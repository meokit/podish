using System.Runtime.InteropServices;
using Fiberish.Core;
using Fiberish.VFS;
using Microsoft.Extensions.Logging;

namespace Podish.Core.Graphics;

internal sealed unsafe partial class AngleDevice
{
    private bool LinearReader => LinearAndroid && _angle.SupportsLinearRead;

    // An EGLImage retains its allocation, not a reader epoch. Texture
    // siblings may outlive the public EGLImage token.
    private readonly record struct LinearImageKey(SharedGpuEpochs Epochs, uint Width, uint Height, uint Pitch, uint Format);

    private sealed class LinearImage(HostGlLibrary library, LinearPrimeScanoutBuffer buffer, LinuxFile file, Action onReleased, ILogger logger)
    {
        internal readonly LinearPrimeScanoutBuffer Buffer = buffer;
        internal readonly LinuxFile File = file;
        internal LinearWriterState? Writer;
        internal nint Mapping, Native, Image;
        internal ulong Publication;
        internal volatile bool Uncertain;
        private volatile bool _failed;
        private readonly List<NativePublication> _reads = [];
        private int _references = 1;

        internal void Retain() => _references++;
        internal void TrackRead(NativePublication retirement)
        {
            _reads.RemoveAll(p => p.Ready && !p.Failed);
            _reads.Add(retirement);
        }

        internal void RetireRead(SharedGpuEpochs.ConsumerLease reader, int result)
        {
            if (result is 0 or -2)
            {
                if (result != 0) _failed = true;
                reader.Release();
            }
            else Quarantine(reader);
        }
        internal bool Usable => !Uncertain && !_failed && _references > 0;

        internal void Release()
        {
            if (--_references != 0) return;
            onReleased();
            foreach (var read in _reads) read.Drain();
            _reads.Clear();
            if (Uncertain) return;
            if (Writer != null && !Writer.Retire())
            {
                Quarantine(null);
                return;
            }
            // Native texture siblings have been deleted or their sharegroup
            // has been destroyed; all submitted read batches have retired.
            if ((Image != 0 && !library.DestroyLinearImage(Image)) ||
                (Native != 0 && !library.DestroyLinearReader(Native)))
            {
                Quarantine(null);
                return;
            }
            if (Mapping != 0) SharedGpuMappedInode.Unmap(Mapping, (nuint)Buffer.BackingSize);
            if (Native != 0) logger.LogDebug("Host GL retired shared GPU reader {Width}x{Height}", Buffer.Width, Buffer.Height);
            Buffer.Release();
            File.Close();
        }

        internal bool EnsureNative()
        {
            if (!Usable) return false;
            if (Native != 0) return true;
            Mapping = SharedGpuMappedInode.Map(Buffer.HostFd, (nuint)Buffer.BackingSize);
            if (Mapping is 0 or -1) { Mapping = 0; return false; }
            Native = library.ImportLinearReader(Mapping, Buffer);
            if (Native != 0)
            {
                logger.LogDebug("Host GL imported shared GPU reader {Width}x{Height}", Buffer.Width, Buffer.Height);
                return true;
            }
            SharedGpuMappedInode.Unmap(Mapping, (nuint)Buffer.BackingSize);
            Mapping = 0;
            return false;
        }

        internal void Quarantine(SharedGpuEpochs.ConsumerLease? reader)
        {
            Uncertain = true;
            // A failed native wait does not prove retirement. Root the
            // mapping, native display and exact reader until process exit.
            library.RetainUnretiredImport((this, reader));
        }
    }

    private sealed class LinearExternalTexture(uint name)
    {
        internal readonly uint Name = name;
        internal uint Native;
        internal LinearImage? Image;
        internal int Min = Linear, Mag = Linear;
        internal int Bindings;
        internal bool Named;
        internal bool SamplerDirty = true;
    }

    private sealed class LinearReadGroup
    {
        internal readonly ExternalProgramState Programs = new();
        internal readonly Dictionary<uint, LinearExternalTexture> Names = [];
        internal readonly HashSet<LinearExternalTexture> Textures = [];
        internal readonly HashSet<uint> PrivateNames = [];
        internal readonly Dictionary<uint, WriterTexture> WriterTextures = [];
        internal bool Uncertain;
        internal bool NeedsCollection;
    }

