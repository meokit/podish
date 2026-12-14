using System.Buffers.Binary;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.VFS;

namespace Fiberish.Syscalls;

public partial class SyscallManager
{
    public void RegisterAndroidDmaHeap()
    {
        RegisterVirtualCharacterDevice("dma_heap/system", sb => new DmaHeapDeviceInode(sb));
    }

    internal int AllocateDmaHeapBuffer(FiberTask task, ulong length, FileFlags flags, ulong fdAddress)
    {
        var table = GetTaskFdTable(task);
        var limit = task.Process.TryGetResourceLimit(LinuxConstants.RLIMIT_NOFILE, out var resourceLimit)
            ? resourceLimit.Soft : ulong.MaxValue;
        var fd = table.Reserve(limit);
        if (fd < 0) return fd;
        LinuxFile? buffer = null;
        try
        {
            using var backing = MemoryContext.CreateDmaHeapBackingFile(length, flags, task.Process.EUID, task.Process.EGID,
                AnonMount);
            buffer = DmaHeapDeviceInode.CreateBufferFile(backing, flags);

            Span<byte> value = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(value, fd);
            if (!task.CPU.CopyToUser(fdAddress, value)) return -(int)Errno.EFAULT;
            var closeOnExec = (flags & FileFlags.O_CLOEXEC) != 0;
            table.PublishReserved(fd, buffer, closeOnExec);
            buffer = null;
            return 0;
        }
        finally
        {
            table.Unreserve(fd);
            buffer?.Close();
        }
    }
}
