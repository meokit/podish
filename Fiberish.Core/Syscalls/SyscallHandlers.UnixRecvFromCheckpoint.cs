using System.Buffers.Binary;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.VFS;

namespace Fiberish.Syscalls;

public partial class SyscallManager
{
    private bool TryBeginCheckpointUnixRecvFrom(Engine engine, int fd, ulong buffer, uint count, int flags,
        ulong address, ulong addressLength, out ValueTask<int> result)
    {
        result = default;
#if FIBER_NATIVE_KERNEL
        if (engine.Owner is not FiberTask task || count == 0 || count > MaximumCheckpointUnixReceive ||
            ValidateOptionalSockaddrPair(address, addressLength) != 0 ||
            !FileIoLease.TryAcquire(this, fd, out var file, out var lease, task)) return false;
        try
        {
            if (file!.IsPathOnly || file.OpenedInode is not UnixSocketInode socket ||
                !socket.CanStartCheckpointReceive || (file.Flags & FileFlags.O_NONBLOCK) != 0 ||
                !IsSupportedCheckpointRecvFromFlags(socket, flags, address, addressLength)) return false;
            if (addressLength != 0)
            {
                Span<byte> length = stackalloc byte[4];
                if (!engine.CopyFromUser(addressLength, length) || BinaryPrimitives.ReadInt32LittleEndian(length) < 0)
                    return false;
            }
            var wait = new CheckpointUnixRecvFrom(this, task, file, socket, fd, buffer, count, flags, address, addressLength);
            _ = lease.DetachFirst();
            try { if (task.TryWaitFile(wait, out result)) { socket.NotifyCheckpointReceiveBlocked(); return true; } }
            catch { wait.Dispose(); throw; }
            wait.Dispose();
            return false;
        }
        finally { lease.Dispose(); }
#else
        if (engine.Owner is not FiberTask task || count == 0 || count > MaximumCheckpointUnixReceive ||
            ValidateOptionalSockaddrPair(address, addressLength) != 0 ||
            GetFD(fd, task) is not { } file || file.IsPathOnly || file.OpenedInode is not UnixSocketInode socket ||
            !socket.CanStartCheckpointReceive || (file.Flags & FileFlags.O_NONBLOCK) != 0 ||
            !IsSupportedCheckpointRecvFromFlags(socket, flags, address, addressLength))
            return false;
        if (addressLength != 0)
        {
            Span<byte> length = stackalloc byte[4];
            if (!engine.CopyFromUser(addressLength, length) || BinaryPrimitives.ReadInt32LittleEndian(length) < 0)
                return false;
        }
        var wait = new CheckpointUnixRecvFrom(this, task, file, socket, fd, buffer, count, flags, address, addressLength);
        try { if (task.TryWaitFile(wait, out result)) { socket.NotifyCheckpointReceiveBlocked(); return true; } }
        catch { wait.Dispose(); throw; }
        wait.Dispose();
        return false;
#endif
    }

    private bool TryBeginCheckpointUnixRead(Engine engine, int fd, ulong buffer, uint count, out ValueTask<int> result)
    {
        result = default;
#if FIBER_NATIVE_KERNEL
        if (engine.Owner is not FiberTask task || count == 0 || count > MaximumCheckpointUnixReceive ||
            !FileIoLease.TryAcquire(this, fd, out var file, out var lease, task)) return false;
        try
        {
            if (file!.IsPathOnly || (file.Flags & FileFlags.O_ACCMODE) == FileFlags.O_WRONLY ||
                (file.Flags & FileFlags.O_NONBLOCK) != 0 || file.IoInode is not UnixSocketInode socket ||
                !ReferenceEquals(file.OpenedInode, socket) || socket.UnixSocketType != System.Net.Sockets.SocketType.Stream ||
                !socket.CanStartCheckpointReceive) return false;
            var wait = new CheckpointUnixRecvFrom(this, task, file, socket, fd, buffer, count, 0, 0, 0, isRead: true);
            _ = lease.DetachFirst();
            try { if (task.TryWaitFile(wait, out result)) { socket.NotifyCheckpointReceiveBlocked(); return true; } }
            catch { wait.Dispose(); throw; }
            wait.Dispose();
            return false;
        }
        finally { lease.Dispose(); }
#else
        if (engine.Owner is not FiberTask task || count == 0 || count > MaximumCheckpointUnixReceive ||
            GetFD(fd, task) is not { } file || file.IsPathOnly ||
            (file.Flags & FileFlags.O_ACCMODE) == FileFlags.O_WRONLY || (file.Flags & FileFlags.O_NONBLOCK) != 0 ||
            file.IoInode is not UnixSocketInode socket || !ReferenceEquals(file.OpenedInode, socket) ||
            socket.UnixSocketType != System.Net.Sockets.SocketType.Stream || !socket.CanStartCheckpointReceive)
            return false;
        var wait = new CheckpointUnixRecvFrom(this, task, file, socket, fd, buffer, count, 0, 0, 0, isRead: true);
        try { if (task.TryWaitFile(wait, out result)) { socket.NotifyCheckpointReceiveBlocked(); return true; } }
        catch { wait.Dispose(); throw; }
        wait.Dispose();
        return false;
#endif
    }

