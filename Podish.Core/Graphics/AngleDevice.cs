using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.VFS;
using Microsoft.Extensions.Logging;
using static Podish.Core.Graphics.GlesOp;
using static Podish.Core.Graphics.GlToken;

namespace Podish.Core.Graphics;

/// <summary>The Podish generated GLES ioctl device (IA-32 and AArch64). All native handles stay on the host.</summary>
internal sealed unsafe partial class AngleDevice : IDisposable
{
    internal const string Name = "podish-gles";
    private const uint RequestV1 = GeneratedGlesAbi.IoctlLegacy32, RequestV2 = GeneratedGlesAbi.Ioctl32, Request64 = GeneratedGlesAbi.Ioctl64;
    private const uint Abi = 2;
    private const int MaxObjects = 64;
    private const int MaxSurfacePixels = 2 * FramebufferDevice.DimensionLimit * FramebufferDevice.DimensionLimit;
    private const uint Pbuffer = 0, Fbdev = 1, Wayland = 2, FbdevPbuffer = 3, Gbm = 4, AndroidWindow = 5;

    private enum EglOperation : uint
    {
        Initialize = PgOp.PG_INIT,
        CreateContext = PgOp.PG_CREATE_CONTEXT,
        DestroyContext = PgOp.PG_DESTROY_CONTEXT,
        CreateSurface = PgOp.PG_CREATE_SURFACE,
        DestroySurface = PgOp.PG_DESTROY_SURFACE,
        MakeCurrent = PgOp.PG_MAKE_CURRENT,
        Present = PgOp.PG_FRAME,
        ResizeSurface = PgOp.PG_RESIZE_SURFACE,
        FramebufferSize = PgOp.PG_FB_SIZE,
        ReleaseThread = PgOp.PG_RELEASE_THREAD,
        SwapBuffers = PgOp.PG_SWAP,
        CreateGbmSurface = PgOp.PG_CREATE_GBM_SURFACE,
        ImportImage = PgOp.PG_IMPORT_IMAGE,
        DestroyImage = PgOp.PG_DESTROY_IMAGE,
        ImageRenderbuffer = PgOp.PG_IMAGE_RENDERBUFFER,
        ImageTexture = PgOp.PG_IMAGE_TEXTURE,
        PresentWaylandGpu = PgOp.PG_PRESENT_WAYLAND_GPU,
        CreateAndroidWindow = PgOp.PG_CREATE_ANDROID_WINDOW,
        BindAndroidBuffer = PgOp.PG_BIND_ANDROID_BUFFER,
        ImportAndroidBuffer = PgOp.PG_IMPORT_ANDROID_BUFFER,
        FinishAndroidBuffer = PgOp.PG_FINISH_ANDROID_BUFFER,
        CreateGpuFence = PgOp.PG_CREATE_GPU_FENCE,
        ValidateGpuFence = PgOp.PG_VALIDATE_GPU_FENCE
    }

    private readonly HostGlLibrary _angle;
    private readonly FramebufferDevice? _fb;
    private readonly bool _linearWayland;
    private bool LinearAndroid => _linearWayland && _angle.LinearAndroidFormat is Pgr1Layout.Rgba8888 or Pgr1Layout.Bgra8888;
    private readonly ILogger _logger;
    private readonly KmsEglOutput? _kms;
    private nint Config => _kms?.Config ?? _angle.Config;
    private bool OpaquePbuffer => !HasKmsOutput && _angle.OpaquePbufferConfig != 0;
    private bool OpaqueAndroid => OpaquePbuffer && LinearAndroid && _angle.OpaqueAndroidCopy;
    internal bool HasKmsOutput { get; }
    internal bool RequiresGeneratedGuestLibraries => _angle.IsZink || _linearWayland;
    private readonly HashSet<Session> _sessions = [];
    private Session? _hostSession;
    private Binding _hostBinding;
    private uint _nextSync = 1;
    private bool _disposed;

    internal AngleDevice(HostGlLibrary.Selection selection, FramebufferDevice? framebuffer, KmsEglWindow? kmsWindow, ILogger logger,
        KmsEglOutput? compositorTextures = null, bool linearWayland = false)
    {
        _angle = HostGlLibrary.Acquire(selection, kmsWindow);
        _fb = framebuffer;
        _logger = logger;
        _linearWayland = linearWayland;
        try
        {
            if (_linearWayland && !_angle.SupportsLinearCopy)
                throw new InvalidOperationException("The selected Host GL backend lacks the shared linear GPU copy ABI or capability.");
            if (_angle.SupportsAsyncFence || _angle.SupportsAsyncDraw)
                _logger.LogDebug("Host GL retirement observer: {Mode}",
                    _angle.SupportsPollFence && _angle.SupportsPollLinear ? "shared nonblocking poll pump" : "native blocking compatibility waits");
            HasKmsOutput = kmsWindow != null;
            _kms = HasKmsOutput ? new KmsEglOutput(_angle, kmsWindow, logger) : compositorTextures;
        }
        catch
        {
            _angle.Release();
            throw;
        }
    }

    internal Inode CreateInode(SuperBlock superBlock) => new DeviceInode(superBlock, this);

    private sealed class DeviceInode : Inode, IAsyncIoctl, IFilePrivateSnapshot
    {
        private readonly AngleDevice _device;

        internal DeviceInode(SuperBlock superBlock, AngleDevice device)
        {
            _device = device;
            SuperBlock = superBlock;
            Type = InodeType.CharDev;
            Ino = 0x5047;
            Mode = 0x1b6; // 0666
            Rdev = 0xf000; // Local virtual device major 240, minor 0.
            SetInitialLinkCount(1, "GLES device registration");
        }

        public override void Open(LinuxFile file)
        {
            base.Open(file);
            var session = new Session();
            file.PrivateData = session;
            using (_device._angle.EnterDisplayLock())
                _device._sessions.Add(session);
        }

        public override void Release(LinuxFile file)
        {
            if (file.PrivateData is Session session)
                _device.Close(session);
            base.Release(file);
        }

        public string SnapshotKind => "podish.gles.v1";