    private sealed class LinearReadContext(LinearReadGroup group)
    {
        internal readonly LinearReadGroup Group = group;
        internal readonly Dictionary<uint, LinearExternalTexture> Units = [];
        internal readonly LinearExternalTexture Default = new(0) { Bindings = 1 };
        internal readonly Dictionary<uint, WriterTexture> WriterFramebuffers = [];
        internal LinearImage? DirtyWriter;
        internal PendingImageWrite? PendingWriter;
    }

    private int ImportAndroidImage(Session session, FiberTask task, GlesArgs a, GuestMemory guest)
    {
        if (session.LinearImages.Count >= MaxObjects) return -0x3003;
        Span<byte> handle = stackalloc byte[Pgr1Layout.NativeHandleSize];
        guest.Read(a.Pointer(0), handle);
        if (!Pgr1Layout.TryParse(handle, out var metadata) || (_angle.LinearReadFormats & (1u << (int)metadata.Format)) == 0 ||
            metadata.Width != a[1] || metadata.Height != a[2] || metadata.PixelStride != a[3] || metadata.Format != a[4])
            return -0x300C;
        uint fourcc = metadata.Format switch
        {
            Pgr1Layout.Bgra8888 => DrmScanoutBuffer.Argb8888,
            Pgr1Layout.Rgba8888 => DrmScanoutBuffer.Abgr8888,
            Pgr1Layout.Rgbx8888 => DrmScanoutBuffer.Xbgr8888,
            _ => 0
        };
        if (fourcc == 0) return -0x300C;
        var file = task.Process.Syscalls.PinFD(metadata.Fd, task);
        if (file == null) return -0x300C;
        try
        {
            if (file.OpenedInode?.Size != metadata.Size ||
                SharedGpuPrime.GetLinearBuffer(file, metadata.Width, metadata.Height, metadata.Pitch,
                    0, fourcc) is not { } scanout) return -0x300C;
            var key = new LinearImageKey(scanout.Epochs, scanout.Width, scanout.Height, scanout.Pitch, scanout.PrimeFormat);
            if (session.LinearImageCache.TryGetValue(key, out var existing))
            {
                scanout.Release();
                if (!existing.Usable) return -0x3002;
                existing.Retain();
            }
            else
            {
                if (session.LinearImageCache.Count >= MaxObjects) { scanout.Release(); return -0x3003; }
                file.Get();
                try
                {
                    existing = new LinearImage(_angle, scanout, file, () => session.LinearImageCache.Remove(key), _logger);
                    session.LinearImageCache.Add(key, existing);
                }
                catch { scanout.Release(); file.Close(); throw; }
            }
            var image = existing;
            uint id = session.NextId++;
            session.LinearImages.Add(id, image);
            return (int)id;
        }
        finally { file.Close(); }
    }

    private static LinearExternalTexture ReadTexture(LinearReadContext state, uint unit) =>
        state.Units.GetValueOrDefault(unit) ?? state.Default;

    private void CollectReadTextures(LinearReadGroup group, bool contextDestroyed = false)
    {
        if (group.Uncertain || (!contextDestroyed && !group.NeedsCollection)) return;
        group.NeedsCollection = false;
        foreach (var texture in group.Textures.Where(t => !t.Named && t.Bindings == 0).ToArray())
        {
            if (texture.Native != 0)
            {
                if (!contextDestroyed) DeleteReadTexture(texture.Native);
                group.PrivateNames.Remove(texture.Native);
            }
            texture.Image?.Release();
            group.Textures.Remove(texture);
        }
    }

    private void QuarantineReadGroup(LinearReadGroup group)
    {
        if (group.Uncertain) return;
        group.Uncertain = true;
        foreach (var texture in group.Textures)
            texture.Image?.Quarantine(null);
        foreach (var texture in group.WriterTextures.Values)
            texture.Image?.Quarantine(null);
        _angle.RetainUnretiredImport(group);
    }

