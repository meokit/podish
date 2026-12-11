using System.Runtime.InteropServices;
using Fiberish.Core;
using Fiberish.VFS;
using Microsoft.Extensions.Logging;
using static Podish.Core.Graphics.GlesOp;
using static Podish.Core.Graphics.GlToken;

namespace Podish.Core.Graphics;

internal sealed unsafe partial class AngleDevice
{
    private bool LinearWriter => LinearReader && _angle.SupportsLinearWriter;

    // Native EGLImage siblings are optimal GL storage. Retain the actual
    // native resource, not the GLuint name; a deleted source name can
    // survive as a sibling/FBO attachment or pending publication.
    private sealed class LinearWriterState(HostGlLibrary library, SharedGpuPrimeLease lease, nint imported,
        nint source, nint nativeImage)
    {
        internal readonly SharedGpuPrimeLease Lease = lease;
        internal nint Imported = imported;
        internal readonly nint Source = source, Image = nativeImage;
        internal LinearReadContext? DirtyOwner;
        internal bool Failed;
        internal NativePublication? InFlight;

        internal bool RetireProducer()
        {
            if (Imported == 0) return true;
            InFlight?.Drain();
            if (!library.DestroyDrawLinear(Imported)) return false;
            Imported = 0;
            Lease.Dispose();
            return true;
        }

        internal bool Retire()
        {
            if (!RetireProducer() || !library.DestroyLinearImage(Image)) return false;
            library.DestroyWriteTexture(Source);
            return true;
        }
    }

    // One reference for the real GL texture name, and one for each tracked
    // framebuffer attachment. Name deletion/reuse cannot alias a different
    // writer, and changing the actual EGLImage on a live texture changes
    // every attachment of that same object.
    private sealed class WriterTexture
    {
        internal LinearImage? Image { get; private set; }
        private int _references = 1;

        internal WriterTexture(LinearImage image)
        {
            Image = image;
            image.Retain();
        }

        internal void Retain() => _references++;
        internal void Release()
        {
            if (--_references == 0) Image?.Release();
        }

        internal void Replace(LinearImage image)
        {
            if (ReferenceEquals(Image, image)) return;
            image.Retain();
            Image?.Release();
            Image = image;
        }

        internal void Orphan()
        {
            Image?.Release();
            Image = null;
        }
    }

    private int AttachWriterImage(Context context, Session session, uint id)
    {
        var state = context.LinearReader!;
        if (!session.LinearImages.TryGetValue(id, out var image) || !image.Usable ||
            image.Buffer.PrimeFormat != DrmScanoutBuffer.Abgr8888 || state.Group.Uncertain)
            return Flag(context, InvalidValue);
        uint name = (uint)GetInteger(TextureBinding2D);
        if (name == 0 || state.Group.PrivateNames.Contains(name) || state.Group.Names.ContainsKey(name))
            return Flag(context, InvalidOperation);
        var previous = state.Group.WriterTextures.GetValueOrDefault(name);
        if (previous == null && state.Group.WriterTextures.Count >= MaxObjects)
            return Flag(context, GL_OUT_OF_MEMORY);
        if (ReferenceEquals(previous?.Image, image)) return image.Writer?.Failed == true ? Flag(context, InvalidOperation) : 0;
        var getError = (delegate* unmanaged[Cdecl]<uint>)Gl("glGetError");
        SaveNativeErrors(context, getError);
        if (image.Writer == null)
        {
            if (!CreateWriterStorage(context, image, name, previous, getError)) return 0;
        }
        else
        {
            if (image.Writer.Failed) return Flag(context, InvalidOperation);
            _angle.BindLinearImage(image.Writer.Image);
            if (!CheckNativeError(context, getError)) return 0;
        }
        if (previous != null) previous.Replace(image);
        else state.Group.WriterTextures.Add(name, new WriterTexture(image));
        return 0;
    }