        public byte[] CaptureFilePrivateSnapshot(LinuxFile file)
        {
            using (_device._angle.EnterDisplayLock())
            {
                if (file.PrivateData is not Session session || !_device._sessions.Contains(session))
                    throw new InvalidOperationException("Graphics file has no live session.");
                return GraphicsFileSnapshot.CaptureGles(session.NextId,
                    session.Lost ? session.LostContexts : session.Contexts.Where(e => !e.Value.Deleted).Select(e => e.Key),
                    session.Lost ? session.LostSurfaces : session.Surfaces.Where(e => !e.Value.Deleted).Select(e => e.Key),
                    session.Lost ? session.LostImages : session.Images.Keys.Concat(session.LinearImages.Keys).Distinct(),
                    session.Lost ? session.LostBindings : session.Bindings.Keys.Where(t => !t.Exited).Select(t => (uint)t.TID));
            }
        }

        public void RestoreFilePrivateSnapshot(LinuxFile file, ReadOnlySpan<byte> record)
        {
            var snapshot = GraphicsFileSnapshot.ReadGles(record);
            using (_device._angle.EnterDisplayLock())
            {
                // The coordinator opens the file first, then restores its state.
                // Refuse to overwrite a session that has already reached the guest.
                if (file.PrivateData is not Session session || !_device._sessions.Contains(session) ||
                    session.Owner != null || session.Contexts.Count != 0 || session.Surfaces.Count != 0)
                    throw new InvalidOperationException("Graphics restore requires a fresh file session.");
                session.NextId = snapshot.NextId;
                session.LostContexts.UnionWith(snapshot.Contexts);
                session.LostSurfaces.UnionWith(snapshot.Surfaces);
                session.LostImages.UnionWith(snapshot.Images);
                session.LostBindings.UnionWith(snapshot.Bindings);
                session.Lost = snapshot.Contexts.Count + snapshot.Surfaces.Count + snapshot.Images.Count + snapshot.Bindings.Count != 0;
            }
        }

        private static bool MatchesRequest(FiberTask task, uint request) =>
            task.CPU.IsAArch64 ? request == Request64 : request is RequestV1 or RequestV2;

        public override int Ioctl(LinuxFile file, FiberTask task, uint request, ulong arg) =>
            MatchesRequest(task, request) && file.PrivateData is Session session
                ? _device.Invoke(session, task, arg, request != RequestV1, false, out _, out _)
                : -(int)Errno.ENOTTY;

        ValueTask<int> IAsyncIoctl.IoctlAsync(LinuxFile file, FiberTask task, uint request, ulong arg) =>
            MatchesRequest(task, request) && file.PrivateData is Session session
                ? _device.InvokeIoctlAsync(session, task, arg, request != RequestV1)
                : ValueTask.FromResult(-(int)Errno.ENOTTY);
    }

    private sealed class Session
    {
        internal readonly Dictionary<uint, Context> Contexts = [];
        internal readonly Dictionary<uint, Surface> Surfaces = [];
        internal readonly Dictionary<FiberTask, Binding> Bindings = [];
        internal readonly Dictionary<uint, KmsEglOutput.TextureBo> Images = [];
        internal readonly Dictionary<uint, LinearImage> LinearImages = [];
        internal readonly Dictionary<LinearImageKey, LinearImage> LinearImageCache = [];
        internal Process? Owner;
        internal bool Lost;
        internal bool LossLogged;
        internal readonly HashSet<uint> LostContexts = [], LostSurfaces = [], LostImages = [], LostBindings = [];
        // Lost nonzero MakeCurrent is rejected, so each restored binding stays on its TID.
        internal readonly HashSet<uint> LostErrorDrained = [];
        internal readonly GuestGraphicsStringCache Strings = new();
        internal uint NextId = 1;
    }

    private sealed class ShareGroup
    {
        internal readonly Dictionary<uint, nint> Syncs = [];
        internal readonly Dictionary<uint, BufferMapping> BufferMappings = [];
        internal LinearReadGroup? LinearRead;
    }

    private sealed class Context(nint handle, uint version, ShareGroup shareGroup)
    {
        internal readonly nint Handle = handle;
        internal readonly uint Version = version;
        internal readonly ShareGroup Shared = shareGroup;
        internal readonly Dictionary<uint, Attribute> Attributes = [];
        internal uint Error;
        internal bool Deleted;
        internal bool Opaque;
        internal bool ZinkMipmapsPending;
        internal bool? SupportsTransformFeedback;
        internal ManagedFramebufferState? Managed;
        internal LinearReadContext? LinearReader;
        internal byte[][]? ReaderExtensions;
        internal byte[]? ReaderExtensionString;
        internal readonly List<NativePublication> Publications = [];
        internal ExternalProgramState? ExternalPrograms => Managed ?? LinearReader?.Group.Programs;
    }

    private sealed class Surface(nint handle, int width, int height, uint kind)
    {
        internal nint Handle = handle;
        internal readonly uint Kind = kind;
        internal int Width = width;
        internal int Height = height;
        internal bool Deleted;
        internal bool Opaque;
        internal GbmBuffers? Buffers;
        internal Dictionary<LinuxFile, LinearImport>? LinearImports;
        internal PendingLinearPresent? PendingPresent;
        internal AndroidAcquisition? AndroidBuffer;
    }

    private readonly record struct Binding(uint Context, uint Draw, uint Read);

    private ValueTask<int> InvokeIoctlAsync(Session session, FiberTask task, ulong address, bool extended)
    {
        int result = Invoke(session, task, address, extended, true, out var pending, out var finish);
        return pending != null ? FinishGpuWriteAsync(pending, task, address) :
            finish != null ? FinishGpuFinishAsync(finish, task, address) : ValueTask.FromResult(result);
    }

