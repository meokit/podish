using Fiberish.Core;
using Fiberish.Native;
using Fiberish.VFS;

namespace Fiberish.Syscalls;

public partial class SyscallManager
{
    internal static ICheckpointFileWait RestoreInotifyRead(FiberTask task, CheckpointWait wait)
    {
#if FIBER_NATIVE_KERNEL
        if (wait.Kind != "inotify-read" || wait.FileTimed || wait.FileDescriptor < 0 || wait.Bitset == 0 ||
            wait.Ordinal < 0 || wait.FileData != null ||
            !FileIoLease.TryAcquire(task.Process.Syscalls, wait.FileDescriptor, out var file, out var lease, task))
            throw new InvalidDataException("Invalid inotify read wait.");
        try
        {
            if (file!.IsPathOnly || (file.Flags & FileFlags.O_ACCMODE) == FileFlags.O_WRONLY ||
                (file.Flags & FileFlags.O_NONBLOCK) != 0 || file.IoInode is not InotifyInode inotify ||
                !inotify.CanStartCheckpointRead || inotify.CheckpointReadWaiterCount != wait.Ordinal)
                throw new InvalidDataException("Invalid inotify read wait.");
            inotify.ValidateCheckpointReadQueue();
            var result = new CheckpointInotifyRead(task, file, inotify, wait.FileDescriptor, wait.FileArgument, wait.Bitset);
            _ = lease.DetachFirst();
            return result;
        }
        finally { lease.Dispose(); }
#else
        if (wait.Kind != "inotify-read" || wait.FileTimed || wait.FileDescriptor < 0 || wait.Bitset == 0 ||
            wait.Ordinal < 0 ||
            wait.FileData != null || task.Process.Syscalls.GetFD(wait.FileDescriptor, task) is not { } file ||
            file.IsPathOnly || (file.Flags & FileFlags.O_ACCMODE) == FileFlags.O_WRONLY ||
            (file.Flags & FileFlags.O_NONBLOCK) != 0 || file.IoInode is not InotifyInode inotify ||
            !inotify.CanStartCheckpointRead || inotify.CheckpointReadWaiterCount != wait.Ordinal)
            throw new InvalidDataException("Invalid inotify read wait.");
        inotify.ValidateCheckpointReadQueue();
        return new CheckpointInotifyRead(task, file, inotify, wait.FileDescriptor, wait.FileArgument, wait.Bitset);
#endif
    }

    private sealed class CheckpointInotifyRead : ICheckpointDeferredFileWait, IDisposable
    {
        private readonly FiberTask _task;
        private readonly InotifyInode _inotify;
        private readonly int _fd;
        private readonly ulong _address;
        private readonly uint _count;
        private LinuxFile? _file;

        internal CheckpointInotifyRead(FiberTask task, LinuxFile file, InotifyInode pipe, int fd, ulong address, uint count)
        {
            _task = task; _file = file; _inotify = pipe; _fd = fd; _address = address; _count = count;
#if !FIBER_NATIVE_KERNEL
            file.Get();
#endif
        }
        public CheckpointWait Capture()
        {
            if (_file == null || !ReferenceEquals(_task.Process.Syscalls.GetFD(_fd, _task), _file) ||
                !_inotify.CanStartCheckpointRead || (_file.Flags & FileFlags.O_NONBLOCK) != 0)
                throw new CheckpointNotQuiescentException("Inotify read no longer has its original blocked state.");
            return new CheckpointWait { Kind = "inotify-read", FileDescriptor = _fd, FileArgument = _address,
                Bitset = _count, Ordinal = _inotify.CheckpointReadOrdinal(_task) };
        }
        public IDisposable Register(Action ready) => _inotify.RegisterCheckpointRead(_file!, _task, ready);
        public bool NeedsDeferredCompletion(WakeReason reason) => reason != WakeReason.Signal &&
            !_inotify.CanStartCheckpointRead;
        public int? Complete(WakeReason reason) => reason == WakeReason.Signal ? -(int)Errno.ERESTARTSYS :
            (_file!.Flags & FileFlags.O_NONBLOCK) != 0 ? -(int)Errno.EAGAIN : null;
        public ValueTask<int> CompleteDeferred()
        {
            var file = _file ?? throw new InvalidOperationException("Inotify read is retired.");
            Iovec[] iovs = [new Iovec { BaseAddr = _address, Len = _count }];
            return DoReadVCore(_task.CPU, file, iovs, 1, -1, 0);
        }
        public void Dispose() => Interlocked.Exchange(ref _file, null)?.Close();
    }
}