    private bool CreateWriterStorage(Context context, LinearImage image, uint name, WriterTexture? previous,
        delegate* unmanaged[Cdecl]<uint> getError)
    {
        // Exclusive producer import is on the same typed PGR1 backing as
        // every window or Vulkan producer. It holds no write epoch until
        // the actual publication, after private optimal rendering.
        var lease = SharedGpuPrime.AcquireDirect(image.File, image.Buffer.BackingSize, _angle.LinearCopyAlignment);
        if (lease == null) { Flag(context, InvalidOperation); return false; }
        nint imported = 0, source = 0, nativeImage = 0;
        bool created = false;
        try
        {
            imported = _angle.ImportDrawLinear(lease);
            if (imported == 0) { Flag(context, InvalidOperation); return false; }
            var texImage = (delegate* unmanaged[Cdecl]<uint, int, int, int, int, int, uint, uint, void*, void>)Gl("glTexImage2D");
            uint unpack = context.Version >= 3 ? (uint)GetInteger(GL_PIXEL_UNPACK_BUFFER_BINDING /* PIXEL_UNPACK_BUFFER_BINDING */) : 0;
            var bindBuffer = (delegate* unmanaged[Cdecl]<uint, uint, void>)Gl("glBindBuffer");
            if (unpack != 0) bindBuffer(GL_PIXEL_UNPACK_BUFFER /* PIXEL_UNPACK_BUFFER */, 0);
            try
            {
                // Real optimal texture allocation. No guest pixel data,
                // no readback. For this full-overwrite output profile
                // the previous backing contents are not imported.
                texImage(Texture2D, 0, GL_RGBA, (int)image.Buffer.Width, (int)image.Buffer.Height,
                    0, GL_RGBA, GL_UNSIGNED_BYTE, null);
            }
            finally { if (unpack != 0) bindBuffer(GL_PIXEL_UNPACK_BUFFER, unpack); }
            if (!CheckNativeError(context, getError)) return false;
            previous?.Orphan();
            source = _angle.CaptureWriteTexture(name, image.Buffer.Width, image.Buffer.Height);
            if (source == 0) { Flag(context, InvalidOperation); return false; }
            nativeImage = _angle.CreateWriterImage(source, context.Handle, name);
            if (nativeImage == 0) { Flag(context, InvalidOperation); return false; }
            image.Writer = new LinearWriterState(_angle, lease, imported, source, nativeImage);
            created = true;
            _logger.LogDebug("Host GL imported writable EGLImage {Width}x{Height}", image.Buffer.Width, image.Buffer.Height);
            return true;
        }
        finally
        {
            if (!created)
            {
                if (nativeImage != 0 && !_angle.DestroyLinearImage(nativeImage))
                {
                    _angle.RetainUnretiredImport((lease, imported, source, nativeImage, image));
                    image.Quarantine(null);
                }
                else
                {
                    if (source != 0) _angle.DestroyWriteTexture(source);
                    if (imported == 0 || _angle.DestroyDrawLinear(imported)) lease.Dispose();
                    else
                    {
                        _angle.RetainUnretiredImport((lease, imported));
                        image.Quarantine(null);
                    }
                }
            }
        }
    }

    private void ReplaceWriterAttachment(LinearReadContext state, uint framebuffer, WriterTexture? writer)
    {
        if (state.WriterFramebuffers.GetValueOrDefault(framebuffer) == writer) return;
        if (state.WriterFramebuffers.Remove(framebuffer, out var previous)) previous.Release();
        if (writer != null)
        {
            writer.Retain();
            state.WriterFramebuffers.Add(framebuffer, writer);
        }
    }

