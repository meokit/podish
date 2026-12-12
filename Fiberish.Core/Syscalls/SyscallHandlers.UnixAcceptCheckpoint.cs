using System.Buffers.Binary;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.VFS;

namespace Fiberish.Syscalls;

public partial class SyscallManager
{
    internal static ICheckpointFileWait RestoreUnixAcceptWait(FiberTask task, CheckpointWait wait)
    {
        if (wait.Kind != "unix-accept" || wait.FileDescriptor < 0 || wait.FileData?.Length != 12 ||
            task.Process.Syscalls.GetFD(wait.FileDescriptor, task) is not { } file ||
            file.IoInode is not UnixSocketInode inode || !inode.CanCaptureCheckpointAccept)
            throw new InvalidDataException("Invalid Unix accept wait.");
        var addressLength = BinaryPrimitives.ReadUInt64LittleEndian(wait.FileData);
        var flags = BinaryPrimitives.ReadInt32LittleEndian(wait.FileData.AsSpan(8));
        if (ValidateOptionalSockaddrPair(wait.FileArgument, addressLength) != 0 || (file.Flags & FileFlags.O_PATH) != 0)
            throw new InvalidDataException("Invalid Unix accept arguments.");
        return new CheckpointUnixAcceptWait(task, file, inode, wait.FileDescriptor, wait.FileArgument,
            addressLength, flags, wait.FileTimed);
    }

    private sealed class CheckpointUnixAcceptWait(FiberTask task, LinuxFile file, UnixSocketInode inode,
        int fd, ulong address, ulong addressLength, int flags, bool timed) : ICheckpointFileWait
    {
        public CheckpointWait Capture()
        {
            if (!ReferenceEquals(task.Process.Syscalls.GetFD(fd, task), file) || !inode.CanCaptureCheckpointAccept)
                throw new CheckpointNotQuiescentException("Unix accept listener changed while waiting.");
            var data = new byte[12];
            BinaryPrimitives.WriteUInt64LittleEndian(data, addressLength);
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(8), flags);
            return new CheckpointWait { Kind = "unix-accept", FileDescriptor = fd, FileArgument = address,
                FileData = data, FileTimed = timed };
        }

        public IDisposable Register(Action ready) => inode.RegisterCheckpointAccept(task, ready);

        public int? Complete(WakeReason reason)
        {
            if (reason == WakeReason.Signal) return timed ? -(int)Errno.EINTR : -(int)Errno.ERESTARTSYS;
            var rc = inode.TryCheckpointAccept(out var accepted, out _);
            if (rc == 0)
                return task.Process.Syscalls.CompleteAcceptedSocket(task, file, flags, address, addressLength,
                    new AcceptedSocketResult(0, accepted, null, accepted!.GetPeerSunPathRaw()));
            if (rc != -(int)Errno.EAGAIN || reason == WakeReason.Timer || (file.Flags & FileFlags.O_NONBLOCK) != 0)
                return rc;
            return null;
        }
    }
}
