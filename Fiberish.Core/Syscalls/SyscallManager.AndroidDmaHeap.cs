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
#if FIBER_AARCH64_SMP || FIBER_NATIVE_KERNEL
        var fd = table.Reserve(limit);
        if (fd < 0) return fd;
#else
        var fd = 0;
        while ((ulong)fd < limit && (table.Fds.ContainsKey(fd) || table.IsReserved(fd))) fd++;
        if ((ulong)fd >= limit) return -(int)Errno.EMFILE;
        table.Reserve(fd);
#endif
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
#if FIBER_AARCH64_SMP || FIBER_NATIVE_KERNEL
            table.PublishReserved(fd, buffer, closeOnExec);
#else
            table.Fds.Add(fd, buffer);
            if (closeOnExec) table.CloseOnExec.Add(fd);
#endif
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