    private void RemoveWriterTextureNames(Context context, ReadOnlySpan<uint> names)
    {
        var state = context.LinearReader!;
        if (state.Group.WriterTextures.Count == 0) return;
        uint draw = (uint)GetInteger(GL_FRAMEBUFFER_BINDING);
        uint read = context.Version >= 3 ? (uint)GetInteger(ReadFramebufferBinding) : draw;
        foreach (uint name in names)
        {
            if (!state.Group.WriterTextures.Remove(name, out var writer)) continue;
            // GL deletion detaches from currently bound framebuffers;
            // unbound FBOs may retain the old texture object.
            if (state.WriterFramebuffers.GetValueOrDefault(draw) == writer) ReplaceWriterAttachment(state, draw, null);
            if (read != draw && state.WriterFramebuffers.GetValueOrDefault(read) == writer)
                ReplaceWriterAttachment(state, read, null);
            writer.Release();
        }
    }

    private bool DispatchLinearWriterGl(Context context, uint op, GlesArgs a, GuestMemory guest, out int value)
    {
        value = 0;
        var state = context.LinearReader!;
        if (state.Group.Uncertain) { value = Flag(context, InvalidOperation); return true; }
        switch (op)
        {
            case GlFramebufferTexture2D:
            case GlFramebufferRenderbuffer:
            {
                // Let the existing guards/native GL handle non-writer
                // objects and invalid private/external names.
                WriterTexture? writer = null;
                if (op == GlFramebufferTexture2D)
                {
                    if (a[2] == TextureExternal || state.Group.Names.ContainsKey(a[3]) ||
                        state.Group.PrivateNames.Contains(a[3])) return false;
                    writer = state.Group.WriterTextures.GetValueOrDefault(a[3]);
                    if (writer?.Image != null && (a[1] != ColorAttachment || a[2] != Texture2D || a[4] != 0))
                    { value = Flag(context, InvalidOperation); return true; }
                }
                if (a[1] != ColorAttachment) return false;
                var fb = GuestFramebuffer(context, a[0]);
                if (fb == 0 || (writer == null && !state.WriterFramebuffers.ContainsKey(fb))) return false;
                var getError = (delegate* unmanaged[Cdecl]<uint>)Gl("glGetError");
                SaveNativeErrors(context, getError);
                value = DispatchGl(context, op, a, guest);
                if (CheckNativeError(context, getError)) ReplaceWriterAttachment(state, fb, writer);
                return true;
            }
            case GlFramebufferTextureLayer:
            {
                if (state.Group.WriterTextures.GetValueOrDefault(a[2])?.Image != null)
                { value = Flag(context, InvalidOperation); return true; }
                var fb = GuestFramebuffer(context, a[0]);
                if (a[1] != ColorAttachment || !state.WriterFramebuffers.ContainsKey(fb)) return false;
                var getError = (delegate* unmanaged[Cdecl]<uint>)Gl("glGetError");
                SaveNativeErrors(context, getError);
                value = DispatchGl(context, op, a, guest);
                if (CheckNativeError(context, getError)) ReplaceWriterAttachment(state, fb, null);
                return true;
            }
            case GlDeleteFramebuffers when state.WriterFramebuffers.Count != 0:
            {
                if ((int)a[0] < 0) { value = Flag(context, InvalidValue); return true; }
                int count = Count(a[0], 4);
                if (count == 0) return true;
                var names = MemoryMarshal.Cast<byte, uint>(guest.Input(a.Pointer(1), count));
                fixed (uint* ptr = names)
                    ((delegate* unmanaged[Cdecl]<int, uint*, void>)Gl("glDeleteFramebuffers"))(names.Length, ptr);
                foreach (uint name in names) ReplaceWriterAttachment(state, name, null);
                return true;
            }
            case GlTexImage2D or GlCopyTexImage2D or GlCompressedTexImage2D or GlTexStorage2D:
            {
                // GL storage redefinition orphans this native EGLImage
                // sibling. Existing FBO attachments reference the same GL
                // texture object, not an independently retained image.
                // Dirty publication retains the old source separately.
                if (a[0] != Texture2D ||
                    state.Group.WriterTextures.GetValueOrDefault((uint)GetInteger(TextureBinding2D)) is not { Image: not null } sibling)
                    return false;
                if (op != GlTexStorage2D && a[1] != 0)
                { value = Flag(context, InvalidOperation); return true; }
                var getError = (delegate* unmanaged[Cdecl]<uint>)Gl("glGetError");
                SaveNativeErrors(context, getError);
                uint priorError = context.Error;
                context.Error = 0;
                try
                {
                    value = DispatchGl(context, op, a, guest);
                    if (CheckNativeError(context, getError) && context.Error == 0) sibling.Orphan();
                }
                finally { if (priorError != 0) context.Error = priorError; }
                return true;
            }
            case GlTexSubImage2D:
                if (a[0] != Texture2D ||
                    state.Group.WriterTextures.GetValueOrDefault((uint)GetInteger(TextureBinding2D))?.Image is not { } upload)
                    return false;
                // Android HardwareBitmapUploader writes a complete RGBA8
                // level, then fences the publication. No old backing
                // contents are imported, so partial updates remain invalid.
                if (a[1] != 0 || a[2] != 0 || a[3] != 0 ||
                    a[4] != upload.Buffer.Width || a[5] != upload.Buffer.Height ||
                    a[6] != GL_RGBA || a[7] != GL_UNSIGNED_BYTE)
                { value = Flag(context, InvalidOperation); return true; }
                value = WriteLinearImage(context, upload, op, a, guest);
                return true;
            case GlCopyTexSubImage2D or GlCompressedTexSubImage2D or GlGenerateMipmap:
                // Arbitrary mutations of shared EGLImage contents are not
                // supported by the full-overwrite contract.
                if (a[0] == Texture2D && state.Group.WriterTextures.GetValueOrDefault((uint)GetInteger(TextureBinding2D))?.Image != null)
                { value = Flag(context, InvalidOperation); return true; }
                return false;
        }

        if (state.WriterFramebuffers.Count == 0 || !IsWriterDraw(op, a) ||
            !state.WriterFramebuffers.TryGetValue((uint)GetInteger(GL_FRAMEBUFFER_BINDING), out var target) || target.Image is not { } image)
            return false;
        value = WriteLinearImage(context, image, op, a, guest);
        return true;
    }

