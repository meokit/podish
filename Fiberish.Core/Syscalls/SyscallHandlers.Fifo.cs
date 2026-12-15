using Fiberish.Core;
using Fiberish.Native;
using Fiberish.VFS;

namespace Fiberish.Syscalls;

internal enum FifoOpenCheckpoint { Reserved, Attached, BeforePublish }

public partial class SyscallManager
{
    internal Action<FifoOpenCheckpoint>? FifoOpenFaultForTesting { get; set; }

    private ValueTask<int> OpenNamedFifo(Dentry dentry, FileFlags flags, Mount mount, FiberTask task)
    {
        var table = GetTaskFdTable(task);
        var fd = table.Reserve(task.Process.TryGetResourceLimit(LinuxConstants.RLIMIT_NOFILE, out var limit)
            ? limit.Soft : ulong.MaxValue);
        if (fd < 0) return ValueTask.FromResult(fd);

        var inode = dentry.Inode!;
        // Reserve without publishing a file: siblings must not fget/close an
        // incompletely opened FIFO, and concurrent opens cannot steal its fd.
        table.AddRef();
        LinuxFile? file = null;
        var transferred = false;
        try
        {
            FifoOpenFaultForTesting?.Invoke(FifoOpenCheckpoint.Reserved);
            file = new LinuxFile(dentry, flags, mount) { SuppressCloseNotification = true };
            PipeInode pipe;
            lock (inode.NamedPipeGate)
            {
#if FIBER_NATIVE_KERNEL
                var current = inode.NamedPipe;
                var plan = NativePipe.FifoOpenPlan(current != null, current?.HasReaders == true,
                    (int)(flags & FileFlags.O_ACCMODE), (flags & FileFlags.O_NONBLOCK) != 0);
                if (plan < 0) return ValueTask.FromResult(plan);
                pipe = plan != 0 ? inode.NamedPipe = new PipeInode(task.CommonKernel, false, inode) : current!;
#else
                if ((flags & FileFlags.O_ACCMODE) == FileFlags.O_WRONLY &&
                    (flags & FileFlags.O_NONBLOCK) != 0 && inode.NamedPipe?.HasReaders != true)
                    return ValueTask.FromResult(-(int)Errno.ENXIO);
                pipe = inode.NamedPipe ??= new PipeInode(task.CommonKernel, false, inode);
#endif
                pipe.Open(file);
                file.NamedPipe = pipe;
            }
            FifoOpenFaultForTesting?.Invoke(FifoOpenCheckpoint.Attached);
            if (pipe.NeedsOpenPeer(file))
            {
                var pending = new PendingOpen(table, task, file, fd);
                transferred = true;
                return CompleteReservedOpen(pending, truncate: false);
            }
            PublishReservedOpen(table, file, fd);
            file = null;
            return ValueTask.FromResult(fd);
        }
        finally
        {
            if (!transferred)
            {
                file?.Close();
                lock (inode.NamedPipeGate) inode.NamedPipe?.ReleaseIfUnopened();
                table.Unreserve(fd);
                ReleaseFdTable(table, task.Process);
            }
        }
    }
}
