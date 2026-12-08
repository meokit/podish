using System.Buffers.Binary;
using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.VFS;
using Podish.Core.Graphics;

namespace Podish.Browser;

internal static partial class BrowserAngleWebGpuProbe
{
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
}