    private int Invoke(Session session, FiberTask task, ulong address, bool extended, bool allowPending,
        out PendingGpuWrite? pending, out PendingGpuFinish? finish)
    {
        pending = null;
        finish = null;
        var guest = new GuestMemory(task);
        Span<ulong> wire = stackalloc ulong[1 + GeneratedGlesAbi.ArgumentWords];
        try
        {
            wire.Clear();
            if (address == 0) return -(int)Errno.EFAULT;
            if (guest.Wide)
                guest.Read(address, MemoryMarshal.AsBytes(wire));
            else
            {
                Span<uint> narrow = stackalloc uint[extended ? 1 + GeneratedGlesAbi.ArgumentWords : 10];
                guest.Read(address, MemoryMarshal.AsBytes(narrow));
                for (int i = 0; i < narrow.Length; ++i) wire[i] = narrow[i];
            }
            if (wire[0] > uint.MaxValue) return -(int)Errno.ENOTTY;
            uint op = (uint)wire[0];
            var args = new GlesArgs(wire[1..], guest.Wide);
            int value;
            using (_angle.EnterDisplayLock())
            {
                if (_disposed || !_sessions.Contains(session)) return -(int)Errno.ENODEV;
                // Forked guests reopen the device and never reuse the parent's guest addresses.
                session.Owner ??= task.Process;
                if (!ReferenceEquals(session.Owner, task.Process)) return -(int)Errno.EPERM;
                bool stringAddress = extended && op is GeneratedGlesAbi.StringAddress or GeneratedGlesAbi.StringIndexAddress;
                bool glCall = stringAddress || op >= GlFirst && op - GlFirst < GlNames.Length;
                if (session.Lost)
                {
                    // Never dispatch an old logical ID to the native backend. Destruction
                    // and unbinding are harmless so guest libraries can release objects.
                    value = ResolveLostCall(op, args[0], (uint)task.TID, glCall,
                        session.LostContexts, session.LostSurfaces, session.LostImages,
                        session.LostBindings, session.LostErrorDrained, out bool recovered);
                    if (recovered)
                    {
                        session.Lost = false;
                        session.LostErrorDrained.Clear();
                    }
                    int result = WriteIoctlResult(task, address, value, false);
                    if (result == 0 && !session.LossLogged &&
                        (glCall ? op == GlGetError && value == 0x0507 : value == -EGL_CONTEXT_LOST))
                    {
                        session.LossLogged = true;
                        string operation = glCall ? GlNames[(int)(op - GlFirst)] : (EglOperation)op switch
                        {
                            EglOperation.Initialize => "eglInitialize",
                            EglOperation.CreateContext => "eglCreateContext",
                            EglOperation.MakeCurrent => "eglMakeCurrent",
                            EglOperation.SwapBuffers => "eglSwapBuffers",
                            _ => Enum.GetName(typeof(EglOperation), op) ?? $"opcode {op}"
                        };
                        _logger.LogInformation("Restored graphics session reported {Error}: PID {Pid}, TID {Tid}, operation {Operation}",
                            glCall ? "GL_CONTEXT_LOST" : "EGL_CONTEXT_LOST", task.PID, task.TID, operation);
                    }
                    return result;
                }
                if (!glCall && RequiresNewId(op) && !CanAllocateId(session.NextId))
                    return WriteIoctlResult(task, address, -EGL_BAD_ALLOC, false);
                // EGL presentation, image lifetime and queue fence operations
                // may consume or publish the backing on the current binding.
                if (!glCall) FlushAliasBatch("egl");
                if (glCall)
                {
                    if (!session.Bindings.TryGetValue(task, out var current) || !Bind(session, current))
                        return -(int)Errno.ENXIO;
                    var context = session.Contexts[current.Context];
                    // Explicit synchronization must cover all accepted reads.
                    if (op is GlFinish or GlFlush or GlReadPixels or GlFenceSync or GlClientWaitSync or GlWaitSync)
                        FlushAliasBatch("sync");
                    try
                    {
                        if (stringAddress)
                            value = GetGeneratedString(session, task, current.Context, context,
                                op == GeneratedGlesAbi.StringIndexAddress, args, guest);
                        else if (op == GlGetError && context.Error != 0)
                        {
                            value = (int)context.Error;
                            context.Error = 0;
                        }
                        // Some GLES2 clients resolve the range-draw symbol from the
                        // unified GLES library. For this single operation we can
                        // implement the draw using core ES2 without claiming ES3.
                        else if (op >= GlEs3First &&
                            (!extended || (context.Version < 3 && op != GlDrawRangeElements)))
                            value = UnsupportedGl(context, op);
                        else if (!_angle.HasQualifiedAstcPboPath &&
                                 TryFilterLegacyZinkAstc(context, op, args, guest, out var legacyAstc))
                            value = legacyAstc;
                        else if (context.SupportsTransformFeedback == false && IsTransformFeedbackCall(op, args))
                            value = RejectTransformFeedback(context, op);
                        else if (op == GlFinish)
                        {
                            if (context.Managed != null) DispatchManagedGl(context, op, args, guest, out _);
                            value = PrepareGlFinish(session, task, current, context, allowPending, out pending, out finish);
                        }
                        else if (LinearWriter && op == GlFlush && context.LinearReader?.DirtyWriter != null)
                            value = PrepareImageWrite(session, task, current, context, allowPending, out pending, asyncFlush: true);
                        else
                            value = context.Managed != null && DispatchManagedGl(context, op, args, guest, out var managed)
                                ? managed : context.LinearReader != null && DispatchLinearReaderGl(context, op, args, guest, out var read)
                                ? read : DispatchOrdinaryGl(context, op, args, guest);
                    }
                    catch (GuestTransferException ex) when (ex.Errno != Errno.EFAULT)
                    {
                        Flag(context, ex.Errno == Errno.E2BIG ? (uint)GL_OUT_OF_MEMORY : InvalidValue);
                        value = 0;
                    }
                }
                else if (_linearWayland && op == (uint)EglOperation.PresentWaylandGpu)
                    value = PrepareLinearPresent(session, task, args[0], (int)args[1], args[2], allowPending, out pending);
                else if (LinearAndroid && guest.Wide && op == (uint)EglOperation.FinishAndroidBuffer)
                    value = PrepareAndroidPresent(session, task, args[0], allowPending, out pending);
                else if (LinearWriter && _angle.SupportsLinearFence && guest.Wide && op == (uint)EglOperation.CreateGpuFence)
                    value = PrepareGpuFence(session, task, allowPending, out pending);
                else
                    value = DispatchEgl(session, task, op, args, guest);
            }

            if (pending != null || finish != null) return 0;
            return WriteIoctlResult(task, address, value, (_linearWayland && op == (uint)EglOperation.PresentWaylandGpu) ||
                (LinearAndroid && guest.Wide && op == (uint)EglOperation.FinishAndroidBuffer) ||
                (LinearWriter && guest.Wide && op == (uint)EglOperation.CreateGpuFence));
        }
        catch (GuestTransferException ex)
        {
            return -(int)ex.Errno;
        }
    }

