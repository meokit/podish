using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.Syscalls;
using Fiberish.VFS;
using Microsoft.Extensions.Logging;
using Podish.Core.Graphics;
using static Podish.Core.Graphics.GlesOp;
using static Podish.Core.Graphics.GlToken;

namespace Podish.Browser;

[SupportedOSPlatform("browser")]
internal static partial class BrowserAngleGles
{
    private const string Egl = "libGLES_podish_webgpu.so";
    private const string Gralloc = "gralloc.podish_webgpu.so";
    private const string ResourcePrefix = "Podish.Browser.WebGpu.";

    internal static bool HasBundledHal =>
        typeof(BrowserAngleGles).Assembly.GetManifestResourceInfo(ResourcePrefix + Egl) != null &&
        typeof(BrowserAngleGles).Assembly.GetManifestResourceInfo(ResourcePrefix + Gralloc) != null;

    internal static void Register(KernelRuntime runtime, BrowserAngleSyncTransport transport)
    {
        var syscalls = runtime.Syscalls;
        var exposeVendorDependency = MountAndroidWebGpuHal(syscalls) ||
            syscalls.PathWalk(GeneratedGlesLibraries.Aarch64VendorPath, followLink: false).Dentry?.Inode?.Type == InodeType.File;
        GeneratedGlesLibraries.MountAarch64(syscalls,
            exposeVendorDependency);
        runtime.Syscalls.RegisterVirtualCharacterDevice("podish-gles", sb => new GlesInode(sb, transport));
    }

    internal static void MountAndroidComposer(SyscallManager syscalls)
    {
        const string name = "hwcomposer.podish.so";
        const string dir = "/vendor/lib64/hw";
        using var stream = typeof(BrowserAngleGles).Assembly.GetManifestResourceStream(ResourcePrefix + name);
        if (stream != null && syscalls.PathWalk(dir + "/" + name, followLink: false).Dentry?.Inode?.Type == InodeType.File)
            MountLibraries(syscalls, (name, dir, stream));
    }

    private static bool MountAndroidWebGpuHal(SyscallManager syscalls)
    {
        const string eglDir = "/vendor/lib64/egl";
        const string grallocDir = "/vendor/lib64/hw";
        var assembly = typeof(BrowserAngleGles).Assembly;
        using var eglStream = assembly.GetManifestResourceStream(ResourcePrefix + Egl);
        if (eglStream == null)
            return false; // Unbundled builds can still use guest-provided libraries.
        // Minimal GLES wire fixtures have no Android vendor partition.
        if (syscalls.PathWalk(eglDir).Dentry?.Inode?.Type != InodeType.Directory ||
            syscalls.PathWalk(grallocDir).Dentry?.Inode?.Type != InodeType.Directory)
            return false;
        using var grallocStream = assembly.GetManifestResourceStream(ResourcePrefix + Gralloc)
            ?? throw new InvalidOperationException("The Browser WebGPU HAL bundle is missing gralloc.");

        MountLibraries(syscalls, (Egl, eglDir, eglStream), (Gralloc, grallocDir, grallocStream));
        BrowserExports.EmitDiagnosticLog(LogLevel.Information, "Mounted Browser WebGPU EGL and gralloc read-only.");
        return true;
    }

