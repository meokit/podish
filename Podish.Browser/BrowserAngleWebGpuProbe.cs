using System.Buffers.Binary;
using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.VFS;

namespace Podish.Browser;

[SupportedOSPlatform("browser")]
internal static partial class BrowserAngleWebGpuProbe
{
    private const uint DrawTriangle = 0xc0185048;
    private const uint AbiVersion = 1;

    internal static void Register(KernelRuntime runtime) =>
        runtime.Syscalls.RegisterVirtualCharacterDevice("podish-angle-webgpu", sb => new DeviceInode(sb));

    private sealed class DeviceInode : Inode
    {
        internal DeviceInode(SuperBlock superBlock)
        {
            SuperBlock = superBlock;
            Type = InodeType.CharDev;
            Ino = 0x5048;
            Mode = 0x180; // 0600
            Rdev = 0xf001;
            SetInitialLinkCount(1, "ANGLE WebGPU probe registration");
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

    [JSImport("drawAngleWebGpuProbe", "podish-worker.mjs")]
    internal static partial int DrawAngleWebGpuProbe(int esMajor, int foreground, int background, nint pixels);
}