    internal static bool CanAllocateId(uint nextId) => nextId is > 0 and <= int.MaxValue;

    private static bool RequiresNewId(uint op) => (EglOperation)op is
        EglOperation.CreateContext or EglOperation.CreateSurface or EglOperation.CreateGbmSurface or
        EglOperation.CreateAndroidWindow or EglOperation.ImportImage or EglOperation.ImportAndroidBuffer;

    // Pure with respect to native graphics: also usable by headless snapshot tests.
    // The sets are the restored logical IDs and bound guest thread IDs.
    internal static int ResolveLostCall(uint op, uint first, uint tid, bool glCall,
        HashSet<uint> contexts, HashSet<uint> surfaces, HashSet<uint> images,
        HashSet<uint> bindings, HashSet<uint> drained, out bool recovered)
    {
        // Image binding entry points are GLES calls carried in the EGL opcode range.
        bool lostGlCall = glCall || op is (uint)EglOperation.ImageTexture or (uint)EglOperation.ImageRenderbuffer;
        int value;
        if (lostGlCall)
        {
            if (op == GlGetError && glCall)
                value = bindings.Contains(tid) && drained.Add(tid) ? 0x0507 : 0;
            else
            {
                drained.Remove(tid);
                value = 0;
            }
        }
        else value = op switch
        {
            (uint)EglOperation.DestroyContext => contexts.Remove(first) ? 0 : -EGL_BAD_CONTEXT,
            (uint)EglOperation.DestroySurface => surfaces.Remove(first) ? 0 : -EGL_BAD_SURFACE,
            (uint)EglOperation.DestroyImage => images.Remove(first) ? 0 : -EGL_BAD_PARAMETER,
            (uint)EglOperation.ReleaseThread => 0,
            (uint)EglOperation.MakeCurrent when first == 0 => 0,
            _ => -EGL_CONTEXT_LOST
        };
        if (!lostGlCall && (op == (uint)EglOperation.ReleaseThread ||
            (op == (uint)EglOperation.MakeCurrent && first == 0)))
        {
            bindings.Remove(tid);
            drained.Remove(tid);
        }
        recovered = contexts.Count + surfaces.Count + images.Count + bindings.Count == 0;
        return value;
    }

    private int DispatchOrdinaryGl(Context context, uint op, GlesArgs args, GuestMemory guest)
    {
        // Mesa Zink/Kosmickrisp can lose ordinary 2D subimage data when it
        // follows outstanding mipmap generation in the same context.
        // A flush alone does not retire that work. Wait once before the
        // next partial upload, not on every glyph update or draw, and
        // leave the dedicated EGLImage/PGR1 publication paths unchanged.
        if (_angle.IsZink && (op is GlTexSubImage2D or GlGenerateMipmap) && args[0] == Texture2D)
        {
            if (op == GlTexSubImage2D && context.ZinkMipmapsPending)
            {
                ((delegate* unmanaged[Cdecl]<void>)Gl("glFinish"))();
                context.ZinkMipmapsPending = false;
            }
            else if (op == GlGenerateMipmap)
                context.ZinkMipmapsPending = true;
        }
        return DispatchGl(context, op, args, guest);
    }

    private static int WriteIoctlResult(FiberTask task, ulong address, int value, bool fenceResult)
    {
        bool wide = task.CPU.IsAArch64;
        int wordSize = wide ? sizeof(ulong) : sizeof(uint);
        ulong resultAddress = address + (uint)wordSize;
        Span<byte> result = stackalloc byte[sizeof(ulong)];
        if (wide)
            BinaryPrimitives.WriteInt64LittleEndian(result, value);
        else
            BinaryPrimitives.WriteInt32LittleEndian(result, value);
        if (resultAddress >= address && task.CPU.CopyToUser(resultAddress, result[..wordSize]))
            return 0;
        if (fenceResult && value >= 0) task.Process.Syscalls.TryFreeFD(value, task);
        return -(int)Errno.EFAULT;
    }

