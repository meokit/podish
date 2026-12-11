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

    internal static void Register(KernelRuntime runtime, bool hardwareDisplay, BrowserAngleSyncTransport? transport)
    {
        if (hardwareDisplay)
        {
            ArgumentNullException.ThrowIfNull(transport);
            runtime.Syscalls.RegisterVirtualCharacterDevice("podish-angle-webgpu", sb => new DisplayInode(sb, transport));
        }
        else
            runtime.Syscalls.RegisterVirtualCharacterDevice("podish-angle-webgpu", sb => new ProbeInode(sb));
    }

    private sealed class Buffer
    {
        internal int Id;
        internal BrowserAngleSyncTransport.Cleanup? Cleanup;
    }

    internal static int GetBufferId(LinuxFile? file) => file?.PrivateData is Buffer buffer ? buffer.Id : 0;

    // Hardware display always belongs to the single shared sync transaction
    // gate; the standalone triangle probe is not a GLES transport.
    private sealed class DisplayInode : Inode, ICooperativeHostIoctl
    {
        private readonly BrowserAngleSyncTransport transport;

        internal DisplayInode(SuperBlock sb, BrowserAngleSyncTransport transport)
        {
            this.transport = transport;
            SuperBlock = sb;
            Type = InodeType.CharDev;
            Ino = 0x5048;
            Mode = 0x1b6;
            Rdev = 0xf001;
            SetInitialLinkCount(1, "ANGLE WebGPU display");
        }

        public override void Open(LinuxFile file)
        {
            base.Open(file);
            var buffer = new Buffer();
            file.PrivateData = buffer;
            buffer.Cleanup = transport.RegisterCleanup(async () =>
            {
                if (buffer.Id > 0) await transport.DisplayAsync(Destroy, buffer.Id);
                buffer.Id = 0;
            }, false);
        }

        public override void Release(LinuxFile file)
        {
            if (file.PrivateData is Buffer { Cleanup: { } cleanup })
                transport.Release(cleanup);
            base.Release(file);
        }

        public override int Ioctl(LinuxFile file, FiberTask task, uint request, ulong address) =>
            -(int)Errno.EOPNOTSUPP;

        public async ValueTask<int> IoctlAsync(LinuxFile file, FiberTask task, uint request, ulong address)
        {
            if (request != DisplayBuffer || file.PrivateData is not Buffer buffer) return -(int)Errno.ENOTTY;
            var packet = new byte[24];
            if (address == 0 || !task.CPU.CopyFromUser(address, packet)) return -(int)Errno.EFAULT;
            var access = new BrowserAngleSyncTransport.GuestAccess(task);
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

    private sealed class ProbeInode : Inode
    {
        internal ProbeInode(SuperBlock sb)
        {
            SuperBlock = sb;
            Type = InodeType.CharDev;
            Ino = 0x5048;
            Mode = 0x180;
            Rdev = 0xf001;
            SetInitialLinkCount(1, "ANGLE WebGPU triangle probe");
        }

        public override unsafe int Ioctl(LinuxFile file, FiberTask task, uint request, ulong address)
        {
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

    private static int DisplayError(int status) => status == -1 ? -(int)Errno.EOPNOTSUPP : -(int)Errno.EIO;

    [JSImport("drawAngleWebGpuProbe", "podish-worker.mjs")]
    internal static partial int DrawAngleWebGpuProbe(int esMajor, int foreground, int background, nint pixels);
}
