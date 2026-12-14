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
#if FIBER_AARCH64_SMP || FIBER_NATIVE_KERNEL
        var fd = table.Reserve(task.Process.TryGetResourceLimit(LinuxConstants.RLIMIT_NOFILE, out var limit)
            ? limit.Soft : ulong.MaxValue);
        if (fd < 0) return ValueTask.FromResult(fd);
#else
        var fd = 0;
        while (table.Fds.ContainsKey(fd) || table.IsReserved(fd)) fd++;
        if (task.Process.TryGetResourceLimit(LinuxConstants.RLIMIT_NOFILE, out var limit) &&
            (ulong)fd >= limit.Soft)
            return ValueTask.FromResult(-(int)Errno.EMFILE);
#endif

        var inode = dentry.Inode!;
        // Reserve without publishing a file: siblings must not fget/close an
        // incompletely opened FIFO, and concurrent opens cannot steal its fd.
#if !FIBER_AARCH64_SMP && !FIBER_NATIVE_KERNEL
        table.Reserve(fd);
#endif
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
                var pending = new PendingFifoOpen(table, task, file, fd);
                transferred = true;
                return CompleteFifoOpen(pending, pipe);
            }
            PublishFifo(table, file, fd);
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

    private void PublishFifo(SharedFdTable table, LinuxFile file, int fd)
    {
        FifoOpenFaultForTesting?.Invoke(FifoOpenCheckpoint.BeforePublish);
#if FIBER_AARCH64_SMP || FIBER_NATIVE_KERNEL
        table.PublishReserved(fd, file, (file.Flags & FileFlags.O_CLOEXEC) != 0);
        try { InotifyEvents.RaiseChild(file.Dentry, file.OpenedInode, LinuxConstants.IN_OPEN); }
        catch
        {
            table.Remove(fd);
            throw;
        }
#else
        try
        {
            if ((file.Flags & FileFlags.O_CLOEXEC) != 0) table.CloseOnExec.Add(fd);
            table.Fds.Add(fd, file);
            InotifyEvents.RaiseChild(file.Dentry, file.OpenedInode, LinuxConstants.IN_OPEN);
        }
        catch
        {
            table.CloseOnExec.Remove(fd);
            table.Fds.Remove(fd);
            throw;
        }
#endif
        file.SuppressCloseNotification = false;
    }

    private async ValueTask<int> CompleteFifoOpen(PendingFifoOpen pending, PipeInode pipe)
    {
        var task = pending.Task;
        TaskAsyncOperationHandle? operation = null;
        try
        {
            // A retiring task does not resume its async state machine. Register
            // resource ownership separately so retirement still rolls back open.
            if (!task.TryEnterAsyncOperation(null, out operation) || operation == null)
                return -(int)Errno.ERESTARTSYS;
            if (!operation.TryAddRegistration(pending)) return -(int)Errno.ERESTARTSYS;
            var rc = await pending.StartWait(pipe);
            if (rc != 0) return rc;
            return pending.TryPublish(this) ? pending.Fd : -(int)Errno.ERESTARTSYS;
        }
        catch (Exception ex)
        {
            return MapSyscallExceptionToErrno(ex);
        }
        finally
        {
            operation?.TryCompleteWithoutScheduling();
            pending.Dispose();
        }
    }

    private sealed class PendingFifoOpen(SharedFdTable table,
        FiberTask task, LinuxFile file, int fd) : ITaskAsyncRegistration
    {
        private readonly Lock _gate = new();
        private SharedFdTable? _table = table;
        private LinuxFile? _file = file;
        public FiberTask Task { get; } = task;
        public int Fd { get; } = fd;
        public bool IsActive { get { lock (_gate) return _table != null; } }
        public void Cancel() => Dispose();

        public ValueTask<int> StartWait(PipeInode pipe)
        {
            lock (_gate)
                return _file == null ? ValueTask.FromResult(-(int)Errno.ERESTARTSYS) : pipe.WaitForOpenPeer(_file, Task);
        }

        public bool TryPublish(SyscallManager manager)
        {
            lock (_gate)
            {
                if (_table == null || _file == null || Task.Exited || Task.IsRetiring) return false;
                manager.PublishFifo(_table, _file, Fd);
                _file = null; // descriptor table owns the reference
                return true;
            }
        }

        public void Dispose()
        {
            SharedFdTable? ownedTable;
            LinuxFile? ownedFile;
            lock (_gate)
            {
                ownedTable = _table;
                if (ownedTable == null) return;
                _table = null;
                ownedFile = _file;
                _file = null;
            }
            ownedFile?.Close();
            ownedTable.Unreserve(Fd);
            ReleaseFdTable(ownedTable, Task.Process);
        }
    }
}