    private static void MountLibraries(SyscallManager syscalls, params (string, string, Stream)[] libraries)
    {
        using var source = new MountFile(syscalls.CreateDetachedTmpfsMount("podish-webgpu-hal"));
        var mount = source.Mount!;
        foreach (var (name, directory, stream) in libraries)
        {
            var data = new byte[checked((int)stream.Length)];
            stream.ReadExactly(data);
            if (data.Length < 64 || !data.AsSpan(0, 7).SequenceEqual("\u007fELF\u0002\u0001\u0001"u8) ||
                BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(16)) != 3 ||
                BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(18)) != 183)
                throw new InvalidDataException($"{name} is not an AArch64 ELF shared library.");
            syscalls.WriteFileInDetachedMount(mount, name, data);
            syscalls.BindMountSubtree(mount, name, directory + "/" + name, readOnly: true);
        }
    }

    private sealed class GlesInode : Inode, ICooperativeHostIoctl
    {
        private readonly BrowserAngleSyncTransport _transport;
        internal GlesInode(SuperBlock superBlock, BrowserAngleSyncTransport transport)
        {
            _transport = transport;
            SuperBlock = superBlock;
            Type = InodeType.CharDev;
            Ino = 0x5047;
            Mode = 0x1b6;
            Rdev = 0xf000;
            SetInitialLinkCount(1, "Browser GLES transport");
        }

        public override void Open(LinuxFile file)
        {
            base.Open(file);
            file.PrivateData = new Session(_transport);
        }

        public override void Release(LinuxFile file)
        {
            if (file.PrivateData is Session session)
                _transport.Release(session.Cleanup);
            base.Release(file);
        }

        ValueTask<int> IAsyncIoctl.IoctlAsync(LinuxFile file, FiberTask task, uint request, ulong address)
        {
            if (request != GeneratedGlesAbi.Ioctl64 || file.PrivateData is not Session session)
                return ValueTask.FromResult(-(int)Errno.ENOTTY);
            var wire = new ulong[1 + GeneratedGlesAbi.ArgumentWords];
            if (address == 0 || !task.CPU.CopyFromUser(address, MemoryMarshal.AsBytes(wire.AsSpan())))
                return ValueTask.FromResult(-(int)Errno.EFAULT);
            return DispatchOwnedAsync(session, task, wire, address, _transport);
        }

        private static async ValueTask<int> DispatchOwnedAsync(Session session, FiberTask task, ulong[] wire,
            ulong address, BrowserAngleSyncTransport transport)
        {
            var access = new BrowserAngleSyncTransport.GuestAccess(task);
            int context = 0, token = 0;
            try
            {
                using (await transport.EnterAsync())
                {
                    access.Check();
                    session.Access = access;
                    try
                    {
                        if (wire[0] == GlFinish)
                        {
                            var submission = await session.TryStartFinishAsync(task);
                            if (!submission.Started)
                                return await DispatchIoctlAsync(session, task, wire, address, access);
                            context = submission.Context;
                            token = submission.Token;
                        }
                        else return await DispatchIoctlAsync(session, task, wire, address, access);
                    }
                    finally { session.Access = null; session.TakePendingFence(); }
                }
                int retirement = token > 0 ? await transport.WaitFenceAsync(token) : -1;
                using (await transport.EnterAsync())
                {
                    access.Check();
                    if (retirement != 1) session.FinishFailed(context);
                    ulong result = 0;
                    return task.CPU.CopyToUser(address + 8, MemoryMarshal.AsBytes(new ReadOnlySpan<ulong>(in result)))
                        ? 0 : -(int)Errno.EFAULT;
                }
            }
            catch (GuestTransferException ex) { return -(int)ex.Errno; }
        }

        public override int Ioctl(LinuxFile file, FiberTask task, uint request, ulong address) =>
            -(int)Errno.EOPNOTSUPP;

        private static async ValueTask<int> DispatchIoctlAsync(Session session, FiberTask task, ulong[] wire, ulong address, BrowserAngleSyncTransport.GuestAccess access)
        {
            int op = (int)wire[0];
            bool returnsFence = session.ReturnsFence(op, (int)wire[1]);
            int result = await session.DispatchAsync(task, op, wire.AsMemory(1));
            // Result writes retain the original checked Guest address path.
            // The owned caller also uses the same retirement boundary.
            var pendingFence = session.TakePendingFence();
            if (task.IsRetiring || task.Exited || !access.IsLive) return -(int)Errno.EINTR;
            if (pendingFence != null)
            {
                if (!returnsFence) throw new InvalidOperationException("Unexpected pending GPU fence.");
                // No suspension between FD allocation and checked guest
                // publication (or closing that exact FD on copy failure).
                result = VirtualGpuSyncFile.CreateFenceFd(task, pendingFence);
                if (result < 0) result = -EGL_BAD_ACCESS;
            }
            ulong wireResult = unchecked((ulong)(long)result);
            if (task.CPU.CopyToUser(address + 8, MemoryMarshal.AsBytes(new ReadOnlySpan<ulong>(in wireResult)))) return 0;
            if (result >= 0 && returnsFence)
                task.Process.Syscalls.TryFreeFD(result, task);
            return -(int)Errno.EFAULT;
        }
    }

    private sealed class Surface(int id, bool isWindow)
    {
        internal readonly bool IsWindow = isWindow;
        internal int BufferId = id;
        internal LinuxFile? BufferFile;

        internal async ValueTask ReleaseAsync(BrowserAngleSyncTransport transport)
        {
            if (BufferFile != null)
                BufferFile.Close();
            else if (BufferId > 0)
                await transport.DisplayAsync(4, BufferId);
        }
    }

    private readonly record struct Current(int Context, int Draw, int Read);
    private readonly record struct Context(int Handle, int Version, int ShareGroup);
    private sealed record BufferMapping(GuestMemory.Staging Staging, int HostPointer, int Length, uint Access);
    private readonly record struct ClientAttribute(uint Size, uint Type, uint Normalized, uint Stride, ulong Address, int ElementBytes);

    private readonly record struct ImportedImage(int Handle, LinuxFile File);

    private sealed class Session
    {
        private readonly BrowserAngleSyncTransport _transport;
        internal BrowserAngleSyncTransport.Cleanup Cleanup { get; }
        internal BrowserAngleSyncTransport.GuestAccess? Access { get; set; }
        private VirtualGpuFence? _pendingFence;
        internal VirtualGpuFence? TakePendingFence()
        {
            var pending = _pendingFence;
            _pendingFence = null;
            return pending;
        }

        internal Session(BrowserAngleSyncTransport transport)
        {
            _transport = transport;
            Cleanup = transport.RegisterCleanup(DisposeAsync, true);
        }

        private bool ReadGuest(FiberTask task, ulong address, Span<byte> bytes)
        {
            Access?.Check();
            return task.CPU.CopyFromUser(address, bytes);
        }

        private bool WriteGuest(FiberTask task, ulong address, ReadOnlySpan<byte> bytes)
        {
            Access?.Check();
            return task.CPU.CopyToUser(address, bytes);
        }

        private GuestMemory CreateGuestMemory(FiberTask task) =>
            new(task, () => Access is { IsLive: true });

        internal async ValueTask<(bool Started, int Context, int Token)> TryStartFinishAsync(FiberTask task)
        {
            var current = _bindings.GetValueOrDefault(task);
            if (!ReferenceEquals(_owner, task.Process) || !_contexts.TryGetValue(current.Context, out var native))
                return (false, 0, 0);
            int token = await _transport.SubmitFenceAsync(PgOp.PG_CREATE_GPU_FENCE, native.Handle,
                _surfaces.GetValueOrDefault(current.Draw)?.BufferId ?? 0,
                _surfaces.GetValueOrDefault(current.Read)?.BufferId ?? 0);
            return (true, current.Context, token);
        }

        private const int MaxTransfer = 16 * 1024 * 1024;
        // Small buffer writes are cheaper on the existing synchronous route,
        // even when a resident reply fits the short IRQ wait budget.
        private const int ResidentBufferThreshold = 256 * 1024;
        // Match the Native transfer budget only for CPU-source 2D textures:
        // tightly packed 4096x4096 RGBA8 needs exactly 64 MiB.
        private const int MaxTextureUpload = GuestMemory.MaxTransfer;
        private const uint MapRead = GL_MAP_READ_BIT, MapWrite = GL_MAP_WRITE_BIT, MapFlushExplicit = GL_MAP_FLUSH_EXPLICIT_BIT;
        private int _nextId = 1;
        private readonly Dictionary<int, Context> _contexts = [];
        private readonly Dictionary<int, Surface> _surfaces = [];
        private readonly Dictionary<int, ImportedImage> _images = [];
        private readonly Podish.Core.Graphics.GuestGraphicsStringCache _generatedStrings = new();
        private Process? _owner;
        private bool _asyncFences;
        internal bool ReturnsFence(int op, int surface) =>
            _asyncFences && (op == GeneratedGlesAbi.CreateGpuFence ||
                op == PgOp.PG_FINISH_ANDROID_BUFFER && _surfaces.GetValueOrDefault(surface)?.IsWindow == true);
        private readonly Dictionary<FiberTask, Current> _bindings = [];
        private readonly Dictionary<(int Group, uint Name), BufferMapping> _bufferMappings = [];
        private readonly HashSet<int> _finishErrors = [];
        private readonly BrowserGlesWire.SyncTokens _syncs = new();
        private const uint ClientArrayTag = BrowserGlesContract.ClientArrayTag;
        private const int ClientIndexRange = BrowserGlesContract.ClientIndexRange;
        private readonly Dictionary<int, Dictionary<uint, ClientAttribute>> _clientAttributes = [];
        private readonly Dictionary<int, int> _clientErrors = [];
        private readonly Dictionary<int, uint> _maxVertexAttributes = [];


        internal void FinishFailed(int context)
        {
            if (_contexts.ContainsKey(context)) _finishErrors.Add(context);
        }


        internal async ValueTask<int> DispatchAsync(FiberTask task, int op, ReadOnlyMemory<ulong> a)
        {
            _owner ??= task.Process;
            if (!ReferenceEquals(_owner, task.Process)) return -(int)Errno.EPERM;
            var args = new uint[GeneratedGlesAbi.ArgumentWords];
            for (int i = 0; i < args.Length; ++i)
                args[i] = (uint)a.Span[i];
            int first = (int)args[0], second = (int)args[1], third = (int)args[2];
            var binding = _bindings.GetValueOrDefault(task);
            switch (op)
            {
                case Podish.Core.Graphics.GeneratedGlesAbi.StringAddress:
                case Podish.Core.Graphics.GeneratedGlesAbi.StringIndexAddress:
                    return await GeneratedStringAsync(task, op, binding, a, args);
                case PgOp.PG_INIT:
                    Span<int> renderable = [EGL_OPENGL_ES2_BIT | EGL_OPENGL_ES3_BIT_KHR]; // EGL_OPENGL_ES2_BIT | EGL_OPENGL_ES3_BIT
                    if (first != 2 || !WriteGuest(task, a.Span[1], MemoryMarshal.AsBytes(renderable)))
                        return -(int)Errno.EINVAL;
                    if (a.Span[6] == GeneratedGlesAbi.AsyncFenceAbi && a.Span[4] != 0)
                    {
                        Span<int> caps = [8]; // PG_PRESENT_ANDROID_FENCE, managed buffer profile
                        if (!WriteGuest(task, a.Span[4], MemoryMarshal.AsBytes(caps))) return -(int)Errno.EFAULT;
                        _asyncFences = true;
                    }
                    return 2;
                case PgOp.PG_CREATE_CONTEXT:
                    if (first != 0 && !_contexts.TryGetValue(first, out _))
                        return -EGL_BAD_CONTEXT;
                    if (third is not (0 or 2 or 3))
                        return -EGL_BAD_MATCH;
                    var shareContext = _contexts.GetValueOrDefault(first);
                    args[0] = (uint)shareContext.Handle;
                    var context = await CallAsync(op, default, args);
                    if (context <= 0)
                        return -EGL_BAD_MATCH;
                    var contextId = _nextId++;
                    _contexts.Add(contextId, new Context(context, third == 0 ? 2 : third,
                        first == 0 ? contextId : shareContext.ShareGroup));
                    return contextId;
                case PgOp.PG_DESTROY_CONTEXT:
                    if (!_contexts.Remove(first, out var deletedContext))
                        return -EGL_BAD_CONTEXT;
                    _finishErrors.Remove(first);
                    _clientAttributes.Remove(first);
                    _clientErrors.Remove(first);
                    _maxVertexAttributes.Remove(first);
                    args[0] = (uint)deletedContext.Handle;
                    var destroyResult = await CallAsync(op, default, args);
                    if (!_contexts.Values.Any(c => c.ShareGroup == deletedContext.ShareGroup))
                    {
                        _syncs.ReleaseGroup(deletedContext.ShareGroup);
                        foreach (var key in _bufferMappings.Keys.Where(key => key.Group == deletedContext.ShareGroup).ToArray())
                            ReleaseMapping(key);
                    }
                    return destroyResult;
                case PgOp.PG_CREATE_SURFACE:
                case PgOp.PG_CREATE_ANDROID_WINDOW:
                    if (first <= 0 || second <= 0)
                        return -EGL_BAD_PARAMETER;
                    var buffer = op == PgOp.PG_CREATE_SURFACE ? await _transport.DisplayAsync(1, 0, first, second) : 0;
                    if (op == PgOp.PG_CREATE_SURFACE && buffer <= 0)
                        return -EGL_BAD_ALLOC;
                    var surfaceId = _nextId++;
                    _surfaces.Add(surfaceId, new Surface(buffer, op == PgOp.PG_CREATE_ANDROID_WINDOW));
                    return surfaceId;
                case PgOp.PG_DESTROY_SURFACE:
                    if (!_surfaces.Remove(first, out var deleted))
                        return -EGL_BAD_SURFACE;
                    await deleted.ReleaseAsync(_transport);
                    return 0;
                case PgOp.PG_MAKE_CURRENT:
                case PgOp.PG_RELEASE_THREAD:
                    if (op == PgOp.PG_RELEASE_THREAD)
                        first = second = third = 0;
                    if ((first != 0 && !_contexts.ContainsKey(first)) ||
                        (second != 0 && !_surfaces.ContainsKey(second)) ||
                        (third != 0 && !_surfaces.ContainsKey(third)))
                        return -EGL_BAD_MATCH;
                    var updated = new Current(first, second, third);
                    var result = await CallAsync(PgOp.PG_MAKE_CURRENT, updated, args);
                    if (result == 0)
                        _bindings[task] = updated;
                    return result;
                case PgOp.PG_SWAP:
                case PgOp.PG_FINISH_ANDROID_BUFFER:
                    if (first != binding.Draw)
                        return -EGL_BAD_SURFACE;
                    if (op == PgOp.PG_FINISH_ANDROID_BUFFER && _asyncFences && _surfaces.GetValueOrDefault(first)?.IsWindow == true)
                        return await SubmitFenceAsync(task, PgOp.PG_FINISH_ANDROID_BUFFER, binding);
                    return await CallAsync(PgOp.PG_FINISH_ANDROID_BUFFER, binding, args);
                case GeneratedGlesAbi.CreateGpuFence when _asyncFences:
                    return await SubmitFenceAsync(task, PgOp.PG_CREATE_GPU_FENCE, binding);
                case GeneratedGlesAbi.ValidateGpuFence when _asyncFences:
                    return a.Span[0] <= uint.MaxValue && VirtualGpuSyncFile.IsFenceFd(task, first) ? 1 : -EGL_BAD_PARAMETER;
                case PgOp.PG_BIND_ANDROID_BUFFER:
                    Access?.Check();
                    var file = task.Process.Syscalls.GetFD(second, task);
                    buffer = BrowserAngleWebGpuProbe.GetBufferId(file);
                    if (buffer == 0 || !_surfaces.TryGetValue(first, out var window) || !window.IsWindow)
                        return -EGL_BAD_SURFACE;
                    if (ReferenceEquals(window.BufferFile, file))
                        return 0;
                    file!.Get();
                    window.BufferFile?.Close();
                    window.BufferFile = file;
                    window.BufferId = buffer;
                    return 0;
                case PgOp.PG_IMPORT_ANDROID_BUFFER:
                    Access?.Check();
                    var imageFile = task.Process.Syscalls.GetFD(first, task);
                    buffer = BrowserAngleWebGpuProbe.GetBufferId(imageFile);
                    if (buffer == 0)
                        return -EGL_BAD_PARAMETER;
                    args[0] = (uint)buffer;
                    imageFile!.Get(); // ownership must precede the host invocation
                    bool imageInstalled = false;
                    try
                    {
                        var image = await CallAsync(op, default, args);
                        if (image <= 0) return -EGL_BAD_PARAMETER;
                        var imageId = _nextId++;
                        _images.Add(imageId, new ImportedImage(image, imageFile));
                        imageInstalled = true;
                        return imageId;
                    }
                    finally { if (!imageInstalled) imageFile.Close(); }
                case PgOp.PG_DESTROY_IMAGE:
                    if (!_images.Remove(first, out var imported))
                        return -EGL_BAD_PARAMETER;
                    args[0] = (uint)imported.Handle;
                    try { return await CallAsync(op, default, args); }
                    finally { imported.File.Close(); }
                case PgOp.PG_IMAGE_RENDERBUFFER:
                case PgOp.PG_IMAGE_TEXTURE:
                    if (!_images.TryGetValue(second, out imported))
                        return -EGL_BAD_PARAMETER;
                    args[1] = (uint)imported.Handle;
                    return await CallAsync(op, binding, args);
                case GlGetError when _clientErrors.Remove(binding.Context, out var clientError):
                    return clientError;
                case GlGetError when _finishErrors.Remove(binding.Context):
                    return GL_INVALID_OPERATION;
                default:
                    if (op is < GlActiveTexture or > GlGetInternalformativ)
                        return -(int)Errno.ENOTTY;
                    return await DispatchGlAsync(task, op, binding, a, args);
            }
        }

        private int ClientError(Current current, int error)
        {
            _clientErrors.TryAdd(current.Context, error);
            return 0;
        }

        private int FailTextureSource(Current current)
        {
            ClientError(current, GL_INVALID_OPERATION);
            return -(int)Errno.EFAULT;
        }

        private async ValueTask<int> SetClientAttributeAsync(Current current, ReadOnlyMemory<ulong> a, uint[] args)
        {
            uint index = args[0], size = args[1], type = args[2], stride = args[4];
            int element = type switch
            {
                GL_BYTE or GL_UNSIGNED_BYTE => 1,
                GL_SHORT or GL_UNSIGNED_SHORT => 2,
                GL_FLOAT or GL_FIXED => 4,
                _ => 0
            };
            if (!_maxVertexAttributes.TryGetValue(current.Context, out uint max))
            {
                int actual = await GetIntegerAsync(current, GL_MAX_VERTEX_ATTRIBS);
                if (actual <= 0) return ClientError(current, GL_INVALID_OPERATION);
                _maxVertexAttributes.Add(current.Context, max = (uint)actual);
            }
            if (index >= max || size is < 1 or > 4 || (int)stride < 0)
                return ClientError(current, GL_INVALID_VALUE);
            if (element == 0) return ClientError(current, GL_INVALID_ENUM);
            // One worker call checks the actual buffer binding and either
            // registers a null native pointer or forwards a real VBO offset.
            args[9] = a.Span[5] > uint.MaxValue ? 1u : 0u;
            args[10] = ClientArrayTag;
            int result = await CallAsync(GlVertexAttribPointer, current, args);
            if (result < 0) return ClientError(current, result == -(int)Errno.ENOMEM ? GL_OUT_OF_MEMORY : GL_INVALID_OPERATION);
            if (result == 1)
            {
                if (!_clientAttributes.TryGetValue(current.Context, out var attributes))
                    _clientAttributes.Add(current.Context, attributes = []);
                attributes[index] = new ClientAttribute(size, type, args[3] & 255, stride, a.Span[5], checked((int)size * element));
            }
            else
                _clientAttributes.GetValueOrDefault(current.Context)?.Remove(index);
            return 0;
        }

        private async ValueTask<int> DrawClientArraysAsync(FiberTask task, int op, Current current, ReadOnlyMemory<ulong> a, uint[] args)
        {
            int count = (int)args[op == GlDrawArrays ? 2 : 1];
            if (count < 0 || (op == GlDrawArrays && (int)args[1] < 0))
                return ClientError(current, GL_INVALID_VALUE);
            var active = new List<(uint Index, ClientAttribute Layout)>();
            var query = new uint[GeneratedGlesAbi.ArgumentWords];
            var value = new byte[4];
            if (count > 0 && _clientAttributes.TryGetValue(current.Context, out var attributes))
            {
                foreach (var (index, layout) in attributes)
                {
                    Array.Clear(query); Array.Clear(value);
                    query[0] = index; query[1] = GL_VERTEX_ATTRIB_ARRAY_ENABLED;
                    if ((await CallAsync(GlGetVertexAttribiv, current, query, value)) != 0)
                        return ClientError(current, GL_INVALID_OPERATION);
                    if (BinaryPrimitives.ReadInt32LittleEndian(value) != 0)
                        active.Add((index, layout));
                }
            }
            bool unbuffered = op == GlDrawElements && (await GetIntegerAsync(current, GL_ELEMENT_ARRAY_BUFFER_BINDING)) == 0;
            if (active.Count == 0 && !unbuffered)
            {
                if (op == GlDrawElements && a.Span[3] > uint.MaxValue) return ClientError(current, GL_INVALID_VALUE);
                return await CallAsync(op, current, args);
            }
            // Size the client copies from the actual indexed range, never
            // from vertex count assumptions or guest addresses in Wasm.
            long maximum = op == GlDrawArrays ? (long)args[1] + count - 1 : -1;
            byte[] indices = [];
            if (op == GlDrawElements && count > 0)
            {
                int element = args[2] switch { GL_UNSIGNED_BYTE => 1, GL_UNSIGNED_SHORT => 2, GL_UNSIGNED_INT => 4, _ => 0 };
                if (element == 0) return ClientError(current, GL_INVALID_ENUM);
                long length = (long)count * element;
                if (length > MaxTransfer) return ClientError(current, GL_OUT_OF_MEMORY);
                if (unbuffered)
                {
                    indices = new byte[(int)length];
                    if (a.Span[3] == 0 || !ReadGuest(task, a.Span[3], indices))
                        return ClientError(current, GL_INVALID_OPERATION);
                    for (int i = 0; i < indices.Length; i += element)
                    {
                        uint index = element switch
                        {
                            1 => indices[i],
                            2 => BinaryPrimitives.ReadUInt16LittleEndian(indices.AsSpan(i, 2)),
                            _ => BinaryPrimitives.ReadUInt32LittleEndian(indices.AsSpan(i, 4))
                        };
                        maximum = Math.Max(maximum, index);
                    }
                    args[3] = 0;
                }
                else
                {
                    if (a.Span[3] > uint.MaxValue) return ClientError(current, GL_INVALID_VALUE);
                    Array.Clear(query); Array.Clear(value);
                    query[0] = args[2]; query[1] = args[3]; query[2] = (uint)count;
                    if ((await CallAsync(ClientIndexRange, current, query, value)) != 0)
                        return ClientError(current, GL_INVALID_OPERATION);
                    maximum = BinaryPrimitives.ReadUInt32LittleEndian(value);
                }
            }
            if (unbuffered) args[3] = 0; // even zero-count draws never forward a guest pointer
            if (maximum > int.MaxValue) return ClientError(current, GL_INVALID_VALUE);
            int header = 8 + 24 * active.Count;
            long total = (long)header + indices.Length;
            var lengths = new int[active.Count];
            for (int i = 0; i < active.Count; i++)
            {
                var layout = active[i].Layout;
                long bytes = maximum * (layout.Stride == 0 ? layout.ElementBytes : layout.Stride) + layout.ElementBytes;
                if (bytes <= 0 || (total += bytes) > MaxTransfer)
                    return ClientError(current, GL_OUT_OF_MEMORY);
                lengths[i] = (int)bytes;
            }
            if (total > MaxTransfer) return ClientError(current, GL_OUT_OF_MEMORY);
            var payload = new byte[(int)total];
            var words = MemoryMarshal.Cast<byte, uint>(payload.AsSpan(0, header));
            words[0] = (uint)active.Count; words[1] = (uint)indices.Length;
            int cursor = header;
            for (int i = 0; i < active.Count; i++)
            {
                var (index, layout) = active[i];
                int at = 2 + i * 6;
                words[at] = index; words[at+1] = layout.Size; words[at+2] = layout.Type;
                words[at+3] = layout.Normalized; words[at+4] = layout.Stride; words[at+5] = (uint)lengths[i];
                if (layout.Address == 0 || !ReadGuest(task, layout.Address, payload.AsSpan(cursor, lengths[i])))
                    return ClientError(current, GL_INVALID_OPERATION);
                cursor += lengths[i];
            }
            indices.CopyTo(payload.AsSpan(cursor));
            args[10] = ClientArrayTag;
            int result = await CallAsync(op, current, args, payload);
            return result < 0 ? ClientError(current, result == -(int)Errno.ENOMEM ? GL_OUT_OF_MEMORY : GL_INVALID_OPERATION) : 0;
        }

        private async ValueTask<int> GeneratedStringAsync(FiberTask task, int op, Current current, ReadOnlyMemory<ulong> a, uint[] args)
        {
            bool indexed = op == Podish.Core.Graphics.GeneratedGlesAbi.StringIndexAddress;
            if (!_contexts.TryGetValue(current.Context, out var context) ||
                (indexed && context.Version < 3))
                return -(int)Errno.EINVAL;
            uint name = args[0], index = indexed ? args[1] : 0;
            Access?.Check();
            if (!_generatedStrings.TryGet(task, (uint)current.Context, name, index, indexed, out ulong address))
            {
                int capacity = indexed ? 256 : name == GL_EXTENSIONS ? 64 * 1024 : 1024;
                byte[] text = new byte[capacity];
                var query = new uint[GeneratedGlesAbi.ArgumentWords];
                Array.Clear(query);
                query[0] = name;
                query[1] = index;
                int result = await CallAsync(indexed ? GlGetStringi : GlGetString, current, query, text);
                if (result != 0) return result;
                Access?.Check();
                address = _generatedStrings.Store(task, (uint)current.Context, name, index, indexed, text);
                if (address == 0) return -(int)Errno.ENOMEM;
            }
            return WriteGuest(task, a.Span[2], MemoryMarshal.AsBytes(new ReadOnlySpan<ulong>(in address)))
                ? 0 : -(int)Errno.EFAULT;
        }

        private async ValueTask<int> DispatchGlAsync(FiberTask task, int op, Current current, ReadOnlyMemory<ulong> a, uint[] args)
        {
            // These internal tags are never forwarded from the guest wire.
            if (op is GlDrawArrays or GlDrawElements or GlVertexAttribPointer or GlDrawRangeElements) args[10] = 0;
            if (_contexts.GetValueOrDefault(current.Context).Version == 2)
            {
                if (op == GlVertexAttribPointer)
                    return await SetClientAttributeAsync(current, a, args);
                if (op is GlDrawArrays or GlDrawElements)
                    return await DrawClientArraysAsync(task, op, current, a, args);
                if (op == GlDrawRangeElements) // glDrawRangeElements(mode, start, end, count, type, indices)
                {
                    if (args[2] < args[1]) return ClientError(current, GL_INVALID_VALUE);
                    ulong[] drawArgs = [a.Span[0], a.Span[3], a.Span[4], a.Span[5], 0, 0, 0, 0, 0, 0, 0];
                    uint[] drawWords = [args[0], args[3], args[4], args[5], 0, 0, 0, 0, 0, 0, 0];
                    return await DrawClientArraysAsync(task, GlDrawElements, current, drawArgs, drawWords);
                }
                if (op == GlGetVertexAttribPointerv && _clientAttributes.GetValueOrDefault(current.Context)?.TryGetValue(args[0], out var saved) == true)
                {
                    if (args[1] != GL_VERTEX_ATTRIB_ARRAY_POINTER) return ClientError(current, GL_INVALID_ENUM);
                    ulong pointer = saved.Address;
                    return WriteGuest(task, a.Span[2], MemoryMarshal.AsBytes(new ReadOnlySpan<ulong>(in pointer)))
                        ? 0 : -(int)Errno.EFAULT;
                }
            }
            if (op is GlUnmapBuffer or GlGetBufferPointerv or GlMapBufferRange or GlFlushMappedBufferRange)
            {
                try { return await DispatchBufferMappingAsync(task, op, current, a, args); }
                catch (GuestTransferException ex) { return -(int)ex.Errno; }
            }

            if (op is >= GlGetUniformIndices and <= GlGetActiveUniformBlockName or >= GlFenceSync and <= GlWaitSync or GlGetSynciv or GlGetAttachedShaders or GlGetFloatv or GlGetIntegeri_v or GlGetInteger64v or GlGetInteger64i_v or GlGetBufferParameteri64v)
            {
                try { return (await DispatchEs3QueryAsync(task, op, current, a, args)); }
                catch (GuestTransferException ex) { return -(int)ex.Errno; }
            }

            ulong source = 0, destination = 0, lengthDestination = 0;
            long size = 0;
            byte[]? payload = null;
            switch (op)
            {
                case GlShaderSource: // glShaderSource
                    payload = GatherShader(task, a.Span[1], a.Span[2], a.Span[3]);
                    if (payload == null)
                        return -(int)Errno.EFAULT;
                    break;
                case GlGetAttribLocation: // glGetAttribLocation
                case GlGetUniformLocation: // glGetUniformLocation
                    payload = ReadString(task, a.Span[1], 4096);
                    if (payload == null)
                        return -(int)Errno.EFAULT;
                    break;
                case GlBindAttribLocation: // glBindAttribLocation
                    payload = ReadString(task, a.Span[2], 4096);
                    if (payload == null)
                        return -(int)Errno.EFAULT;
                    break;
                case GlBufferData: // glBufferData
                    source = a.Span[2];
                    size = source == 0 ? 0 : args[1];
                    break;
                case GlBufferSubData: // glBufferSubData
                    source = a.Span[3];
                    size = args[2];
                    break;
                case GlDeleteBuffers: case GlDeleteFramebuffers: case GlDeleteRenderbuffers: case GlDeleteTextures: case GlDeleteQueries: case GlDeleteVertexArrays: case GlDeleteSamplers: // glDelete*
                    if ((int)args[0] < 0) return ClientError(current, GL_INVALID_VALUE);
                    source = a.Span[1];
                    size = (long)args[0] * 4;
                    break;
                case GlGenBuffers: case GlGenFramebuffers: case GlGenRenderbuffers: case GlGenTextures: case GlGenQueries: case GlGenVertexArrays: case GlGenSamplers: // glGen*
                    if ((int)args[0] < 0) return ClientError(current, GL_INVALID_VALUE);
                    destination = a.Span[1];
                    size = (long)args[0] * 4;
                    break;
                case GlGetVertexAttribiv: // glGetVertexAttribiv
                    destination = a.Span[2];
                    size = args[1] == GL_CURRENT_VERTEX_ATTRIB ? 16 : 4;
                    break;
                case GlGetProgramiv: case GlGetShaderiv: // glGetProgramiv, glGetShaderiv
                    destination = a.Span[2];
                    size = 4;
                    break;
                case GlGetShaderPrecisionFormat: // glGetShaderPrecisionFormat
                    destination = a.Span[2];
                    size = 12;
                    break;
                case GlGetInternalformativ: // glGetInternalformativ
                    destination = a.Span[4];
                    size = (long)args[3] * 4;
                    break;
                case GlGetIntegerv: // glGetIntegerv
                    destination = a.Span[1];
                    size = (long)(await StateCountAsync(current, args[0])) * 4;
                    if (size > MaxTransfer) return ClientError(current, GL_OUT_OF_MEMORY);
                    // ANGLE may return a variable-sized state array. Reserve enough
                    // Wasm storage even when the transport has no size rule for it.
                    payload = new byte[Math.Max(16 * 1024, (int)size)];
                    break;
                case GlGetProgramInfoLog: case GlGetShaderInfoLog: // glGetProgramInfoLog, glGetShaderInfoLog
                    destination = a.Span[3];
                    lengthDestination = a.Span[2];
                    size = (long)args[1] + 4;
                    break;
                case GlGetActiveAttrib: case GlGetActiveUniform: // glGetActiveAttrib, glGetActiveUniform
                    size = (long)args[2] + 12;
                    break;
                case GlGetString: // glGetString
                    destination = a.Span[1];
                    size = args[2];
                    break;
                case GlGetStringi: // glGetStringi
                    destination = a.Span[2];
                    size = args[3];
                    break;
                case GlVertexAttribPointer: // glVertexAttribPointer supports buffer offsets.
                    if (a.Span[5] > uint.MaxValue)
                        return -(int)Errno.EINVAL;
                    break;
                case GlVertexAttribIPointer: // glVertexAttribIPointer
                    if (a.Span[4] > uint.MaxValue)
                        return -(int)Errno.EINVAL;
                    break;
                case GlDrawElements: case GlDrawElementsInstanced: // glDrawElements, glDrawElementsInstanced
                    if (a.Span[3] > uint.MaxValue)
                        return -(int)Errno.EINVAL;
                    break;
                case GlDrawRangeElements: // glDrawRangeElements
                    if (a.Span[5] > uint.MaxValue)
                        return -(int)Errno.EINVAL;
                    break;
                case GlBindBufferRange: // glBindBufferRange
                    if (a.Span[3] > int.MaxValue || a.Span[4] > int.MaxValue)
                        return ClientError(current, GL_INVALID_VALUE);
                    break;
                case GlCopyBufferSubData: // glCopyBufferSubData
                    if (a.Span[2] > int.MaxValue || a.Span[3] > int.MaxValue || a.Span[4] > int.MaxValue)
                        return ClientError(current, GL_INVALID_VALUE);
                    break;
                case GlDrawBuffers: // glDrawBuffers
                    if ((int)args[0] < 0) return ClientError(current, GL_INVALID_VALUE);
                    source = a.Span[1];
                    size = (long)args[0] * 4;
                    break;
                case GlInvalidateFramebuffer: case GlInvalidateSubFramebuffer: // glInvalidate*Framebuffer
                    if ((int)args[1] < 0) return ClientError(current, GL_INVALID_VALUE);
                    source = a.Span[2];
                    size = (long)args[1] * 4;
                    break;
                case GlClearBufferiv: case GlClearBufferuiv: case GlClearBufferfv: // glClearBuffer* (fi is scalar)
                    source = a.Span[2];
                    size = args[0] == GL_COLOR ? 16 : 4; // GL_COLOR vs depth/stencil
                    break;
                case GlCompressedTexImage2D: case GlCompressedTexSubImage2D:
                case GlCompressedTexImage3D: case GlCompressedTexSubImage3D:
                    // The last scalar is imageSize, followed by the CPU data
                    // pointer or (with GL_PIXEL_UNPACK_BUFFER) a buffer offset.
                    bool sub = op is GlCompressedTexSubImage2D or GlCompressedTexSubImage3D;
                    bool layered = op is GlCompressedTexImage3D or GlCompressedTexSubImage3D;
                    int warg = sub ? (layered ? 5 : 4) : 3;
                    int farg = sub ? (layered ? 8 : 6) : 2;
                    int szarg = layered ? (sub ? 9 : 7) : (sub ? 7 : 6);
                    int ptrarg = szarg + 1;
                    int w = (int)args[warg], h = (int)args[warg + 1],
                        layers = layered ? (int)args[warg + 2] : 1;
                    if (w < 0 || h < 0 || layers < 0 || (int)args[szarg] < 0)
                        return ClientError(current, GL_INVALID_VALUE);
                    long expected = BrowserGlesWire.AstcBytes(args[farg], w, h, layers);
                    if (expected < 0)
                        return ClientError(current, GL_INVALID_ENUM);
                    if (expected != args[szarg])
                        return ClientError(current, GL_INVALID_VALUE);
                    if (_contexts.GetValueOrDefault(current.Context).Version >= 3 &&
                        (await GetIntegerAsync(current, GL_PIXEL_UNPACK_BUFFER_BINDING)) != 0)
                    {
                        if (a.Span[ptrarg] > uint.MaxValue)
                            return ClientError(current, GL_INVALID_VALUE);
                        break; // checked, real buffer offset; no CPU allocation
                    }
                    source = a.Span[ptrarg];
                    args[ptrarg] = 0; // never forward a guest pointer
                    if (source != 0)
                        size = expected;
                    else if (sub && expected != 0)
                        return ClientError(current, GL_INVALID_OPERATION);
                    break;
                case GlTexImage3D: case GlTexSubImage3D: // glTexImage3D, glTexSubImage3D
                    // TextureWgpu's pinned upload path ignores unpackBuffer.
                    // Unlike an actual staged CPU payload, a PBO offset would
                    // be interpreted as a native pointer here.
                    if ((await GetIntegerAsync(current, GL_PIXEL_UNPACK_BUFFER_BINDING)) != 0)
                        return ClientError(current, GL_INVALID_OPERATION);
                    int volumeArg = op == GlTexImage3D ? 3 : 5;
                    int width = (int)args[volumeArg], height = (int)args[volumeArg+1],
                        depth = (int)args[volumeArg+2];
                    if (width < 0 || height < 0 || depth < 0)
                        return ClientError(current, GL_INVALID_VALUE);
                    source = a.Span[op == GlTexImage3D ? 9 : 10];
                    if (source != 0)
                        size = await PixelBytesAsync(current, width, height, args[op == GlTexImage3D ? 7 : 8],
                            args[op == GlTexImage3D ? 8 : 9], es3: true, depth: depth, volume: true);
                    else if (op == GlTexSubImage3D && width != 0 && height != 0 && depth != 0)
                        return ClientError(current, GL_INVALID_OPERATION);
                    if (size < 0) return ClientError(current, GL_INVALID_ENUM);
                    break;
                case GlReadPixels: // glReadPixels
                    args[10] = 0;
                    var packEs3 = _contexts.GetValueOrDefault(current.Context).Version >= 3;
                    if ((int)args[2] < 0 || (int)args[3] < 0)
                        return ClientError(current, GL_INVALID_VALUE);
                    if (packEs3 && (await GetIntegerAsync(current, GL_PIXEL_PACK_BUFFER_BINDING)) != 0)
                    {
                        // The pinned WebGPU framebuffer backend does not
                        // implement a pixel-pack-buffer destination.
                        return ClientError(current, GL_INVALID_OPERATION);
                    }
                    if (args[4] is GL_DEPTH_COMPONENT or GL_STENCIL_INDEX or GL_DEPTH_STENCIL) // depth/stencil readback not implemented
                        return ClientError(current, GL_INVALID_OPERATION);
                    if (args[2] == 0 || args[3] == 0)
                        break; // ANGLE still validates the enum arguments.
                    destination = a.Span[6];
                    if (destination == 0)
                        return ClientError(current, GL_INVALID_OPERATION);
                    size = await PixelBytesAsync(current, (int)args[2], (int)args[3], args[4], args[5], packEs3, pack: true);
                    if (size < 0)
                        return ClientError(current, GL_INVALID_ENUM);
                    if (size > MaxTransfer)
                        return ClientError(current, GL_OUT_OF_MEMORY);
                    // Retain bytes in skipped rows/pixels and pack-alignment gaps.
                    source = destination;
                    break;
                case GlTexImage2D: case GlTexSubImage2D: // glTexImage2D, glTexSubImage2D
                    var es3 = _contexts.GetValueOrDefault(current.Context).Version >= 3;
                    if (es3 && (await GetIntegerAsync(current, GL_PIXEL_UNPACK_BUFFER_BINDING)) != 0)
                    {
                        if (a.Span[8] > uint.MaxValue)
                            return -(int)Errno.EINVAL;
                        args[10] = 1;
                        break;
                    }
                    source = a.Span[8];
                    if (source != 0)
                        size = await PixelBytesAsync(current, (int)args[op == GlTexImage2D ? 3 : 4],
                            (int)args[op == GlTexImage2D ? 4 : 5], args[6], args[7], es3);
                    else if (op == GlTexSubImage2D && args[4] != 0 && args[5] != 0)
                        return -(int)Errno.EINVAL;
                    break;
                default:
                    var components = UniformComponents(op);
                    if (components != 0)
                    {
                        source = a.Span[op is >= GlUniformMatrix2fv and <= GlUniformMatrix4fv or >= GlUniformMatrix2x3fv and <= GlUniformMatrix4x3fv ? 3 : 2];
                        size = (long)args[1] * components * 4;
                    }
                    break;
            }

            bool cpuTextureUpload = op is GlTexImage2D or GlTexSubImage2D or
                GlCompressedTexImage2D or GlCompressedTexSubImage2D or
                GlCompressedTexImage3D or GlCompressedTexSubImage3D && source != 0 && size > 0;
            if (size < 0 || size > (cpuTextureUpload ? MaxTextureUpload : MaxTransfer))
            {
                // Preserve the raw wire result and also report the bounded
                // upload failure to callers using void GLES entry points.
                if (cpuTextureUpload)
                    ClientError(current, GL_OUT_OF_MEMORY);
                return -(int)Errno.E2BIG;
            }
            // All compound validation/size calculation above is unchanged.
            // Only the bounded ordinary CPU RGBA8 source may be retained
            // past the syscall. Native/external preflight still checks
            // the actual pixel-store and texture state.
            if ((op is GlTexImage2D or GlTexSubImage2D) &&
                source != 0 && size >= GuestMemory.ResidentInputThreshold &&
                payload == null && destination == 0 && args[10] == 0 &&
                args[0] == GL_TEXTURE_2D && args[6] == GL_RGBA && args[7] == GL_UNSIGNED_BYTE &&
                size % 4 == 0 &&
                (ulong)args[op == GlTexImage2D ? 3 : 4] * args[op == GlTexImage2D ? 4 : 5] == (ulong)size / 4)
            {
                int? transferred = await _transport.CallResidentAsync(op,
                    _contexts.GetValueOrDefault(current.Context).Handle,
                    _surfaces.GetValueOrDefault(current.Draw)?.BufferId ?? 0,
                    _surfaces.GetValueOrDefault(current.Read)?.BufferId ?? 0,
                    args, CreateGuestMemory(task), source, (int)size);
                if (transferred is { } uploadResult)
                {
                    if (uploadResult < 0)
                        ClientError(current, uploadResult == -(int)Errno.ENOMEM ? GL_OUT_OF_MEMORY : GL_INVALID_OPERATION);
                    return uploadResult;
                }
            }
            // BufferData/SubData retain the existing non-texture transfer
            // cap and the native GLES validation. A mapped allocation may
            // require the original post-call staging cleanup; leave it on
            // that checked route rather than returning early from dispatch.
            if ((op is GlBufferData or GlBufferSubData) &&
                source != 0 && size >= ResidentBufferThreshold &&
                size <= MaxTransfer && payload == null && destination == 0 &&
                (op != GlBufferData || (await BoundBufferMappingAsync(current, args[0])).Mapping == null))
            {
                int? transferred = await _transport.CallResidentAsync(op,
                    _contexts.GetValueOrDefault(current.Context).Handle,
                    _surfaces.GetValueOrDefault(current.Draw)?.BufferId ?? 0,
                    _surfaces.GetValueOrDefault(current.Read)?.BufferId ?? 0,
                    args, CreateGuestMemory(task), source, (int)size);
                if (transferred is { } bufferResult)
                    return bufferResult;
            }
            if (op == GlReadPixels && size >= ResidentBufferThreshold && size <= MaxTransfer &&
                args[4] == GL_RGBA && args[5] == GL_UNSIGNED_BYTE &&
                (ulong)args[2] * args[3] * 4 == (ulong)size)
            {
                // The direct path writes the entire guest result. Snapshot the
                // original bytes only if ANGLE needs to preserve fallback gaps.
                payload = new byte[(int)size];
                var guest = CreateGuestMemory(task);
                var area = guest.ResidentOutputArea(destination, (int)size);
                var readback = await _transport.CallReadbackAsync(op,
                    _contexts.GetValueOrDefault(current.Context).Handle,
                    _surfaces.GetValueOrDefault(current.Draw)?.BufferId ?? 0,
                    _surfaces.GetValueOrDefault(current.Read)?.BufferId ?? 0,
                    args, payload, guest, destination, area);
                if (readback.Result < 0) return ClientError(current, GL_INVALID_OPERATION);
                Access?.Check();
                if (readback.Direct) return readback.Result;
                return WriteGuest(task, destination, payload) ? readback.Result : ClientError(current, GL_INVALID_OPERATION);
            }
            if (size != 0)
            {
                if (source == 0 && op is (GlDeleteQueries or GlDrawBuffers or GlClearBufferiv or GlClearBufferuiv or GlClearBufferfv or GlInvalidateFramebuffer or GlInvalidateSubFramebuffer))
                    return ClientError(current, GL_INVALID_OPERATION);
                if (destination == 0 && op == GlGenQueries)
                    return ClientError(current, GL_INVALID_OPERATION);
                try { payload ??= new byte[(int)size]; }
                catch (OutOfMemoryException) when (cpuTextureUpload)
                {
                    ClientError(current, GL_OUT_OF_MEMORY);
                    return -(int)Errno.ENOMEM;
                }
                if (source != 0 && !ReadGuest(task, source, payload))
                    return op == GlReadPixels ? ClientError(current, GL_INVALID_OPERATION) :
                        op is GlCompressedTexImage2D or GlCompressedTexSubImage2D or
                            GlCompressedTexImage3D or GlCompressedTexSubImage3D
                            ? FailTextureSource(current) : -(int)Errno.EFAULT;
            }
            (BufferMapping? previousMapping, (int Group, uint Name) previousKey) =
                op == GlBufferData ? await BoundBufferMappingAsync(current, args[0]) : default;
            var result = await CallAsync(op, current, args, payload);
            if (cpuTextureUpload && result < 0)
                ClientError(current, result == -(int)Errno.ENOMEM ? GL_OUT_OF_MEMORY : GL_INVALID_OPERATION);
            if (op == GlReadPixels && result < 0)
                return ClientError(current, GL_INVALID_OPERATION);
            if (previousMapping != null && (await GetBufferPointerAsync(current, args[0])) != previousMapping.HostPointer)
                ReleaseMapping(previousKey);
            if (op == GlDeleteBuffers && result >= 0 && payload != null)
            {
                int group = _contexts.GetValueOrDefault(current.Context).ShareGroup;
                foreach (uint name in MemoryMarshal.Cast<byte, uint>(payload))
                    ReleaseMapping((group, name));
            }
            if (result >= 0 && payload != null && op is GlGetActiveAttrib or GlGetActiveUniform)
            {
                for (int i = 3; i <= 6; ++i)
                {
                    if (a.Span[i] != 0 && !WriteGuest(task, a.Span[i],
                            i == 6 ? payload.AsSpan(12) : payload.AsSpan(4 * (i - 3), 4)))
                        return -(int)Errno.EFAULT;
                }
            }
            if (result < 0 || payload == null || destination == 0)
                return result;
            if (op is GlGetProgramInfoLog or GlGetShaderInfoLog)
            {
                if (lengthDestination != 0 && !WriteGuest(task, lengthDestination, payload.AsSpan(0, 4)))
                    return -(int)Errno.EFAULT;
                return WriteGuest(task, destination, payload.AsSpan(4)) ? result : -(int)Errno.EFAULT;
            }
            if (op == GlGetShaderPrecisionFormat)
                return WriteGuest(task, destination, payload.AsSpan(0, 8)) &&
                    WriteGuest(task, a.Span[3], payload.AsSpan(8, 4)) ? result : -(int)Errno.EFAULT;
            return WriteGuest(task, destination, payload.AsSpan(0, (int)size)) ? result
                : op == GlReadPixels ? ClientError(current, GL_INVALID_OPERATION) : -(int)Errno.EFAULT;
        }

        private async ValueTask<int> DispatchEs3QueryAsync(FiberTask task, int op, Current current, ReadOnlyMemory<ulong> a, uint[] args)
        {
            var guest = CreateGuestMemory(task);
            if (op == GlFenceSync) // glFenceSync: wire result is an opaque positive token.
            {
                int native = await CallAsync(op, current, args);
                if (native < 0) return ClientError(current, native == -(int)Errno.ENOMEM ? GL_OUT_OF_MEMORY : GL_INVALID_OPERATION);
                if (native == 0) return 0;
                int group = _contexts.GetValueOrDefault(current.Context).ShareGroup;
                int token = _syncs.Add(group, (uint)native);
                if (token != 0) return token;
                // Exhausted token space: retire the just-created native object.
                args[0] = (uint)native;
                await CallAsync(GlDeleteSync, current, args);
                return ClientError(current, GL_OUT_OF_MEMORY);
            }
            if (op is >= GlIsSync and <= GlWaitSync or GlGetSynciv)
            {
                int group = _contexts.GetValueOrDefault(current.Context).ShareGroup;
                if (!_syncs.TryResolve(group, a.Span[0], out uint native))
                {
                    if (op == GlIsSync || (op == GlDeleteSync && a.Span[0] == 0)) return 0;
                    ClientError(current, GL_INVALID_VALUE);
                    return op == GlClientWaitSync ? GL_WAIT_FAILED : 0;
                }
                args[0] = native;
                if (op != GlGetSynciv)
                {
                    // GLuint64 is represented by two low-word slots in the
                    // generated GLES ABI. The worker reconstructs both
                    // halves as an i64 BigInt, including GL_TIMEOUT_IGNORED.
                    int result = await CallAsync(op, current, args);
                    if (result < 0)
                    {
                        ClientError(current, GL_INVALID_OPERATION);
                        return op == GlClientWaitSync ? GL_WAIT_FAILED : 0;
                    }
                    if (op == GlDeleteSync) _syncs.Remove((int)a.Span[0]);
                    return result;
                }
            }
            switch (op)
            {
                case GlGetUniformBlockIndex: // glGetUniformBlockIndex
                    return await CallAsync(op, current, args, guest.String(a.Span[1]));
                case GlGetUniformIndices: // glGetUniformIndices
                {
                    int count = (int)args[1];
                    if (count < 0) return ClientError(current, GL_INVALID_VALUE);
                    if (count == 0) return await CallAsync(op, current, args);
                    if ((long)count * 8 > MaxTransfer) return ClientError(current, GL_OUT_OF_MEMORY);
                    var names = new List<byte[]>(count);
                    long total = (long)count * 8;
                    foreach (ulong pointer in guest.PointerArray(a.Span[2], count))
                    {
                        var text = guest.String(pointer);
                        if ((total += text.Length) > MaxTransfer) return ClientError(current, GL_OUT_OF_MEMORY);
                        names.Add(text);
                    }
                    var payload = BrowserGlesWire.PackNames(names, MaxTransfer)!;
                    var output = payload.AsMemory(0, count * 4);
                    guest.Read(a.Span[3], output.Span); // preserve output on native GL error
                    int result = await CallAsync(op, current, args, payload);
                    if (result >= 0) guest.Write(a.Span[3], output.Span);
                    return result;
                }
                case GlGetActiveUniformsiv: // glGetActiveUniformsiv
                {
                    int count = (int)args[1];
                    if (count < 0) return ClientError(current, GL_INVALID_VALUE);
                    if (count == 0) return await CallAsync(op, current, args);
                    if ((long)count * 8 > MaxTransfer) return ClientError(current, GL_OUT_OF_MEMORY);
                    int bytes = count * 4;
                    var payload = new byte[bytes * 2];
                    guest.Read(a.Span[2], payload.AsSpan(0, bytes));
                    var output = payload.AsMemory(bytes);
                    guest.Read(a.Span[4], output.Span);
                    int result = await CallAsync(op, current, args, payload);
                    if (result >= 0) guest.Write(a.Span[4], output.Span);
                    return result;
                }
                case GlGetActiveUniformBlockiv: // glGetActiveUniformBlockiv
                {
                    int count = 1;
                    if (args[2] == GL_UNIFORM_BLOCK_ACTIVE_UNIFORM_INDICES)
                    {
                        var value = new byte[4];
                        Array.Clear(value);
                        args[2] = GL_UNIFORM_BLOCK_ACTIVE_UNIFORMS;
                        int queried = await CallAsync(op, current, args, value);
                        args[2] = GL_UNIFORM_BLOCK_ACTIVE_UNIFORM_INDICES;
                        if (queried < 0) return queried;
                        count = BinaryPrimitives.ReadInt32LittleEndian(value);
                        if (count == 0) return 0;
                    }
                    if (count < 0 || (long)count * 4 > MaxTransfer) return ClientError(current, GL_OUT_OF_MEMORY);
                    var payload = new byte[count * 4];
                    guest.Read(a.Span[3], payload);
                    int result = await CallAsync(op, current, args, payload);
                    if (result >= 0) guest.Write(a.Span[3], payload);
                    return result;
                }
                case GlGetAttachedShaders: // glGetAttachedShaders (also GLES2)
                case GlGetActiveUniformBlockName: // glGetActiveUniformBlockName
                case GlGetSynciv: // glGetSynciv (native token already resolved)
                {
                    int countIndex = op == GlGetAttachedShaders ? 1 : 2;
                    int count = (int)args[countIndex];
                    if (count < 0) return ClientError(current, GL_INVALID_VALUE);
                    long bytes = (long)count * (op == GlGetActiveUniformBlockName ? 1 : 4);
                    if (bytes + 4 > MaxTransfer) return ClientError(current, GL_OUT_OF_MEMORY);
                    ulong lengthAddress = a.Span[countIndex+1], outputAddress = a.Span[countIndex+2];
                    // Keep optional length and complete destination capacity
                    // in scratch storage so an invalid or short native query
                    // never clobbers the caller's unused output elements.
                    var payload = new byte[(int)bytes + 4];
                    if (lengthAddress != 0) guest.Read(lengthAddress, payload.AsSpan(0, 4));
                    var output = payload.AsMemory(4);
                    guest.Read(outputAddress, output.Span);
                    int result = await CallAsync(op, current, args, payload);
                    if (result >= 0)
                    {
                        if (lengthAddress != 0) guest.Write(lengthAddress, payload.AsSpan(0, 4));
                        guest.Write(outputAddress, output.Span);
                    }
                    return result;
                }
                default: // Float and 64-bit/indexed state queries.
                {
                    int count = op is GlGetFloatv or GlGetInteger64v ? (await StateCountAsync(current, args[0])) : 1;
                    int elementSize = op is GlGetInteger64v or GlGetInteger64i_v or GlGetBufferParameteri64v ? 8 : 4;
                    if (count < 0 || (long)count * elementSize > MaxTransfer)
                        return ClientError(current, GL_OUT_OF_MEMORY);
                    int size = count * elementSize;
                    // As in GetIntegerv, reserve enough room for extension
                    // state vectors whose cardinality is implementation-defined.
                    var payload = new byte[Math.Max(32 * 1024, size)];
                    ulong outputAddress = a.Span[op is GlGetFloatv or GlGetInteger64v ? 1 : 2];
                    var output = payload.AsMemory(0, size);
                    guest.Read(outputAddress, output.Span);
                    int result = await CallAsync(op, current, args, payload);
                    if (result >= 0) guest.Write(outputAddress, output.Span);
                    return result;
                }
            }
        }

        private async ValueTask<int> DispatchBufferMappingAsync(FiberTask task, int op, Current current, ReadOnlyMemory<ulong> a, uint[] args)
        {
            var guest = CreateGuestMemory(task);
            if (op == GlMapBufferRange)
                return await MapBufferAsync(task, guest, current, a, args);

            var (mapping, key) = await BoundBufferMappingAsync(current, args[0]);
            if (op == GlGetBufferPointerv)
            {
                var hostPointer = new byte[4];
                Array.Clear(hostPointer);
                var result = await CallAsync(op, current, args, hostPointer);
                if (result < 0) return result;
                ulong address = mapping != null && BinaryPrimitives.ReadInt32LittleEndian(hostPointer) == mapping.HostPointer
                    ? mapping.Staging.Address : 0;
                return WriteGuest(task, a.Span[2], MemoryMarshal.AsBytes(new ReadOnlySpan<ulong>(in address)))
                    ? 0 : -(int)Errno.EFAULT;
            }
            if (mapping == null)
                return await CallAsync(op, current, args);

            if (op == GlFlushMappedBufferRange)
            {
                if ((mapping.Access & MapFlushExplicit) == 0 || a.Span[1] > (ulong)mapping.Length ||
                    a.Span[2] > (ulong)mapping.Length - a.Span[1])
                    return await CallAsync(op, current, args);
                args[10] = (uint)mapping.HostPointer;
                if (await TryMappedResidentAsync(task, guest, current, op, args, mapping,
                        (int)a.Span[1], (int)a.Span[2]) is { } flushed)
                    return flushed;
                var bytes = new byte[(int)a.Span[2]];
                guest.Read(mapping.Staging.Address + (uint)a.Span[1], bytes);
                return await CallAsync(op, current, args, bytes);
            }

            try
            {
                if ((mapping.Access & (MapWrite | MapFlushExplicit)) != MapWrite)
                    return await CallAsync(op, current, args);
                args[10] = (uint)mapping.HostPointer;
                if (await TryMappedResidentAsync(task, guest, current, op, args, mapping,
                        0, mapping.Length) is { } unmapped)
                    return unmapped;
                var bytes = new byte[mapping.Length];
                guest.Read(mapping.Staging.Address, bytes);
                return await CallAsync(op, current, args, bytes);
            }
            finally { ReleaseMapping(key); }
        }

        private async ValueTask<int?> TryMappedResidentAsync(FiberTask task, GuestMemory guest, Current current,
            int op, uint[] args, BufferMapping mapping, int offset, int length)
        {
            var staging = mapping.Staging;
            // Only the staging area originally allocated for this mapping,
            // in its owning live address space, is eligible. A split/rebound
            // area or a cold source keeps the original checked copy route.
            if (length < ResidentBufferThreshold ||
                length > MaxTransfer || offset < 0 || offset > mapping.Length ||
                length > mapping.Length - offset ||
                !ReferenceEquals(staging.Process, task.Process) ||
                !ReferenceEquals(staging.Memory, task.Process.Mem) ||
                task.Process.MemoryReleased ||
                !ReferenceEquals(staging.Memory.FindVmArea(staging.Address), staging.Area) ||
                (ulong)mapping.Length > staging.Length)
                return null;

            uint prior = args[9];
            args[9] = (uint)mapping.Length;
            try
            {
                return await _transport.CallResidentAsync(op,
                    _contexts.GetValueOrDefault(current.Context).Handle,
                    _surfaces.GetValueOrDefault(current.Draw)?.BufferId ?? 0,
                    _surfaces.GetValueOrDefault(current.Read)?.BufferId ?? 0,
                    args, guest, staging.Address + (uint)offset, length);
            }
            finally { args[9] = prior; }
        }

        private async ValueTask<int> MapBufferAsync(FiberTask task, GuestMemory guest, Current current, ReadOnlyMemory<ulong> a, uint[] args)
        {
            if (a.Span[2] > MaxTransfer || a.Span[1] > int.MaxValue)
                return -(int)Errno.E2BIG;
            var binding = BufferBinding(args[0]);
            if (binding == 0)
                return await CallAsync(GlMapBufferRange, current, args);
            int group = _contexts.GetValueOrDefault(current.Context).ShareGroup;
            uint name = (uint)(await GetIntegerAsync(current, binding));
            var key = (group, name);
            int length = (int)a.Span[2];
            var staging = guest.AllocateStaging(length);
            int pointer = 0;
            bool installed = false;
            try
            {
                var contents = new byte[length];
                bool direct = false;
                if (length >= ResidentBufferThreshold && length % 4 == 0 &&
                    args[1] % 8 == 0 && args[3] == GL_MAP_READ_BIT)
                {
                    (pointer, direct) = await _transport.CallReadbackAsync(GlMapBufferRange,
                        _contexts.GetValueOrDefault(current.Context).Handle,
                        _surfaces.GetValueOrDefault(current.Draw)?.BufferId ?? 0,
                        _surfaces.GetValueOrDefault(current.Read)?.BufferId ?? 0,
                        args, contents, guest, staging.Address, staging.Area);
                }
                else
                    pointer = await CallAsync(GlMapBufferRange, current, args, contents);
                if (pointer <= 0)
                    return pointer;
                Access?.Check();
                if (!ReferenceEquals(staging.Memory, task.Process.Mem) ||
                    !ReferenceEquals(staging.Memory.FindVmArea(staging.Address), staging.Area) ||
                    staging.Area.Start != staging.Address || staging.Area.Length != staging.Length)
                    return -(int)Errno.EFAULT;
                if (!direct) guest.Write(staging.Address, contents);
                ulong address = staging.Address;
                if (!WriteGuest(task, a.Span[4], MemoryMarshal.AsBytes(new ReadOnlySpan<ulong>(in address))))
                    return -(int)Errno.EFAULT;
                ReleaseMapping(key);
                _bufferMappings.Add(key, new BufferMapping(staging, pointer, length, args[3]));
                installed = true;
                return 0;
            }
            finally
            {
                if (!installed)
                {
                    try
                    {
                        if (pointer > 0) await CallAsync(GlUnmapBuffer, current, args);
                    }
                    finally { staging.Release(); }
                }
            }
        }

        private async ValueTask<(BufferMapping? Mapping, (int Group, uint Name) Key)> BoundBufferMappingAsync(
            Current current, uint target)
        {
            uint binding = BufferBinding(target);
            if (_bufferMappings.Count == 0 || binding == 0)
                return default;
            var key = (_contexts.GetValueOrDefault(current.Context).ShareGroup, (uint)await GetIntegerAsync(current, binding));
            if (!_bufferMappings.TryGetValue(key, out var mapping))
                return (null, key);
            return (await GetBufferPointerAsync(current, target)) == mapping.HostPointer ? (mapping, key) : (null, key);
        }

        private async ValueTask<int> GetBufferPointerAsync(Current current, uint target)
        {
            var args = new uint[GeneratedGlesAbi.ArgumentWords];
            var value = new byte[4];
            Array.Clear(args);
            args[0] = target;
            args[1] = GL_BUFFER_MAP_POINTER;
            Array.Clear(value);
            return (await CallAsync(GlGetBufferPointerv, current, args, value)) == 0 ? BinaryPrimitives.ReadInt32LittleEndian(value) : 0;
        }

        private static uint BufferBinding(uint target) => target switch
        {
            GL_ARRAY_BUFFER => GL_ARRAY_BUFFER_BINDING,
            GL_ELEMENT_ARRAY_BUFFER => GL_ELEMENT_ARRAY_BUFFER_BINDING,
            GL_PIXEL_PACK_BUFFER => GL_PIXEL_PACK_BUFFER_BINDING,
            GL_PIXEL_UNPACK_BUFFER => GL_PIXEL_UNPACK_BUFFER_BINDING,
            GL_COPY_READ_BUFFER or GL_COPY_WRITE_BUFFER => target, // GL_COPY_READ_BUFFER and GL_COPY_WRITE_BUFFER
            GL_UNIFORM_BUFFER => GL_UNIFORM_BUFFER_BINDING,
            GL_TRANSFORM_FEEDBACK_BUFFER => GL_TRANSFORM_FEEDBACK_BUFFER_BINDING,
            _ => 0,
        };

        private void ReleaseMapping((int Group, uint Name) key)
        {
            if (_bufferMappings.Remove(key, out var mapping))
                mapping.Staging.Release();
        }

        private static int UniformComponents(int op) => op switch
        {
            GlUniform1fv or GlUniform1iv or GlUniform1uiv => 1,
            GlUniform2fv or GlUniform2iv or GlUniform2uiv => 2,
            GlUniform3fv or GlUniform3iv or GlUniform3uiv => 3,
            GlUniform4fv or GlUniform4iv or GlUniformMatrix2fv or GlUniform4uiv => 4,
            GlUniformMatrix2x3fv or GlUniformMatrix3x2fv => 6,
            GlUniformMatrix2x4fv or GlUniformMatrix4x2fv => 8,
            GlUniformMatrix3fv => 9,
            GlUniformMatrix3x4fv or GlUniformMatrix4x3fv => 12,
            GlUniformMatrix4fv => 16,
            _ => 0,
        };

        private async ValueTask<long> PixelBytesAsync(Current current, int width, int height, uint format, uint type, bool es3,
            bool pack = false, int depth = 1, bool volume = false)
        {
            if (width <= 0 || height <= 0 || depth <= 0)
                return 0;
            var components = format switch
            {
                GL_DEPTH_COMPONENT or GL_RED or GL_ALPHA or GL_LUMINANCE or GL_RED_INTEGER or GL_DEPTH_STENCIL => 1,
                GL_RG or GL_LUMINANCE_ALPHA or GL_RG_INTEGER => 2,
                GL_RGB or GL_RGB_INTEGER => 3,
                GL_RGBA or GL_BGRA_EXT or GL_RGBA_INTEGER => 4,
                _ => 0,
            };
            var bytes = type switch
            {
                GL_BYTE or GL_UNSIGNED_BYTE => components,
                GL_SHORT or GL_UNSIGNED_SHORT or GL_HALF_FLOAT or GL_HALF_FLOAT_OES => 2 * components,
                GL_INT or GL_UNSIGNED_INT or GL_FLOAT => 4 * components,
                GL_UNSIGNED_SHORT_5_6_5 or GL_UNSIGNED_SHORT_4_4_4_4 or GL_UNSIGNED_SHORT_5_5_5_1 => components == 0 ? 0 : 2,
                GL_UNSIGNED_INT_24_8 or GL_UNSIGNED_INT_2_10_10_10_REV or GL_UNSIGNED_INT_10F_11F_11F_REV or GL_UNSIGNED_INT_5_9_9_9_REV => components == 0 ? 0 : 4,
                GL_FLOAT_32_UNSIGNED_INT_24_8_REV => components == 0 ? 0 : 8,
                _ => 0,
            };
            if (bytes == 0 || width > 8192 || height > 8192)
                return -1;
            var alignment = await GetIntegerAsync(current, pack ? (uint)GL_PACK_ALIGNMENT : (uint)GL_UNPACK_ALIGNMENT);
            if (alignment is not (1 or 2 or 4 or 8))
                alignment = 4;
            // These unpack queries are core in GLES3. Issuing them in GLES2 would
            // leak GL_INVALID_ENUM into the application's next glGetError.
            var rowLength = es3 ? (await GetIntegerAsync(current, pack ? (uint)GL_PACK_ROW_LENGTH : (uint)GL_UNPACK_ROW_LENGTH)) : 0;
            var skipRows = es3 ? (await GetIntegerAsync(current, pack ? (uint)GL_PACK_SKIP_ROWS : (uint)GL_UNPACK_SKIP_ROWS)) : 0;
            var skipPixels = es3 ? (await GetIntegerAsync(current, pack ? (uint)GL_PACK_SKIP_PIXELS : (uint)GL_UNPACK_SKIP_PIXELS)) : 0;
            int imageHeight = volume ? (await GetIntegerAsync(current, GL_UNPACK_IMAGE_HEIGHT)) : 0;
            int skipImages = volume ? (await GetIntegerAsync(current, GL_UNPACK_SKIP_IMAGES)) : 0;
            return BrowserGlesWire.PixelBytes(width, height, depth, bytes, alignment,
                rowLength, skipRows, skipPixels, imageHeight, skipImages);
        }

        private async ValueTask<int> StateCountAsync(Current current, uint pname) => pname switch
        {
            GL_ALIASED_POINT_SIZE_RANGE or GL_ALIASED_LINE_WIDTH_RANGE or GL_DEPTH_RANGE or GL_MAX_VIEWPORT_DIMS => 2,
            GL_SCISSOR_BOX or GL_VIEWPORT or GL_COLOR_CLEAR_VALUE or GL_COLOR_WRITEMASK or GL_BLEND_COLOR => 4,
            GL_COMPRESSED_TEXTURE_FORMATS => Math.Max(0, (await GetIntegerAsync(current, GL_NUM_COMPRESSED_TEXTURE_FORMATS))),
            GL_SHADER_BINARY_FORMATS => Math.Max(0, (await GetIntegerAsync(current, GL_NUM_SHADER_BINARY_FORMATS))),
            GL_PROGRAM_BINARY_FORMATS => Math.Max(0, (await GetIntegerAsync(current, GL_NUM_PROGRAM_BINARY_FORMATS))),
            _ => 1,
        };

        private async ValueTask<int> GetIntegerAsync(Current current, uint name)
        {
            var args = new uint[GeneratedGlesAbi.ArgumentWords];
            var value = new byte[4];
            Array.Clear(args);
            args[0] = name;
            Array.Clear(value);
            return (await CallAsync(GlGetIntegerv, current, args, value)) == 0 ? BinaryPrimitives.ReadInt32LittleEndian(value) : 0;
        }

        private byte[]? ReadString(FiberTask task, ulong address, int limit)
        {
            using var result = new MemoryStream();
            Span<byte> chunk = stackalloc byte[256];
            while (address != 0 && result.Length < limit)
            {
                var count = Math.Min(chunk.Length, Math.Min(limit - (int)result.Length, 4096 - (int)(address & 4095)));
                var bytes = chunk[..count];
                if (!ReadGuest(task, address, bytes))
                    return null;
                var end = bytes.IndexOf((byte)0);
                if (end >= 0)
                {
                    result.Write(bytes[..(end + 1)]);
                    return result.ToArray();
                }
                result.Write(bytes);
                address += (uint)count;
            }
            return null;
        }

        private byte[]? GatherShader(FiberTask task, ulong count, ulong strings, ulong lengths)
        {
            if (count is 0 or > 64)
                return null;
            Span<ulong> addresses = stackalloc ulong[(int)count];
            Span<int> sizes = stackalloc int[(int)count];
            if (!ReadGuest(task, strings, MemoryMarshal.AsBytes(addresses)))
                return null;
            sizes.Fill(-1);
            if (lengths != 0 && !ReadGuest(task, lengths, MemoryMarshal.AsBytes(sizes)))
                return null;
            using var result = new MemoryStream();
            for (int i = 0; i < addresses.Length; ++i)
            {
                if (sizes[i] < 0)
                {
                    var text = ReadString(task, addresses[i], 1024 * 1024 - (int)result.Length);
                    if (text == null) return null;
                    result.Write(text.AsSpan(0, text.Length - 1));
                }
                else
                {
                    if (result.Length + sizes[i] > 1024 * 1024) return null;
                    var bytes = new byte[sizes[i]];
                    if (!ReadGuest(task, addresses[i], bytes)) return null;
                    result.Write(bytes);
                }
            }
            return result.ToArray();
        }

        private async ValueTask<int> SubmitFenceAsync(FiberTask task, int op, Current current)
        {
            int context = _contexts.GetValueOrDefault(current.Context).Handle;
            int draw = _surfaces.GetValueOrDefault(current.Draw)?.BufferId ?? 0;
            int read = _surfaces.GetValueOrDefault(current.Read)?.BufferId ?? 0;
            _pendingFence = await BrowserGpuCompletion.SubmitAsync(task, _transport, Access!.Value, op, context, draw, read);
            return _pendingFence != null ? 0 : -EGL_BAD_ACCESS;
        }

        private ValueTask<int> CallAsync(int op, Current current, uint[] args, byte[]? payload = null) =>
            _transport.CallAsync(op, _contexts.GetValueOrDefault(current.Context).Handle,
                _surfaces.GetValueOrDefault(current.Draw)?.BufferId ?? 0,
                _surfaces.GetValueOrDefault(current.Read)?.BufferId ?? 0, args, payload);

        internal async ValueTask DisposeAsync()
        {
            _generatedStrings.Dispose();
            var args = new uint[GeneratedGlesAbi.ArgumentWords];
            try
            {
                await CallAsync(PgOp.PG_MAKE_CURRENT, default, args);
                foreach (var image in _images.Values)
                {
                    args[0] = (uint)image.Handle;
                    await CallAsync(PgOp.PG_DESTROY_IMAGE, default, args);
                }
                foreach (var context in _contexts.Values)
                {
                    args[0] = (uint)context.Handle;
                    await CallAsync(PgOp.PG_DESTROY_CONTEXT, default, args);
                }
            }
            finally
            {
                foreach (var image in _images.Values) image.File.Close();
                _images.Clear();
                try
                {
                    foreach (var surface in _surfaces.Values) await surface.ReleaseAsync(_transport);
                }
                finally
                {
                    _surfaces.Clear();
                    _contexts.Clear();
                    _bindings.Clear();
                    foreach (var mapping in _bufferMappings.Values) mapping.Staging.Release();
                    _bufferMappings.Clear();
                    _syncs.Clear();
                }
            }
        }

    }
}