    internal static ICheckpointFileWait RestoreUnixRecvFrom(FiberTask task, CheckpointWait wait)
    {
        var isRead = wait.Kind == "unix-read";
#if FIBER_NATIVE_KERNEL
        if ((!isRead && wait.Kind != "unix-recvfrom") || wait.FileTimed || wait.FileDescriptor < 0 || wait.Ordinal < 0 ||
            wait.Bitset == 0 || wait.Bitset > MaximumCheckpointUnixReceive || wait.FileData is not { Length: 24 } data ||
            !FileIoLease.TryAcquire(task.Process.Syscalls, wait.FileDescriptor, out var file, out var lease, task))
            throw new InvalidDataException("Invalid Unix recvfrom wait.");
        try
        {
            if (file!.IsPathOnly || file.OpenedInode is not UnixSocketInode socket || !socket.CanStartCheckpointReceive ||
                socket.CheckpointReceiveWaiterCount != wait.Ordinal)
                throw new InvalidDataException("Invalid Unix recvfrom wait.");
            socket.ValidateCheckpointReceiveQueue();
            var flags = BinaryPrimitives.ReadInt32LittleEndian(data);
            var address = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(4));
            var addressLength = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(12));
            if (BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(20)) != 1 ||
                ValidateOptionalSockaddrPair(address, addressLength) != 0 || (file.Flags & FileFlags.O_NONBLOCK) != 0 ||
                !IsSupportedCheckpointRecvFromFlags(socket, flags, address, addressLength) ||
                (isRead && (flags != 0 || address != 0 || addressLength != 0 ||
                            socket.UnixSocketType != System.Net.Sockets.SocketType.Stream ||
                            !ReferenceEquals(file.IoInode, socket) || (file.Flags & FileFlags.O_ACCMODE) == FileFlags.O_WRONLY)))
                throw new InvalidDataException("Invalid Unix receive arguments.");
            var result = new CheckpointUnixRecvFrom(task.Process.Syscalls, task, file, socket, wait.FileDescriptor,
                wait.FileArgument, wait.Bitset, flags, address, addressLength, isRead);
            _ = lease.DetachFirst();
            return result;
        }
        finally { lease.Dispose(); }
#else
        if ((!isRead && wait.Kind != "unix-recvfrom") || wait.FileTimed || wait.FileDescriptor < 0 || wait.Ordinal < 0 ||
            wait.Bitset == 0 || wait.Bitset > MaximumCheckpointUnixReceive || wait.FileData is not { Length: 24 } data ||
            task.Process.Syscalls.GetFD(wait.FileDescriptor, task) is not { } file || file.IsPathOnly ||
            file.OpenedInode is not UnixSocketInode socket || !socket.CanStartCheckpointReceive ||
            socket.CheckpointReceiveWaiterCount != wait.Ordinal)
            throw new InvalidDataException("Invalid Unix recvfrom wait.");
        socket.ValidateCheckpointReceiveQueue();
        var flags = BinaryPrimitives.ReadInt32LittleEndian(data);
        var address = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(4));
        var addressLength = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(12));
        if (BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(20)) != 1 ||
            ValidateOptionalSockaddrPair(address, addressLength) != 0 || (file.Flags & FileFlags.O_NONBLOCK) != 0 ||
            !IsSupportedCheckpointRecvFromFlags(socket, flags, address, addressLength) ||
            (isRead && (flags != 0 || address != 0 || addressLength != 0 ||
                        socket.UnixSocketType != System.Net.Sockets.SocketType.Stream ||
                        !ReferenceEquals(file.IoInode, socket) || (file.Flags & FileFlags.O_ACCMODE) == FileFlags.O_WRONLY)))
            throw new InvalidDataException("Invalid Unix receive arguments.");
        return new CheckpointUnixRecvFrom(task.Process.Syscalls, task, file, socket, wait.FileDescriptor,
            wait.FileArgument, wait.Bitset, flags, address, addressLength, isRead);
