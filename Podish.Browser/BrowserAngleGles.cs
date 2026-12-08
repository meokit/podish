using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.VFS;
using Podish.Core.Graphics;

namespace Podish.Browser;

[SupportedOSPlatform("browser")]
internal static partial class BrowserAngleGles
{
    internal static void Register(KernelRuntime runtime)
    {
        // Explicit opt-in in the guest: the existing Android HAL is not replaced.
        var split = runtime.Syscalls.PathWalk(Podish.Core.Graphics.GeneratedGlesLibraries.Aarch64VendorPath, followLink: false);
        Podish.Core.Graphics.GeneratedGlesLibraries.MountAarch64(runtime.Syscalls,
            exposeVendorDependency: split.Dentry?.Inode?.Type == InodeType.File);
        runtime.Syscalls.RegisterVirtualCharacterDevice("podish-gles", sb => new GlesInode(sb));
    }

    private sealed class GlesInode : Inode, IAsyncIoctl
    {
        internal GlesInode(SuperBlock superBlock)
        {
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
            file.PrivateData = new Session();
        }

        public override void Release(LinuxFile file)
        {
            if (file.PrivateData is Session session)
                session.Dispose();
            base.Release(file);
        }

        ValueTask<int> IAsyncIoctl.IoctlAsync(LinuxFile file, FiberTask task, uint request, ulong address)
        {
            if (request != GeneratedGlesAbi.Ioctl64 || file.PrivateData is not Session session)
                return ValueTask.FromResult(-(int)Errno.ENOTTY);
            Span<ulong> wire = stackalloc ulong[12];
            if (address == 0 || !task.CPU.CopyFromUser(address, MemoryMarshal.AsBytes(wire)))
                return ValueTask.FromResult(-(int)Errno.EFAULT);
            if (wire[0] == 108 && session.TryStartFinish(task, out int context, out var fence))
            {
                if (fence != null) return FinishAsync(task, session, context, fence, address);
                // A failed queue submission is a GL error, not successful
                // retirement and not a blocking Atomics.wait fallback.
                session.FinishFailed(context);
                ulong result = 0;
                return ValueTask.FromResult(task.CPU.CopyToUser(address + 8,
                    MemoryMarshal.AsBytes(new ReadOnlySpan<ulong>(in result))) ? 0 : -(int)Errno.EFAULT);
            }
            return ValueTask.FromResult(DispatchIoctl(session, task, wire, address));
        }

        private static async ValueTask<int> FinishAsync(FiberTask task, Session session, int context,
            VirtualGpuFence fence, ulong address)
        {
            if (!await fence.WaitForRetirementAsync(task)) return -(int)Errno.EINTR;
            if (fence.Failed) session.FinishFailed(context);
            ulong result = 0;
            return task.CPU.CopyToUser(address + 8, MemoryMarshal.AsBytes(new ReadOnlySpan<ulong>(in result)))
                ? 0 : -(int)Errno.EFAULT;
        }

        public override int Ioctl(LinuxFile file, FiberTask task, uint request, ulong address)
        {
            if (request != Podish.Core.Graphics.GeneratedGlesAbi.Ioctl64 || file.PrivateData is not Session session)
                return -(int)Errno.ENOTTY;
            Span<ulong> wire = stackalloc ulong[12];
            if (address == 0 || !task.CPU.CopyFromUser(address, MemoryMarshal.AsBytes(wire)))
                return -(int)Errno.EFAULT;
            return DispatchIoctl(session, task, wire, address);
        }

        private static int DispatchIoctl(Session session, FiberTask task, Span<ulong> wire, ulong address)
        {
            int op = (int)wire[0];
            bool returnsFence = session.ReturnsFence(op, (int)wire[1]);
            int result = session.Dispatch(task, op, wire[1..]);
            wire[1] = unchecked((ulong)(long)result);
            if (task.CPU.CopyToUser(address + 8, MemoryMarshal.AsBytes(wire.Slice(1, 1)))) return 0;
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

        internal void Release()
        {
            if (BufferFile != null)
                BufferFile.Close();
            else if (BufferId > 0)
                BrowserAngleWebGpuProbe.ReleaseInternalBuffer(BufferId);
        }
    }

    private readonly record struct Current(int Context, int Draw, int Read);
    private readonly record struct Context(int Handle, int Version, int ShareGroup);
    private sealed record BufferMapping(GuestMemory.Staging Staging, int HostPointer, int Length, uint Access);
    private readonly record struct ClientAttribute(uint Size, uint Type, uint Normalized, uint Stride, ulong Address, int ElementBytes);

    private readonly record struct ImportedImage(int Handle, LinuxFile File);

    private sealed class Session
    {
        private const int MaxTransfer = 16 * 1024 * 1024;
        // Match the Native transfer budget only for CPU-source 2D textures:
        // tightly packed 4096x4096 RGBA8 needs exactly 64 MiB.
        private const int MaxTextureUpload = GuestMemory.MaxTransfer;
        private const uint MapRead = 1, MapWrite = 2, MapFlushExplicit = 0x10;
        private int _nextId = 1;
        private readonly Dictionary<int, Context> _contexts = [];
        private readonly Dictionary<int, Surface> _surfaces = [];
        private readonly Dictionary<int, ImportedImage> _images = [];
        private readonly Podish.Core.Graphics.GuestGraphicsStringCache _generatedStrings = new();
        private Process? _owner;
        private bool _asyncFences;
        internal bool ReturnsFence(int op, int surface) =>
            _asyncFences && (op == GeneratedGlesAbi.CreateGpuFence ||
                op == 21 && _surfaces.GetValueOrDefault(surface)?.IsWindow == true);
        private readonly Dictionary<FiberTask, Current> _bindings = [];
        private readonly Dictionary<(int Group, uint Name), BufferMapping> _bufferMappings = [];
        private readonly HashSet<int> _finishErrors = [];
        private readonly BrowserGlesWire.SyncTokens _syncs = new();
        private const uint ClientArrayTag = 0x504f4443;
        private const int ClientIndexRange = 1000;
        private readonly Dictionary<int, Dictionary<uint, ClientAttribute>> _clientAttributes = [];
        private readonly Dictionary<int, int> _clientErrors = [];
        private readonly Dictionary<int, uint> _maxVertexAttributes = [];


