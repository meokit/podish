using System.Net.Sockets;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.Syscalls;

namespace Fiberish.VFS;

public sealed class UnixSocketCheckpointMessage
{
    public byte[] Data { get; set; } = [];
    public byte[]? SourceSunPathRaw { get; set; }
    public UnixCredentials? Credentials { get; set; }
}

public sealed class UnixSocketCheckpointRecord
{
    public int Id { get; set; }
    public SocketType Type { get; set; }
    public int PeerId { get; set; }
    public List<int> Pending { get; set; } = [];
    public List<UnixSocketCheckpointMessage> Messages { get; set; } = [];
    public byte[]? Partial { get; set; }
    public int PartialOffset { get; set; }
    public int QueuedBytes { get; set; }
    public byte[]? Local { get; set; }
    public byte[]? PeerAddress { get; set; }
    public bool HasBinding { get; set; }
    public int PathInodeId { get; set; }
    public UnixCredentials? PeerCredentials { get; set; }
    public UnixCredentials? SendCredentials { get; set; }
    public bool Listening { get; set; }
    public int Backlog { get; set; }
    public bool PassCred { get; set; }
    public bool PeerWriteClosed { get; set; }
    public bool ShutdownRead { get; set; }
    public bool ShutdownWrite { get; set; }
    public long ReceiveTimeoutMs { get; set; }
    public long SendTimeoutMs { get; set; }
    public int Mode { get; set; }
    public int Uid { get; set; }
    public int Gid { get; set; }
    public string? ExternalOwner { get; set; }
}

public sealed class UnixSocketCheckpoint
{
    public List<UnixSocketCheckpointRecord> Sockets { get; set; } = [];
}

public sealed class UnixSocketCheckpointCapture
{
    public UnixSocketCheckpoint Snapshot { get; } = new();
    public Dictionary<UnixSocketInode, int> Ids { get; } = new(ReferenceEqualityComparer.Instance);
}

public partial class UnixSocketInode
{
    private string? _checkpointExternalOwner;

    // A host-side protocol endpoint cannot be reconstructed from the socket
    // graph alone. Mark listeners before accepting connections so even queued
    // connections are rejected until the owner supplies a restore protocol.
    public void RejectCheckpointForExternalOwner(string owner) =>
        _checkpointExternalOwner = string.IsNullOrWhiteSpace(owner)
            ? throw new ArgumentException("An external owner is required.", nameof(owner)) : owner;
    internal bool CanStartCheckpointReceive
    {
        get { using (EnterStateScope()) return _receiveTimeoutMs < 0 && IsCheckpointReceivePendingUnsafe(); }
    }
    internal bool IsCheckpointReceivePending()
    {
        using (EnterStateScope()) return IsCheckpointReceivePendingUnsafe();
    }
    private bool IsCheckpointReceivePendingUnsafe() => !_lifecycleClosed && !_listening && !_shutDownRead && !_peerWriteClosed &&
        _partialBuffer == null && _receiveQueue.Count == 0 && (UnixSocketType == SocketType.Dgram || _peer != null);
    internal string InspectCheckpointReceiveEligibility()
    {
        using (EnterStateScope())
            return $"timeoutMs={_receiveTimeoutMs}, pending={IsCheckpointReceivePendingUnsafe()}, " +
                $"closed={_lifecycleClosed}, listening={_listening}, readShutdown={_shutDownRead}, " +
                $"peerWriteClosed={_peerWriteClosed}, peerPresent={_peer != null}, " +
                $"partial={_partialBuffer != null}, queuedMessages={Math.Min(_receiveQueue.Count, 65536)}";
    }
    internal IDisposable RegisterCheckpointReceive(FiberTask task, Action ready)
    {
        using var scope = EpollCheckpointRegistrations.PipeReadScope(task);
        return _readWaitQueue.RegisterCancelable(ready, task.CommonKernel)
            ?? throw new InvalidOperationException("Cannot register Unix receive wait.");
    }
    internal void NotifyCheckpointReceiveBlocked() => _writeWaitQueue.Set();
    internal int CheckpointReceiveOrdinal(FiberTask task) => _readWaitQueue.CheckpointPipeReaderOrdinal(task);
    internal int CheckpointReceiveWaiterCount => _readWaitQueue.CheckpointPipeReaderCount;
    internal void ValidateCheckpointReceiveQueue() => _readWaitQueue.ValidateExclusivePipeReaderQueue();