    private int WriteLinearImage(Context context, LinearImage image, uint op, GlesArgs a, GuestMemory guest)
    {
        var state = context.LinearReader!;
        var writerState = image.Writer;
        if (!image.Usable || writerState == null || writerState.Failed ||
            (state.DirtyWriter != null && !ReferenceEquals(state.DirtyWriter, image)) ||
            (writerState.DirtyOwner != null && !ReferenceEquals(writerState.DirtyOwner, state)))
            return Flag(context, InvalidOperation);

        var error = (delegate* unmanaged[Cdecl]<uint>)Gl("glGetError");
        SaveNativeErrors(context, error);
        uint saved = context.Error;
        context.Error = 0;
        try
        {
            int value = DispatchLinearReaderGlCore(context, op, a, guest, out var result) ? result : DispatchGl(context, op, a, guest);
            if (CheckNativeError(context, error) && context.Error == 0 && state.DirtyWriter == null)
            {
                image.Retain();
                state.DirtyWriter = image;
                writerState.DirtyOwner = state;
            }
            return value;
        }
        finally { if (saved != 0) context.Error = saved; }
    }

    private static bool IsWriterDraw(uint op, GlesArgs a) => op switch
    {
        GlClear => (a[0] & GL_COLOR_BUFFER_BIT) != 0,
        GlDrawArrays or GlDrawArraysInstanced or GlDrawElements or GlDrawElementsInstanced or GlDrawRangeElements => true,
        GlBlitFramebuffer => (a[8] & GL_COLOR_BUFFER_BIT) != 0,
        GlClearBufferfv or GlClearBufferiv or GlClearBufferuiv => a[0] == GL_COLOR,
        _ => false
    };