#endif
    }

    private static bool IsSupportedCheckpointRecvFromFlags(UnixSocketInode socket, int flags, ulong address, ulong addressLength) =>
        flags == 0 || (flags == LinuxConstants.MSG_WAITALL && socket.UnixSocketType == System.Net.Sockets.SocketType.Stream &&
                       address == 0 && addressLength == 0);

    private sealed class CheckpointUnixRecvFrom : ICheckpointDeferredFileWait, IDisposable
    {
        private readonly SyscallManager _manager;
        private readonly FiberTask _task;
        private readonly UnixSocketInode _socket;
        private readonly int _fd, _flags;
        private readonly bool _isRead;
        private readonly uint _count;
        private readonly ulong _bufferAddress, _address, _addressLength;
        private readonly byte[] _buffer;
        private LinuxFile? _file;
        private bool _deferredStarted;

        internal CheckpointUnixRecvFrom(SyscallManager manager, FiberTask task, LinuxFile file, UnixSocketInode socket,
            int fd, ulong buffer, uint count, int flags, ulong address, ulong addressLength, bool isRead = false)
        {
            _manager = manager; _task = task; _file = file; _socket = socket; _fd = fd; _bufferAddress = buffer;
            _flags = flags; _address = address; _addressLength = addressLength; _isRead = isRead; _count = count; _buffer = isRead ? [] : new byte[checked((int)count)];
#if !FIBER_NATIVE_KERNEL
            file.Get();
#endif
        }
        public CheckpointWait Capture()
        {
            if (_deferredStarted || _file == null || !ReferenceEquals(_manager.GetFD(_fd, _task), _file) || !_socket.CanStartCheckpointReceive || (_file.Flags & FileFlags.O_NONBLOCK) != 0)
                throw new CheckpointNotQuiescentException("Unix recvfrom no longer has its original blocked state.");
            var data = new byte[24];
            BinaryPrimitives.WriteInt32LittleEndian(data, _flags);
            BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(4), _address);
            BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(12), _addressLength);
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(20), 1);
            return new CheckpointWait { Kind = _isRead ? "unix-read" : "unix-recvfrom", FileDescriptor = _fd, FileArgument = _bufferAddress,
                Bitset = _count, FileData = data, Ordinal = _socket.CheckpointReceiveOrdinal(_task) };
        }
        public IDisposable Register(Action ready) => _socket.RegisterCheckpointReceive(_task, ready);
        public bool NeedsDeferredCompletion(WakeReason reason) => reason != WakeReason.Signal &&
            !_task.HasInterruptingPendingSignal() && !_socket.IsCheckpointReceivePending();
        public int? Complete(WakeReason reason) => reason == WakeReason.Signal || _task.HasInterruptingPendingSignal()
            ? -(int)Errno.ERESTARTSYS : null;
        public async ValueTask<int> CompleteDeferred()
        {
            var file = _file ?? throw new InvalidOperationException("Unix recvfrom is retired.");
            _deferredStarted = true;
            if (_isRead)
            {
                Iovec[] iovs = [new Iovec { BaseAddr = _bufferAddress, Len = _count }];
                return await DoReadVCore(_task.CPU, file, iovs, 1, -1, 0);
            }
            var waitAll = _flags == LinuxConstants.MSG_WAITALL;
            var scratch = waitAll ? new byte[_buffer.Length] : _buffer;
            var total = 0;
            byte[]? sourcePath = null;
            while (true)
            {
                var received = await _socket.ResumeCheckpointReceive(file, _task, scratch, _buffer.Length - total);
                try
                {
                    if (received.BytesRead <= 0)
                    {
                        if (total == 0 && received.BytesRead < 0) return received.BytesRead;
                        break;
                    }
                    sourcePath ??= received.SourceSunPathRaw;
                    if (waitAll) scratch.AsSpan(0, received.BytesRead).CopyTo(_buffer.AsSpan(total));
                    total += received.BytesRead;
                    // Ancillary data is a stream boundary. recvfrom cannot install the
                    // rights; close its transferred holds and return the data so far.
                    if (!waitAll || total == _buffer.Length || received.Fds is { Count: > 0 } ||
                        received.Credentials != null || _task.HasInterruptingPendingSignal())
                        break;
                }
                finally
                {
                    if (received.Fds != null) foreach (var receivedFile in received.Fds) receivedFile.Close();
                }
            }
            if (total > 0 && !_task.CPU.CopyToUser(_bufferAddress, _buffer.AsSpan(0, total)))
                return -(int)Errno.EFAULT;
            if (_address != 0 && _addressLength != 0)
            {
                var address = new SocketAddressResult(null, sourcePath);
                var rc = WriteAnySockaddr(_task.CPU, file, _address, _addressLength, address);
                if (rc < 0) return rc;
            }
            return total;
        }

        public void Dispose() => Interlocked.Exchange(ref _file, null)?.Close();
    }
}