    private int DispatchEgl(Session session, FiberTask task, uint op, GlesArgs a, GuestMemory guest)
    {
        switch ((EglOperation)op)
        {
            case EglOperation.Initialize: // Initialize and negotiate the wire ABI.
                if (a[0] == 1) return _angle.IsZink || _linearWayland || guest.Wide ? -EGL_NOT_INITIALIZED : 1;
                if (a[0] != Abi) return -(int)Errno.EINVAL;
                int renderable = HostGlLibrary.Es2Bit | (_angle.SupportsEs3 ? HostGlLibrary.Es3Bit : 0);
                // Optional appended outputs understood by new guest EGL glue.
                // Reject old adapters for restricted or linear presentation profiles.
                if (((_angle.IsZink || _linearWayland || guest.Wide) && (a.Pointer(2) == 0 || a.Pointer(3) == 0)) || (_linearWayland && a.Pointer(4) == 0)) return -EGL_NOT_INITIALIZED;
                guest.Write(a.Pointer(1), MemoryMarshal.AsBytes(new ReadOnlySpan<int>(in renderable)));
                if (a.Pointer(2) != 0)
                {
                    int surfaces = (_angle.IsZink || guest.Wide) && !_linearWayland ? 1 : 5; // EGL_PBUFFER_BIT, EGL_WINDOW_BIT
                    guest.Write(a.Pointer(2), MemoryMarshal.AsBytes(new ReadOnlySpan<int>(in surfaces)));
                }
                if (a.Pointer(3) != 0)
                {
                    // Do not claim GLES conformance for an unvalidated Vulkan driver.
                    int conformant = _angle.IsZink ? 0 : renderable;
                    guest.Write(a.Pointer(3), MemoryMarshal.AsBytes(new ReadOnlySpan<int>(in conformant)));
                }
                if (a.Pointer(4) != 0)
                {
                    int presentation = _linearWayland ? 1 : 0;
                    if (LinearAndroid && guest.Wide && a.Pointer(5) != 0)
                    {
                        presentation |= 2;
                        if (LinearReader) presentation |= 4;
                        if (LinearWriter && _angle.SupportsLinearFence) presentation |= 8;
                        uint format = _angle.LinearAndroidFormat;
                        guest.Write(a.Pointer(5), MemoryMarshal.AsBytes(new ReadOnlySpan<uint>(in format)));
                    }
                    guest.Write(a.Pointer(4), MemoryMarshal.AsBytes(new ReadOnlySpan<int>(in presentation)));
                }
                // Optional native-only output; legacy and Browser adapters
                // leave it zero. An opaque Android window is advertised
                // only after the native RGB888 GPU transfer proof.
                if (a.Pointer(7) != 0)
                {
                    int opaqueSurfaces = OpaquePbuffer ? 1 | (OpaqueAndroid && guest.Wide ? 4 : 0) : 0;
                    guest.Write(a.Pointer(7), MemoryMarshal.AsBytes(new ReadOnlySpan<int>(in opaqueSurfaces)));
                }
                return (int)Abi;
            case EglOperation.CreateContext:
                if (a[4] > 1 || (a[4] == 1 && (!OpaquePbuffer || a[1] != 0))) return -EGL_BAD_CONFIG;
                return CreateContext(session, a[0], a[1] != 0, a[2], a[3], guest.Wide, a[4] == 1);
            case EglOperation.DestroyContext: return DeleteContext(session, a[0]);
            case EglOperation.CreateSurface:
                if (a[3] > 1 || (a[3] == 1 && !OpaquePbuffer)) return -EGL_BAD_CONFIG;
                if (a[3] == 1 && a[2] != Pbuffer) return -EGL_BAD_MATCH;
                return a[2] == AndroidWindow ? -EGL_BAD_ATTRIBUTE : CreateSurface(session, (int)a[0], (int)a[1], a[2], a[3] == 1);
            case EglOperation.DestroySurface: return DeleteSurface(session, a[0]);
            case EglOperation.MakeCurrent: return SetCurrent(session, task, new Binding(a[0], a[1], a[2]));
            case EglOperation.Present: return Present(session, task, a[0], a.Pointer(1), a[2], guest);
            case EglOperation.ResizeSurface:
                if (session.Surfaces.TryGetValue(a[0], out var resizing) && resizing.Kind == AndroidWindow)
                    return -EGL_BAD_SURFACE; // only a validated dequeued PGR1 slot can resize an Android surface
                return ResizeSurface(session, task, a[0], (int)a[1], (int)a[2]);
            case EglOperation.FramebufferSize:
            {
                if (_fb == null) return -EGL_BAD_NATIVE_WINDOW;
                var (width, height) = _fb.VisibleSize;
                Span<int> size = [width, height];
                guest.Write(a.Pointer(0), MemoryMarshal.AsBytes(size));
                return 0;
            }
            case EglOperation.ReleaseThread: return SetCurrent(session, task, default);
            case EglOperation.SwapBuffers: return Present(session, task, a[0], 0, 0, guest);
            case EglOperation.CreateGbmSurface:
                return CreateGbmSurface(session, task, (int)a[0], (int)a[1], (int)a[2], a.Pointer(3), guest);
            case EglOperation.ImportImage: return ImportImage(session, task, a);
            case EglOperation.DestroyImage:
                if (session.LinearImages.Remove(a[0], out var linearImage)) { linearImage.Release(); return 0; }
                return DestroyImage(session, a[0]);
            case EglOperation.ImageRenderbuffer: return BindImageRenderbuffer(session, task, a[0], a[1]);
            case EglOperation.ImageTexture:
                if (session.Bindings.TryGetValue(task, out var imageBinding) &&
                    session.Contexts[imageBinding.Context] is { LinearReader: not null } readContext)
                    return Bind(session, imageBinding) ? AttachLinearImage(readContext, session, a[0], a[1]) : 0;
                return BindImageTexture(session, task, a[0], a[1]);
            case EglOperation.ValidateGpuFence when LinearWriter && _angle.SupportsLinearFence && guest.Wide:
                return VirtualGpuSyncFile.IsFenceFd(task, (int)a[0]) ? 1 : -EGL_BAD_PARAMETER;
            case EglOperation.ImportAndroidBuffer when LinearReader && guest.Wide:
                return ImportAndroidImage(session, task, a, guest);
            case EglOperation.CreateAndroidWindow when LinearAndroid && guest.Wide:
                if (a[2] > 1 || (a[2] == 1 && !OpaqueAndroid)) return -EGL_BAD_CONFIG;
                return CreateSurface(session, (int)a[0], (int)a[1], AndroidWindow, a[2] == 1);
            case EglOperation.BindAndroidBuffer when LinearAndroid && guest.Wide:
                return AcquireAndroidBuffer(session, task, a, guest);
            case EglOperation.PresentWaylandGpu: return PresentWaylandGpu(session, task, a[0], (int)a[1], a[2]);
            default: return -(int)Errno.ENOTTY;
        }
    }

    private int CreateContext(Session session, uint share, bool managed, uint version, uint flags, bool wide, bool opaque)
    {
        if (session.Contexts.Count >= MaxObjects) return -EGL_BAD_ALLOC;
        if (version == 0) version = 2; // Older guest libraries leave this word zero.
        if (version is not (2 or 3) || (version == 3 && !_angle.SupportsEs3)) return -EGL_BAD_MATCH;
        if ((flags & ~(uint)EGL_CONTEXT_OPENGL_DEBUG_BIT_KHR) != 0) return -EGL_BAD_ATTRIBUTE;
        ShareGroup? shareGroup = null;
        nint shared = 0;
        if (share != 0)
        {
            if (!session.Contexts.TryGetValue(share, out var other) || other.Deleted) return -EGL_BAD_CONTEXT;
            if (managed || other.Managed != null) return -EGL_BAD_MATCH;
            if (LinearReader && ((other.LinearReader != null) != wide)) return -EGL_BAD_MATCH;
            shared = other.Handle;
            shareGroup = other.Shared;
        }
        if (managed)
        {
            if (_angle.IsZink) return -EGL_BAD_MATCH;
            if (_managedOwner != null) return -EGL_BAD_ACCESS;
            shared = _kms?.TextureContext() ?? 0;
            if (shared == 0) return -EGL_BAD_MATCH;
        }
        int* attributes = stackalloc int[]
        {
            EGL_CONTEXT_CLIENT_VERSION, managed ? 3 : (int)version, EGL_CONTEXT_MINOR_VERSION_KHR, 0, EGL_CONTEXT_FLAGS_KHR, (int)flags,
            EGL_CONTEXT_OPENGL_BACKWARDS_COMPATIBLE_ANGLE, 0, EGL_ROBUST_RESOURCE_INITIALIZATION_ANGLE, 1, EGL_NONE,
        };
        if (_angle.IsZink)
        {
            // Mesa does not accept ANGLE-specific context attributes.
            attributes[6] = EGL_NONE;
            if (!_angle.BindGlesApi()) return AngleError();
        }
        var handle = _angle.CreateContext(_angle.Display, opaque ? _angle.OpaquePbufferConfig : Config, shared, attributes);
        if (handle == 0) return AngleError();
        var id = session.NextId++;
        var context = new Context(handle, version, shareGroup ?? new ShareGroup())
            { Managed = managed ? new ManagedFramebufferState(_kms!) : null, Opaque = opaque };
        if (!managed && wide && LinearReader)
        {
            var group = context.Shared.LinearRead ??= new LinearReadGroup();
            context.LinearReader = new LinearReadContext(group);
            group.Textures.Add(context.LinearReader.Default);
        }
        session.Contexts.Add(id, context);
        if (managed) _managedOwner = session;
        return (int)id;
    }