    private void DeleteReadTexture(uint name) =>
        ((delegate* unmanaged[Cdecl]<int, uint*, void>)Gl("glDeleteTextures"))(1, &name);

    private uint NewReadTexture(LinearReadGroup group)
    {
        uint name = 0;
        ((delegate* unmanaged[Cdecl]<int, uint*, void>)Gl("glGenTextures"))(1, &name);
        if (name != 0) group.PrivateNames.Add(name);
        return name;
    }

    // Called after destroying this native context; orphaned objects in an
    // alive sharegroup are collected the next time one of its contexts
    // becomes current. Last sharegroup teardown retires all native names.
    private void ReleaseReadContext(LinearReadContext state, bool last)
    {
        state.PendingWriter?.CancelLocked();
        ReleaseDirtyWriter(state);
        foreach (var fb in state.WriterFramebuffers.Values) fb.Release();
        state.WriterFramebuffers.Clear();
        foreach (var texture in state.Units.Values) texture.Bindings--;
        state.Default.Bindings--;
        state.Units.Clear();
        state.Group.NeedsCollection = true;
        if (!last) return;
        foreach (var texture in state.Group.Textures) texture.Named = false;
        state.Group.Names.Clear();
        foreach (var writer in state.Group.WriterTextures.Values) writer.Release();
        state.Group.WriterTextures.Clear();
        CollectReadTextures(state.Group, contextDestroyed: true);
    }

    private int BindReadTexture(Context context, uint name)
    {
        var state = context.LinearReader!;
        var group = state.Group;
        uint unit = (uint)GetInteger(ActiveTexture);
        var old = ReadTexture(state, unit);
        if (name == old.Name && (name == 0 || group.Names.GetValueOrDefault(name) == old)) return 0;
        if (name == 0) state.Units.Remove(unit);
        else
        {
            if (group.PrivateNames.Contains(name)) return Flag(context, InvalidOperation);
            if (!group.Names.TryGetValue(name, out var texture))
            {
                if (((delegate* unmanaged[Cdecl]<uint, byte>)Gl("glIsTexture"))(name) != 0)
                    return Flag(context, InvalidOperation);
                if (group.Textures.Count >= MaxObjects) return Flag(context, 0x0505);
                // Reserve the guest GL name, but never attach backing to
                // this placeholder; hidden sibling names cannot be used
                // as ordinary textures or framebuffer attachments.
                var previous = (uint)GetInteger(TextureBinding2D);
                var getError = (delegate* unmanaged[Cdecl]<uint>)Gl("glGetError");
                SaveNativeErrors(context, getError);
                BindTexture2D(name);
                bool ok = CheckNativeError(context, getError);
                BindTexture2D(previous);
                if (!ok) return 0;
                texture = new LinearExternalTexture(name) { Named = true };
                group.Names.Add(name, texture);
                group.Textures.Add(texture);
            }
            texture.Bindings++;
            state.Units[unit] = texture;
        }
        if (old.Name != 0) { old.Bindings--; if (!old.Named && old.Bindings == 0) group.NeedsCollection = true; }
        CollectReadTextures(group);
        return 0;
    }