    internal int TryCheckpointAccept(out UnixSocketInode? accepted, out long timeoutMs)
    {
        using (EnterStateScope())
        {
            timeoutMs = _receiveTimeoutMs;
            accepted = null;
            if (!_listening || _lifecycleClosed) return -(int)Errno.EINVAL;
            if (!_pendingConnections.TryDequeue(out accepted)) return -(int)Errno.EAGAIN;
            if (_pendingConnections.Count == 0) _readWaitQueue.Reset();
            return 0;
        }
    }

    internal IDisposable RegisterCheckpointAccept(FiberTask task, Action ready)
    {
        using var scope = EpollCheckpointRegistrations.PollRegistrationScope(task);
        return _readWaitQueue.RegisterCancelable(ready, task.CommonKernel)
            ?? throw new InvalidOperationException("Cannot register Unix accept wait.");
    }

    internal bool CanCaptureCheckpointAccept
    {
        get { using (EnterStateScope()) return _listening && !_lifecycleClosed && _pendingConnections.Count == 0; }
    }

    // Verify a caller-supplied absolute guest path against the namespace's
    // actual bound inode key. The original bind address may be relative, renamed,
    // unlinked, or replaced; none of those is safe to infer from sun_path alone.
    internal bool TryGetCheckpointPathBinding(SyscallManager syscalls, ReadOnlySpan<byte> absolutePath, out Inode? inode)
    {
        inode = null;
        if (absolutePath.IsEmpty || absolutePath[0] != (byte)'/' || absolutePath.IndexOf((byte)0) >= 0 ||
            !syscalls.TryGetUnixPathSocketKey(this, out var key)) return false;
        var bytes = absolutePath.ToArray();
        var location = syscalls.PathWalker.PathWalk(bytes, bytes.Length);
        var found = location.IsValid ? location.Dentry?.Inode : null;
        if (found == null || found.Type != InodeType.Socket || found.Dev != key.Dev || found.Ino != key.Ino ||
            !ReferenceEquals(syscalls.LookupUnixPathSocket(found), this)) return false;
        inode = found;
        return true;
    }

