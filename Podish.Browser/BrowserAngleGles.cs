using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.VFS;

namespace Podish.Browser;

[SupportedOSPlatform("browser")]
internal static partial class BrowserAngleGles
{
    internal static void Register(KernelRuntime runtime) =>
        runtime.Syscalls.RegisterVirtualCharacterDevice("podish-gles", sb => new GlesInode(sb));

    private sealed class GlesInode : Inode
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

        public override int Ioctl(LinuxFile file, FiberTask task, uint request, ulong address)
        {
            if (request != 0xc0605047 || file.PrivateData is not Session session)
                return -(int)Errno.ENOTTY;
            Span<ulong> wire = stackalloc ulong[12];
            if (address == 0 || !task.CPU.CopyFromUser(address, MemoryMarshal.AsBytes(wire)))
                return -(int)Errno.EFAULT;
            wire[1] = unchecked((ulong)(long)session.Dispatch(task, (int)wire[0], wire[1..]));
            return task.CPU.CopyToUser(address + 8, MemoryMarshal.AsBytes(wire.Slice(1, 1))) ? 0 : -(int)Errno.EFAULT;
        }
    }

    private sealed class Surface(int id)
    {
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
    private readonly record struct ImportedImage(int Handle, LinuxFile File);

    private sealed class Session
    {
        private int _nextId = 1;
        private readonly Dictionary<int, int> _contexts = [];
        private readonly Dictionary<int, Surface> _surfaces = [];
        private readonly Dictionary<int, ImportedImage> _images = [];
        private readonly Dictionary<FiberTask, Current> _bindings = [];

        internal int Dispatch(FiberTask task, int op, ReadOnlySpan<ulong> a)
        {
            Span<uint> args = stackalloc uint[11];
            for (int i = 0; i < args.Length; ++i)
                args[i] = (uint)a[i];
            int first = (int)args[0], second = (int)args[1], third = (int)args[2];
            var binding = _bindings.GetValueOrDefault(task);
            switch (op)
            {
                case 1:
                    Span<int> renderable = [0x0044]; // EGL_OPENGL_ES2_BIT | EGL_OPENGL_ES3_BIT
                    return first == 2 && task.CPU.CopyToUser(a[1], MemoryMarshal.AsBytes(renderable))
                        ? 2 : -(int)Errno.EINVAL;
                case 2:
                    if (first != 0 && !_contexts.TryGetValue(first, out _))
                        return -0x3006;
                    if (third is not (0 or 2 or 3))
                        return -0x3009;
                    args[0] = (uint)_contexts.GetValueOrDefault(first);
                    var context = Call(op, default, args);
                    if (context <= 0)
                        return -0x3009;
                    var contextId = _nextId++;
                    _contexts.Add(contextId, context);
                    return contextId;
                case 3:
                    if (!_contexts.Remove(first, out context))
                        return -0x3006;
                    args[0] = (uint)context;
                    return Call(op, default, args);
                case 4:
                case 18:
                    if (first <= 0 || second <= 0)
                        return -0x300c;
                    var buffer = op == 4 ? BrowserAngleWebGpuProbe.CreateInternalBuffer(first, second) : 0;
                    if (op == 4 && buffer <= 0)
                        return -0x3003;
                    var surfaceId = _nextId++;
                    _surfaces.Add(surfaceId, new Surface(buffer));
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
                    return Call(21, binding, args);
                case 19:
                    var file = task.Process.Syscalls.GetFD(second, task);
                    buffer = BrowserAngleWebGpuProbe.GetBufferId(file);
                    if (buffer == 0 || !_surfaces.TryGetValue(first, out var window))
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
                default:
                    if (op is < 64 or > 309)
                        return -(int)Errno.ENOTTY;
                    return DispatchGl(task, op, binding, a, args);
            }
        }

        private int DispatchGl(FiberTask task, int op, Current current, ReadOnlySpan<ulong> a, Span<uint> args)
        {
            const int maxTransfer = 16 * 1024 * 1024;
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
                case 76: // glBufferData
                    source = a[2];
                    size = source == 0 ? 0 : args[1];
                    break;
                case 77: // glBufferSubData
                    source = a[3];
                    size = args[2];
                    break;
                case 92: case 93: case 97: case 235: // glDelete*
                    source = a[1];
                    size = (long)args[0] * 4;
                    break;
                case 113: case 115: case 117: case 236: // glGen*
                    destination = a[1];
                    size = (long)args[0] * 4;
                    break;
                case 128: case 131: // glGetProgramiv, glGetShaderiv
                    destination = a[2];
                    size = 4;
                    break;
                case 127: // glGetIntegerv
                    destination = a[1];
                    size = args[0] switch
                    {
                        0x0ba2 or 0x0c10 or 0x0c22 or 0x0c23 => 16,
                        0x0b70 or 0x0d3a or 0x846d or 0x846e => 8,
                        _ => 4,
                    };
                    // ANGLE may return a variable-sized state array. Reserve enough
                    // Wasm storage even when the transport has no size rule for it.
                    payload = new byte[16 * 1024];
                    break;
                case 129: case 132: // glGetProgramInfoLog, glGetShaderInfoLog
                    destination = a[3];
                    lengthDestination = a[2];
                    size = (long)args[1] + 4;
                    break;
                case 135: // glGetString
                    destination = a[1];
                    size = args[2];
                    break;
                case 204: // glVertexAttribPointer supports buffer offsets.
                    if (a[5] > uint.MaxValue)
                        return -(int)Errno.EINVAL;
                    break;
            }

            if (size < 0 || size > maxTransfer)
                return -(int)Errno.E2BIG;
            if (size != 0)
            {
                payload ??= new byte[(int)size];
                if (source != 0 && !task.CPU.CopyFromUser(source, payload))
                    return -(int)Errno.EFAULT;
            }
            var result = Call(op, current, args, payload);
            if (result < 0 || payload == null || destination == 0)
                return result;
            if (op is 129 or 132)
            {
                if (lengthDestination != 0 && !task.CPU.CopyToUser(lengthDestination, payload.AsSpan(0, 4)))
                    return -(int)Errno.EFAULT;
                return task.CPU.CopyToUser(destination, payload.AsSpan(4)) ? result : -(int)Errno.EFAULT;
            }
            return task.CPU.CopyToUser(destination, payload.AsSpan(0, (int)size)) ? result : -(int)Errno.EFAULT;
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

        private unsafe int Call(int op, Current current, Span<uint> args, Span<byte> payload = default)
        {
            fixed (uint* words = args)
            fixed (byte* data = payload)
            {
                return CommandAngleGles(op, _contexts.GetValueOrDefault(current.Context),
                    _surfaces.GetValueOrDefault(current.Draw)?.BufferId ?? 0,
                    _surfaces.GetValueOrDefault(current.Read)?.BufferId ?? 0, (nint)words, (nint)data, payload.Length);
            }
        }

        internal void Dispose()
        {
            Span<uint> args = stackalloc uint[11];
            Call(6, default, args);
            foreach (var image in _images.Values)
            {
                args[0] = (uint)image.Handle;
                Call(14, default, args);
                image.File.Close();
            }
            foreach (var context in _contexts.Values)
            {
                args[0] = (uint)context;
                Call(3, default, args);
            }
            foreach (var surface in _surfaces.Values)
                surface.Release();
        }
    }

    [JSImport("commandAngleGles", "podish-worker.mjs")]
    private static partial int CommandAngleGles(int op, int context, int draw, int read, nint args, nint payload, int length);
}