    private int CreateSurface(Session session, int width, int height, uint kind, bool opaque = false)
    {
        if (session.Surfaces.Count >= MaxObjects) return -EGL_BAD_ALLOC;
        if ((_angle.IsZink || _linearWayland) && kind != Pbuffer && !(kind == Wayland && _linearWayland) && !(kind == AndroidWindow && LinearAndroid)) return -EGL_BAD_MATCH;
        if (!ValidSize(width, height) || (kind > FbdevPbuffer && kind != AndroidWindow)) return -EGL_BAD_ATTRIBUTE;
        if (kind is Fbdev or FbdevPbuffer && _fb == null) return -EGL_BAD_NATIVE_WINDOW;
        if (!FitsSurfaceBudget(width, height)) return -EGL_BAD_ALLOC;
        var handle = NewPbuffer(width, height, opaque);
        if (handle == 0) return AngleError();
        var id = session.NextId++;
        session.Surfaces.Add(id, new Surface(handle, width, height, kind) { Opaque = opaque });
        return (int)id;
    }

    private int DeleteContext(Session session, uint id)
    {
        if (!session.Contexts.TryGetValue(id, out var context) || context.Deleted) return -EGL_BAD_CONTEXT;
        context.Deleted = true;
        if (!session.Bindings.Values.Any(binding => binding.Context == id))
            FreeContext(session, id);
        return 0;
    }

    private int DeleteSurface(Session session, uint id)
    {
        if (!session.Surfaces.TryGetValue(id, out var surface) || surface.Deleted) return -EGL_BAD_SURFACE;
        surface.Deleted = true;
        if (!session.Bindings.Values.Any(binding => binding.Draw == id || binding.Read == id))
            FreeSurface(session, id);
        return 0;
    }

    private void FreeContext(Session session, uint id)
    {
        if (session.Contexts.Remove(id, out var ctx))
        {
            DrainPublications(ctx);
            bool retired = _angle.DestroyContext(_angle.Display, ctx.Handle) != 0;
            ctx.Managed?.Dispose();
            bool last = !session.Contexts.Values.Any(other => ReferenceEquals(ctx.Shared, other.Shared));
            if (ctx.LinearReader != null)
            {
                if (!retired)
                {
                    QuarantineReadGroup(ctx.LinearReader.Group);
                    ctx.LinearReader.DirtyWriter?.Quarantine(null);
                    foreach (var attachment in ctx.LinearReader.WriterFramebuffers.Values) attachment.Image?.Quarantine(null);
                }
                ReleaseReadContext(ctx.LinearReader, last && retired);
            }
            if (last)
                foreach (var mapping in ctx.Shared.BufferMappings.Values)
                    mapping.Release();
        }
    }

    private void FreeSurface(Session session, uint id)
    {
        if (!session.Surfaces.Remove(id, out var surface)) return;
        ReleaseLinearImports(surface);
        ReleaseAndroidAcquisition(surface);
        if (surface.Buffers is { } buffers) buffers.Dispose();
        else _angle.DestroySurface(_angle.Display, surface.Handle);
    }

    private int SetCurrent(Session session, FiberTask task, Binding binding)
    {
        // A guest thread can exit without eglReleaseThread.
        foreach (var dead in session.Bindings.Keys.Where(thread => thread.Exited).ToArray())
            RemoveBinding(session, dead);

        var previous = session.Bindings.GetValueOrDefault(task);
        if (binding.Context != 0)
        {
            if (!session.Contexts.TryGetValue(binding.Context, out var context) ||
                (context.Deleted && binding.Context != previous.Context)) return -EGL_BAD_CONTEXT;
            if (!AvailableSurface(session, binding.Draw, previous) ||
                !AvailableSurface(session, binding.Read, previous)) return -EGL_BAD_SURFACE;
            if ((binding.Draw != 0 && session.Surfaces[binding.Draw].Opaque != context.Opaque) ||
                (binding.Read != 0 && session.Surfaces[binding.Read].Opaque != context.Opaque))
                return -EGL_BAD_MATCH;
            foreach (var (otherTask, other) in session.Bindings)
            {
                if (otherTask == task) continue;
                if (other.Context == binding.Context ||
                    (binding.Draw != 0 && (other.Draw == binding.Draw || other.Read == binding.Draw)) ||
                    (binding.Read != 0 && (other.Draw == binding.Read || other.Read == binding.Read)))
                    return -EGL_BAD_ACCESS;
            }
        }
        else if (binding.Draw != 0 || binding.Read != 0) return -EGL_BAD_MATCH;

        if (!Bind(session, binding)) return AngleError();
        if (binding.Context == 0)
            session.Bindings.Remove(task);
        else
            session.Bindings[task] = binding;
        CollectDeleted(session, previous);
        return 0;
    }

    private static bool AvailableSurface(Session session, uint id, Binding previous) =>
        id == 0 || session.Surfaces.TryGetValue(id, out var surface) &&
        (!surface.Deleted || id == previous.Draw || id == previous.Read);

    private void RemoveBinding(Session session, FiberTask task)
    {
        if (!session.Bindings.Remove(task, out var binding)) return;
        if (_hostSession == session && _hostBinding == binding)
            Unbind();
        CollectDeleted(session, binding);
    }