    private int AttachLinearImage(Context context, Session session, uint target, uint id)
    {
        if (target == Texture2D && LinearWriter)
            return AttachWriterImage(context, session, id);
        if (target != TextureExternal) return Flag(context, InvalidEnum);
        if (!session.LinearImages.TryGetValue(id, out var image)) return Flag(context, InvalidValue);
        var state = context.LinearReader!;
        var texture = ReadTexture(state, (uint)GetInteger(ActiveTexture));
        var group = state.Group;
        if (group.Uncertain || !image.Usable) return Flag(context, InvalidOperation);
        if (texture.Image == image) return 0;
        var previous = (uint)GetInteger(TextureBinding2D);
        var getError = (delegate* unmanaged[Cdecl]<uint>)Gl("glGetError");
        SaveNativeErrors(context, getError);
        uint native = NewReadTexture(group);
        if (native == 0) return Flag(context, 0x0505);
        bool attached = false;
        try
        {
            if (!image.EnsureNative()) return Flag(context, InvalidOperation);
            BindTexture2D(native);
            SetReadSampler(texture);
            if (image.Image == 0)
            {
                if (_angle.IsZink)
                {
                    var texImage = (delegate* unmanaged[Cdecl]<uint, int, int, int, int, int, uint, uint, void*, void>)Gl("glTexImage2D");
                    uint format = image.Buffer.PrimeFormat switch
                    {
                        DrmScanoutBuffer.Argb8888 => 0x80E1u, // GL_BGRA_EXT
                        DrmScanoutBuffer.Abgr8888 => 0x1908u, // GL_RGBA
                        DrmScanoutBuffer.Xbgr8888 => 0x1907u, // GL_RGB, opaque alpha
                        _ => 0
                    };
                    if (format == 0) return Flag(context, InvalidOperation);
                    texImage(Texture2D, 0, (int)format, (int)image.Buffer.Width, (int)image.Buffer.Height, 0, format, 0x1401, null);
                    if (!CheckNativeError(context, getError)) return 0;
                }
                image.Image = _angle.CreateLinearImage(image.Native, context.Handle, native);
                if (image.Image == 0) return Flag(context, InvalidOperation);
                if (!_angle.IsZink) _angle.BindLinearImage(image.Image);
            }
            else _angle.BindLinearImage(image.Image);

            if (!CheckNativeError(context, getError)) return 0;
            attached = true;
            image.Retain();
            if (texture.Native != 0)
            {
                DeleteReadTexture(texture.Native);
                group.PrivateNames.Remove(texture.Native);
            }
            texture.Image?.Release();
            texture.Image = image;
            texture.Native = native;
            texture.SamplerDirty = false;
            return 0;
        }
        finally
        {
            BindTexture2D(previous);
            if (!attached)
            {
                DeleteReadTexture(native);
                group.PrivateNames.Remove(native);
            }
        }
    }

    private void SetReadSampler(LinearExternalTexture texture)
    {
        var parameter = (delegate* unmanaged[Cdecl]<uint, uint, int, void>)Gl("glTexParameteri");
        parameter(Texture2D, MinFilter, texture.Min);
        parameter(Texture2D, MagFilter, texture.Mag);
        parameter(Texture2D, WrapS, ClampToEdge);
        parameter(Texture2D, WrapT, ClampToEdge);
    }

    private bool DispatchLinearReaderGl(Context context, uint op, GlesArgs a, GuestMemory guest, out int value)
    {
        if (LinearWriter && DispatchLinearWriterGl(context, op, a, guest, out value)) return true;
        return DispatchLinearReaderGlCore(context, op, a, guest, out value);
    }

