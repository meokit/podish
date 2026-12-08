using System.Buffers.Binary;
using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.VFS;
using Podish.Core.Graphics;

namespace Podish.Browser;

[SupportedOSPlatform("browser")]
internal static partial class BrowserAngleWebGpuProbe
{
    private const uint DrawTriangle = 0xc0185048;
    private const uint DisplayBuffer = 0xc0185049;
    private const uint AbiVersion = 1;
    private const int Create = 1, RenderTest = 2, Present = 3, Destroy = 4, PresentAsync = BrowserGlesContract.DisplayPresentAsync;

    internal static void Register(KernelRuntime runtime, bool hardwareDisplay = false, BrowserAngleStaticTransport? transport = null) =>
        runtime.Syscalls.RegisterVirtualCharacterDevice("podish-angle-webgpu", sb => transport == null ? new DeviceInode(sb, hardwareDisplay) : new StaticDeviceInode(sb, transport));

    private sealed class Buffer
    {
        internal int Id;
        internal BrowserAngleStaticTransport.Cleanup? Cleanup;
    }

    internal static int GetBufferId(LinuxFile? file) => file?.PrivateData is Buffer buffer ? buffer.Id : 0;

    internal static int CreateInternalBuffer(int width, int height) => CommandAngleWebGpuDisplay(Create, 0, width, height);

    internal static void ReleaseInternalBuffer(int id) => CommandAngleWebGpuDisplay(Destroy, id, 0, 0);

    private class DeviceInode : Inode
    {
        private readonly bool _hardwareDisplay;

        protected readonly BrowserAngleStaticTransport? Transport;
        internal DeviceInode(SuperBlock superBlock, bool hardwareDisplay, BrowserAngleStaticTransport? transport = null)
        {
            _hardwareDisplay = hardwareDisplay;
            Transport = transport;
            SuperBlock = superBlock;
            Type = InodeType.CharDev;
            Ino = 0x5048;
            Mode = hardwareDisplay ? 0x1b6 : 0x180;
            Rdev = 0xf001;
            SetInitialLinkCount(1, "ANGLE WebGPU probe registration");
        }

        public override void Open(LinuxFile file)
        {
            base.Open(file);
            if (_hardwareDisplay)
                {
                var buffer = new Buffer();
                file.PrivateData = buffer;
                if (Transport != null) buffer.Cleanup = Transport.RegisterCleanup(async () =>
                {
                    if (buffer.Id > 0) await Transport.DisplayAsync(Destroy, buffer.Id);
                    buffer.Id = 0;
                }, false);
            }
        }

        public override void Release(LinuxFile file)
        {
            if (Transport != null && file.PrivateData is Buffer { Cleanup: { } cleanup })
                Transport.Release(cleanup);
            else if (file.PrivateData is Buffer { Id: > 0 } buffer)
                CommandAngleWebGpuDisplay(Destroy, buffer.Id, 0, 0);
            base.Release(file);
        }

        public override unsafe int Ioctl(LinuxFile file, FiberTask task, uint request, ulong address)
        {
            if (Transport != null) return -(int)Errno.EOPNOTSUPP;
            if (_hardwareDisplay)
                return request == DisplayBuffer && file.PrivateData is Buffer buffer
                    ? DisplayIoctl(buffer, task, address)
                    : -(int)Errno.ENOTTY;
            if (request != DrawTriangle)
                return -(int)Errno.ENOTTY;

            Span<byte> packet = stackalloc byte[24];
            if (address == 0 || !task.CPU.CopyFromUser(address, packet))
                return -(int)Errno.EFAULT;
            var esMajor = BinaryPrimitives.ReadInt32LittleEndian(packet[4..]);
            if (BinaryPrimitives.ReadUInt32LittleEndian(packet) != AbiVersion || esMajor is not (0 or 2 or 3))
                return -(int)Errno.EINVAL;

            var foreground = BinaryPrimitives.ReadInt32LittleEndian(packet[8..]);
            var background = BinaryPrimitives.ReadInt32LittleEndian(packet[12..]);
            fixed (byte* pixels = packet[16..])
            {
                var result = DrawAngleWebGpuProbe(esMajor == 0 ? 2 : esMajor, foreground, background, (nint)pixels);
                if (result != 0)
                    return result == 1 ? -(int)Errno.EOPNOTSUPP : -(int)Errno.EIO;
            }

            return task.CPU.CopyToUser(address, packet) ? 0 : -(int)Errno.EFAULT;
        }
    }

