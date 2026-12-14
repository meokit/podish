using Fiberish.Core;
using Fiberish.VFS;

namespace Fiberish.Syscalls;

public partial class SyscallManager
{
    // Linux fget semantics: descriptor removal must not release an in-flight
    // open description. Ready I/O needs only these stack-local reference pins;
    // allocate retirement cleanup only when an operation really suspends.
    private struct FileIoLease : IDisposable
    {
        private LinuxFile? _first;
        private LinuxFile? _second;

        public FileIoLease(LinuxFile first, LinuxFile? second = null)
        {
            _first = first;
            _second = ReferenceEquals(first, second) ? null : second;
            first.Get();
            _second?.Get();
        }

        private FileIoLease(LinuxFile first, LinuxFile? second, bool alreadyPinned)
        {
            _first = first;
            _second = ReferenceEquals(first, second) ? null : second;
        }

        public static bool TryAcquire(SyscallManager sm, int fd, out LinuxFile? file, out FileIoLease lease,
            FiberTask? task = null)
        {
#if FIBER_NATIVE_KERNEL
            var table = task == null ? sm.CurrentFdTable : sm.GetTaskFdTable(task);
            file = table.PinFile(fd);
            lease = file == null ? default : new FileIoLease(file, null, true);
#else
            file = sm.GetFD(fd, task);
            lease = file == null ? default : new FileIoLease(file);
#endif
            return file != null;
        }

        public static bool TryAcquirePair(SyscallManager sm, int firstFd, int secondFd,
            out LinuxFile? first, out LinuxFile? second, out FileIoLease lease)
        {
#if FIBER_NATIVE_KERNEL
            var pinned = sm.CurrentFdTable.PinPair(firstFd, secondFd, out first, out second, out var rollback);
            rollback?.Close();
            lease = pinned ? new FileIoLease(first!, second, true) : default;
            return pinned;
#else
            first = sm.GetFD(firstFd);
            second = sm.GetFD(secondFd);
            var found = first != null && second != null;
            lease = found ? new FileIoLease(first!, second) : default;
            return found;
#endif
        }

#if FIBER_NATIVE_KERNEL
        public LinuxFile DetachFirst()
        {
            var file = _first ?? throw new InvalidOperationException("No pinned file to transfer.");
            if (_second != null) throw new InvalidOperationException("Cannot transfer a pair as one pin.");
            _first = null;
            return file;
        }
        public static FileIoLease FromPinned(LinuxFile file) => new(file, null, true);
#endif

        public ValueTask<T> Complete<T>(ValueTask<T> operation, FiberTask? task)
        {
            if (operation.IsCompleted) return operation;
            var pending = new PendingFileIo(_first!, _second);
            _first = _second = null;
            try { return CompletePinnedFileIo(operation, task, pending); }
            catch
            {
                pending.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            var first = _first;
            var second = _second;
            _first = _second = null;
            first?.Close();
            second?.Close();
        }
    }

    private static async ValueTask<T> CompletePinnedFileIo<T>(ValueTask<T> operation, FiberTask? task,
        PendingFileIo pending)
    {
        TaskAsyncOperationHandle? cleanup = null;
        try
        {
            if (task != null)
            {
                if (task.TryEnterAsyncOperation(null, out cleanup) && cleanup != null)
                    cleanup.TryAddRegistration(pending);
                else
                    pending.Dispose(); // Already retiring; its I/O continuation will not run.
            }
            return await operation;
        }
        finally
        {
            cleanup?.TryCompleteWithoutScheduling();
            pending.Dispose();
        }
    }

    private sealed class PendingFileIo(LinuxFile first, LinuxFile? second) : ITaskAsyncRegistration
    {
        private LinuxFile? _first = first;
        private LinuxFile? _second = second;
        public bool IsActive => _first != null;
        public void Cancel() => Dispose();
        public void Dispose()
        {
            Interlocked.Exchange(ref _first, null)?.Close();
            Interlocked.Exchange(ref _second, null)?.Close();
        }
    }
}