    private bool DispatchLinearReaderGlCore(Context context, uint op, GlesArgs a, GuestMemory guest, out int value)
    {
        if (DispatchExternalProgramGl(context, op, a, guest, out value)) return true;
        var state = context.LinearReader!;
        var group = state.Group;
        CollectReadTextures(group);
        value = 0;
        if (group.Uncertain) { value = Flag(context, InvalidOperation); return true; }
        switch (op)
        {
            case GlGetBooleanv or GlGetFloatv or GlGetIntegerv when a[0] == TextureBindingExternal:
                WriteTextureQuery(op, guest, a.Pointer(1), (int)ReadTexture(state, (uint)GetInteger(ActiveTexture)).Name);
                return true;
            case GlBindTexture:
                if (a[0] == TextureExternal) { value = BindReadTexture(context, a[1]); return true; }
                if (group.Names.ContainsKey(a[1]) || group.PrivateNames.Contains(a[1]))
                { value = Flag(context, InvalidOperation); return true; }
                return false;
            case GlIsTexture when group.PrivateNames.Contains(a[0]):
                return true;
            case GlFramebufferTexture2D when a[2] == TextureExternal:
                value = Flag(context, InvalidEnum);
                return true;
            case GlFramebufferTexture2D when group.Names.ContainsKey(a[3]) || group.PrivateNames.Contains(a[3]):
                value = Flag(context, InvalidOperation);
                return true;
            case GlFramebufferTextureLayer when group.Names.ContainsKey(a[2]) || group.PrivateNames.Contains(a[2]):
                value = Flag(context, InvalidOperation);
                return true;
            case GlDeleteTextures:
                if ((int)a[0] < 0) { value = Flag(context, InvalidValue); return true; }
                var count = Count(a[0], 4);
                if (count == 0) return true;
                var names = MemoryMarshal.Cast<byte, uint>(guest.Input(a.Pointer(1), count));
                foreach (uint name in names)
                    if (group.PrivateNames.Contains(name)) { value = Flag(context, InvalidOperation); return true; }
                fixed (uint* ptr = names)
                    ((delegate* unmanaged[Cdecl]<int, uint*, void>)Gl("glDeleteTextures"))(names.Length, ptr);
                RemoveWriterTextureNames(context, names);
                foreach (uint name in names)
                {
                    if (!group.Names.Remove(name, out var texture)) continue;
                    texture.Named = false;
                    group.NeedsCollection = true;
                    foreach (var unit in state.Units.Where(entry => entry.Value == texture).Select(entry => entry.Key).ToArray())
                    {
                        texture.Bindings--;
                        state.Units.Remove(unit);
                    }
                }
                CollectReadTextures(group);
                return true;
            case GlDrawArrays or GlDrawArraysInstanced or GlDrawElements or GlDrawElementsInstanced or GlDrawRangeElements:
                if (!TryGetExternalUnits(context, out var units)) { value = Flag(context, InvalidOperation); return true; }
                if (units == null) return false;
                value = DrawLinearImages(context, op, a, guest, units);
                return true;
        }
        if (a[0] != TextureExternal) return false;
        switch (op)
        {
            case GlGetTexParameterfv or GlGetTexParameteriv or GlTexParameterf or GlTexParameterfv or GlTexParameteri or GlTexParameteriv:
                var texture = ReadTexture(state, (uint)GetInteger(ActiveTexture));
                int min = texture.Min, mag = texture.Mag;
                value = ExternalSamplerParameter(context, op, a, guest, ref texture.Min, ref texture.Mag);
                if (min != texture.Min || mag != texture.Mag) texture.SamplerDirty = true;
                return true;
            case GlTexImage2D or GlTexSubImage2D or GlCopyTexImage2D or GlCopyTexSubImage2D or
                 GlCompressedTexImage2D or GlCompressedTexSubImage2D or GlGenerateMipmap or GlTexStorage2D:
                value = Flag(context, InvalidEnum);
                return true;
        }
        return false;
    }

