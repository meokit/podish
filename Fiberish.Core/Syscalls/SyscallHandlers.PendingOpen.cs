using Fiberish.Core;
using Fiberish.Native;
using Fiberish.VFS;

namespace Fiberish.Syscalls;

public partial class SyscallManager
{
    private ValueTask<int> OpenSilkFile(Dentry dentry, FileFlags flags, Mount mount, FiberTask task, bool truncate)
    {
        var table = GetTaskFdTable(task);
        var fd = table.Reserve(GetNoFileLimit(task.Process));
        if (fd < 0) return ValueTask.FromResult(fd);

        // The uninstalled description pins the dentry, mount and exact inode
        // across O_TRUNC and open. No path lookup is repeated after suspension.
        table.AddRef();
        LinuxFile? file = null;
        try
        {
            file = new LinuxFile(dentry, flags, mount) { SuppressCloseNotification = true };
            var pending = new PendingOpen(table, task, file, fd);
            return CompleteReservedOpen(pending, truncate);
        }
        catch
        {
            try { file?.Close(); }
            finally
            {
                table.Unreserve(fd);
                ReleaseFdTable(table, task.Process);
            }
            throw;
        }
    }

    private void PublishReservedOpen(SharedFdTable table, LinuxFile file, int fd)
    {
        if (file.NamedPipe != null) FifoOpenFaultForTesting?.Invoke(FifoOpenCheckpoint.BeforePublish);
        table.PublishReserved(fd, file, (file.Flags & FileFlags.O_CLOEXEC) != 0);
        try { InotifyEvents.RaiseChild(file.Dentry, file.OpenedInode, LinuxConstants.IN_OPEN); }
        catch
        {
            table.Remove(fd, file);
            throw;
        }
        file.SuppressCloseNotification = false;
    }

    private async ValueTask<int> CompleteReservedOpen(PendingOpen pending, bool truncate)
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
            if (truncate)
            {
                var result = await pending.StartTruncate(CreateFileMutationContext(task.CPU, task.Process));
                if (result != 0) return result;
            }
            var rc = await pending.StartOpen();
            // Truncation has committed. Replaying it could erase a later write.
            if (truncate && rc == -(int)Errno.ERESTARTSYS) return -(int)Errno.EINTR;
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

    private sealed class PendingOpen(SharedFdTable table,
        FiberTask task, LinuxFile file, int fd) : ITaskAsyncRegistration
    {
        private readonly Lock _gate = new();
        private SharedFdTable? _table = table;
        private LinuxFile? _file = file;
        public FiberTask Task { get; } = task;
        public int Fd { get; } = fd;
        public bool IsActive { get { lock (_gate) return _table != null; } }
        public void Cancel() => Dispose();

        public ValueTask<int> StartTruncate(FileMutationContext context)
        {
            lock (_gate)
                return _file?.OpenedInode is SilkInode silk
                    ? silk.ResizePayloadAsync(Task, 0, context)
                    : ValueTask.FromResult(-(int)Errno.ERESTARTSYS);
        }

        public ValueTask<int> StartOpen()
        {
            lock (_gate)
            {
                if (_file == null) return ValueTask.FromResult(-(int)Errno.ERESTARTSYS);
                return _file.NamedPipe is { } pipe
                    ? pipe.WaitForOpenPeer(_file, Task)
                    : ((SilkInode)_file.OpenedInode!).OpenPayloadAsync(Task, _file);
            }
        }

        public bool TryPublish(SyscallManager manager)
        {
            lock (_gate)
            {
                if (_table == null || _file == null || Task.Exited || Task.IsRetiring) return false;
                manager.PublishReservedOpen(_table, _file, Fd);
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
            try { ownedFile?.Close(); }
            finally
            {
                ownedTable.Unreserve(Fd);
                ReleaseFdTable(ownedTable, Task.Process);
            }
        }
    }
}