    private void CollectDeleted(Session session, Binding binding)
    {
        if (session.Contexts.TryGetValue(binding.Context, out var context) && context.Deleted &&
            !session.Bindings.Values.Any(item => item.Context == binding.Context))
            FreeContext(session, binding.Context);

        CollectSurface(session, binding.Draw);
        if (binding.Read != binding.Draw) CollectSurface(session, binding.Read);
    }

    private void CollectSurface(Session session, uint id)
    {
        if (session.Surfaces.TryGetValue(id, out var surface) && surface.Deleted &&
            !session.Bindings.Values.Any(item => item.Draw == id || item.Read == id))
            FreeSurface(session, id);
    }

    // The container scheduler executes device ioctls and closes on its runtime thread.
    // Restore the appropriate EGL binding when it switches between guest tasks.
    private bool Bind(Session session, Binding binding)
    {
        if (_hostSession == session && _hostBinding == binding) return true;
        if (binding.Context == 0) return Unbind();
        FlushAliasBatch("binding");
        var draw = binding.Draw == 0 ? 0 : session.Surfaces[binding.Draw].Handle;
        var read = binding.Read == 0 ? 0 : session.Surfaces[binding.Read].Handle;
        if (_angle.MakeCurrent(_angle.Display, draw, read, session.Contexts[binding.Context].Handle) == 0)
            return false;
        var context = session.Contexts[binding.Context];
        if (_angle.IsZink && context.Version >= 3 && context.SupportsTransformFeedback == null)
        {
            context.SupportsTransformFeedback = _angle.CurrentContextSupportsTransformFeedback();
            _logger.LogDebug("Zink GLES3 transform feedback supported: {Supported}", context.SupportsTransformFeedback);
        }
        _hostSession = session;
        _hostBinding = binding;
        return true;
    }

    private bool Unbind()
    {
        if (_hostSession == null) return true;
        FlushAliasBatch("unbind");
        if (_angle.MakeCurrent(_angle.Display, 0, 0, 0) == 0) return false;
        _hostSession = null;
        _hostBinding = default;
        return true;
    }

    private int ResizeSurface(Session session, FiberTask task, uint id, int width, int height)
    {
        if (!session.Surfaces.TryGetValue(id, out var surface) || surface.Kind is Pbuffer or FbdevPbuffer or Gbm)
            return -EGL_BAD_SURFACE;
        if (!ValidSize(width, height)) return -EGL_BAD_ATTRIBUTE;
        if (!FitsSurfaceBudget(width, height, surface)) return -EGL_BAD_ALLOC;
        if (session.Bindings.Any(entry => entry.Key != task && (entry.Value.Draw == id || entry.Value.Read == id)))
            return -EGL_BAD_ACCESS;
        if (width == surface.Width && height == surface.Height) return 0;
        var old = surface.Handle;
        var replacement = NewPbuffer(width, height, surface.Opaque);
        if (replacement == 0) return AngleError();
        if (_hostSession == session && (_hostBinding.Draw == id || _hostBinding.Read == id))
        {
            var binding = _hostBinding;
            if (!Unbind())
            {
                _angle.DestroySurface(_angle.Display, replacement);
                return AngleError();
            }
            surface.Handle = replacement;
            if (!Bind(session, binding))
            {
                var error = AngleError();
                surface.Handle = old;
                _angle.DestroySurface(_angle.Display, replacement);
                return error;
            }
        }
        surface.Handle = replacement;
        surface.Width = width;
        surface.Height = height;
        ReleaseLinearImports(surface);
        _angle.DestroySurface(_angle.Display, old);
        return 0;
    }

    private nint NewPbuffer(int width, int height, bool opaque = false)
    {
        int* attributes = stackalloc int[] { EGL_WIDTH, width, EGL_HEIGHT, height, EGL_NONE };
        return _angle.CreatePbufferSurface(_angle.Display, opaque ? _angle.OpaquePbufferConfig : Config, attributes);
    }

    private int PresentWaylandGpu(Session session, FiberTask task, uint id, int fd, uint pitch)
    {
        if (!session.Surfaces.TryGetValue(id, out var surface) || surface.Kind != Wayland ||
            !session.Bindings.TryGetValue(task, out var binding) || binding.Draw != id)
            return -EGL_BAD_SURFACE;
        if (_kms == null) return -EGL_BAD_SURFACE;
        var file = task.Process.Syscalls.GetFD(fd, task);
        if (DrmCardInode.GetGpuPrimeBuffer(file, (uint)surface.Width, (uint)surface.Height, pitch, 0x34325258)
                is not KmsEglOutput.TextureBo buffer || buffer.Owner != _kms || buffer.InUse)
            return -EGL_BAD_PARAMETER;
        if (!Bind(session, binding)) return AngleError();
        if (!_kms.CopyWaylandFrame(surface.Handle, buffer)) return -EGL_BAD_ACCESS;
        return _angle.SwapBuffers(_angle.Display, surface.Handle) != 0 ? 0 : AngleError();
    }

