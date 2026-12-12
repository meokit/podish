using System.Buffers.Binary;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.VFS;

namespace Fiberish.Syscalls;

public partial class SyscallManager
{
    internal static ICheckpointFileWait RestoreNetstackAcceptWait(FiberTask task, CheckpointWait wait)
    {
        if (wait.Kind != "netstack-accept" || wait.FileTimed || wait.FileDescriptor < 0 || wait.Ordinal < 0 ||
            wait.FileData?.Length != 12 || task.Process.Syscalls.GetFD(wait.FileDescriptor, task) is not { } file ||
            file.IsPathOnly || file.IoInode is not NetstackSocketInode inode || !inode.CanCheckpointAccept ||
            inode.CheckpointAcceptWaiterCount != wait.Ordinal)
            throw new InvalidDataException("Invalid netstack accept wait.");
        inode.ValidateCheckpointAcceptWaiters();
        ulong addressLength = BinaryPrimitives.ReadUInt64LittleEndian(wait.FileData);
        int flags = BinaryPrimitives.ReadInt32LittleEndian(wait.FileData.AsSpan(8));
        if (ValidateOptionalSockaddrPair(wait.FileArgument, addressLength) != 0)
            throw new InvalidDataException("Invalid netstack accept arguments.");
        return new CheckpointNetstackAcceptWait(task.Process.Syscalls, task, file, inode, wait.FileDescriptor, wait.FileArgument, addressLength, flags);
    }

    private sealed class CheckpointNetstackAcceptWait : ICheckpointFileWait, IDisposable
    {
        private readonly FiberTask _task;
        private readonly SyscallManager _manager;
        private readonly NetstackSocketInode _inode;
        private readonly int _fd, _flags;
        private readonly ulong _address, _addressLength;
        private LinuxFile? _file;
        internal CheckpointNetstackAcceptWait(SyscallManager manager, FiberTask task, LinuxFile file, NetstackSocketInode inode,
            int fd, ulong address, ulong addressLength, int flags)
        {
            _manager = manager; _task = task; _file = file; _inode = inode; _fd = fd; _address = address;
            _addressLength = addressLength; _flags = flags; file.Get();
        }
        public CheckpointWait Capture()
        {
            if (_file == null || !ReferenceEquals(_manager.GetFD(_fd, _task), _file) ||
                !_inode.CanCheckpointAccept)
                throw new CheckpointNotQuiescentException("Netstack accept listener changed while waiting.");
            var data = new byte[12];
            BinaryPrimitives.WriteUInt64LittleEndian(data, _addressLength);
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(8), _flags);
            return new CheckpointWait { Kind = "netstack-accept", FileDescriptor = _fd, FileArgument = _address,
                FileData = data, Ordinal = _inode.CheckpointAcceptOrdinal(_task) };
        }
        public IDisposable Register(Action ready) => _inode.RegisterCheckpointAccept(_file!, _task, ready);
        public int? Complete(WakeReason reason)
        {
            if (reason == WakeReason.Signal)
                return _inode.CheckpointAcceptInterruptIsEintr ? -(int)Errno.EINTR : -(int)Errno.ERESTARTSYS;
            if (!_inode.CheckpointAcceptReady) return null;
            var file = _file!;
            return _manager.CompleteAcceptedSocket(_task, file, _flags, _address, _addressLength,
                _inode.TryCheckpointAccept(file, _task, _flags));
        }
        public void Dispose()
        {
            _inode.ReleaseCheckpointAccept(_task);
            Interlocked.Exchange(ref _file, null)?.Close();
        }
    }
}