    private static void ReleaseDirtyWriter(LinearReadContext state)
    {
        if (state.DirtyWriter is not { } image) return;
        state.DirtyWriter = null;
        if (image.Writer != null) image.Writer.DirtyOwner = null;
        image.Release();
    }

    private sealed class PendingImageWrite(AngleDevice owner, KernelScheduler scheduler, Session session,
        Binding binding, Context context, LinearImage image, LinearWriterState writer, SharedGpuEpochs.WriteEpoch write, bool fenceResult, bool asyncFlush, bool finishAfterWrite)
        : PendingGpuWrite(owner, scheduler, write)
    {
        protected override bool Current => ReferenceEquals(context.LinearReader?.PendingWriter, this);
        protected override void Clear() => context.LinearReader!.PendingWriter = null;
        internal override bool FenceResult => fenceResult;
        internal override bool FinishAfterWrite => finishAfterWrite;
        protected override int Fail() => WriterFailure(context, fenceResult);
        protected override int Complete(FiberTask task)
        {
            if (Owner._sessions.Contains(session) && ReferenceEquals(session.Owner, task.Process) &&
                session.Bindings.TryGetValue(task, out var current) && current == binding &&
                session.Contexts.GetValueOrDefault(binding.Context) == context &&
                context.LinearReader?.DirtyWriter == image && image.Writer == writer &&
                writer.DirtyOwner == context.LinearReader && !writer.Failed && image.Usable)
            {
                int result = Owner.CompleteImageWrite(session, task, context, binding, image, writer, Write, fenceResult, asyncFlush);
                if (finishAfterWrite)
                    Owner.PrepareQueueFinish(session, task, binding, context, true, out Finish);
                return result;
            }
            Write.Dispose();
            return Fail();
        }
    }

    private int PrepareImageWrite(Session session, FiberTask task, Binding binding, Context context, bool allowPending,
        out PendingGpuWrite? pending, bool fenceResult = false, bool asyncFlush = false, bool finishAfterWrite = false)
    {
        pending = null;
        var state = context.LinearReader!;
        if (state.PendingWriter != null || state.DirtyWriter is not { Writer: { } writer } image ||
            !image.Usable || writer.Failed || writer.DirtyOwner != state)
            return WriterFailure(context, fenceResult);
        if (writer.InFlight is { } previous)
        {
            if (!previous.Drain()) return WriterFailure(context, fenceResult);
            writer.InFlight = null;
        }
        if (writer.Lease.ReserveWrite(task.CommonKernel) is not { } write)
            return WriterFailure(context, fenceResult);
        if (write.Ready.Signaled) return CompleteImageWrite(session, task, context, binding, image, writer, write, fenceResult, asyncFlush);
        if (!allowPending) { write.Dispose(); return WriterFailure(context, fenceResult); }
        try
        {
            var request = new PendingImageWrite(this, task.CommonKernel, session, binding, context, image, writer, write, fenceResult, asyncFlush, finishAfterWrite);
            state.PendingWriter = request;
            pending = request;
        }
        catch { write.Dispose(); throw; }
        _logger.LogDebug("Host GL waiting for shared GPU consumer retirement before EGLImage publication");
        return 0;
    }

    private static int WriterFailure(Context context, bool fenceResult) =>
        fenceResult ? -EGL_BAD_ACCESS : Flag(context, InvalidOperation);