    private int DrawLinearImages(Context context, uint op, GlesArgs a, GuestMemory guest, HashSet<uint> units)
    {
        var state = context.LinearReader!;
        var previousUnit = (uint)GetInteger(ActiveTexture);
        var previous = new List<(uint Unit, uint Texture)>();
        var readers = new Dictionary<LinearImage, SharedGpuEpochs.ConsumerLease>();
        var admitted = new HashSet<LinearImage>();
        bool drawSubmitted = false;
        try
        {
            foreach (uint unit in units)
            {
                // GLES3 can consume ESSL1 external samplers. A sampler
                // object with external-incompatible modes is not a
                // validated sampling configuration; never silently let
                // an ordinary 2D repeat/mipmap sampler alter external
                // image reads.
                if (context.Version >= 3)
                {
                    SelectTextureUnit(unit);
                    uint sampler = (uint)GetInteger(0x8919); // GL_SAMPLER_BINDING
                    if (sampler != 0)
                    {
                        var get = (delegate* unmanaged[Cdecl]<uint, uint, int*, void>)Gl("glGetSamplerParameteriv");
                        int min = 0, s = 0, t = 0;
                        get(sampler, MinFilter, &min);
                        get(sampler, WrapS, &s);
                        get(sampler, WrapT, &t);
                        if (min is not (Linear or Nearest) || s != ClampToEdge || t != ClampToEdge)
                            return Flag(context, InvalidOperation);
                    }
                }
                var texture = ReadTexture(state, unit);
                if (texture.Native == 0)
                {
                    texture.Native = NewReadTexture(state.Group);
                    if (texture.Native == 0) return Flag(context, 0x0505);
                }
                if (texture.Image is { } image && admitted.Add(image))
                {
                    if (!image.Usable || image.Buffer.Epochs.SnapshotPublished() is not { } ticket ||
                        !image.Buffer.Epochs.TryRead(ticket, out var reader) || reader == null)
                        return Flag(context, InvalidOperation);
                    readers.Add(image, reader);
                    if (_angle.IsZink && image.Publication != ticket)
                    {
                        bool async = _angle.SupportsAsyncRead;
                        if (!(async ? _angle.SubmitLinearRead(image.Native, texture.Native, image.Buffer) :
                            _angle.RefreshLinearImage(image.Native, texture.Native, image.Buffer)))
                        {
                            image.Quarantine(reader);
                            readers.Remove(image);
                            return Flag(context, InvalidOperation);
                        }
                        if (async)
                        {
                            // A Zink sample uses the private optimal texture.
                            // Only the copy, not subsequent samples, owns this read.
                            var publication = new NativePublication(new GpuSubmissionCompletion(guest.Scheduler),
                                () => _angle.WaitLinear(image.Native), true, () => { }, _logger,
                                retire: result => image.RetireRead(reader, result),
                                poll: _angle.SupportsPollLinear ? () => _angle.PollLinear(image.Native) : null);
                            image.TrackRead(publication);
                            TrackPublication(context, publication);
                            readers.Remove(image);
                            _logger.LogDebug("Host Zink submitted asynchronous shared GPU reader refresh");
                        }
                        image.Publication = ticket;
                        _logger.LogDebug("Host Zink refreshed shared GPU reader publication {Publication} {Width}x{Height}", ticket, image.Buffer.Width, image.Buffer.Height);
                    }
                }
                SelectTextureUnit(unit);
                previous.Add((unit, (uint)GetInteger(TextureBinding2D)));
                BindTexture2D(texture.Native);
                if (texture.SamplerDirty) { SetReadSampler(texture); texture.SamplerDirty = false; }
            }
            // Zink backing reads belong to their submitted copies.
            // Sampling the private texture needs no additional backing epoch.
            if (_angle.IsZink)
            {
                foreach (var reader in readers.Values) reader.Release();
                readers.Clear();
            }
            drawSubmitted = true;
            return DispatchGl(context, op, a, guest);
        }
        finally
        {
            // Submit at the draw boundary so another guest can reserve the
            // backing even if this context goes idle without glFlush.
            // All alias images sampled by this draw share one real fence.
            if (drawSubmitted && readers.Count > 0)
            {
                nint nativeFence = _angle.SupportsAsyncRead ? _angle.SubmitFence() : 0;
                if (nativeFence != 0)
                {
                    var batch = readers.ToArray();
                    var publication = new NativePublication(new GpuSubmissionCompletion(guest.Scheduler),
                        () => _angle.WaitFence(nativeFence), true, () => { }, _logger,
                        () => _angle.RetainUnretiredImport(nativeFence),
                        result =>
                        {
                            foreach (var (image, reader) in batch) image.RetireRead(reader, result);
                        }, poll: _angle.SupportsPollFence ? () => _angle.PollFence(nativeFence) : null);
                    foreach (var (image, _) in batch) image.TrackRead(publication);
                    TrackPublication(context, publication);
                    readers.Clear();
                    _logger.LogDebug("Host GL submitted asynchronous alias reader retirement");
                }
                else if (!_angle.RetireLinearReadBatch())
                {
                    foreach (var (image, reader) in readers) image.Quarantine(reader);
                    readers.Clear();
                    Flag(context, InvalidOperation);
                }
            }
            foreach (var reader in readers.Values) reader.Release();
            foreach (var (unit, texture) in previous)
            {
                SelectTextureUnit(unit);
                BindTexture2D(texture);
            }
            SelectTextureUnit(previousUnit);
        }
    }
}
