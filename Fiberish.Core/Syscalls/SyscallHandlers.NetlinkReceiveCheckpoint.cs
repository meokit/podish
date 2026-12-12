using System.Buffers.Binary;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.VFS;
namespace Fiberish.Syscalls;
public partial class SyscallManager
{
    private const int MaximumCheckpointNetlinkReceive = 64 * 1024 * 1024;
    private const int NetlinkReceiveHeaderBytes = 36;
    private bool TryBeginCheckpointNetlinkReceive(Engine engine, int fd, ulong message, int flags, out ValueTask<int> result)
    {
        result = default;
        if (engine.Owner is not FiberTask task || GetFD(fd, task) is not { } file ||
            file.OpenedInode is not NetlinkSocketInode socket || !socket.CanStartCheckpointReceive ||
            (file.Flags & FileFlags.O_NONBLOCK) != 0 ||
            (flags & (LinuxConstants.MSG_DONTWAIT | LinuxConstants.MSG_OOB | LinuxConstants.MSG_ERRQUEUE)) != 0) return false;
        var header = ReadMsgHdr(engine, message);
        if (header.Error != 0) return false;
        var iovs = ReadIovecsDef(engine, header.Value.msg_iov, header.Value.msg_iovlen);
        if (iovs.Error != 0) return false;
        long length = iovs.Iovecs.Sum(iov => (long)iov.Len);
        if (length > MaximumCheckpointNetlinkReceive || (length == 0 && (flags & LinuxConstants.MSG_TRUNC) == 0)) return false;
        var wait = new CheckpointNetlinkReceive(task, file, socket, fd, message, flags, header.Value, iovs.Iovecs);
        try { if (task.TryWaitFile(wait, out result)) return true; }
        catch { wait.Dispose(); throw; }
        wait.Dispose(); return false;
    }
    internal static ICheckpointFileWait RestoreNetlinkReceive(FiberTask task, CheckpointWait wait)
    {
        if (wait.Kind != "netlink-recvmsg" || wait.FileTimed || wait.FileDescriptor < 0 || wait.Ordinal < 0 ||
            task.Process.Syscalls.GetFD(wait.FileDescriptor, task) is not { } file ||
            file.OpenedInode is not NetlinkSocketInode socket || (file.Flags & FileFlags.O_NONBLOCK) != 0 ||
            !socket.CanStartCheckpointReceive || socket.CheckpointReceiveWaiterCount != wait.Ordinal ||
            wait.FileData is not { Length: >= NetlinkReceiveHeaderBytes } data)
            throw new InvalidDataException("Invalid netlink receive wait.");
        socket.ValidateCheckpointReceiveQueue();
        var flags = BinaryPrimitives.ReadInt32LittleEndian(data);
        var name = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(4));
        var nameLength = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(12));
        var control = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(16));
        var controlLength = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(24));
        var count = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(28));
        var version = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(32));
        if (version != 1 || count < 0 || count > 1024 || data.Length != NetlinkReceiveHeaderBytes + count * 12 ||
            controlLength is < 0 or > (1 << 20) ||
            (flags & (LinuxConstants.MSG_DONTWAIT | LinuxConstants.MSG_OOB | LinuxConstants.MSG_ERRQUEUE)) != 0)
            throw new InvalidDataException("Invalid netlink receive arguments.");
        var iovs = new Iovec[count];
        long total = 0;
        for (var i = 0; i < count; i++)
        {
            var item = data.AsSpan(NetlinkReceiveHeaderBytes + i * 12, 12);
            var address = BinaryPrimitives.ReadUInt64LittleEndian(item);
            var length = BinaryPrimitives.ReadUInt32LittleEndian(item[8..]);
            total += length;
            if (total > MaximumCheckpointNetlinkReceive || !task.CPU.IsUserRange(address, length))
                throw new InvalidDataException("Invalid netlink receive vector.");
            iovs[i] = new Iovec { BaseAddr = address, Len = length };
        }
        if (total == 0 && (flags & LinuxConstants.MSG_TRUNC) == 0)
            throw new InvalidDataException("Invalid empty netlink receive wait.");
        var header = new MsgHdr { msg_name = name, msg_namelen = nameLength, msg_control = control,
            msg_controllen = controlLength, msg_iovlen = count };
        return new CheckpointNetlinkReceive(task, file, socket, wait.FileDescriptor, wait.FileArgument, flags, header, iovs);
    }
    private sealed class CheckpointNetlinkReceive : ICheckpointDeferredFileWait, IDisposable
    {
        private readonly FiberTask _task;
        private readonly NetlinkSocketInode _socket;
        private readonly int _fd;
        private readonly ulong _message;
        private readonly int _flags;
        private readonly MsgHdr _header;
        private readonly Iovec[] _iovs;
        private readonly byte[] _buffer;
        private LinuxFile? _file;
        internal CheckpointNetlinkReceive(FiberTask task, LinuxFile file, NetlinkSocketInode socket,
            int fd, ulong message, int flags, MsgHdr header, Iovec[] iovs)
        {
            _task = task; _file = file; _socket = socket; _fd = fd; _message = message;
            _flags = flags; _header = header; _iovs = iovs;
            _buffer = new byte[checked((int)iovs.Sum(iov => (long)iov.Len))];
            file.Get();
        }
        public CheckpointWait Capture()
        {
            if (_file == null || !ReferenceEquals(_task.Process.Syscalls.GetFD(_fd, _task), _file) ||
                (_file.Flags & FileFlags.O_NONBLOCK) != 0 || !_socket.CanStartCheckpointReceive)
                throw new CheckpointNotQuiescentException("Netlink receive no longer has its original blocked state.");
            var data = new byte[NetlinkReceiveHeaderBytes + _iovs.Length * 12];
            BinaryPrimitives.WriteInt32LittleEndian(data, _flags);
            BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(4), _header.msg_name);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(12), _header.msg_namelen);
            BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(16), _header.msg_control);
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(24), _header.msg_controllen);
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(28), _iovs.Length);
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(32), 1);
            for (var i = 0; i < _iovs.Length; i++)
            {
                var item = data.AsSpan(NetlinkReceiveHeaderBytes + i * 12, 12);
                BinaryPrimitives.WriteUInt64LittleEndian(item, _iovs[i].BaseAddr);
                BinaryPrimitives.WriteUInt32LittleEndian(item[8..], _iovs[i].Len);
            }
            return new CheckpointWait { Kind = "netlink-recvmsg", FileDescriptor = _fd, FileArgument = _message,
                FileData = data, Ordinal = _socket.CheckpointReceiveOrdinal(_task) };
        }
        public IDisposable Register(Action ready) => _socket.RegisterCheckpointReceive(_task, ready);
        public bool NeedsDeferredCompletion(WakeReason reason) => reason != WakeReason.Signal && !_socket.CanStartCheckpointReceive;
        public int? Complete(WakeReason reason) => reason == WakeReason.Signal ? -(int)Errno.ERESTARTSYS :
            (_file!.Flags & FileFlags.O_NONBLOCK) != 0 ? -(int)Errno.EAGAIN : null;
        public async ValueTask<int> CompleteDeferred()
        {
            var file = _file ?? throw new InvalidOperationException("Netlink receive is retired.");
            var packet = await _socket.RecvPacketAsync(file, _task, _buffer, _flags, _buffer.Length);
            return _task.Process.Syscalls.CompleteNetlinkRecvMsg(_task.CPU, file, _socket, _message, _flags, _header,
                _iovs, _buffer, packet);
        }
        public void Dispose() => Interlocked.Exchange(ref _file, null)?.Close();
    }
}