    private int PrepareGpuFence(Session session, FiberTask task, bool allowPending, out PendingGpuWrite? pending)
    {
        pending = null;
        if (!session.Bindings.TryGetValue(task, out var binding) || !Bind(session, binding))
            return -EGL_BAD_MATCH;
        var context = session.Contexts[binding.Context];
        if (context.LinearReader?.DirtyWriter != null)
            return PrepareImageWrite(session, task, binding, context, allowPending, out pending, fenceResult: true);
        if (_angle.SupportsAsyncFence)
        {
            var completion = new GpuSubmissionCompletion(task.CommonKernel);
            int fenceFd = VirtualGpuSyncFile.CreateFenceFd(task, MergeContextPublications(context, completion.Fence));
            if (fenceFd < 0) return -EGL_BAD_ALLOC;
            nint nativeFence = _angle.SubmitFence();
            if (nativeFence == 0)
            {
                task.Process.Syscalls.TryFreeFD(fenceFd, task);
                return -EGL_BAD_ACCESS;
            }
            var publication = new NativePublication(completion, () => _angle.WaitFence(nativeFence), true,
                () => { }, _logger, () => _angle.RetainUnretiredImport(nativeFence),
                poll: _angle.SupportsPollFence ? () => _angle.PollFence(nativeFence) : null);
            TrackPublication(context, publication);
            _logger.LogDebug("Host GL submitted asynchronous queue fence");
            return fenceFd;
        }
        if (!_angle.RetireLinearReadBatch() || !DrainPublications(context)) return -EGL_BAD_ACCESS;
        int fd = VirtualGpuSyncFile.CreateFenceFd(task, null);
        return fd < 0 ? -EGL_BAD_ALLOC : fd;
    }

    private int CompleteImageWrite(Session session, FiberTask task, Context context, Binding binding, LinearImage image,
        LinearWriterState writer, SharedGpuEpochs.WriteEpoch write, bool fenceResult, bool asyncFlush)
    {
        if (!Bind(session, binding) || !write.TryBegin())
        { write.Dispose(); return WriterFailure(context, fenceResult); }

        if ((fenceResult || asyncFlush) && _angle.SupportsAsyncWriter)
        {
            var completion = new GpuSubmissionCompletion(task.CommonKernel, write);
            int asyncFd = fenceResult ? VirtualGpuSyncFile.CreateFenceFd(task, MergeContextPublications(context, completion.Fence)) : -1;
            if (fenceResult && asyncFd < 0) { write.Dispose(); return -EGL_BAD_ALLOC; }
            int submitted = _angle.SubmitWriteLinear(writer.Imported, writer.Source, image.Buffer, out uint format);
            if (submitted != 0)
            {
                if (asyncFd >= 0) task.Process.Syscalls.TryFreeFD(asyncFd, task);
                writer.Failed = true;
                if (!writer.RetireProducer()) image.Quarantine(null);
                ReleaseDirtyWriter(context.LinearReader!);
                return WriterFailure(context, fenceResult);
            }
            uint width = image.Buffer.Width, height = image.Buffer.Height;
            var publication = new NativePublication(_angle, writer.Imported, completion, format == image.Buffer.PrimeFormat,
                () => _logger.LogDebug("Host GL writable EGLImage GPU publication {Width}x{Height}", width, height), _logger);
            writer.InFlight = publication;
            TrackPublication(context, publication);
            _logger.LogDebug("Host GL submitted asynchronous EGLImage GPU publication {Width}x{Height}", width, height);
            ReleaseDirtyWriter(context.LinearReader!);
            return fenceResult ? asyncFd : 0;
        }

        if (!_angle.CopyWriteLinear(writer.Imported, writer.Source, image.Buffer))
        {
            writer.Failed = true;
            // Only proven native retirement can cancel the active epoch.
            if (!writer.RetireProducer()) image.Quarantine(null);
            ReleaseDirtyWriter(context.LinearReader!);
            return WriterFailure(context, fenceResult);
        }

        write.Publish();
        _logger.LogDebug("Host GL writable EGLImage GPU publication {Width}x{Height}", image.Buffer.Width, image.Buffer.Height);
        ReleaseDirtyWriter(context.LinearReader!);
        if (!fenceResult) return 0;
        int fd = VirtualGpuSyncFile.CreateFenceFd(task, null);
        return fd < 0 ? -EGL_BAD_ALLOC : fd;
    }
}