    // Caller quiesces guest producers, includes every file-description root and
    // records the path inode by graph ID (which also handles renamed/unlinked names).
    internal static UnixSocketCheckpointCapture CaptureGraph(IEnumerable<UnixSocketInode> roots,
        Func<UnixSocketInode, int>? capturePathBinding = null,
        IReadOnlyDictionary<UnixSocketInode, HashSet<FiberTask>>? approvedDaemonSockets = null)
    {
        var result = new UnixSocketCheckpointCapture();
        var queue = new Queue<UnixSocketInode>();
        int Add(UnixSocketInode? socket)
        {
            if (socket == null) return 0;
            if (result.Ids.TryGetValue(socket, out int found)) return found;
            if (result.Ids.Count >= 65536) throw new NotSupportedException("Too many Unix sockets.");
            int id = result.Ids.Count + 1;
            result.Ids.Add(socket, id); queue.Enqueue(socket); return id;
        }
        foreach (var root in roots) Add(root ?? throw new ArgumentException("Null socket."));
        while (queue.TryDequeue(out var socket))
        {
            HashSet<FiberTask>? approvedTasks = null;
            approvedDaemonSockets?.TryGetValue(socket, out approvedTasks);
            if (socket._checkpointExternalOwner != null && (approvedTasks == null || approvedTasks.Count == 0))
                throw new NotSupportedException($"Unix socket belongs to {socket._checkpointExternalOwner}, whose state cannot be restored.");
            if (socket.UnixSocketType is not (SocketType.Stream or SocketType.Dgram or SocketType.Seqpacket) || socket._lifecycleClosed ||
                socket._readWaitQueue.HasCheckpointWaitersExcept(approvedTasks) || socket._writeWaitQueue.HasCheckpointWaitersExcept(approvedTasks))
                throw new NotSupportedException("Unix socket has unsupported type, lifecycle or waiters.");
            if (socket._receiveQueue.Any(m => m.Fds.Count != 0))
                throw new NotSupportedException("Unix socket has in-flight SCM_RIGHTS.");
            bool bound = socket._releaseUnbindCallback != null;
            int pathId = 0;
            if (bound && socket._localSunPathRaw is { Length: > 0 } local && local[0] != 0)
            {
                pathId = capturePathBinding?.Invoke(socket) ?? 0;
                if (pathId <= 0) throw new NotSupportedException("Unix path binding requires a captured inode ID.");
            }
            if (bound && socket._localSunPathRaw is not { Length: > 0 })
                throw new NotSupportedException("Invalid Unix socket binding.");
            var record = new UnixSocketCheckpointRecord {
                Id = result.Ids[socket], Type = socket.UnixSocketType, PeerId = Add(socket._peer),
                Pending = socket._pendingConnections.Select(Add).ToList(),
                Messages = socket._receiveQueue.Select(m => new UnixSocketCheckpointMessage { Data = m.Data.ToArray(),
                    SourceSunPathRaw = m.SourceSunPathRaw?.ToArray(), Credentials = m.Credentials }).ToList(),
                Partial = socket._partialBuffer?.ToArray(), PartialOffset = socket._partialOffset, QueuedBytes = socket._queuedBytes,
                Local = socket._localSunPathRaw?.ToArray(), PeerAddress = socket._peerSunPathRaw?.ToArray(),
                HasBinding = bound, PathInodeId = pathId, PeerCredentials = socket._peerCredentials,
                SendCredentials = socket._sendCredentialsOverride, Listening = socket._listening, Backlog = socket._listenBacklog,
                PassCred = socket._passCred, PeerWriteClosed = socket._peerWriteClosed, ShutdownRead = socket._shutDownRead,
                ShutdownWrite = socket._shutDownWrite, ReceiveTimeoutMs = socket._receiveTimeoutMs, SendTimeoutMs = socket._sendTimeoutMs,
                Mode = socket.Mode, Uid = socket.Uid, Gid = socket.Gid, ExternalOwner = socket._checkpointExternalOwner
            };
            result.Snapshot.Sockets.Add(record);
        }
        ValidateGraph(result.Snapshot);
        return result;
    }

    // The returned graph is unpublished. On failure all namespace bindings are
    // rolled back; callers must dispose their runtime if later restore fails.
    internal static Dictionary<int, UnixSocketInode> RestoreGraph(UnixSocketCheckpoint snapshot,
        SuperBlock superBlock, KernelScheduler scheduler, SyscallManager syscalls, Func<int, Inode?>? resolvePathBinding = null)
    {
        ValidateGraph(snapshot);
        var sockets = snapshot.Sockets.ToDictionary(r => r.Id, r => new UnixSocketInode(0, superBlock, r.Type, scheduler));
        var bound = new List<UnixSocketInode>();
        try
        {
            foreach (var record in snapshot.Sockets)
            {
                var socket = sockets[record.Id];
                socket._peer = record.PeerId == 0 ? null : sockets[record.PeerId];
                foreach (int id in record.Pending) socket._pendingConnections.Enqueue(sockets[id]);
                foreach (var message in record.Messages) socket._receiveQueue.Enqueue(new UnixMessage { Data = message.Data.ToArray(),
                    SourceSunPathRaw = message.SourceSunPathRaw?.ToArray(), Credentials = message.Credentials });
                socket._partialBuffer = record.Partial?.ToArray(); socket._partialOffset = record.PartialOffset;
                socket._queuedBytes = record.QueuedBytes; socket._localSunPathRaw = record.Local?.ToArray();
                socket._peerSunPathRaw = record.PeerAddress?.ToArray(); socket._peerCredentials = record.PeerCredentials;
                socket._sendCredentialsOverride = record.SendCredentials; socket._listening = record.Listening;
                socket._listenBacklog = record.Backlog; socket._passCred = record.PassCred; socket._peerWriteClosed = record.PeerWriteClosed;
                socket._shutDownRead = record.ShutdownRead; socket._shutDownWrite = record.ShutdownWrite;
                socket._receiveTimeoutMs = record.ReceiveTimeoutMs; socket._sendTimeoutMs = record.SendTimeoutMs;
                socket._checkpointExternalOwner = record.ExternalOwner;
                socket.Mode = record.Mode; socket.Uid = record.Uid; socket.Gid = record.Gid;
                if (socket.IsReadReady()) socket._readWaitQueue.Set(); else socket._readWaitQueue.Reset();
                socket.UpdateWriteWaitQueueState();
                if (!record.HasBinding) continue;
                bool ok;
                if (record.Local![0] == 0)
                    ok = syscalls.TryBindUnixAbstractSocket(Convert.ToHexString(record.Local.AsSpan(1)), socket);
                else
                {
                    var pathInode = resolvePathBinding?.Invoke(record.PathInodeId);
                    if (pathInode?.Type != InodeType.Socket) throw new InvalidDataException("Missing Unix socket path inode.");
                    ok = syscalls.TryBindUnixPathSocket(pathInode, socket);
                }
                if (!ok) throw new InvalidDataException("Duplicate Unix socket binding.");
                socket._releaseUnbindCallback = syscalls.UnbindUnixSocket; bound.Add(socket);
            }
            return sockets;
        }
        catch { foreach (var socket in bound) syscalls.UnbindUnixSocket(socket); throw; }
    }