        internal bool TryStartFinish(FiberTask task, out int context, out VirtualGpuFence? fence)
        {
            var current = _bindings.GetValueOrDefault(task);
            context = current.Context;
            fence = null;
            if (!ReferenceEquals(_owner, task.Process) || !_contexts.TryGetValue(context, out var native)) return false;
            fence = BrowserGpuCompletion.SubmitFinish(task, native.Handle,
                _surfaces.GetValueOrDefault(current.Draw)?.BufferId ?? 0,
                _surfaces.GetValueOrDefault(current.Read)?.BufferId ?? 0);
            return true;
        }

        internal void FinishFailed(int context)
        {
            if (_contexts.ContainsKey(context)) _finishErrors.Add(context);
        }


        internal int Dispatch(FiberTask task, int op, ReadOnlySpan<ulong> a)
        {
            _owner ??= task.Process;
            if (!ReferenceEquals(_owner, task.Process)) return -(int)Errno.EPERM;
            Span<uint> args = stackalloc uint[11];
            for (int i = 0; i < args.Length; ++i)
                args[i] = (uint)a[i];
            int first = (int)args[0], second = (int)args[1], third = (int)args[2];
            var binding = _bindings.GetValueOrDefault(task);
            switch (op)
            {
                case Podish.Core.Graphics.GeneratedGlesAbi.StringAddress:
                case Podish.Core.Graphics.GeneratedGlesAbi.StringIndexAddress:
                    return GeneratedString(task, op, binding, a, args);
                case 1:
                    Span<int> renderable = [0x0044]; // EGL_OPENGL_ES2_BIT | EGL_OPENGL_ES3_BIT
                    if (first != 2 || !task.CPU.CopyToUser(a[1], MemoryMarshal.AsBytes(renderable)))
                        return -(int)Errno.EINVAL;
                    if (a[6] == GeneratedGlesAbi.AsyncFenceAbi && a[4] != 0)
                    {
                        Span<int> caps = [8]; // PG_PRESENT_ANDROID_FENCE, managed buffer profile
                        if (!task.CPU.CopyToUser(a[4], MemoryMarshal.AsBytes(caps))) return -(int)Errno.EFAULT;
                        _asyncFences = true;
                    }
                    return 2;
                case 2:
                    if (first != 0 && !_contexts.TryGetValue(first, out _))
                        return -0x3006;
                    if (third is not (0 or 2 or 3))
                        return -0x3009;
                    var shareContext = _contexts.GetValueOrDefault(first);
                    args[0] = (uint)shareContext.Handle;
                    var context = Call(op, default, args);
                    if (context <= 0)
                        return -0x3009;
                    var contextId = _nextId++;
                    _contexts.Add(contextId, new Context(context, third == 0 ? 2 : third,
                        first == 0 ? contextId : shareContext.ShareGroup));
                    return contextId;
                case 3:
                    if (!_contexts.Remove(first, out var deletedContext))
                        return -0x3006;
                    _finishErrors.Remove(first);
                    _clientAttributes.Remove(first);
                    _clientErrors.Remove(first);
                    _maxVertexAttributes.Remove(first);
                    args[0] = (uint)deletedContext.Handle;
                    var destroyResult = Call(op, default, args);
                    if (!_contexts.Values.Any(c => c.ShareGroup == deletedContext.ShareGroup))
                    {
                        _syncs.ReleaseGroup(deletedContext.ShareGroup);
                        foreach (var key in _bufferMappings.Keys.Where(key => key.Group == deletedContext.ShareGroup).ToArray())
                            ReleaseMapping(key);
                    }
                    return destroyResult;
                case 4:
                case 18:
                    if (first <= 0 || second <= 0)
                        return -0x300c;
                    var buffer = op == 4 ? BrowserAngleWebGpuProbe.CreateInternalBuffer(first, second) : 0;
                    if (op == 4 && buffer <= 0)
                        return -0x3003;
                    var surfaceId = _nextId++;
                    _surfaces.Add(surfaceId, new Surface(buffer, op == 18));
                    return surfaceId;
                case 5:
                    if (!_surfaces.Remove(first, out var deleted))
                        return -0x300d;
                    deleted.Release();
                    return 0;
                case 6:
                case 10:
                    if (op == 10)
                        first = second = third = 0;
                    if ((first != 0 && !_contexts.ContainsKey(first)) ||
                        (second != 0 && !_surfaces.ContainsKey(second)) ||
                        (third != 0 && !_surfaces.ContainsKey(third)))
                        return -0x3009;
                    var updated = new Current(first, second, third);
                    var result = Call(6, updated, args);
                    if (result == 0)
                        _bindings[task] = updated;
                    return result;
                case 11:
                case 21:
                    if (first != binding.Draw)
                        return -0x300d;
                    if (op == 21 && _asyncFences && _surfaces.GetValueOrDefault(first)?.IsWindow == true)
                        return SubmitFence(task, 21, binding);
                    return Call(21, binding, args);
                case GeneratedGlesAbi.CreateGpuFence when _asyncFences:
                    return SubmitFence(task, 24, binding);
                case GeneratedGlesAbi.ValidateGpuFence when _asyncFences:
                    return a[0] <= uint.MaxValue && VirtualGpuSyncFile.IsFenceFd(task, first) ? 1 : -0x300c;
                case 19:
                    var file = task.Process.Syscalls.GetFD(second, task);
                    buffer = BrowserAngleWebGpuProbe.GetBufferId(file);
                    if (buffer == 0 || !_surfaces.TryGetValue(first, out var window) || !window.IsWindow)
                        return -0x300d;
                    if (ReferenceEquals(window.BufferFile, file))
                        return 0;
                    file!.Get();
                    window.BufferFile?.Close();
                    window.BufferFile = file;
                    window.BufferId = buffer;
                    return 0;
                case 20:
                    var imageFile = task.Process.Syscalls.GetFD(first, task);
                    buffer = BrowserAngleWebGpuProbe.GetBufferId(imageFile);
                    if (buffer == 0)
                        return -0x300c;
                    args[0] = (uint)buffer;
                    var image = Call(op, default, args);
                    if (image <= 0)
                        return -0x300c;
                    imageFile!.Get();
                    var imageId = _nextId++;
                    _images.Add(imageId, new ImportedImage(image, imageFile));
                    return imageId;
                case 14:
                    if (!_images.Remove(first, out var imported))
                        return -0x300c;
                    args[0] = (uint)imported.Handle;
                    result = Call(op, default, args);
                    imported.File.Close();
                    return result;
                case 15:
                case 16:
                    if (!_images.TryGetValue(second, out imported))
                        return -0x300c;
                    args[1] = (uint)imported.Handle;
                    return Call(op, binding, args);
                case 124 when _clientErrors.Remove(binding.Context, out var clientError):
                    return clientError;
                case 124 when _finishErrors.Remove(binding.Context):
                    return 0x0502; // GL_INVALID_OPERATION
                default:
                    if (op is < 64 or > 309)
                        return -(int)Errno.ENOTTY;
                    return DispatchGl(task, op, binding, a, args);
            }
        }