    private int Present(Session session, FiberTask task, uint id, ulong output, uint length, GuestMemory guest)
    {
        if (!session.Surfaces.TryGetValue(id, out var surface)) return -EGL_BAD_SURFACE;
        if (!session.Bindings.TryGetValue(task, out var binding) || binding.Draw != id)
            return -EGL_BAD_SURFACE;
        if ((_angle.IsZink || _linearWayland) && surface.Kind != Pbuffer) return -EGL_BAD_MATCH; // no CPU fallback
        if (!Bind(session, binding)) return AngleError();
        if (surface.Buffers is { } buffers) return SwapGbmSurface(session, binding, surface, buffers);
        if (surface.Kind != Pbuffer)
        {
            var size = surface.Width * surface.Height * 4;
            if (surface.Kind == Wayland && (output == 0 || length < size)) return -EGL_BAD_PARAMETER;
            var pixels = ArrayPool<byte>.Shared.Rent(size);
            try
            {
                // glReadPixels reads the EGL read surface, while swap presents the draw surface.
                if (binding.Read != id && !Bind(session, binding with { Read = id })) return AngleError();
                ReadFrame(session.Contexts[binding.Context], surface, pixels.AsSpan(0, size));
                if (!Bind(session, binding)) return AngleError();
                if (surface.Kind is Fbdev or FbdevPbuffer)
                {
                    if (!_fb!.TryPresentRgba(pixels.AsSpan(0, size), surface.Width, surface.Height,
                            scale: surface.Kind == FbdevPbuffer))
                        return -EGL_BAD_NATIVE_WINDOW;
                }
                else
                {
                    var stride = surface.Width * 4;
                    var row = ArrayPool<byte>.Shared.Rent(stride);
                    try
                    {
                        for (var y = 0; y < surface.Height; y++)
                        {
                            var src = pixels.AsSpan((surface.Height - 1 - y) * stride, stride);
                            var dst = row.AsSpan(0, stride);
                            for (var x = 0; x < stride; x += 4)
                            {
                                dst[x] = src[x + 2];
                                dst[x + 1] = src[x + 1];
                                dst[x + 2] = src[x];
                                dst[x + 3] = 0xff;
                            }
                            var offset = (ulong)output + (ulong)(y * stride);
                            if (offset > uint.MaxValue) return -EGL_BAD_PARAMETER;
                            guest.Write((uint)offset, dst);
                        }
                    }
                    finally { ArrayPool<byte>.Shared.Return(row); }
                }
            }
            finally { ArrayPool<byte>.Shared.Return(pixels); }
        }
        return _angle.SwapBuffers(_angle.Display, surface.Handle) != 0 ? 0 : AngleError();
    }

    private void ReadFrame(Context context, Surface surface, Span<byte> pixels)
    {
        var bindFramebuffer = (delegate* unmanaged[Cdecl]<uint, uint, void>)Gl("glBindFramebuffer");
        var read = (delegate* unmanaged[Cdecl]<int, int, int, int, uint, uint, void*, void>)Gl("glReadPixels");
        var store = (delegate* unmanaged[Cdecl]<uint, int, void>)Gl("glPixelStorei");
        var es3 = context.Version >= 3 || context.Managed != null;
        var target = es3 ? ReadFramebuffer : GL_FRAMEBUFFER;
        var framebuffer = (uint)GetInteger(es3 ? ReadFramebufferBinding : GL_FRAMEBUFFER_BINDING);
        if (framebuffer != 0) bindFramebuffer(target, 0);

        Span<(uint Parameter, int Previous)> pack = stackalloc (uint, int)[es3 ? 4 : 1];
        pack[0] = (PackAlignment, GetInteger(PackAlignment));
        if (es3)
        {
            pack[1] = (GL_PACK_ROW_LENGTH, GetInteger(GL_PACK_ROW_LENGTH)); // PACK_ROW_LENGTH
            pack[2] = (GL_PACK_SKIP_ROWS, GetInteger(GL_PACK_SKIP_ROWS)); // PACK_SKIP_ROWS
            pack[3] = (GL_PACK_SKIP_PIXELS, GetInteger(GL_PACK_SKIP_PIXELS)); // PACK_SKIP_PIXELS
        }
        var bindBuffer = (delegate* unmanaged[Cdecl]<uint, uint, void>)Gl("glBindBuffer");
        var pixelBuffer = es3 ? (uint)GetInteger(PixelPackBufferBinding) : 0;
        var readBuffer = es3 ? (uint)GetInteger(GL_READ_BUFFER) : GL_BACK; // READ_BUFFER defaults to BACK
        var selectReadBuffer = es3 ? (delegate* unmanaged[Cdecl]<uint, void>)Gl("glReadBuffer") : null;
        try
        {
            foreach (var (parameter, previous) in pack)
            {
                var desired = parameter == PackAlignment ? 4 : 0;
                if (previous != desired) store(parameter, desired);
            }
            if (pixelBuffer != 0) bindBuffer(PixelPackBuffer, 0);
            if (readBuffer != GL_BACK) selectReadBuffer(GL_BACK);
            // A failed read must never copy another frame from a pooled buffer into a guest.
            pixels.Clear();
            fixed (byte* ptr = pixels)
                read(0, 0, surface.Width, surface.Height, GL_RGBA, GL_UNSIGNED_BYTE, ptr);
        }
        finally
        {
            if (readBuffer != GL_BACK) selectReadBuffer(readBuffer);
            if (pixelBuffer != 0) bindBuffer(PixelPackBuffer, pixelBuffer);
            foreach (var (parameter, previous) in pack)
                if (previous != (parameter == PackAlignment ? 4 : 0)) store(parameter, previous);
            if (framebuffer != 0) bindFramebuffer(target, framebuffer);
        }
    }

    private int AngleError()
    {
        var error = _angle.GetError();
        return error == EGL_SUCCESS ? -EGL_BAD_ACCESS : -error;
    }

    private bool FitsSurfaceBudget(int width, int height, Surface? replaced = null)
    {
        var allocated = _sessions.Sum(session => session.Surfaces.Values.Sum(surface =>
            (long)surface.Width * surface.Height * (surface.Buffers?.Slots.Length ?? 1)));
        if (replaced != null) allocated -= (long)replaced.Width * replaced.Height;
        return allocated + (long)width * height <= MaxSurfacePixels;
    }

    private static bool ValidSize(int width, int height) =>
        width is > 0 and <= FramebufferDevice.DimensionLimit &&
        height is > 0 and <= FramebufferDevice.DimensionLimit;

    private void Close(Session session)
    {
        using (_angle.EnterDisplayLock())
        {
            if (!_sessions.Remove(session)) return;
            if (_hostSession == session) Unbind();
            foreach (var surface in session.Surfaces.Values) ReleaseLinearImports(surface);
            foreach (var id in session.Contexts.Keys.ToArray())
                FreeContext(session, id);
            foreach (var image in session.Images.Values)
                image.Release();
            session.Images.Clear();
            foreach (var image in session.LinearImages.Values) image.Release();
            session.LinearImages.Clear();
            foreach (var id in session.Surfaces.Keys.ToArray())
                FreeSurface(session, id);
            session.Contexts.Clear();
            session.Surfaces.Clear();
            session.Bindings.Clear();
            session.Strings.Dispose();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        using (_angle.EnterDisplayLock())
        {
            foreach (var session in _sessions.ToArray())
                Close(session);
            if (HasKmsOutput) _kms?.Dispose();
        }
        _angle.Release();
    }
}
