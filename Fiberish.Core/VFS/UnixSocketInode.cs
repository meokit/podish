using System.Buffers;
using System.Buffers.Binary;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Fiberish.Auth.Permission;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.Syscalls;

namespace Fiberish.VFS;

public class UnixMessage
{
    public byte[] Data { get; init; } = [];
    public List<LinuxFile> Fds { get; init; } = new();
    public byte[]? SourceSunPathRaw { get; init; }
    public UnixCredentials? Credentials { get; init; }
}

internal sealed record UnixSocketDebugState(
    int QueuedBytes,
    int ReceiveQueueCount,
    int PartialBytesRemaining,
    bool PeerWriteClosed,
    bool ShutDownRead,
    bool ShutDownWrite,
    bool HasPeer,
    bool IsListening,
    bool ReadWaitSignaled,
    bool WriteWaitSignaled);

internal sealed record UnixSocketDebugDequeueResult(
    int BytesRead,
    byte[] Data,
    int FdCount,
    UnixSocketDebugState StateAfter);

public partial class UnixSocketInode : Inode, ITaskWaitSource, IDispatcherWaitSource, IDispatcherEdgeWaitSource,
    ISocketEndpointOps, ISocketDataOps, ISocketOptionOps
{
    // Backpressure: track queued bytes to limit memory usage
    private const int MaxSendBuffer = 262144; // 256KB
    private readonly Queue<UnixSocketInode> _pendingConnections = new();
    private readonly AsyncWaitQueue _readWaitQueue;

    // For AF_UNIX
    private readonly Queue<UnixMessage> _receiveQueue = new();
    private readonly KernelScheduler _scheduler;
    private readonly AsyncWaitQueue _writeWaitQueue;
    private bool _lifecycleClosed;
    private int _listenBacklog = 1;
    private bool _listening;
    private byte[]? _localSunPathRaw;

    // Buffer for stream mode partial reads
    private byte[]? _partialBuffer;
    private int _partialOffset;
    private bool _passCred;
    private UnixSocketInode? _peer;
    private UnixCredentials? _peerCredentials;
    private byte[]? _peerSunPathRaw;
    private bool _peerWriteClosed;
    private int _queuedBytes;
    private long _receiveTimeoutMs = -1;
    private Action<UnixSocketInode>? _releaseUnbindCallback;
    private UnixCredentials? _sendCredentialsOverride;
    private long _sendTimeoutMs = -1;
    private bool _shutDownRead;
    private bool _shutDownWrite;

    public UnixSocketInode(ulong ino, SuperBlock sb, SocketType type, KernelScheduler scheduler)
    {
        Ino = ino;
        SuperBlock = sb;
        Type = InodeType.Socket;
        Mode = 0x1ED;
        UnixSocketType = type;
        _scheduler = scheduler;
        _readWaitQueue = new AsyncWaitQueue(scheduler);
        _writeWaitQueue = new AsyncWaitQueue(scheduler);
        _writeWaitQueue.Set(); // Initially writable
    }

    public SocketType UnixSocketType { get; }

    public bool IsListening
    {
        get
        {
            using (EnterStateScope())
            {
                return _listening;
            }
        }
    }

    public bool IsConnected
    {
        get
        {
            using (EnterStateScope())
            {
                return _peer != null;
            }
        }
    }

    public bool IsBound
    {
        get
        {
            using (EnterStateScope())
            {
                return _localSunPathRaw != null;
            }
        }
    }

    bool IDispatcherWaitSource.RegisterWait(LinuxFile file, IReadyDispatcher dispatcher, Action callback,
        short events)
    {
        var scheduler = dispatcher.Scheduler
                        ?? throw new InvalidOperationException(
                            "Unix socket readiness wait requires an explicit scheduler.");
        using (EnterStateScope())
        {
            var readWatch = new QueueReadinessWatch(PollEvents.POLLIN, IsReadReady, _readWaitQueue,
                _readWaitQueue.Reset);
            var writeWatch = BuildWriteWatch(events);
            return QueueReadinessRegistration.Register(callback, scheduler, events, readWatch, writeWatch);
        }
    }

    IDisposable? IDispatcherWaitSource.RegisterWaitHandle(LinuxFile file, IReadyDispatcher dispatcher,
        Action callback, short events)
    {
        var scheduler = dispatcher.Scheduler
                        ?? throw new InvalidOperationException(
                            "Unix socket readiness wait requires an explicit scheduler.");
        using (EnterStateScope())
        {
            var readWatch = new QueueReadinessWatch(PollEvents.POLLIN, IsReadReady, _readWaitQueue,
                _readWaitQueue.Reset);
            var writeWatch = BuildWriteWatch(events);
            return QueueReadinessRegistration.RegisterHandle(callback, scheduler, events, readWatch, writeWatch);
        }
    }

    IDisposable? IDispatcherEdgeWaitSource.RegisterEdgeTriggeredWaitHandle(LinuxFile file,
        IReadyDispatcher dispatcher, Action callback, short events)
    {
        var scheduler = dispatcher.Scheduler
                        ?? throw new InvalidOperationException(
                            "Unix socket readiness wait requires an explicit scheduler.");
        using (EnterStateScope())
        {
            var readWatch = new QueueReadinessWatch(PollEvents.POLLIN, IsReadReady, _readWaitQueue,
                _readWaitQueue.Reset);
            var writeWatch = BuildWriteWatch(events);
            return QueueReadinessRegistration.RegisterHandleOnNextSignal(callback, scheduler, events, readWatch,
                writeWatch);
        }
    }

    public ValueTask<int> SendAsync(LinuxFile file, FiberTask task, ReadOnlyMemory<byte> buffer, int flags)
    {
        return SendAsync(file, task, buffer, flags, GetDeadline(task, _sendTimeoutMs));
    }

    private async ValueTask<int> SendAsync(LinuxFile file, FiberTask task, ReadOnlyMemory<byte> buffer, int flags,
        long? deadline)
    {
        var rc = await SendMessageAsync(file, task, buffer, null, flags, null, deadline);
        if (rc == -(int)Errno.EPIPE && UnixSocketType != SocketType.Dgram && (flags & LinuxConstants.MSG_NOSIGNAL) == 0)
            task.PostSignal((int)Signal.SIGPIPE);
        return rc;
    }

    public async ValueTask<int> SendToAsync(LinuxFile file, FiberTask task, ReadOnlyMemory<byte> buffer, int flags,
        object endpoint)
    {
        UnixSocketInode? explicitPeer = null;

        if (endpoint is UnixSockaddrInfo unixAddr)
        {
            if (UnixSocketType != SocketType.Dgram) return -(int)Errno.EISCONN;
            var sm = task.CPU.CurrentSyscallManager;
            if (sm == null) return -(int)Errno.ENOSYS;

            if (unixAddr.IsAbstract)
            {
                explicitPeer = sm.LookupUnixAbstractSocket(unixAddr.AbstractKey);
            }
            else
            {
                var loc = sm.PathWalker.PathWalk(unixAddr.PathBytes, unixAddr.PathBytes.Length);
                if (!loc.IsValid || loc.Dentry?.Inode == null) return -(int)Errno.ENOENT;
                if (loc.Dentry.Inode.Type != InodeType.Socket) return -(int)Errno.ECONNREFUSED;
                explicitPeer = sm.LookupUnixPathSocket(loc.Dentry.Inode);
            }

            if (explicitPeer == null) return -(int)Errno.ECONNREFUSED;
        }
        else if (endpoint != null)
        {
            return -(int)Errno.EAFNOSUPPORT;
        }

        var rc = await SendMessageAsync(file, task, buffer, null, flags, explicitPeer);
        if (rc == -(int)Errno.EPIPE && UnixSocketType != SocketType.Dgram && (flags & LinuxConstants.MSG_NOSIGNAL) == 0)
            task.PostSignal((int)Signal.SIGPIPE);
        return rc;
    }

    public async ValueTask<int> RecvAsync(LinuxFile file, FiberTask task, byte[] buffer, int flags, int maxBytes = -1)
    {
        var res = await RecvMessageAsync(file, task, buffer, flags, maxBytes);
        var bytes = res.BytesRead;
        if (bytes > 0 && res.Fds != null)
            foreach (var f in res.Fds)
                f.Close();
        return bytes;
    }

    async ValueTask<RecvMessageResult> ISocketDataOps.RecvFromAsync(LinuxFile file, FiberTask task, byte[] buffer,
        int flags, int maxBytes)
    {
        var res = await RecvMessageAsync(file, task, buffer, flags, maxBytes);
        return new RecvMessageResult(res.BytesRead, res.Fds, null, res.SourceSunPathRaw, res.Credentials);
    }

    public async ValueTask<int> SendMsgAsync(LinuxFile file, FiberTask task, byte[] buffer, List<LinuxFile>? fds,
        int flags, object? endpoint)
    {
        UnixSocketInode? explicitPeer = null;

        if (endpoint is UnixSockaddrInfo unixAddr)
        {
            if (UnixSocketType != SocketType.Dgram) return -(int)Errno.EISCONN;
            var sm = task.CPU.CurrentSyscallManager;
            if (sm == null) return -(int)Errno.ENOSYS;

            if (unixAddr.IsAbstract)
            {
                explicitPeer = sm.LookupUnixAbstractSocket(unixAddr.AbstractKey);
            }
            else
            {
                var loc = sm.PathWalker.PathWalk(unixAddr.PathBytes, unixAddr.PathBytes.Length);
                if (!loc.IsValid || loc.Dentry?.Inode == null) return -(int)Errno.ENOENT;
                if (loc.Dentry.Inode.Type != InodeType.Socket) return -(int)Errno.ECONNREFUSED;
                explicitPeer = sm.LookupUnixPathSocket(loc.Dentry.Inode);
            }

            if (explicitPeer == null) return -(int)Errno.ECONNREFUSED;
        }

        var rc = await SendMessageAsync(file, task, buffer, fds, flags, explicitPeer);
        if (rc == -(int)Errno.EPIPE && UnixSocketType != SocketType.Dgram && (flags & LinuxConstants.MSG_NOSIGNAL) == 0)
            task.PostSignal((int)Signal.SIGPIPE);
        return rc;
    }

    async ValueTask<RecvMessageResult> ISocketDataOps.RecvMsgAsync(LinuxFile file, FiberTask task, byte[] buffer,
        int flags, int maxBytes)
    {
        var res = await RecvMessageAsync(file, task, buffer, flags, maxBytes);
        return new RecvMessageResult(res.BytesRead, res.Fds, null, res.SourceSunPathRaw, res.Credentials);
    }


    // --- Capability Methods ---
    public AddressFamily SocketAddressFamily => AddressFamily.Unix;

    public int Bind(LinuxFile file, FiberTask task, object endpoint)
    {
        if (endpoint is not UnixSockaddrInfo unixAddr) return -(int)Errno.EAFNOSUPPORT;
        if (IsBound) return -(int)Errno.EINVAL;
        if (unixAddr.SunPathRaw.Length == 0) return -(int)Errno.EINVAL;

        var sm = task.CPU.CurrentSyscallManager;
        if (sm == null) return -(int)Errno.ENOSYS;

        if (unixAddr.IsAbstract)
        {
            if (!sm.TryBindUnixAbstractSocket(unixAddr.AbstractKey, this))
                return -(int)Errno.EADDRINUSE;
            SetLocalSunPathRaw(unixAddr.SunPathRaw);
            SetReleaseUnbindCallback(sm.UnbindUnixSocket);
            return 0;
        }

        var (parent, name, createErr) = sm.PathWalker.PathWalkForCreate(unixAddr.PathBytes, unixAddr.PathBytes.Length);
        if (createErr < 0) return createErr;
        if (!parent.IsValid || name.IsEmpty) return -(int)Errno.EINVAL;
        if (parent.Mount != null && parent.Mount.IsReadOnly) return -(int)Errno.EROFS;

        var existing = sm.PathWalker.PathWalk(unixAddr.PathBytes, unixAddr.PathBytes.Length);
        if (existing.IsValid) return -(int)Errno.EADDRINUSE;

        var create = DacPolicy.ComputeCreationMetadata(task.Process, parent.Dentry!.Inode!, Mode & 0x0FFF, false);
        var socketDentry = new Dentry(name, null, parent.Dentry, parent.Dentry!.SuperBlock);

        try
        {
            parent.Dentry.Inode!.Mknod(socketDentry, create.Mode, create.Uid, create.Gid, InodeType.Socket, 0);
        }
        catch (Exception)
        {
            return -(int)Errno.EACCES;
        }

        if (socketDentry.Inode == null)
        {
            try
            {
                parent.Dentry.Inode!.Unlink(name);
                _ = parent.Dentry.TryUncacheChild(name, "SysBind.rollback.mknod-null-inode", out _);
            }
            catch
            {
            }

            return -(int)Errno.EIO;
        }

        if (!sm.TryBindUnixPathSocket(socketDentry.Inode, this))
        {
            try
            {
                parent.Dentry.Inode!.Unlink(name);
                _ = parent.Dentry.TryUncacheChild(name, "SysBind.rollback.bind-failed", out _);
            }
            catch
            {
            }

            return -(int)Errno.EADDRINUSE;
        }

        SetLocalSunPathRaw(unixAddr.SunPathRaw);
        SetReleaseUnbindCallback(sm.UnbindUnixSocket);
        return 0;
    }

    public async ValueTask<int> ConnectAsync(LinuxFile file, FiberTask task, object endpoint)
    {
        if (endpoint is not UnixSockaddrInfo unixAddr) return -(int)Errno.EAFNOSUPPORT;

        var sm = task.CPU.CurrentSyscallManager;
        if (sm == null) return -(int)Errno.ENOSYS;

        UnixSocketInode? target = null;
        if (unixAddr.IsAbstract)
        {
            target = sm.LookupUnixAbstractSocket(unixAddr.AbstractKey);
        }
        else
        {
            var loc = sm.PathWalker.PathWalk(unixAddr.PathBytes, unixAddr.PathBytes.Length);
            if (!loc.IsValid || loc.Dentry?.Inode == null) return -(int)Errno.ENOENT;
            if (loc.Dentry.Inode.Type != InodeType.Socket) return -(int)Errno.ECONNREFUSED;
            var accessErr = DacPolicy.CheckPathAccess(task.Process, loc.Dentry.Inode, AccessMode.MayWrite, true);
            if (accessErr < 0) return accessErr;
            target = sm.LookupUnixPathSocket(loc.Dentry.Inode);
        }

        if (target == null) return -(int)Errno.ECONNREFUSED;
        if (UnixSocketType != target.UnixSocketType) return -(int)Errno.EPROTOTYPE;

        if (UnixSocketType == SocketType.Dgram)
        {
            ConnectPair(target);
            SetPeerSunPathRaw(target.GetLocalSunPathRaw());
            return 0;
        }

        if (IsConnected) return -(int)Errno.EISCONN;
        if (!target.IsListening) return -(int)Errno.ECONNREFUSED;

        var serverConn = new UnixSocketInode(0, SuperBlock, UnixSocketType, _scheduler);
        ConnectPair(serverConn);
        serverConn.ConnectPair(this);
        serverConn.SetLocalSunPathRaw(target.GetLocalSunPathRaw());
        serverConn.SetPeerSunPathRaw(GetLocalSunPathRaw());
        // Linux sets both ends' peer credentials here, and SO_PEERCRED reads them, so a
        // client that only recorded nothing reports uid -1 to its peer check:
        //   init_peercred(newsk)      -> the accepted socket sees the connecting task
        //   copy_peercred(sk, other)  -> the client sees whoever called listen()
        // The copy is from the listening socket, not from the connecting task, because
        // unix_listen() latched its own credentials when the server started listening.
        serverConn.SetPeerCredentials(new UnixCredentials(task.Process.TGID, task.Process.EUID, task.Process.EGID));

        var enqueueRc = target.EnqueueConnection(serverConn);
        if (enqueueRc < 0)
        {
            // The connection never existed, so nothing is latched on the client: the
            // kernel copies the listener's credentials to the client only once the
            // request is queued, and a failed connect() leaves SO_PEERCRED and
            // getpeername reporting "no peer" instead of the listener it never reached.
            DisconnectPeer();
            return enqueueRc;
        }

        SetPeerSunPathRaw(target.GetLocalSunPathRaw());
        SetPeerCredentials(target.GetPeerCredentials());
        return 0;
    }

    int ISocketEndpointOps.Listen(LinuxFile file, FiberTask task, int backlog)
    {
        return Listen(backlog, new UnixCredentials(task.Process.TGID, task.Process.EUID, task.Process.EGID));
    }

    async ValueTask<AcceptedSocketResult> ISocketEndpointOps.AcceptAsync(LinuxFile file, FiberTask task, int flags)
    {
        var (rc, inode) = await AcceptAsync(file, task, flags);
        if (rc != 0 || inode == null) return new AcceptedSocketResult(rc, null);
        return new AcceptedSocketResult(0, inode, null, inode.GetPeerSunPathRaw());
    }

    public SocketAddressResult GetSockName(LinuxFile file, FiberTask task)
    {
        return new SocketAddressResult(null, GetLocalSunPathRaw());
    }

    public SocketAddressResult GetPeerName(LinuxFile file, FiberTask task)
    {
        if (!IsConnected) return new SocketAddressResult(Rc: -(int)Errno.ENOTCONN);
        return new SocketAddressResult(null, GetPeerSunPathRaw());
    }

    int ISocketEndpointOps.Shutdown(LinuxFile file, FiberTask task, int how)
    {
        return Shutdown(how);
    }

    public int SetSocketOption(LinuxFile file, FiberTask task, int level, int optname, ReadOnlySpan<byte> optval)
    {
        if (level != LinuxConstants.SOL_SOCKET)
            return -(int)Errno.ENOPROTOOPT;

        switch (optname)
        {
            case LinuxConstants.SO_REUSEADDR:
            case LinuxConstants.SO_KEEPALIVE:
            case LinuxConstants.SO_SNDBUF:
            case LinuxConstants.SO_RCVBUF:
            case 12: // SO_PRIORITY
                return 0;
            case LinuxConstants.SO_PASSCRED:
                if (optval.Length < 4)
                    return -(int)Errno.EINVAL;
                _passCred = BinaryPrimitives.ReadInt32LittleEndian(optval) != 0;
                return 0;
            case LinuxConstants.SO_RCVTIMEO:
            case LinuxConstants.SO_RCVTIMEO_NEW:
                return SetTimeout(optval, task.CPU.IsAArch64 || optname == LinuxConstants.SO_RCVTIMEO_NEW,
                    ref _receiveTimeoutMs);
            case LinuxConstants.SO_SNDTIMEO:
            case LinuxConstants.SO_SNDTIMEO_NEW:
                return SetTimeout(optval, task.CPU.IsAArch64 || optname == LinuxConstants.SO_SNDTIMEO_NEW,
                    ref _sendTimeoutMs);
            default:
                _ = file;
                _ = task;
                return -(int)Errno.ENOPROTOOPT;
        }
    }

    public int GetSocketOption(LinuxFile file, FiberTask task, int level, int optname, Span<byte> optval,
        out int written)
    {
        written = 4;
        if (level != LinuxConstants.SOL_SOCKET)
        {
            if (level == LinuxConstants.IPPROTO_IP || level == LinuxConstants.IPPROTO_TCP)
                return -(int)Errno.ENOPROTOOPT;
            return -(int)Errno.EOPNOTSUPP;
        }

        switch (optname)
        {
            case LinuxConstants.SO_DOMAIN:
                if (optval.Length < 4) return -(int)Errno.EINVAL;
                BinaryPrimitives.WriteInt32LittleEndian(optval, LinuxConstants.AF_UNIX);
                return 0;
            case LinuxConstants.SO_TYPE:
                if (optval.Length < 4) return -(int)Errno.EINVAL;
                BinaryPrimitives.WriteInt32LittleEndian(optval, UnixSocketType switch
                {
                    SocketType.Stream => LinuxConstants.SOCK_STREAM,
                    SocketType.Dgram => LinuxConstants.SOCK_DGRAM,
                    SocketType.Seqpacket => LinuxConstants.SOCK_SEQPACKET,
                    _ => 0
                });
                return 0;
            case LinuxConstants.SO_ERROR:
                if (optval.Length < 4) return -(int)Errno.EINVAL;
                BinaryPrimitives.WriteInt32LittleEndian(optval, 0);
                return 0;
            case LinuxConstants.SO_SNDBUF:
            case LinuxConstants.SO_RCVBUF:
                if (optval.Length < 4) return -(int)Errno.EINVAL;
                BinaryPrimitives.WriteInt32LittleEndian(optval, MaxSendBuffer);
                return 0;
            case LinuxConstants.SO_PASSCRED:
                if (optval.Length < 4) return -(int)Errno.EINVAL;
                BinaryPrimitives.WriteInt32LittleEndian(optval, _passCred ? 1 : 0);
                return 0;
            case LinuxConstants.SO_RCVTIMEO:
            case LinuxConstants.SO_RCVTIMEO_NEW:
                written = GetTimeout(optval, task.CPU.IsAArch64 || optname == LinuxConstants.SO_RCVTIMEO_NEW,
                    _receiveTimeoutMs);
                return 0;
            case LinuxConstants.SO_SNDTIMEO:
            case LinuxConstants.SO_SNDTIMEO_NEW:
                written = GetTimeout(optval, task.CPU.IsAArch64 || optname == LinuxConstants.SO_SNDTIMEO_NEW,
                    _sendTimeoutMs);
                return 0;
            case LinuxConstants.SO_PEERCRED:
            {
                // struct ucred is three little-endian int32s (pid, uid, gid) and the
                // kernel reports the recorded peer, never the calling task. Only a
                // socket that never recorded one (no socketpair, no listen, no
                // connect) falls through to cred_to_ucred(NULL): pid 0, uid/gid -1.
                // The kernel clamps the reported length to sizeof(struct ucred)
                // instead of failing, so a short buffer truncates the struct.
                // The recorded ids are raw kernel ids. Linux converts them with
                // from_kuid_munged(current_user_ns(), ...) and pid_vnr(), i.e. into
                // the *caller's* user and pid namespace. Fiberish has no user or pid
                // namespaces, so reporting the raw ids is equivalent today; adding
                // namespaces without translating here would disclose host ids.
                written = Math.Min(12, optval.Length);
                var cred = _peerCredentials;
                Span<byte> ucred = stackalloc byte[12];
                BinaryPrimitives.WriteInt32LittleEndian(ucred[..4], cred?.Pid ?? 0);
                BinaryPrimitives.WriteInt32LittleEndian(ucred[4..8], cred?.Uid ?? -1);
                BinaryPrimitives.WriteInt32LittleEndian(ucred[8..12], cred?.Gid ?? -1);
                ucred[..written].CopyTo(optval);
                return 0;
            }
            default:
                return -(int)Errno.ENOPROTOOPT;
        }
    }

    private static int SetTimeout(ReadOnlySpan<byte> value, bool guestTime64, ref long timeoutMs)
    {
        if (value.Length < (guestTime64 ? 16 : 8)) return -(int)Errno.EINVAL;

        var seconds = guestTime64
            ? BinaryPrimitives.ReadInt64LittleEndian(value)
            : BinaryPrimitives.ReadInt32LittleEndian(value);
        var microseconds = guestTime64
            ? BinaryPrimitives.ReadInt64LittleEndian(value[8..])
            : BinaryPrimitives.ReadInt32LittleEndian(value[4..]);
        if (microseconds is < 0 or >= 1_000_000) return -(int)Errno.EDOM;

        if (seconds < 0)
            timeoutMs = 0;
        else if ((seconds == 0 && microseconds == 0) || seconds >= long.MaxValue / 1000 - 1)
            timeoutMs = -1;
        else
            timeoutMs = seconds * 1000 + (microseconds + 999) / 1000;

        return 0;
    }

    private static int GetTimeout(Span<byte> destination, bool guestTime64, long timeoutMs)
    {
        Span<byte> value = stackalloc byte[16];
        timeoutMs = Math.Max(0, timeoutMs);
        var seconds = timeoutMs / 1000;
        var microseconds = timeoutMs % 1000 * 1000;
        if (guestTime64)
        {
            BinaryPrimitives.WriteInt64LittleEndian(value, seconds);
            BinaryPrimitives.WriteInt64LittleEndian(value[8..], microseconds);
        }
        else
        {
            BinaryPrimitives.WriteInt32LittleEndian(value, unchecked((int)seconds));
            BinaryPrimitives.WriteInt32LittleEndian(value[4..], (int)microseconds);
            value = value[..8];
        }

        var written = Math.Min(value.Length, destination.Length);
        value[..written].CopyTo(destination);
        return written;
    }

    public bool RegisterWait(LinuxFile file, FiberTask task, Action callback, short events)
    {
        using (EnterStateScope())
        {
            var readWatch = new QueueReadinessWatch(PollEvents.POLLIN, IsReadReady, _readWaitQueue,
                _readWaitQueue.Reset);
            var writeWatch = BuildWriteWatch(events);
            return QueueReadinessRegistration.Register(callback, task, events, readWatch, writeWatch);
        }
    }

    public IDisposable? RegisterWaitHandle(LinuxFile file, FiberTask task, Action callback, short events)
    {
        using (EnterStateScope())
        {
            var readWatch = new QueueReadinessWatch(PollEvents.POLLIN, IsReadReady, _readWaitQueue,
                _readWaitQueue.Reset);
            var writeWatch = BuildWriteWatch(events);
            return QueueReadinessRegistration.RegisterHandle(callback, task, events, readWatch, writeWatch);
        }
    }

    internal UnixSocketDebugState GetDebugState()
    {
        using (EnterStateScope())
        {
            return new UnixSocketDebugState(
                _queuedBytes,
                _receiveQueue.Count,
                _partialBuffer == null ? 0 : _partialBuffer.Length - _partialOffset,
                _peerWriteClosed,
                _shutDownRead,
                _shutDownWrite,
                _peer != null,
                _listening,
                _readWaitQueue.IsSignaled,
                _writeWaitQueue.IsSignaled);
        }
    }

    internal UnixSocketDebugDequeueResult? DebugTryDequeue(int maxBytes)
    {
        using (EnterStateScope())
        {
            if (_partialBuffer != null)
            {
                var toCopy = Math.Min(maxBytes, _partialBuffer.Length - _partialOffset);
                var data = new byte[toCopy];
                Array.Copy(_partialBuffer, _partialOffset, data, 0, toCopy);
                _partialOffset += toCopy;
                if (_partialOffset >= _partialBuffer.Length)
                {
                    _partialBuffer = null;
                    _partialOffset = 0;
                }

                if (_receiveQueue.Count == 0 && _partialBuffer == null)
                    _readWaitQueue.Reset();
                _queuedBytes -= toCopy;
                UpdateWriteWaitQueueState();
                _writeWaitQueue.Set();
                return new UnixSocketDebugDequeueResult(toCopy, data, 0, GetDebugState());
            }

            if (!_receiveQueue.TryDequeue(out var msg))
                return null;

            var bytes = Math.Min(maxBytes, msg.Data.Length);
            var copied = new byte[bytes];
            Array.Copy(msg.Data, 0, copied, 0, bytes);

            if (UnixSocketType == SocketType.Stream && bytes < msg.Data.Length)
            {
                _partialBuffer = msg.Data;
                _partialOffset = bytes;
            }

            _queuedBytes -= bytes;
            if (UnixSocketType != SocketType.Stream || bytes >= msg.Data.Length)
                _queuedBytes -= msg.Data.Length - bytes;
            UpdateWriteWaitQueueState();
            if (_receiveQueue.Count == 0 && _partialBuffer == null)
                _readWaitQueue.Reset();
            return new UnixSocketDebugDequeueResult(bytes, copied, msg.Fds.Count, GetDebugState());
        }
    }

    private StateScope EnterStateScope([CallerMemberName] string? caller = null)
    {
        return default;
    }

    public void ConnectPair(UnixSocketInode peer)
    {
        using (EnterStateScope())
        {
            _peer = peer;
            _peerWriteClosed = false;
            _listening = false;
        }
    }

    public void DisconnectPeer()
    {
        using (EnterStateScope())
        {
            _peer = null;
            _peerWriteClosed = false;
            _peerSunPathRaw = null;
        }

        _writeWaitQueue.Set();
    }

    public int Listen(int backlog, UnixCredentials listenerCredentials)
    {
        if (UnixSocketType == SocketType.Dgram) return -(int)Errno.EOPNOTSUPP;

        using (EnterStateScope())
        {
            if (_peer != null) return -(int)Errno.EINVAL;
            _listening = true;
            _listenBacklog = Math.Max(1, backlog);
            // unix_listen() latches the listening task's credentials "so connect can
            // copy them"; without it a client has nothing to report as its peer. The
            // parameter is required: an omitted argument used to mean "report
            // 0/-1/-1 to every client", which is the bug this latch exists to avoid.
            _peerCredentials = listenerCredentials;
            return 0;
        }
    }

    public int EnqueueConnection(UnixSocketInode accepted)
    {
        using (EnterStateScope())
        {
            if (!_listening) return -(int)Errno.ECONNREFUSED;
            if (_pendingConnections.Count >= _listenBacklog) return -(int)Errno.EAGAIN;
            accepted._checkpointExternalOwner = _checkpointExternalOwner;
            _pendingConnections.Enqueue(accepted);
            _readWaitQueue.Set();
            return 0;
        }
    }

    public async ValueTask<(int Rc, UnixSocketInode? Inode)> AcceptAsync(LinuxFile file, FiberTask task, int flags)
    {
        using (EnterStateScope())
        {
            if (!_listening) return (-(int)Errno.EINVAL, null);
        }

        var deadline = GetDeadline(task, _receiveTimeoutMs);
        while (true)
        {
            using (EnterStateScope())
            {
                if (_pendingConnections.TryDequeue(out var accepted))
                {
                    if (_pendingConnections.Count == 0)
                        _readWaitQueue.Reset();
                    return (0, accepted);
                }
            }

            if ((file.Flags & FileFlags.O_NONBLOCK) != 0)
                return (-(int)Errno.EAGAIN, null);

            var wait = await WaitForIoAsync(_readWaitQueue, task, deadline);
            if (wait < 0) return (wait, null);
        }
    }

    public int Shutdown(int how)
    {
        UnixSocketInode? peerToNotifyWriteClosed = null;
        switch (how)
        {
            case 0: // SHUT_RD
                using (EnterStateScope())
                {
                    _shutDownRead = true;
                    _peerWriteClosed = true;
                    _partialBuffer = null;
                    _partialOffset = 0;
                    while (_receiveQueue.TryDequeue(out var dropped))
                        ReleaseQueuedFds(dropped.Fds);
                    _queuedBytes = 0;
                    UpdateWriteWaitQueueState();
                }

                _readWaitQueue.Set();
                _writeWaitQueue.Set();
                return 0;

            case 1: // SHUT_WR
                using (EnterStateScope())
                {
                    if (_shutDownWrite) return 0;
                    _shutDownWrite = true;
                    if (UnixSocketType != SocketType.Dgram) peerToNotifyWriteClosed = _peer;
                }

                peerToNotifyWriteClosed?.NotifyPeerWriteClosed();
                return 0;

            case 2: // SHUT_RDWR
                using (EnterStateScope())
                {
                    _shutDownRead = true;
                    _shutDownWrite = true;
                    _peerWriteClosed = true;
                    _partialBuffer = null;
                    _partialOffset = 0;
                    while (_receiveQueue.TryDequeue(out var dropped))
                        ReleaseQueuedFds(dropped.Fds);
                    _queuedBytes = 0;
                    if (UnixSocketType != SocketType.Dgram) peerToNotifyWriteClosed = _peer;
                    UpdateWriteWaitQueueState();
                }

                peerToNotifyWriteClosed?.NotifyPeerWriteClosed();
                _readWaitQueue.Set();
                _writeWaitQueue.Set();
                return 0;

            default:
                return -(int)Errno.EINVAL;
        }
    }

    private void NotifyPeerWriteClosed()
    {
        using (EnterStateScope())
        {
            _peerWriteClosed = true;
        }

        _readWaitQueue.Set();
        _writeWaitQueue.Set();
    }

    public void SetLocalSunPathRaw(byte[]? raw)
    {
        using (EnterStateScope())
        {
            _localSunPathRaw = raw == null ? null : [.. raw];
        }
    }

    public byte[]? GetLocalSunPathRaw()
    {
        using (EnterStateScope())
        {
            return _localSunPathRaw == null ? null : [.. _localSunPathRaw];
        }
    }

    public void SetPeerSunPathRaw(byte[]? raw)
    {
        using (EnterStateScope())
        {
            _peerSunPathRaw = raw == null ? null : [.. raw];
        }
    }

    public byte[]? GetPeerSunPathRaw()
    {
        using (EnterStateScope())
        {
            return _peerSunPathRaw == null ? null : [.. _peerSunPathRaw];
        }
    }

    public void SetPeerCredentials(UnixCredentials? credentials)
    {
        using (EnterStateScope())
        {
            _peerCredentials = credentials;
        }
    }

    public UnixCredentials? GetPeerCredentials()
    {
        using (EnterStateScope())
        {
            return _peerCredentials;
        }
    }

    public void SetSendCredentialsOverride(UnixCredentials? credentials)
    {
        using (EnterStateScope())
        {
            _sendCredentialsOverride = credentials;
        }
    }

    public void SetReleaseUnbindCallback(Action<UnixSocketInode>? callback)
    {
        using (EnterStateScope())
        {
            _releaseUnbindCallback = callback;
        }
    }

    public override short Poll(LinuxFile file, short events)
    {
        short revents = 0;
        using (EnterStateScope())
        {
            var readWatch = new QueueReadinessWatch(PollEvents.POLLIN, IsReadReady, _readWaitQueue,
                _readWaitQueue.Reset);
            var writeWatch = BuildWriteWatch(events);
            revents |= QueueReadinessRegistration.ComputeRevents(events, readWatch, writeWatch);

            if ((events & PollEvents.POLLOUT) != 0 && !_listening &&
                (_shutDownWrite || _peer == null || _peer._shutDownRead))
                revents |= PollEvents.POLLERR;

            if (_shutDownRead && _shutDownWrite) revents |= PollEvents.POLLHUP;
        }

        return revents;
    }

    private bool IsReadReady()
    {
        if (_listening)
            return _pendingConnections.Count > 0;

        return _receiveQueue.Count > 0 || _partialBuffer != null || _shutDownRead || _peerWriteClosed;
    }

    private int BytesAvailableLocked()
    {
        if (_partialBuffer != null)
            return _partialBuffer.Length - _partialOffset;

        if (UnixSocketType != SocketType.Stream && _receiveQueue.TryPeek(out var nextMessage))
            return nextMessage.Data.Length;

        return _queuedBytes;
    }

    private QueueReadinessWatch BuildWriteWatch(short events)
    {
        if ((events & PollEvents.POLLOUT) == 0 || _listening || _shutDownWrite || _peer == null || _peer._shutDownRead)
            return default;

        return new QueueReadinessWatch(PollEvents.POLLOUT, () => _peer._queuedBytes < MaxSendBuffer, _writeWaitQueue,
            _writeWaitQueue.Reset);
    }

    public override bool RegisterWait(LinuxFile file, Action callback, short events)
    {
        return false;
    }

    public override IDisposable? RegisterWaitHandle(LinuxFile file, Action callback, short events)
    {
        return null;
    }

    public override IDisposable? RegisterEdgeTriggeredWaitHandle(LinuxFile file, Action callback, short events)
    {
        using (EnterStateScope())
        {
            var readWatch = new QueueReadinessWatch(PollEvents.POLLIN, IsReadReady, _readWaitQueue,
                _readWaitQueue.Reset);
            var writeWatch = BuildWriteWatch(events);
            return QueueReadinessRegistration.RegisterHandleOnNextSignal(callback, _scheduler, events, readWatch,
                writeWatch);
        }
    }

    public override int Ioctl(LinuxFile linuxFile, FiberTask task, uint request, ulong arg)
    {
        var engine = task.CPU;
        switch (request)
        {
            case LinuxConstants.FIONBIO:
            {
                Span<byte> valBuf = stackalloc byte[4];
                if (!engine.CopyFromUser(arg, valBuf))
                    return -(int)Errno.EFAULT;

                var val = MemoryMarshal.Read<int>(valBuf);
                if (val != 0)
                    linuxFile.Flags |= FileFlags.O_NONBLOCK;
                else
                    linuxFile.Flags &= ~FileFlags.O_NONBLOCK;
                return 0;
            }
            case LinuxConstants.FIONREAD:
            {
                int available;
                using (EnterStateScope())
                {
                    available = BytesAvailableLocked();
                }

                Span<byte> valBuf = stackalloc byte[4];
                MemoryMarshal.Write(valBuf, in available);
                return engine.CopyToUser(arg, valBuf) ? 0 : -(int)Errno.EFAULT;
            }
            default:
                return base.Ioctl(linuxFile, task, request, arg);
        }
    }

    public override async ValueTask<AwaitResult> WaitForRead(LinuxFile file, FiberTask task)
    {
        return await _readWaitQueue.WaitInterruptiblyAsync(task);
    }

    public override async ValueTask<AwaitResult> WaitForWrite(LinuxFile file, FiberTask task,
        int minWritableBytes = 1)
    {
        _ = minWritableBytes;
        return await _writeWaitQueue.WaitInterruptiblyAsync(task);
    }

    public void EnqueueMessage(UnixMessage msg)
    {
        using (EnterStateScope())
        {
            if (_shutDownRead || _peerWriteClosed)
            {
                ReleaseQueuedFds(msg.Fds);
                return;
            }

            _receiveQueue.Enqueue(msg);
            _queuedBytes += msg.Data.Length;
            UpdateWriteWaitQueueState();
        }

        _readWaitQueue.Set(); // Signal that data is available (like PipeInode)
    }

    public void PeerDisconnected()
    {
        using (EnterStateScope())
        {
            _shutDownRead = true;
            _shutDownWrite = true;
            _peerWriteClosed = true;
            _peer = null;
            UpdateWriteWaitQueueState();
        }

        _readWaitQueue.Signal();
        _writeWaitQueue.Signal();
    }

    public ValueTask<(int BytesRead, List<LinuxFile>? Fds, byte[]? SourceSunPathRaw, UnixCredentials? Credentials)>
        RecvMessageAsync(LinuxFile file, FiberTask task, byte[] buffer, int flags, int maxBytes = -1) =>
        RecvMessageCore(file, task, buffer, maxBytes,
            (file.Flags & FileFlags.O_NONBLOCK) != 0 || (flags & LinuxConstants.MSG_DONTWAIT) != 0,
            GetDeadline(task, _receiveTimeoutMs));

    internal ValueTask<(int BytesRead, List<LinuxFile>? Fds, byte[]? SourceSunPathRaw, UnixCredentials? Credentials)>
        ResumeCheckpointReceive(LinuxFile file, FiberTask task, byte[] buffer, int maxBytes) =>
        RecvMessageCore(file, task, buffer, maxBytes, nonBlocking: false, deadline: null);

    private async ValueTask<(int BytesRead, List<LinuxFile>? Fds, byte[]? SourceSunPathRaw, UnixCredentials? Credentials)>
        RecvMessageCore(LinuxFile file, FiberTask task, byte[] buffer, int maxBytes, bool nonBlocking, long? deadline)
    {
        var recvLen = maxBytes > 0 ? Math.Min(maxBytes, buffer.Length) : buffer.Length;
        if (recvLen <= 0) return (0, null, null, null);
        while (true)
        {
            using (EnterStateScope())
            {
                if (_partialBuffer != null)
                {
                    var toCopy = Math.Min(recvLen, _partialBuffer.Length - _partialOffset);
                    Array.Copy(_partialBuffer, _partialOffset, buffer, 0, toCopy);
                    _partialOffset += toCopy;
                    if (_partialOffset >= _partialBuffer.Length)
                    {
                        _partialBuffer = null;
                        _partialOffset = 0;
                    }

                    if (_receiveQueue.Count == 0 && _partialBuffer == null)
                        _readWaitQueue.Reset();
                    _queuedBytes -= toCopy;
                    UpdateWriteWaitQueueState();
                    _writeWaitQueue.Set();
                    return (toCopy, null, null, null);
                }

                if (_receiveQueue.TryDequeue(out var msg))
                {
                    var toCopy = Math.Min(recvLen, msg.Data.Length);
                    Array.Copy(msg.Data, 0, buffer, 0, toCopy);

                    if (UnixSocketType == SocketType.Stream && toCopy < msg.Data.Length)
                    {
                        _partialBuffer = msg.Data;
                        _partialOffset = toCopy;
                    }

                    // For Datagram, truncated bytes are discarded.
                    _queuedBytes -= toCopy;
                    if (UnixSocketType != SocketType.Stream || toCopy >= msg.Data.Length)
                        _queuedBytes -= msg.Data.Length - toCopy; // discard remainder for dgram
                    UpdateWriteWaitQueueState();
                    if (_receiveQueue.Count == 0 && _partialBuffer == null)
                        _readWaitQueue.Reset();
                    return (toCopy, msg.Fds, msg.SourceSunPathRaw, msg.Credentials);
                }

                if (_shutDownRead)
                    return (0, null, null, null); // EOF

                if (UnixSocketType != SocketType.Dgram)
                {
                    if (_peer == null)
                        return (-(int)Errno.ENOTCONN, null, null, null);
                    if (_peerWriteClosed && _receiveQueue.Count == 0)
                        return (0, null, null, null); // EOF
                }
            }

            _writeWaitQueue.Set();

            if (nonBlocking)
                return (-(int)Errno.EAGAIN, null, null, null);

            var wait = await WaitForIoAsync(_readWaitQueue, task, deadline);
            if (wait < 0) return (wait, null, null, null);
        }
    }

    public async ValueTask<int> SendMessageAsync(LinuxFile file, FiberTask task, byte[] data, List<LinuxFile>? fds,
        int flags)
    {
        return await SendMessageAsync(file, task, data, fds, flags, null);
    }

    public ValueTask<int> SendMessageAsync(LinuxFile file, FiberTask task, ReadOnlyMemory<byte> data,
        List<LinuxFile>? fds, int flags, UnixSocketInode? explicitPeer)
    {
        return SendMessageAsync(file, task, data, fds, flags, explicitPeer, GetDeadline(task, _sendTimeoutMs));
    }

    private async ValueTask<int> SendMessageAsync(LinuxFile file, FiberTask task, ReadOnlyMemory<byte> data,
        List<LinuxFile>? fds, int flags, UnixSocketInode? explicitPeer, long? deadline)
    {
        var nonBlocking = (file.Flags & FileFlags.O_NONBLOCK) != 0 ||
                          (flags & LinuxConstants.MSG_DONTWAIT) != 0;
        UnixSocketInode? peer;
        using (EnterStateScope())
        {
            if (_shutDownWrite) return -(int)Errno.EPIPE;
            if (_listening) return -(int)Errno.EINVAL;
            peer = explicitPeer ?? _peer;
        }

        if (peer == null)
            return UnixSocketType == SocketType.Dgram ? -(int)Errno.EDESTADDRREQ : -(int)Errno.ENOTCONN;

        while (true)
        {
            using (peer.EnterStateScope())
            {
                var peerError = GetPeerWriteError(peer);
                if (peerError != 0) return peerError;
                if (peer._queuedBytes < MaxSendBuffer)
                    break;
            }

            if (nonBlocking)
                return -(int)Errno.EAGAIN;

            var wait = await WaitForIoAsync(peer._writeWaitQueue, task, deadline);
            if (wait < 0) return wait;

            using (EnterStateScope())
            {
                if (_shutDownWrite) return -(int)Errno.EPIPE;
                var currentPeer = explicitPeer ?? _peer;
                if (currentPeer == null) return -(int)Errno.EPIPE;
                peer = currentPeer;
            }
        }

        var clonedData = data.ToArray();
        UnixCredentials? credentials = null;
        if (peer._passCred)
            credentials = _sendCredentialsOverride ??
                          new UnixCredentials(task.Process.TGID, task.Process.EUID, task.Process.EGID);

        var msg = new UnixMessage
        {
            Data = clonedData,
            SourceSunPathRaw = GetLocalSunPathRaw(),
            Credentials = credentials
        };
        if (fds != null)
        {
            foreach (var f in fds) f.Get();
            msg.Fds.AddRange(fds);
        }

        peer.EnqueueMessage(msg);
        return clonedData.Length;
    }

    private static long? GetDeadline(FiberTask task, long timeoutMs)
    {
        if (timeoutMs < 0) return null;

        var now = task.CommonKernel.CurrentRealTick;
        return now + Math.Min(timeoutMs, long.MaxValue - now);
    }

    private static async ValueTask<int> WaitForIoAsync(AsyncWaitQueue queue, FiberTask task, long? deadline)
    {
        var remaining = deadline - task.CommonKernel.CurrentRealTick;
        if (remaining <= 0) return -(int)Errno.EAGAIN;

        var interrupted = deadline.HasValue ? Errno.EINTR : Errno.ERESTARTSYS;
        if (task.HasInterruptingPendingSignal()) return -(int)interrupted;

        var result = remaining.HasValue
            ? await queue.WaitInterruptiblyAsync(task, (int)Math.Min(remaining.Value, int.MaxValue))
            : await queue.WaitInterruptiblyAsync(task);
        if (result == AwaitResult.Interrupted || task.HasInterruptingPendingSignal()) return -(int)interrupted;
        return 0;
    }

    public async ValueTask<int> SendMessageAsync(LinuxFile file, FiberTask task, byte[] data, List<LinuxFile>? fds,
        int flags,
        UnixSocketInode? explicitPeer)
    {
        return await SendMessageAsync(file, task, data.AsMemory(), fds, flags, explicitPeer);
    }

    private int GetPeerWriteError(UnixSocketInode peer)
    {
        if (UnixSocketType == SocketType.Dgram && peer._lifecycleClosed)
        {
            if (ReferenceEquals(_peer, peer)) DisconnectPeer();
            return -(int)Errno.ECONNREFUSED;
        }
        return peer._shutDownRead ? -(int)Errno.EPIPE : 0;
    }

    private void CloseLifecycleOnce()
    {
        Action<UnixSocketInode>? callback;
        UnixSocketInode? peerToNotify;
        using (EnterStateScope())
        {
            if (_lifecycleClosed) return;
            _lifecycleClosed = true;
            callback = _releaseUnbindCallback;
            _releaseUnbindCallback = null;
            peerToNotify = UnixSocketType == SocketType.Dgram ? null : _peer;
            _peer = null;
            _shutDownRead = true;
            _shutDownWrite = true;
            _peerWriteClosed = true;
            _partialBuffer = null;
            _partialOffset = 0;
            while (_receiveQueue.TryDequeue(out var msg)) ReleaseQueuedFds(msg.Fds);

            _queuedBytes = 0;
            UpdateWriteWaitQueueState();
        }

        peerToNotify?.PeerDisconnected();
        _readWaitQueue.Signal();
        _writeWaitQueue.Signal();
        callback?.Invoke(this);
    }

    public override void Release(LinuxFile linuxFile)
    {
        CloseLifecycleOnce();
    }

    protected override void OnEvictCache()
    {
        CloseLifecycleOnce();
        base.OnEvictCache();
    }

    public override int ReadToHost(FiberTask? task, LinuxFile file, Span<byte> buffer, long offset)
    {
        _ = task;
        using (EnterStateScope())
        {
            if (_partialBuffer != null)
            {
                var toCopy = Math.Min(buffer.Length, _partialBuffer.Length - _partialOffset);
                new ReadOnlySpan<byte>(_partialBuffer, _partialOffset, toCopy).CopyTo(buffer.Slice(0, toCopy));
                _partialOffset += toCopy;
                if (_partialOffset >= _partialBuffer.Length)
                {
                    _partialBuffer = null;
                    _partialOffset = 0;
                }

                // Reset read wait queue if no more data
                if (_receiveQueue.Count == 0 && _partialBuffer == null)
                    _readWaitQueue.Reset();
                _queuedBytes -= toCopy;
                UpdateWriteWaitQueueState();
                _writeWaitQueue.Set(); // backpressure relief 
                return toCopy;
            }

            if (_receiveQueue.TryDequeue(out var msg))
            {
                var toCopy = Math.Min(buffer.Length, msg.Data.Length);
                new ReadOnlySpan<byte>(msg.Data, 0, toCopy).CopyTo(buffer.Slice(0, toCopy));

                if (UnixSocketType == SocketType.Stream && toCopy < msg.Data.Length)
                {
                    _partialBuffer = msg.Data;
                    _partialOffset = toCopy;
                }

                if (msg.Fds != null)
                    foreach (var f in msg.Fds)
                        f.Close();

                // Reset read wait queue if no more data
                if (_receiveQueue.Count == 0 && _partialBuffer == null)
                    _readWaitQueue.Reset();

                _queuedBytes -= msg.Data.Length;
                if (UnixSocketType == SocketType.Stream && toCopy < msg.Data.Length)
                    _queuedBytes += msg.Data.Length - toCopy; // partial still queued
                UpdateWriteWaitQueueState();
                _writeWaitQueue.Set(); // backpressure relief

                return toCopy;
            }

            if (_shutDownRead || _peer == null || _peerWriteClosed)
                return 0; // EOF
        }

        return -(int)Errno.EAGAIN;
    }

    public override int WriteFromHost(FiberTask? task, LinuxFile file, ReadOnlySpan<byte> buffer,
        long offset)
    {
        _ = task;
        UnixSocketInode? peer;
        using (EnterStateScope())
        {
            if (_shutDownWrite) return -(int)Errno.EPIPE;
            if (_listening) return -(int)Errno.EINVAL;
            if (_peer == null)
                return UnixSocketType == SocketType.Dgram ? -(int)Errno.EDESTADDRREQ : -(int)Errno.ENOTCONN;
            peer = _peer;
        }

        // Backpressure check for synchronous write
        using (peer.EnterStateScope())
        {
            var peerError = GetPeerWriteError(peer);
            if (peerError != 0) return peerError;
            if (peer._queuedBytes >= MaxSendBuffer)
                return -(int)Errno.EAGAIN;
        }

        var clonedData = buffer.ToArray();
        var msg = new UnixMessage { Data = clonedData, SourceSunPathRaw = GetLocalSunPathRaw() };
        peer.EnqueueMessage(msg);
        return buffer.Length;
    }

    public override async ValueTask<int> ReadV(Engine engine, LinuxFile file, FiberTask? task,
        ArraySegment<Iovec> iovs, long offset, int flags)
    {
        if (task == null) return -(int)Errno.EPERM;

        var totalCap = 0L;
        foreach (var iov in iovs) totalCap += iov.Len;
        if (totalCap == 0) return 0;

        var recvFlags = 0;
        if ((file.Flags & FileFlags.O_NONBLOCK) != 0 || (flags & 0x00000008) != 0)
            recvFlags |= LinuxConstants.MSG_DONTWAIT;

        var chunkBuf = ArrayPool<byte>.Shared.Rent((int)Math.Min(totalCap, 65536));
        try
        {
            var totalRead = 0;
            var iovIndex = 0;
            var iovOffset = 0u;

            while (totalRead < totalCap)
            {
                var gatherLen = (int)Math.Min(totalCap - totalRead, 65536);

                // For stream sockets, after first successful read we don't want to block
                var currentFlags = recvFlags;
                if (totalRead > 0 && UnixSocketType == SocketType.Stream)
                    currentFlags |= LinuxConstants.MSG_DONTWAIT;

                var n = await RecvAsync(file, task, chunkBuf, currentFlags, gatherLen);

                if (n < 0)
                {
                    if (n == -(int)Errno.EAGAIN && totalRead > 0)
                        break;
                    return totalRead > 0 ? totalRead : n;
                }

                if (n == 0) break; // EOF

                var chunkProcessed = 0;
                while (chunkProcessed < n && iovIndex < iovs.Count)
                {
                    var iov = iovs[iovIndex];
                    var rem = iov.Len - iovOffset;
                    if (rem == 0)
                    {
                        iovIndex++;
                        iovOffset = 0;
                        continue;
                    }

                    var toCopy = (int)Math.Min(n - chunkProcessed, rem);
                    if (!engine.CopyToUser(iov.BaseAddr + iovOffset, chunkBuf.AsSpan(chunkProcessed, toCopy)))
                        return totalRead > 0 ? totalRead : -(int)Errno.EFAULT;

                    chunkProcessed += toCopy;
                    totalRead += toCopy;
                    iovOffset += (uint)toCopy;
                    if (iovOffset >= iov.Len)
                    {
                        iovIndex++;
                        iovOffset = 0;
                    }
                }

                if (UnixSocketType != SocketType.Stream)
                    break; // Datagrams only read one message!
            }

            return totalRead;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunkBuf);
        }
    }

    public override async ValueTask<int> WriteV(Engine engine, LinuxFile file, FiberTask? task,
        ArraySegment<Iovec> iovs, long offset, int flags)
    {
        if (task == null) return -(int)Errno.EPERM;

        var totalLen = 0L;
        foreach (var iov in iovs) totalLen += iov.Len;
        if (totalLen == 0) return 0;
        if (totalLen > 65536 && UnixSocketType == SocketType.Dgram)
            return -(int)Errno.EMSGSIZE;

        var toRent = UnixSocketType == SocketType.Dgram ? (int)totalLen : (int)Math.Min(totalLen, 65536);
        var chunkBuf = ArrayPool<byte>.Shared.Rent(toRent);
        try
        {
            var totalWritten = 0;
            var iovIndex = 0;
            var iovOffset = 0u;
            var deadline = GetDeadline(task, _sendTimeoutMs);

            while (totalWritten < totalLen)
            {
                var gatherLen = 0;

                // Gather up to 64K
                while (iovIndex < iovs.Count && gatherLen < 65536)
                {
                    var iov = iovs[iovIndex];
                    var rem = iov.Len - iovOffset;
                    if (rem == 0)
                    {
                        iovIndex++;
                        iovOffset = 0;
                        continue;
                    }

                    var copyLen = (int)Math.Min(rem, 65536 - gatherLen);
                    if (!engine.CopyFromUser(iov.BaseAddr + iovOffset, chunkBuf.AsSpan(gatherLen, copyLen)))
                        return totalWritten > 0 ? totalWritten : -(int)Errno.EFAULT;

                    gatherLen += copyLen;
                    iovOffset += (uint)copyLen;
                    if (iovOffset >= iov.Len)
                    {
                        iovIndex++;
                        iovOffset = 0;
                    }
                }

                if (gatherLen == 0) break;

                var payload = chunkBuf.AsMemory(0, gatherLen);
                var sendFlags = 0;
                if ((flags & 0x00000008) != 0 /* RWF_NOWAIT */)
                    sendFlags |= LinuxConstants.MSG_DONTWAIT;

                var n = await SendAsync(file, task, payload, sendFlags, deadline);

                if (n == -(int)Errno.EPIPE) return n;

                if (n < 0)
                    return totalWritten > 0 ? totalWritten : n;

                totalWritten += n;
                if (n < gatherLen) break; // Partial write
            }

            return totalWritten;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunkBuf);
        }
    }

    private static void ReleaseQueuedFds(List<LinuxFile>? fds)
    {
        if (fds == null || fds.Count == 0) return;
        foreach (var f in fds) f.Close();
    }

    private void UpdateWriteWaitQueueState()
    {
        if (_queuedBytes >= MaxSendBuffer || _shutDownRead)
            _writeWaitQueue.Reset();
        else
            _writeWaitQueue.Set();
    }

    // Single-thread scheduling model: keep a using-scope shape so lock semantics
    // can be introduced centrally later without changing call sites.
    private readonly struct StateScope : IDisposable
    {
        public void Dispose()
        {
        }
    }
}