        private int ClientError(Current current, int error)
        {
            _clientErrors.TryAdd(current.Context, error);
            return 0;
        }

        private int SetClientAttribute(Current current, ReadOnlySpan<ulong> a, Span<uint> args)
        {
            uint index = args[0], size = args[1], type = args[2], stride = args[4];
            int element = type switch
            {
                0x1400 or 0x1401 => 1,
                0x1402 or 0x1403 => 2,
                0x1406 or 0x140c => 4,
                _ => 0
            };
            if (!_maxVertexAttributes.TryGetValue(current.Context, out uint max))
            {
                int actual = GetInteger(current, 0x8869); // GL_MAX_VERTEX_ATTRIBS
                if (actual <= 0) return ClientError(current, 0x0502);
                _maxVertexAttributes.Add(current.Context, max = (uint)actual);
            }
            if (index >= max || size is < 1 or > 4 || (int)stride < 0)
                return ClientError(current, 0x0501);
            if (element == 0) return ClientError(current, 0x0500);
            // One worker call checks the actual buffer binding and either
            // registers a null native pointer or forwards a real VBO offset.
            args[9] = a[5] > uint.MaxValue ? 1u : 0u;
            args[10] = ClientArrayTag;
            int result = Call(204, current, args);
            if (result < 0) return ClientError(current, result == -(int)Errno.ENOMEM ? 0x0505 : 0x0502);
            if (result == 1)
            {
                if (!_clientAttributes.TryGetValue(current.Context, out var attributes))
                    _clientAttributes.Add(current.Context, attributes = []);
                attributes[index] = new ClientAttribute(size, type, args[3] & 255, stride, a[5], checked((int)size * element));
            }
            else
                _clientAttributes.GetValueOrDefault(current.Context)?.Remove(index);
            return 0;
        }

        private int DrawClientArrays(FiberTask task, int op, Current current, ReadOnlySpan<ulong> a, Span<uint> args)
        {
            int count = (int)args[op == 104 ? 2 : 1];
            if (count < 0 || (op == 104 && (int)args[1] < 0))
                return ClientError(current, 0x0501);
            var active = new List<(uint Index, ClientAttribute Layout)>();
            Span<uint> query = stackalloc uint[11];
            Span<byte> value = stackalloc byte[4];
            if (count > 0 && _clientAttributes.TryGetValue(current.Context, out var attributes))
            {
                foreach (var (index, layout) in attributes)
                {
                    query.Clear(); value.Clear();
                    query[0] = index; query[1] = 0x8622; // GL_VERTEX_ATTRIB_ARRAY_ENABLED
                    if (Call(142, current, query, value) != 0)
                        return ClientError(current, 0x0502);
                    if (BinaryPrimitives.ReadInt32LittleEndian(value) != 0)
                        active.Add((index, layout));
                }
            }
            bool unbuffered = op == 105 && GetInteger(current, 0x8895) == 0;
            if (active.Count == 0 && !unbuffered)
            {
                if (op == 105 && a[3] > uint.MaxValue) return ClientError(current, 0x0501);
                return Call(op, current, args);
            }
            // Size the client copies from the actual indexed range, never
            // from vertex count assumptions or guest addresses in Wasm.
            long maximum = op == 104 ? (long)args[1] + count - 1 : -1;
            byte[] indices = [];
            if (op == 105 && count > 0)
            {
                int element = args[2] switch { 0x1401 => 1, 0x1403 => 2, 0x1405 => 4, _ => 0 };
                if (element == 0) return ClientError(current, 0x0500);
                long length = (long)count * element;
                if (length > MaxTransfer) return ClientError(current, 0x0505);
                if (unbuffered)
                {
                    indices = new byte[(int)length];
                    if (a[3] == 0 || !task.CPU.CopyFromUser(a[3], indices))
                        return ClientError(current, 0x0502);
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
                    if (a[3] > uint.MaxValue) return ClientError(current, 0x0501);
                    query.Clear(); value.Clear();
                    query[0] = args[2]; query[1] = args[3]; query[2] = (uint)count;
                    if (Call(ClientIndexRange, current, query, value) != 0)
                        return ClientError(current, 0x0502);
                    maximum = BinaryPrimitives.ReadUInt32LittleEndian(value);
                }
            }
            if (unbuffered) args[3] = 0; // even zero-count draws never forward a guest pointer
            if (maximum > int.MaxValue) return ClientError(current, 0x0501);
            int header = 8 + 24 * active.Count;
            long total = (long)header + indices.Length;
            var lengths = new int[active.Count];
            for (int i = 0; i < active.Count; i++)
            {
                var layout = active[i].Layout;
                long bytes = maximum * (layout.Stride == 0 ? layout.ElementBytes : layout.Stride) + layout.ElementBytes;
                if (bytes <= 0 || (total += bytes) > MaxTransfer)
                    return ClientError(current, 0x0505);
                lengths[i] = (int)bytes;
            }
            if (total > MaxTransfer) return ClientError(current, 0x0505);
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
                if (layout.Address == 0 || !task.CPU.CopyFromUser(layout.Address, payload.AsSpan(cursor, lengths[i])))
                    return ClientError(current, 0x0502);
                cursor += lengths[i];
            }
            indices.CopyTo(payload.AsSpan(cursor));
            args[10] = ClientArrayTag;
            int result = Call(op, current, args, payload);
            return result < 0 ? ClientError(current, result == -(int)Errno.ENOMEM ? 0x0505 : 0x0502) : 0;
        }