    private static void ValidateGraph(UnixSocketCheckpoint snapshot)
    {
        if (snapshot?.Sockets == null || snapshot.Sockets.Count > 65536 || snapshot.Sockets.Any(r => r == null || r.Id <= 0) ||
            snapshot.Sockets.Select(r => r.Id).Distinct().Count() != snapshot.Sockets.Count)
            throw new InvalidDataException("Invalid Unix socket graph.");
        var records = snapshot.Sockets.ToDictionary(r => r.Id);
        var pending = new HashSet<int>();
        foreach (var r in snapshot.Sockets)
        {
            if (r.Type is not (SocketType.Stream or SocketType.Dgram or SocketType.Seqpacket) || r.Pending == null || r.Messages == null ||
                r.Backlog < 1 || r.ReceiveTimeoutMs < -1 || r.SendTimeoutMs < -1 || r.Mode < 0 || (r.Mode & ~0xfff) != 0 ||
                r.Local?.Length > 108 || r.PeerAddress?.Length > 108 || r.PeerId < 0 ||
                (r.ExternalOwner != null && (string.IsNullOrWhiteSpace(r.ExternalOwner) || r.ExternalOwner.Length > 256)) ||
                (r.PeerId != 0 && (!records.TryGetValue(r.PeerId, out var peer) || peer.Type != r.Type ||
                    (r.Type != SocketType.Dgram && peer.PeerId != r.Id))) ||
                (r.Listening && (r.Type == SocketType.Dgram || r.PeerId != 0)) ||
                (!r.Listening && r.Pending.Count != 0) || r.Pending.Count > r.Backlog ||
                (r.HasBinding && (r.Local == null || r.Local.Length == 0)) ||
                (r.HasBinding && r.Local![0] != 0 ? r.PathInodeId <= 0 : r.PathInodeId != 0))
                throw new InvalidDataException("Invalid Unix socket state.");
            foreach (int id in r.Pending)
                if (!records.TryGetValue(id, out var accepted) || accepted.Type != r.Type || accepted.Listening || !pending.Add(id))
                    throw new InvalidDataException("Invalid pending Unix connection.");
            long bytes = 0;
            if (r.Partial != null)
            {
                if (r.Type != SocketType.Stream || r.PartialOffset < 0 || r.PartialOffset >= r.Partial.Length)
                    throw new InvalidDataException("Invalid partial Unix message.");
                bytes += r.Partial.Length - r.PartialOffset;
            }
            else if (r.PartialOffset != 0) throw new InvalidDataException("Invalid partial Unix message offset.");
            foreach (var m in r.Messages)
            {
                if (m?.Data == null || m.SourceSunPathRaw?.Length > 108) throw new InvalidDataException("Invalid Unix message.");
                bytes += m.Data.Length;
            }
            if (bytes != r.QueuedBytes || bytes > int.MaxValue) throw new InvalidDataException("Invalid Unix socket queue length.");
        }
    }
}