    private sealed class StaticDeviceInode(SuperBlock sb, BrowserAngleStaticTransport transport)
        : DeviceInode(sb, true, transport), ICooperativeHostIoctl
    {
        public async ValueTask<int> IoctlAsync(LinuxFile file, FiberTask task, uint request, ulong address)
        {
            if (request != DisplayBuffer || file.PrivateData is not Buffer buffer) return -(int)Errno.ENOTTY;
            var packet = new byte[24];
            if (address == 0 || !task.CPU.CopyFromUser(address, packet)) return -(int)Errno.EFAULT;
            var access = new BrowserAngleStaticTransport.GuestAccess(task);
            try
            {
                using var gate = await transport.EnterAsync();
                access.Check();
                if (BinaryPrimitives.ReadUInt32LittleEndian(packet) != AbiVersion ||
                    BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(8)) != 0) return -(int)Errno.EINVAL;
                int op = BinaryPrimitives.ReadInt32LittleEndian(packet.AsSpan(4));
                int first = BinaryPrimitives.ReadInt32LittleEndian(packet.AsSpan(12));
                int second = BinaryPrimitives.ReadInt32LittleEndian(packet.AsSpan(16));
                int format = BinaryPrimitives.ReadInt32LittleEndian(packet.AsSpan(20));
                if (op == BrowserAngleWebGpuProbe.Create)
                {
                    if (buffer.Id != 0 || first <= 0 || second <= 0 || format is not (1 or 2))
                        return -(int)Errno.EINVAL;
                    int id = await transport.DisplayAsync(BrowserAngleWebGpuProbe.Create, 0, first, second);
                    if (id <= 0) return id == 0 ? -(int)Errno.EINVAL : DisplayError(id);
                    buffer.Id = id;
                    return access.IsLive ? 0 : -(int)Errno.EINTR;
                }
                if (buffer.Id == 0 || format != 0 || op is not (Present or PresentAsync or RenderTest))
                    return -(int)Errno.EINVAL;
                if (task.Process.EUID is not (0 or 1003) && task.Process.EGID != 1003 &&
                    !task.Process.SupplementaryGroups.Contains(1003)) return -(int)Errno.EPERM;
                if (op is (Present or PresentAsync) && (first != 0 || second != 0)) return -(int)Errno.EINVAL;
                if (op == PresentAsync)
                {
                    var completion = await BrowserGpuCompletion.SubmitAsync(task, transport, access, PresentAsync, 0, 0, 0, buffer.Id);
                    access.Check();
                    int fence = completion != null ? VirtualGpuSyncFile.CreateFenceFd(task, completion) : -(int)Errno.EIO;
                    return VirtualGpuSyncFile.WriteFd(task, address, packet, 8, fence);
                }
                int result = await transport.DisplayAsync(op, buffer.Id, first, second);
                return !access.IsLive ? -(int)Errno.EINTR : result == 0 ? 0 : DisplayError(result);
            }
            catch (GuestTransferException ex) { return -(int)ex.Errno; }
        }
    }

    private static int DisplayIoctl(Buffer buffer, FiberTask task, ulong address)
    {
        Span<byte> packet = stackalloc byte[24];
        if (address == 0 || !task.CPU.CopyFromUser(address, packet))
            return -(int)Errno.EFAULT;
        if (BinaryPrimitives.ReadUInt32LittleEndian(packet) != AbiVersion ||
            BinaryPrimitives.ReadUInt32LittleEndian(packet[8..]) != 0)
            return -(int)Errno.EINVAL;

        var op = BinaryPrimitives.ReadInt32LittleEndian(packet[4..]);
        var first = BinaryPrimitives.ReadInt32LittleEndian(packet[12..]);
        var second = BinaryPrimitives.ReadInt32LittleEndian(packet[16..]);
        var format = BinaryPrimitives.ReadInt32LittleEndian(packet[20..]);
        if (op == Create)
        {
            if (buffer.Id != 0 || first <= 0 || second <= 0 || format is not (1 or 2))
                return -(int)Errno.EINVAL;
            var id = CommandAngleWebGpuDisplay(Create, 0, first, second);
            if (id <= 0)
                return id == 0 ? -(int)Errno.EINVAL : DisplayError(id);
            // The GPU resource belongs to the open file description. Android can pass
            // duplicate FDs through Binder without exposing a compositor texture ID.
            buffer.Id = id;
            return 0;
        }

        if (buffer.Id == 0 || format != 0 || op is not (Present or PresentAsync or RenderTest))
            return -(int)Errno.EINVAL;
        // Different Android HWC services use either the graphics UID or group.
        if (task.Process.EUID is not (0 or 1003) && task.Process.EGID != 1003 &&
            !task.Process.SupplementaryGroups.Contains(1003))
            return -(int)Errno.EPERM;
        if (op is (Present or PresentAsync) && (first != 0 || second != 0))
            return -(int)Errno.EINVAL;
        if (op == PresentAsync)
        {
            int fence = BrowserGpuCompletion.Submit(task, PresentAsync, 0, 0, 0, buffer.Id);
            return VirtualGpuSyncFile.WriteFd(task, address, packet, 8, fence);
        }
        var result = CommandAngleWebGpuDisplay(op, buffer.Id, first, second);
        return result == 0 ? 0 : DisplayError(result);
    }

    private static int DisplayError(int status) => status == -1 ? -(int)Errno.EOPNOTSUPP : -(int)Errno.EIO;

    [JSImport("commandAngleWebGpuDisplay", "podish-worker.mjs")]
    private static partial int CommandAngleWebGpuDisplay(int op, int id, int first, int second);

    [JSImport("drawAngleWebGpuProbe", "podish-worker.mjs")]
    internal static partial int DrawAngleWebGpuProbe(int esMajor, int foreground, int background, nint pixels);
}