        private int GeneratedString(FiberTask task, int op, Current current, ReadOnlySpan<ulong> a, Span<uint> args)
        {
            bool indexed = op == Podish.Core.Graphics.GeneratedGlesAbi.StringIndexAddress;
            if (!_contexts.TryGetValue(current.Context, out var context) ||
                (indexed && context.Version < 3))
                return -(int)Errno.EINVAL;
            uint name = args[0], index = indexed ? args[1] : 0;
            if (!_generatedStrings.TryGet(task, (uint)current.Context, name, index, indexed, out ulong address))
            {
                int capacity = indexed ? 256 : name == 0x1f03 ? 64 * 1024 : 1024;
                byte[] text = new byte[capacity];
                Span<uint> query = stackalloc uint[11];
                query.Clear();
                query[0] = name;
                query[1] = index;
                int result = Call(indexed ? 266 : 135, current, query, text);
                if (result != 0) return result;
                address = _generatedStrings.Store(task, (uint)current.Context, name, index, indexed, text);
                if (address == 0) return -(int)Errno.ENOMEM;
            }
            return task.CPU.CopyToUser(a[2], MemoryMarshal.AsBytes(new ReadOnlySpan<ulong>(in address)))
                ? 0 : -(int)Errno.EFAULT;
        }

        private int DispatchGl(FiberTask task, int op, Current current, ReadOnlySpan<ulong> a, Span<uint> args)
        {
            // These internal tags are never forwarded from the guest wire.
            if (op is 104 or 105 or 204 or 207) args[10] = 0;
            if (_contexts.GetValueOrDefault(current.Context).Version == 2)
            {
                if (op == 204)
                    return SetClientAttribute(current, a, args);
                if (op is 104 or 105)
                    return DrawClientArrays(task, op, current, a, args);
                if (op == 207) // glDrawRangeElements(mode, start, end, count, type, indices)
                {
                    if (args[2] < args[1]) return ClientError(current, 0x0501); // GL_INVALID_VALUE
                    Span<ulong> drawArgs = [a[0], a[3], a[4], a[5], 0, 0, 0, 0, 0, 0, 0];
                    Span<uint> drawWords = [args[0], args[3], args[4], args[5], 0, 0, 0, 0, 0, 0, 0];
                    return DrawClientArrays(task, 105, current, drawArgs, drawWords);
                }
                if (op == 143 && _clientAttributes.GetValueOrDefault(current.Context)?.TryGetValue(args[0], out var saved) == true)
                {
                    if (args[1] != 0x8645) return ClientError(current, 0x0500); // GL_VERTEX_ATTRIB_ARRAY_POINTER
                    ulong pointer = saved.Address;
                    return task.CPU.CopyToUser(a[2], MemoryMarshal.AsBytes(new ReadOnlySpan<ulong>(in pointer)))
                        ? 0 : -(int)Errno.EFAULT;
                }
            }
            if (op is 220 or 221 or 232 or 233)
            {
                try { return DispatchBufferMapping(task, op, current, a, args); }
                catch (GuestTransferException ex) { return -(int)ex.Errno; }
            }

            if (op is >= 268 and <= 272 or >= 276 and <= 280 or 282 or 120 or 125 or 238 or 281 or 283 or 284)
            {
                try { return DispatchEs3Query(task, op, current, a, args); }
                catch (GuestTransferException ex) { return -(int)ex.Errno; }
            }

            ulong source = 0, destination = 0, lengthDestination = 0;
            long size = 0;
            byte[]? payload = null;
            switch (op)
            {
                case 162: // glShaderSource
                    payload = GatherShader(task, a[1], a[2], a[3]);
                    if (payload == null)
                        return -(int)Errno.EFAULT;
                    break;
                case 121: // glGetAttribLocation
                case 140: // glGetUniformLocation
                    payload = ReadString(task, a[1], 4096);
                    if (payload == null)
                        return -(int)Errno.EFAULT;
                    break;
                case 66: // glBindAttribLocation
                    payload = ReadString(task, a[2], 4096);
                    if (payload == null)
                        return -(int)Errno.EFAULT;
                    break;
                case 76: // glBufferData
                    source = a[2];
                    size = source == 0 ? 0 : args[1];
                    break;
                case 77: // glBufferSubData
                    source = a[3];
                    size = args[2];
                    break;
                case 92: case 93: case 95: case 97: case 214: case 235: case 286: // glDelete*
                    if ((int)args[0] < 0) return ClientError(current, 0x0501);
                    source = a[1];
                    size = (long)args[0] * 4;
                    break;
                case 113: case 115: case 116: case 117: case 213: case 236: case 285: // glGen*
                    if ((int)args[0] < 0) return ClientError(current, 0x0501);
                    destination = a[1];
                    size = (long)args[0] * 4;
                    break;
                case 142: // glGetVertexAttribiv
                    destination = a[2];
                    size = args[1] == 0x8626 ? 16 : 4;
                    break;
                case 128: case 131: // glGetProgramiv, glGetShaderiv
                    destination = a[2];
                    size = 4;
                    break;
                case 133: // glGetShaderPrecisionFormat
                    destination = a[2];
                    size = 12;
                    break;
                case 309: // glGetInternalformativ
                    destination = a[4];
                    size = (long)args[3] * 4;
                    break;
                case 127: // glGetIntegerv
                    destination = a[1];
                    size = (long)StateCount(current, args[0]) * 4;
                    if (size > MaxTransfer) return ClientError(current, 0x0505);
                    // ANGLE may return a variable-sized state array. Reserve enough
                    // Wasm storage even when the transport has no size rule for it.
                    payload = new byte[Math.Max(16 * 1024, (int)size)];
                    break;
                case 129: case 132: // glGetProgramInfoLog, glGetShaderInfoLog
                    destination = a[3];
                    lengthDestination = a[2];
                    size = (long)args[1] + 4;
                    break;
                case 118: case 119: // glGetActiveAttrib, glGetActiveUniform
                    size = (long)args[2] + 12;
                    break;
                case 135: // glGetString
                    destination = a[1];
                    size = args[2];
                    break;
                case 266: // glGetStringi
                    destination = a[2];
                    size = args[3];
                    break;
                case 204: // glVertexAttribPointer supports buffer offsets.
                    if (a[5] > uint.MaxValue)
                        return -(int)Errno.EINVAL;
                    break;
                case 245: // glVertexAttribIPointer
                    if (a[4] > uint.MaxValue)
                        return -(int)Errno.EINVAL;
                    break;
                case 105: case 275: // glDrawElements, glDrawElementsInstanced
                    if (a[3] > uint.MaxValue)
                        return -(int)Errno.EINVAL;
                    break;
                case 207: // glDrawRangeElements
                    if (a[5] > uint.MaxValue)
                        return -(int)Errno.EINVAL;
                    break;
                case 241: // glBindBufferRange
                    if (a[3] > int.MaxValue || a[4] > int.MaxValue)
                        return ClientError(current, 0x0501);
                    break;
                case 267: // glCopyBufferSubData
                    if (a[2] > int.MaxValue || a[3] > int.MaxValue || a[4] > int.MaxValue)
                        return ClientError(current, 0x0501);
                    break;
                case 222: // glDrawBuffers
                    if ((int)args[0] < 0) return ClientError(current, 0x0501);
                    source = a[1];
                    size = (long)args[0] * 4;
                    break;
                case 305: case 306: // glInvalidate*Framebuffer
                    if ((int)args[1] < 0) return ClientError(current, 0x0501);
                    source = a[2];
                    size = (long)args[1] * 4;
                    break;
                case 262: case 263: case 264: // glClearBuffer* (fi is scalar)
                    source = a[2];
                    size = args[0] == 0x1800 ? 16 : 4; // GL_COLOR vs depth/stencil
                    break;
                case 208: case 209: // glTexImage3D, glTexSubImage3D
                    // TextureWgpu's pinned upload path ignores unpackBuffer.
                    // Unlike an actual staged CPU payload, a PBO offset would
                    // be interpreted as a native pointer here.
                    if (GetInteger(current, 0x88ef) != 0) // GL_PIXEL_UNPACK_BUFFER_BINDING
                        return ClientError(current, 0x0502);
                    int volumeArg = op == 208 ? 3 : 5;
                    int width = (int)args[volumeArg], height = (int)args[volumeArg+1],
                        depth = (int)args[volumeArg+2];
                    if (width < 0 || height < 0 || depth < 0)
                        return ClientError(current, 0x0501);
                    source = a[op == 208 ? 9 : 10];
                    if (source != 0)
                        size = PixelBytes(current, width, height, args[op == 208 ? 7 : 8],
                            args[op == 208 ? 8 : 9], es3: true, depth: depth, volume: true);
                    else if (op == 209 && width != 0 && height != 0 && depth != 0)
                        return ClientError(current, 0x0502);
                    if (size < 0) return ClientError(current, 0x0500);
                    break;
                case 156: // glReadPixels
                    args[10] = 0;
                    var packEs3 = _contexts.GetValueOrDefault(current.Context).Version >= 3;
                    if ((int)args[2] < 0 || (int)args[3] < 0)
                        return ClientError(current, 0x0501); // GL_INVALID_VALUE
                    if (packEs3 && GetInteger(current, 0x88ed) != 0) // GL_PIXEL_PACK_BUFFER_BINDING
                    {
                        // The pinned WebGPU framebuffer backend does not
                        // implement a pixel-pack-buffer destination.
                        return ClientError(current, 0x0502);
                    }
                    if (args[4] is 0x1902 or 0x1901 or 0x84f9) // depth/stencil readback not implemented
                        return ClientError(current, 0x0502);
                    if (args[2] == 0 || args[3] == 0)
                        break; // ANGLE still validates the enum arguments.
                    destination = a[6];
                    if (destination == 0)
                        return ClientError(current, 0x0502); // GL_INVALID_OPERATION
                    size = PixelBytes(current, (int)args[2], (int)args[3], args[4], args[5], packEs3, pack: true);
                    if (size < 0)
                        return ClientError(current, 0x0500); // GL_INVALID_ENUM
                    if (size > MaxTransfer)
                        return ClientError(current, 0x0505); // GL_OUT_OF_MEMORY
                    // Retain bytes in skipped rows/pixels and pack-alignment gaps.
                    source = destination;
                    break;
                case 169: case 174: // glTexImage2D, glTexSubImage2D
                    var es3 = _contexts.GetValueOrDefault(current.Context).Version >= 3;
                    if (es3 && GetInteger(current, 0x88ef) != 0) // GL_PIXEL_UNPACK_BUFFER_BINDING
                    {
                        if (a[8] > uint.MaxValue)
                            return -(int)Errno.EINVAL;
                        args[10] = 1;
                        break;
                    }
                    source = a[8];
                    if (source != 0)
                        size = PixelBytes(current, (int)args[op == 169 ? 3 : 4],
                            (int)args[op == 169 ? 4 : 5], args[6], args[7], es3);
                    else if (op == 174 && args[4] != 0 && args[5] != 0)
                        return -(int)Errno.EINVAL;
                    break;
                default:
                    var components = UniformComponents(op);
                    if (components != 0)
                    {
                        source = a[op is >= 191 and <= 193 or >= 223 and <= 228 ? 3 : 2];
                        size = (long)args[1] * components * 4;
                    }
                    break;
            }

            bool cpuTextureUpload = op is 169 or 174 && source != 0 && size > 0;
            if (size < 0 || size > (cpuTextureUpload ? MaxTextureUpload : MaxTransfer))
            {
                // Preserve the raw wire result and also report the bounded
                // upload failure to callers using void GLES entry points.
                if (cpuTextureUpload)
                    ClientError(current, 0x0505); // GL_OUT_OF_MEMORY
                return -(int)Errno.E2BIG;
            }
            if (size != 0)
            {
                if (source == 0 && op is (214 or 222 or 262 or 263 or 264 or 305 or 306))
                    return ClientError(current, 0x0502);
                if (destination == 0 && op == 213)
                    return ClientError(current, 0x0502);
                try { payload ??= new byte[(int)size]; }
                catch (OutOfMemoryException) when (cpuTextureUpload)
                {
                    ClientError(current, 0x0505);
                    return -(int)Errno.ENOMEM;
                }
                if (source != 0 && !task.CPU.CopyFromUser(source, payload))
                    return op == 156 ? ClientError(current, 0x0502) : -(int)Errno.EFAULT;
            }
            (int Group, uint Name) previousKey = default;
            var previousMapping = op == 76 ? BoundBufferMapping(current, args[0], out previousKey) : null;
            var result = Call(op, current, args, payload);
            if (cpuTextureUpload && result < 0)
                ClientError(current, result == -(int)Errno.ENOMEM ? 0x0505 : 0x0502);
            if (op == 156 && result < 0)
                return ClientError(current, 0x0502);
            if (previousMapping != null && GetBufferPointer(current, args[0]) != previousMapping.HostPointer)
                ReleaseMapping(previousKey);
            if (op == 92 && result >= 0 && payload != null)
            {
                int group = _contexts.GetValueOrDefault(current.Context).ShareGroup;
                foreach (uint name in MemoryMarshal.Cast<byte, uint>(payload))
                    ReleaseMapping((group, name));
            }
            if (result >= 0 && payload != null && op is 118 or 119)
            {
                for (int i = 3; i <= 6; ++i)
                {
                    if (a[i] != 0 && !task.CPU.CopyToUser(a[i],
                            i == 6 ? payload.AsSpan(12) : payload.AsSpan(4 * (i - 3), 4)))
                        return -(int)Errno.EFAULT;
                }
            }
            if (result < 0 || payload == null || destination == 0)
                return result;
            if (op is 129 or 132)
            {
                if (lengthDestination != 0 && !task.CPU.CopyToUser(lengthDestination, payload.AsSpan(0, 4)))
                    return -(int)Errno.EFAULT;
                return task.CPU.CopyToUser(destination, payload.AsSpan(4)) ? result : -(int)Errno.EFAULT;
            }
            if (op == 133)
                return task.CPU.CopyToUser(destination, payload.AsSpan(0, 8)) &&
                    task.CPU.CopyToUser(a[3], payload.AsSpan(8, 4)) ? result : -(int)Errno.EFAULT;
            return task.CPU.CopyToUser(destination, payload.AsSpan(0, (int)size)) ? result
                : op == 156 ? ClientError(current, 0x0502) : -(int)Errno.EFAULT;
        }

