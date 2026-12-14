using Fiberish.Core;
using Fiberish.Native;
using Fiberish.VFS;

namespace Fiberish.Syscalls;

public partial class SyscallManager
{
    internal static ICheckpointFileWait RestorePipeRead(FiberTask task, CheckpointWait wait)
    {
#if FIBER_NATIVE_KERNEL
        if (wait.Kind != "pipe-read" || wait.FileTimed || wait.FileDescriptor < 0 || wait.Bitset == 0 ||
            wait.Ordinal < 0 || wait.FileData != null ||
            !FileIoLease.TryAcquire(task.Process.Syscalls, wait.FileDescriptor, out var file, out var lease, task))
            throw new InvalidDataException("Invalid pipe read wait.");
        try
        {
            if (file!.IsPathOnly || (file.Flags & FileFlags.O_ACCMODE) == FileFlags.O_WRONLY ||
                (file.Flags & FileFlags.O_NONBLOCK) != 0 || file.IoInode is not PipeInode pipe ||
                !pipe.CanStartCheckpointRead || pipe.CheckpointReadWaiterCount != wait.Ordinal)
                throw new InvalidDataException("Invalid pipe read wait.");
            pipe.ValidateCheckpointReadQueue();
            var result = new CheckpointPipeRead(task, file, pipe, wait.FileDescriptor, wait.FileArgument, wait.Bitset);
            _ = lease.DetachFirst();
            return result;
        }
        finally { lease.Dispose(); }
#else
        if (wait.Kind != "pipe-read" || wait.FileTimed || wait.FileDescriptor < 0 || wait.Bitset == 0 ||
            wait.Ordinal < 0 ||
            wait.FileData != null || task.Process.Syscalls.GetFD(wait.FileDescriptor, task) is not { } file ||
            file.IsPathOnly || (file.Flags & FileFlags.O_ACCMODE) == FileFlags.O_WRONLY ||
            (file.Flags & FileFlags.O_NONBLOCK) != 0 || file.IoInode is not PipeInode pipe ||
            !pipe.CanStartCheckpointRead || pipe.CheckpointReadWaiterCount != wait.Ordinal)
            throw new InvalidDataException("Invalid pipe read wait.");
        pipe.ValidateCheckpointReadQueue();
        return new CheckpointPipeRead(task, file, pipe, wait.FileDescriptor, wait.FileArgument, wait.Bitset);
#endif
    }

    private sealed class CheckpointPipeRead : ICheckpointDeferredFileWait, IDisposable
    {
        private readonly FiberTask _task;
        private readonly PipeInode _pipe;
        private readonly int _fd;
        private readonly ulong _address;
        private readonly uint _count;
        private LinuxFile? _file;

        internal CheckpointPipeRead(FiberTask task, LinuxFile file, PipeInode pipe, int fd, ulong address, uint count)
        {
            _task = task; _file = file; _pipe = pipe; _fd = fd; _address = address; _count = count;
#if !FIBER_NATIVE_KERNEL
            file.Get();
#endif
        }
        public CheckpointWait Capture()
        {
            if (_file == null || !ReferenceEquals(_task.Process.Syscalls.GetFD(_fd, _task), _file) ||
                !_pipe.CanStartCheckpointRead || (_file.Flags & FileFlags.O_NONBLOCK) != 0)
                throw new CheckpointNotQuiescentException("Pipe read no longer has its original blocked state.");
            return new CheckpointWait { Kind = "pipe-read", FileDescriptor = _fd, FileArgument = _address,
                Bitset = _count, Ordinal = _pipe.CheckpointReadOrdinal(_task) };
        }
        public IDisposable Register(Action ready) => _pipe.RegisterCheckpointRead(_task, ready);
        public bool NeedsDeferredCompletion(WakeReason reason) => reason != WakeReason.Signal &&
            _pipe.PeekReadableLength(1) != -(int)Errno.EAGAIN;
        public int? Complete(WakeReason reason) => reason == WakeReason.Signal ? -(int)Errno.ERESTARTSYS :
            (_file!.Flags & FileFlags.O_NONBLOCK) != 0 ? -(int)Errno.EAGAIN : null;
        public ValueTask<int> CompleteDeferred()
        {
            var file = _file ?? throw new InvalidOperationException("Pipe read is retired.");
            Iovec[] iovs = [new Iovec { BaseAddr = _address, Len = _count }];
            return DoReadVCore(_task.CPU, file, iovs, 1, -1, 0);
        }
        public void Dispose() => Interlocked.Exchange(ref _file, null)?.Close();
    }
}