        private int DispatchEs3Query(FiberTask task, int op, Current current, ReadOnlySpan<ulong> a, Span<uint> args)
        {
            var guest = new GuestMemory(task);
            if (op == 276) // glFenceSync: wire result is an opaque positive token.
            {
                int native = Call(op, current, args);
                if (native < 0) return ClientError(current, native == -(int)Errno.ENOMEM ? 0x0505 : 0x0502);
                if (native == 0) return 0;
                int group = _contexts.GetValueOrDefault(current.Context).ShareGroup;
                int token = _syncs.Add(group, (uint)native);
                if (token != 0) return token;
                // Exhausted token space: retire the just-created native object.
                args[0] = (uint)native;
                Call(278, current, args);
                return ClientError(current, 0x0505);
            }
            if (op is >= 277 and <= 280 or 282)
            {
                int group = _contexts.GetValueOrDefault(current.Context).ShareGroup;
                if (!_syncs.TryResolve(group, a[0], out uint native))
                {
                    if (op == 277 || (op == 278 && a[0] == 0)) return 0;
                    ClientError(current, 0x0501); // GL_INVALID_VALUE
                    return op == 279 ? 0x911d : 0; // GL_WAIT_FAILED
                }
                args[0] = native;
                if (op != 282)
                {
                    // GLuint64 is represented by two low-word slots in the
                    // generated GLES ABI. The worker reconstructs both
                    // halves as an i64 BigInt, including GL_TIMEOUT_IGNORED.
                    int result = Call(op, current, args);
                    if (result < 0)
                    {
                        ClientError(current, 0x0502);
                        return op == 279 ? 0x911d : 0;
                    }
                    if (op == 278) _syncs.Remove((int)a[0]);
                    return result;
                }
            }
            switch (op)
            {
                case 270: // glGetUniformBlockIndex
                    return Call(op, current, args, guest.String(a[1]));
                case 268: // glGetUniformIndices
                {
                    int count = (int)args[1];
                    if (count < 0) return ClientError(current, 0x0501);
                    if (count == 0) return Call(op, current, args);
                    if ((long)count * 8 > MaxTransfer) return ClientError(current, 0x0505);
                    var names = new List<byte[]>(count);
                    long total = (long)count * 8;
                    foreach (ulong pointer in guest.PointerArray(a[2], count))
                    {
                        var text = guest.String(pointer);
                        if ((total += text.Length) > MaxTransfer) return ClientError(current, 0x0505);
                        names.Add(text);
                    }
                    var payload = BrowserGlesWire.PackNames(names, MaxTransfer)!;
                    var output = payload.AsSpan(0, count * 4);
                    guest.Read(a[3], output); // preserve output on native GL error
                    int result = Call(op, current, args, payload);
                    if (result >= 0) guest.Write(a[3], output);
                    return result;
                }
                case 269: // glGetActiveUniformsiv
                {
                    int count = (int)args[1];
                    if (count < 0) return ClientError(current, 0x0501);
                    if (count == 0) return Call(op, current, args);
                    if ((long)count * 8 > MaxTransfer) return ClientError(current, 0x0505);
                    int bytes = count * 4;
                    var payload = new byte[bytes * 2];
                    guest.Read(a[2], payload.AsSpan(0, bytes));
                    var output = payload.AsSpan(bytes);
                    guest.Read(a[4], output);
                    int result = Call(op, current, args, payload);
                    if (result >= 0) guest.Write(a[4], output);
                    return result;
                }
                case 271: // glGetActiveUniformBlockiv
                {
                    int count = 1;
                    if (args[2] == 0x8a43) // GL_UNIFORM_BLOCK_ACTIVE_UNIFORM_INDICES
                    {
                        Span<byte> value = stackalloc byte[4];
                        value.Clear();
                        args[2] = 0x8a42; // GL_UNIFORM_BLOCK_ACTIVE_UNIFORMS
                        int queried = Call(op, current, args, value);
                        args[2] = 0x8a43;
                        if (queried < 0) return queried;
                        count = BinaryPrimitives.ReadInt32LittleEndian(value);
                        if (count == 0) return 0;
                    }
                    if (count < 0 || (long)count * 4 > MaxTransfer) return ClientError(current, 0x0505);
                    var payload = new byte[count * 4];
                    guest.Read(a[3], payload);
                    int result = Call(op, current, args, payload);
                    if (result >= 0) guest.Write(a[3], payload);
                    return result;
                }
                case 120: // glGetAttachedShaders (also GLES2)
                case 272: // glGetActiveUniformBlockName
                case 282: // glGetSynciv (native token already resolved)
                {
                    int countIndex = op == 120 ? 1 : 2;
                    int count = (int)args[countIndex];
                    if (count < 0) return ClientError(current, 0x0501);
                    long bytes = (long)count * (op == 272 ? 1 : 4);
                    if (bytes + 4 > MaxTransfer) return ClientError(current, 0x0505);
                    ulong lengthAddress = a[countIndex+1], outputAddress = a[countIndex+2];
                    // Keep optional length and complete destination capacity
                    // in scratch storage so an invalid or short native query
                    // never clobbers the caller's unused output elements.
                    var payload = new byte[(int)bytes + 4];
                    if (lengthAddress != 0) guest.Read(lengthAddress, payload.AsSpan(0, 4));
                    var output = payload.AsSpan(4);
                    guest.Read(outputAddress, output);
                    int result = Call(op, current, args, payload);
                    if (result >= 0)
                    {
                        if (lengthAddress != 0) guest.Write(lengthAddress, payload.AsSpan(0, 4));
                        guest.Write(outputAddress, output);
                    }
                    return result;
                }
                default: // Float and 64-bit/indexed state queries.
                {
                    int count = op is 125 or 281 ? StateCount(current, args[0]) : 1;
                    int elementSize = op is 281 or 283 or 284 ? 8 : 4;
                    if (count < 0 || (long)count * elementSize > MaxTransfer)
                        return ClientError(current, 0x0505);
                    int size = count * elementSize;
                    // As in GetIntegerv, reserve enough room for extension
                    // state vectors whose cardinality is implementation-defined.
                    var payload = new byte[Math.Max(32 * 1024, size)];
                    ulong outputAddress = a[op is 125 or 281 ? 1 : 2];
                    var output = payload.AsSpan(0, size);
                    guest.Read(outputAddress, output);
                    int result = Call(op, current, args, payload);
                    if (result >= 0) guest.Write(outputAddress, output);
                    return result;
                }
            }
        }

        private int DispatchBufferMapping(FiberTask task, int op, Current current, ReadOnlySpan<ulong> a, Span<uint> args)
        {
            var guest = new GuestMemory(task);
            if (op == 232)
                return MapBuffer(task, guest, current, a, args);

            var mapping = BoundBufferMapping(current, args[0], out var key);
            if (op == 221)
            {
                Span<byte> hostPointer = stackalloc byte[4];
                hostPointer.Clear();
                var result = Call(op, current, args, hostPointer);
                if (result < 0) return result;
                ulong address = mapping != null && BinaryPrimitives.ReadInt32LittleEndian(hostPointer) == mapping.HostPointer
                    ? mapping.Staging.Address : 0;
                return task.CPU.CopyToUser(a[2], MemoryMarshal.AsBytes(new ReadOnlySpan<ulong>(in address)))
                    ? 0 : -(int)Errno.EFAULT;
            }
            if (mapping == null)
                return Call(op, current, args);

            if (op == 233)
            {
                if ((mapping.Access & MapFlushExplicit) == 0 || a[1] > (ulong)mapping.Length ||
                    a[2] > (ulong)mapping.Length - a[1])
                    return Call(op, current, args);
                args[10] = (uint)mapping.HostPointer;
                var bytes = new byte[(int)a[2]];
                guest.Read(mapping.Staging.Address + (uint)a[1], bytes);
                return Call(op, current, args, bytes);
            }

            try
            {
                if ((mapping.Access & (MapWrite | MapFlushExplicit)) != MapWrite)
                    return Call(op, current, args);
                var bytes = new byte[mapping.Length];
                guest.Read(mapping.Staging.Address, bytes);
                args[10] = (uint)mapping.HostPointer;
                return Call(op, current, args, bytes);
            }
            finally { ReleaseMapping(key); }
        }

        private int MapBuffer(FiberTask task, GuestMemory guest, Current current, ReadOnlySpan<ulong> a, Span<uint> args)
        {
            if (a[2] > MaxTransfer || a[1] > int.MaxValue)
                return -(int)Errno.E2BIG;
            var binding = BufferBinding(args[0]);
            if (binding == 0)
                return Call(232, current, args);
            int group = _contexts.GetValueOrDefault(current.Context).ShareGroup;
            uint name = (uint)GetInteger(current, binding);
            var key = (group, name);
            int length = (int)a[2];
            var staging = guest.AllocateStaging(length);
            int pointer = 0;
            bool installed = false;
            try
            {
                var contents = new byte[length];
                pointer = Call(232, current, args, contents);
                if (pointer <= 0)
                    return pointer;
                guest.Write(staging.Address, contents);
                ulong address = staging.Address;
                if (!task.CPU.CopyToUser(a[4], MemoryMarshal.AsBytes(new ReadOnlySpan<ulong>(in address))))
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
                    if (pointer > 0) Call(220, current, args);
                    staging.Release();
                }
            }
        }

        private BufferMapping? BoundBufferMapping(Current current, uint target, out (int Group, uint Name) key)
        {
            key = default;
            uint binding = BufferBinding(target);
            if (_bufferMappings.Count == 0 || binding == 0)
                return null;
            key = (_contexts.GetValueOrDefault(current.Context).ShareGroup, (uint)GetInteger(current, binding));
            if (!_bufferMappings.TryGetValue(key, out var mapping))
                return null;
            return GetBufferPointer(current, target) == mapping.HostPointer ? mapping : null;
        }

        private int GetBufferPointer(Current current, uint target)
        {
            Span<uint> args = stackalloc uint[11];
            Span<byte> value = stackalloc byte[4];
            args.Clear();
            args[0] = target;
            args[1] = 0x88bd; // GL_BUFFER_MAP_POINTER
            value.Clear();
            return Call(221, current, args, value) == 0 ? BinaryPrimitives.ReadInt32LittleEndian(value) : 0;
        }

        private static uint BufferBinding(uint target) => target switch
        {
            0x8892 => 0x8894, // GL_ARRAY_BUFFER
            0x8893 => 0x8895, // GL_ELEMENT_ARRAY_BUFFER
            0x88eb => 0x88ed, // GL_PIXEL_PACK_BUFFER
            0x88ec => 0x88ef, // GL_PIXEL_UNPACK_BUFFER
            0x8f36 or 0x8f37 => target, // GL_COPY_READ_BUFFER and GL_COPY_WRITE_BUFFER
            0x8a11 => 0x8a28, // GL_UNIFORM_BUFFER
            0x8c8e => 0x8c8f, // GL_TRANSFORM_FEEDBACK_BUFFER
            _ => 0,
        };

        private void ReleaseMapping((int Group, uint Name) key)
        {
            if (_bufferMappings.Remove(key, out var mapping))
                mapping.Staging.Release();
        }

        private static int UniformComponents(int op) => op switch
        {
            176 or 178 or 258 => 1,
            180 or 182 or 259 => 2,
            184 or 186 or 260 => 3,
            188 or 190 or 191 or 261 => 4,
            223 or 224 => 6,
            225 or 226 => 8,
            192 => 9,
            227 or 228 => 12,
            193 => 16,
            _ => 0,
        };

        private long PixelBytes(Current current, int width, int height, uint format, uint type, bool es3,
            bool pack = false, int depth = 1, bool volume = false)
        {
            if (width <= 0 || height <= 0 || depth <= 0)
                return 0;
            var components = format switch
            {
                0x1902 or 0x1903 or 0x1906 or 0x1909 or 0x8d94 or 0x84f9 => 1,
                0x8227 or 0x190a or 0x8228 => 2,
                0x1907 or 0x8d98 => 3,
                0x1908 or 0x80e1 or 0x8d99 => 4,
                _ => 0,
            };
            var bytes = type switch
            {
                0x1400 or 0x1401 => components,
                0x1402 or 0x1403 or 0x140b or 0x8d61 => 2 * components,
                0x1404 or 0x1405 or 0x1406 => 4 * components,
                0x8363 or 0x8033 or 0x8034 => components == 0 ? 0 : 2,
                0x84fa or 0x8368 or 0x8c3b or 0x8c3e => components == 0 ? 0 : 4,
                0x8dad => components == 0 ? 0 : 8,
                _ => 0,
            };
            if (bytes == 0 || width > 8192 || height > 8192)
                return -1;
            var alignment = GetInteger(current, pack ? 0x0d05u : 0x0cf5u);
            if (alignment is not (1 or 2 or 4 or 8))
                alignment = 4;
            // These unpack queries are core in GLES3. Issuing them in GLES2 would
            // leak GL_INVALID_ENUM into the application's next glGetError.
            var rowLength = es3 ? GetInteger(current, pack ? 0x0d02u : 0x0cf2u) : 0;
            var skipRows = es3 ? GetInteger(current, pack ? 0x0d03u : 0x0cf3u) : 0;
            var skipPixels = es3 ? GetInteger(current, pack ? 0x0d04u : 0x0cf4u) : 0;
            int imageHeight = volume ? GetInteger(current, 0x806e) : 0; // GL_UNPACK_IMAGE_HEIGHT
            int skipImages = volume ? GetInteger(current, 0x806d) : 0; // GL_UNPACK_SKIP_IMAGES
            return BrowserGlesWire.PixelBytes(width, height, depth, bytes, alignment,
                rowLength, skipRows, skipPixels, imageHeight, skipImages);
        }

        private int StateCount(Current current, uint pname) => pname switch
        {
            0x846d or 0x846e or 0x0b70 or 0x0d3a => 2,
            0x0c10 or 0x0ba2 or 0x0c22 or 0x0c23 or 0x8005 => 4,
            0x86a3 => Math.Max(0, GetInteger(current, 0x86a2)), // GL_COMPRESSED_TEXTURE_FORMATS
            0x8df8 => Math.Max(0, GetInteger(current, 0x8df9)), // GL_SHADER_BINARY_FORMATS
            0x87ff => Math.Max(0, GetInteger(current, 0x87fe)), // GL_PROGRAM_BINARY_FORMATS
            _ => 1,
        };

        private int GetInteger(Current current, uint name)
        {
            Span<uint> args = stackalloc uint[11];
            Span<byte> value = stackalloc byte[4];
            args.Clear();
            args[0] = name;
            value.Clear();
            return Call(127, current, args, value) == 0 ? BinaryPrimitives.ReadInt32LittleEndian(value) : 0;
        }

        private static byte[]? ReadString(FiberTask task, ulong address, int limit)
        {
            using var result = new MemoryStream();
            Span<byte> chunk = stackalloc byte[256];
            while (address != 0 && result.Length < limit)
            {
                var count = Math.Min(chunk.Length, Math.Min(limit - (int)result.Length, 4096 - (int)(address & 4095)));
                var bytes = chunk[..count];
                if (!task.CPU.CopyFromUser(address, bytes))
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

        private static byte[]? GatherShader(FiberTask task, ulong count, ulong strings, ulong lengths)
        {
            if (count is 0 or > 64)
                return null;
            Span<ulong> addresses = stackalloc ulong[(int)count];
            Span<int> sizes = stackalloc int[(int)count];
            if (!task.CPU.CopyFromUser(strings, MemoryMarshal.AsBytes(addresses)))
                return null;
            sizes.Fill(-1);
            if (lengths != 0 && !task.CPU.CopyFromUser(lengths, MemoryMarshal.AsBytes(sizes)))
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
                    if (!task.CPU.CopyFromUser(addresses[i], bytes)) return null;
                    result.Write(bytes);
                }
            }
            return result.ToArray();
        }

        private int SubmitFence(FiberTask task, int op, Current current)
        {
            int fd = BrowserGpuCompletion.Submit(task, op, _contexts.GetValueOrDefault(current.Context).Handle,
                _surfaces.GetValueOrDefault(current.Draw)?.BufferId ?? 0,
                _surfaces.GetValueOrDefault(current.Read)?.BufferId ?? 0);
            return fd >= 0 ? fd : -0x3002;
        }

        private unsafe int Call(int op, Current current, Span<uint> args, Span<byte> payload = default)
        {
            fixed (uint* words = args)
            fixed (byte* data = payload)
            {
                return CommandAngleGles(op, _contexts.GetValueOrDefault(current.Context).Handle,
                    _surfaces.GetValueOrDefault(current.Draw)?.BufferId ?? 0,
                    _surfaces.GetValueOrDefault(current.Read)?.BufferId ?? 0, (nint)words, (nint)data, payload.Length);
            }
        }

        internal void Dispose()
        {
            _generatedStrings.Dispose();
            Span<uint> args = stackalloc uint[11];
            args.Clear();
            Call(6, default, args);
            foreach (var image in _images.Values)
            {
                args[0] = (uint)image.Handle;
                Call(14, default, args);
                image.File.Close();
            }
            foreach (var context in _contexts.Values)
            {
                args[0] = (uint)context.Handle;
                Call(3, default, args);
            }
            foreach (var surface in _surfaces.Values)
                surface.Release();
            foreach (var mapping in _bufferMappings.Values)
                mapping.Staging.Release();
            _bufferMappings.Clear();
            _syncs.Clear();
        }
    }

    [JSImport("commandAngleGles", "podish-worker.mjs")]
    private static partial int CommandAngleGles(int op, int context, int draw, int read, nint args, nint payload, int length);
}
