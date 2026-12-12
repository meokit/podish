using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using Fiberish.Core;
using Fiberish.Core.Net;
using Fiberish.Native;
using Fiberish.Syscalls;

namespace Fiberish.VFS;

internal sealed record NetlinkSocketAddress(uint PortId, uint Groups);

public readonly record struct NetlinkRecvResult(int CopiedBytes, int OriginalLength, uint MulticastGroup);

public sealed partial class NetlinkSocketInode : Inode, ITaskWaitSource, IDispatcherWaitSource,
    IDispatcherEdgeWaitSource, ISocketOptionOps, IGuestNetworkListener
{
    private const int MaxAckOriginalLength = 1024;
    private const int DefaultSocketBufferBytes = 212992;
    private const int MaxSocketBufferBytes = 8 * 1024 * 1024;

    private readonly Lock _queueGate = new();
    private readonly HashSet<uint> _memberships = [];
    private readonly AsyncWaitQueue _readWaitQueue;
    private readonly Queue<(byte[] Data, uint MulticastGroup)> _responses = new();
    private readonly KernelScheduler _scheduler;
    private readonly GuestNetworkState? _state;
    private int _recvBufferBytes = DefaultSocketBufferBytes;
    private int _sendBufferBytes = DefaultSocketBufferBytes;
    private bool _passCred;

    internal NetlinkSocketAddress Address { get; set; } = new(0, 0);
    internal NetlinkSocketAddress? Peer { get; private set; }
    internal bool PassCred => _passCred;

    public NetlinkSocketInode(ulong ino, SuperBlock sb, KernelScheduler scheduler, GuestNetworkState? state)
    {
        Ino = ino;
        SuperBlock = sb;
        Type = InodeType.Socket;
        Mode = 0x1ED;
        _scheduler = scheduler;
        _readWaitQueue = new AsyncWaitQueue(scheduler);
        _state = state;
        // Route sockets observe the shared guest network state; the callback is held weakly by
        // the state, so an abandoned socket cannot keep the state alive.
        _state?.Subscribe(this);
    }

    bool IDispatcherWaitSource.RegisterWait(LinuxFile file, IReadyDispatcher dispatcher, Action callback,
        short events)
    {
        return ((IDispatcherWaitSource)this).RegisterWaitHandle(file, dispatcher, callback, events) != null;
    }

    IDisposable? IDispatcherWaitSource.RegisterWaitHandle(LinuxFile file, IReadyDispatcher dispatcher,
        Action callback, short events)
    {
        if ((events & PollEvents.POLLIN) == 0)
            return null;
        var scheduler = dispatcher.Scheduler
                        ?? throw new InvalidOperationException(
                            "Netlink readiness wait requires an explicit scheduler.");
        using (EnterStateScope())
        {
            var readWatch = new QueueReadinessWatch(PollEvents.POLLIN, () => _responses.Count > 0, _readWaitQueue,
                _readWaitQueue.Reset);
            return QueueReadinessRegistration.RegisterHandle(callback, scheduler, events, readWatch);
        }
    }

    IDisposable? IDispatcherEdgeWaitSource.RegisterEdgeTriggeredWaitHandle(LinuxFile file,
        IReadyDispatcher dispatcher, Action callback, short events)
    {
        if ((events & PollEvents.POLLIN) == 0)
            return null;
        var scheduler = dispatcher.Scheduler
                        ?? throw new InvalidOperationException(
                            "Netlink readiness wait requires an explicit scheduler.");
        using (EnterStateScope())
        {
            var readWatch = new QueueReadinessWatch(PollEvents.POLLIN, () => _responses.Count > 0, _readWaitQueue,
                _readWaitQueue.Reset);
            return QueueReadinessRegistration.RegisterHandleOnNextSignal(callback, scheduler, events, readWatch);
        }
    }

    public bool RegisterWait(LinuxFile file, FiberTask task, Action callback, short events)
    {
        _ = task;
        return RegisterWaitHandle(file, task, callback, events) != null;
    }

    public IDisposable? RegisterWaitHandle(LinuxFile file, FiberTask task, Action callback, short events)
    {
        _ = task;
        if ((events & PollEvents.POLLIN) == 0)
            return null;
        using (EnterStateScope())
        {
            var readWatch = new QueueReadinessWatch(PollEvents.POLLIN, () => _responses.Count > 0, _readWaitQueue,
                _readWaitQueue.Reset);
            return QueueReadinessRegistration.RegisterHandle(callback, task, events, readWatch);
        }
    }

    private StateScope EnterStateScope([CallerMemberName] string? caller = null)
    {
        return new StateScope(_queueGate);
    }

    // ── connect / bind ──────────────────────────────────────────────────────

    /// <summary>
    ///     Connects this socket to a netlink peer. Only the kernel endpoint (port id 0) exists in
    ///     this guest; an unbound socket is auto-bound to the caller's port id, matching Linux.
    /// </summary>
    internal int Connect(FiberTask task, NetlinkSocketAddress peer)
    {
        ArgumentNullException.ThrowIfNull(task);
        lock (_queueGate)
        {
            if (Peer != null && !Peer.Equals(peer))
                return -(int)Errno.EISCONN;
            if (peer.PortId != 0)
                return -(int)Errno.ECONNREFUSED;

            if (Address.PortId == 0)
                Address = Address with { PortId = (uint)task.Process.TGID };
            Peer = peer;
            return 0;
        }
    }

    internal int Bind(FiberTask task, NetlinkSocketAddress address)
    {
        ArgumentNullException.ThrowIfNull(task);
        lock (_queueGate)
        {
            if (Address.PortId != 0)
                return -(int)Errno.EINVAL;
            Address = address with { PortId = address.PortId == 0 ? (uint)task.Process.TGID : address.PortId };
            return 0;
        }
    }

    // ── data path ───────────────────────────────────────────────────────────

    public ValueTask<int> SendAsync(LinuxFile file, FiberTask task, ReadOnlyMemory<byte> payload, int flags)
    {
        _ = file;
        _ = flags;
        return ValueTask.FromResult(HandleWrite(task, payload.Span));
    }

    public async ValueTask<int> RecvAsync(LinuxFile file, FiberTask task, byte[] buffer, int flags, int maxBytes = -1)
    {
        var result = await RecvPacketAsync(file, task, buffer, flags, maxBytes);
        if (result.CopiedBytes < 0)
            return result.CopiedBytes;

        return (flags & LinuxConstants.MSG_TRUNC) != 0 ? result.OriginalLength : result.CopiedBytes;
    }

    public async ValueTask<NetlinkRecvResult> RecvPacketAsync(LinuxFile file, FiberTask task, byte[] buffer, int flags,
        int maxBytes = -1)
    {
        var recvLen = maxBytes >= 0 ? Math.Min(maxBytes, buffer.Length) : buffer.Length;
        if (recvLen <= 0 && (flags & LinuxConstants.MSG_TRUNC) == 0)
            return new NetlinkRecvResult(0, 0, 0);

        while (true)
        {
            (byte[]? Data, uint MulticastGroup) packet = default;
            AsyncWaitQueue? waitQueue = null;
            using (EnterStateScope())
            {
                if (_responses.Count > 0)
                {
                    packet = (flags & LinuxConstants.MSG_PEEK) != 0
                        ? _responses.Peek()
                        : _responses.Dequeue();
                    if (_responses.Count == 0)
                        _readWaitQueue.Reset();
                }
                else
                {
                    waitQueue = _readWaitQueue;
                }
            }

            if (packet.Data != null)
            {
                var copyLen = Math.Min(Math.Max(recvLen, 0), packet.Data.Length);
                if (copyLen > 0)
                    packet.Data.AsSpan(0, copyLen).CopyTo(buffer);
                return new NetlinkRecvResult(copyLen, packet.Data.Length, packet.MulticastGroup);
            }

            if ((file.Flags & FileFlags.O_NONBLOCK) != 0 || (flags & LinuxConstants.MSG_DONTWAIT) != 0)
                return new NetlinkRecvResult(-(int)Errno.EAGAIN, 0, 0);

            if (task.HasInterruptingPendingSignal())
                return new NetlinkRecvResult(-(int)Errno.ERESTARTSYS, 0, 0);

            var result = await (waitQueue ?? _readWaitQueue).WaitInterruptiblyAsync(task);
            if (result == AwaitResult.Interrupted)
                return new NetlinkRecvResult(-(int)Errno.ERESTARTSYS, 0, 0);
        }
    }

    public override int WriteFromHost(FiberTask? task, LinuxFile linuxFile,
        ReadOnlySpan<byte> buffer, long offset)
    {
        _ = linuxFile;
        _ = offset;
        return HandleWrite(task, buffer);
    }

    public override int ReadToHost(FiberTask? task, LinuxFile linuxFile, Span<byte> buffer,
        long offset)
    {
        _ = task;
        _ = linuxFile;
        _ = offset;
        using (EnterStateScope())
        {
            if (_responses.Count == 0)
                return -(int)Errno.EAGAIN;

            var (message, _) = _responses.Dequeue();
            if (_responses.Count == 0)
                _readWaitQueue.Reset();

            var copyLen = Math.Min(buffer.Length, message.Length);
            message.AsSpan(0, copyLen).CopyTo(buffer);
            return copyLen;
        }
    }

    public override async ValueTask<int> ReadV(Engine engine, LinuxFile file, FiberTask? task,
        ArraySegment<Iovec> iovs, long offset, int flags)
    {
        if (task == null)
            return await ReadVViaHostBuffer(engine, file, task, iovs, offset, flags);

        long totalLength = 0;
        foreach (var iov in iovs)
        {
            if (iov.Len == 0) continue;
            totalLength += iov.Len;
            if (totalLength > MaxSocketBufferBytes)
                totalLength = MaxSocketBufferBytes;
        }

        if (totalLength == 0 && (flags & LinuxConstants.MSG_TRUNC) == 0)
            return 0;

        var len = (int)totalLength;
        var buffer = ArrayPool<byte>.Shared.Rent(len);
        try
        {
            var result = await RecvPacketAsync(file, task, buffer, flags, len);
            if (result.CopiedBytes < 0)
                return result.CopiedBytes;

            var copied = 0;
            foreach (var iov in iovs)
            {
                if (iov.Len == 0 || copied >= result.CopiedBytes) continue;
                var chunk = Math.Min((int)iov.Len, result.CopiedBytes - copied);
                if (!engine.CopyToUser(iov.BaseAddr, buffer.AsSpan(copied, chunk)))
                    return -(int)Errno.EFAULT;
                copied += chunk;
            }

            return (flags & LinuxConstants.MSG_TRUNC) != 0 ? result.OriginalLength : result.CopiedBytes;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public override ValueTask<int> WriteV(Engine engine, LinuxFile file, FiberTask? task,
        ArraySegment<Iovec> iovs, long offset, int flags)
    {
        _ = file;
        _ = offset;
        _ = flags;

        if (_state == null)
            return ValueTask.FromResult(-(int)Errno.EOPNOTSUPP);

        long totalLength = 0;
        foreach (var iov in iovs)
        {
            if (iov.Len == 0) continue;
            totalLength += iov.Len;
            if (totalLength > MaxSocketBufferBytes)
                return ValueTask.FromResult(-(int)Errno.EMSGSIZE);
        }

        if (totalLength == 0)
            return ValueTask.FromResult(0);

        var buffer = ArrayPool<byte>.Shared.Rent((int)totalLength);
        try
        {
            var written = 0;
            foreach (var iov in iovs)
            {
                if (iov.Len == 0) continue;
                var chunkLen = (int)iov.Len;
                if (!engine.CopyFromUser(iov.BaseAddr, buffer.AsSpan(written, chunkLen)))
                    return ValueTask.FromResult(-(int)Errno.EFAULT);
                written += chunkLen;
            }

            return ValueTask.FromResult(HandleWrite(task, buffer.AsSpan(0, written)));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public override short Poll(LinuxFile file, short events)
    {
        var revents = (events & PollEvents.POLLOUT) != 0 ? PollEvents.POLLOUT : (short)0;

        using (EnterStateScope())
        {
            var readWatch = new QueueReadinessWatch(PollEvents.POLLIN, () => _responses.Count > 0, _readWaitQueue,
                _readWaitQueue.Reset);
            revents |= QueueReadinessRegistration.ComputeRevents(events, readWatch);
        }

        return revents;
    }

    public override IDisposable? RegisterWaitHandle(LinuxFile file, Action callback, short events)
    {
        return null;
    }

    public override IDisposable? RegisterEdgeTriggeredWaitHandle(LinuxFile file, Action callback, short events)
    {
        if ((events & PollEvents.POLLIN) == 0)
            return null;
        using (EnterStateScope())
        {
            var readWatch = new QueueReadinessWatch(PollEvents.POLLIN, () => _responses.Count > 0, _readWaitQueue,
                _readWaitQueue.Reset);
            return QueueReadinessRegistration.RegisterHandleOnNextSignal(callback, _scheduler, events, readWatch);
        }
    }

    // ── socket options (SOL_NETLINK group membership) ───────────────────────

    public int SetSocketOption(LinuxFile file, FiberTask task, int level, int optname, ReadOnlySpan<byte> optval)
    {
        _ = file;
        if (level == LinuxConstants.SOL_SOCKET)
        {
            switch (optname)
            {
                case LinuxConstants.SO_RCVBUF:
                case LinuxConstants.SO_SNDBUF:
                case LinuxConstants.SO_RCVBUFFORCE:
                case LinuxConstants.SO_SNDBUFFORCE:
                {
                    var forced = optname is LinuxConstants.SO_RCVBUFFORCE or LinuxConstants.SO_SNDBUFFORCE;
                    if (forced && !HasNetAdmin(task)) return -(int)Errno.EPERM;
                    if (optval.Length < 4) return -(int)Errno.EINVAL;

                    var requested = BinaryPrimitives.ReadInt32LittleEndian(optval);
                    var ceiling = forced ? MaxSocketBufferBytes : DefaultSocketBufferBytes * 2;
                    var effective = (int)Math.Clamp((long)Math.Max(0, requested) * 2, 256, ceiling);
                    if (optname is LinuxConstants.SO_RCVBUF or LinuxConstants.SO_RCVBUFFORCE)
                        _recvBufferBytes = effective;
                    else
                        _sendBufferBytes = effective;
                    return 0;
                }
                case LinuxConstants.SO_PASSCRED:
                    if (optval.Length < 4) return -(int)Errno.EINVAL;
                    _passCred = BinaryPrimitives.ReadInt32LittleEndian(optval) != 0;
                    return 0;
                default:
                    return -(int)Errno.ENOPROTOOPT;
            }
        }

        if (level != LinuxConstants.SOL_NETLINK)
            return -(int)Errno.ENOPROTOOPT;

        switch (optname)
        {
            case LinuxConstants.NETLINK_ADD_MEMBERSHIP:
            case LinuxConstants.NETLINK_DROP_MEMBERSHIP:
            {
                if (optval.Length < 4) return -(int)Errno.EINVAL;
                var group = BinaryPrimitives.ReadUInt32LittleEndian(optval);
                if (group == 0) return -(int)Errno.EINVAL;

                lock (_queueGate)
                {
                    if (optname == LinuxConstants.NETLINK_ADD_MEMBERSHIP)
                    {
                        if (!_memberships.Add(group)) return -(int)Errno.EEXIST;
                    }
                    else if (!_memberships.Remove(group))
                    {
                        return -(int)Errno.ENOENT;
                    }
                }

                return 0;
            }
            case LinuxConstants.NETLINK_PKTINFO:
            case LinuxConstants.NETLINK_NO_ENOBUFS:
                return 0;
            default:
                return -(int)Errno.ENOPROTOOPT;
        }
    }

    public int GetSocketOption(LinuxFile file, FiberTask task, int level, int optname, Span<byte> optval,
        out int written)
    {
        _ = file;
        _ = task;
        written = 0;
        if (level != LinuxConstants.SOL_SOCKET)
            return -(int)Errno.ENOPROTOOPT;

        if (optval.Length < 4)
            return -(int)Errno.EINVAL;

        switch (optname)
        {
            case LinuxConstants.SO_RCVBUF:
                BinaryPrimitives.WriteInt32LittleEndian(optval, _recvBufferBytes);
                written = 4;
                return 0;
            case LinuxConstants.SO_SNDBUF:
                BinaryPrimitives.WriteInt32LittleEndian(optval, _sendBufferBytes);
                written = 4;
                return 0;
            case LinuxConstants.SO_DOMAIN:
                BinaryPrimitives.WriteInt32LittleEndian(optval, LinuxConstants.AF_NETLINK);
                written = 4;
                return 0;
            case LinuxConstants.SO_PASSCRED:
                BinaryPrimitives.WriteInt32LittleEndian(optval, _passCred ? 1 : 0);
                written = 4;
                return 0;
            default:
                return -(int)Errno.ENOPROTOOPT;
        }
    }

    // ── multicast notifications ─────────────────────────────────────────────

    public void OnGuestNetworkChanged(GuestNetworkEvent evt)
    {
        byte[]? message;
        lock (_queueGate)
        {
            var groups = Address.Groups | _memberships.Aggregate(0u, (acc, g) => acc | g);
            if ((groups & evt.MulticastGroup) == 0) return;
            message = BuildEventMessage(evt);
            if (message == null) return;
            _responses.Enqueue((message, evt.MulticastGroup));
        }

        _readWaitQueue.Set();
    }

    private byte[]? BuildEventMessage(GuestNetworkEvent evt)
    {
        if (_state == null) return null;

        switch (evt.MessageType)
        {
            case LinuxConstants.RTM_NEWLINK:
            case LinuxConstants.RTM_DELLINK:
            {
                if (evt.Device == null) return null;
                var iface = _state.TryGetInterface(evt.Device.Name);
                return iface == null ? null : BuildLinkMessage(iface, evt.MessageType, 0, 0, 0);
            }
            case LinuxConstants.RTM_NEWADDR:
            case LinuxConstants.RTM_DELADDR:
            {
                if (evt.Device == null || evt.Address == null) return null;
                return BuildAddrMessage(evt.Device.Name, evt.Device.IfIndex, evt.Address, evt.PrefixLength,
                    evt.MessageType, 0, 0, 0);
            }
            case LinuxConstants.RTM_NEWROUTE:
            case LinuxConstants.RTM_DELROUTE:
                return evt.Route == null ? null : BuildRouteMessage(evt.Route, evt.MessageType, 0, 0, 0);
            case LinuxConstants.RTM_NEWRULE:
            case LinuxConstants.RTM_DELRULE:
                return evt.Rule == null ? null : BuildRuleMessage(evt.Rule, evt.MessageType, 0, 0, 0);
            case LinuxConstants.RTM_NEWNEIGH:
            case LinuxConstants.RTM_DELNEIGH:
                return evt.Neighbor == null ? null : BuildNeighborMessage(evt.Neighbor, evt.MessageType, 0, 0, 0);
            default:
                return null;
        }
    }

    // ── request handling ────────────────────────────────────────────────────

    private int HandleWrite(FiberTask? task, ReadOnlySpan<byte> payload)
    {
        // NETLINK_KOBJECT_UEVENT stays read-only: guest processes cannot inject kernel events.
        if (_state == null)
            return -(int)Errno.EOPNOTSUPP;

        if (payload.Length < 16)
            return -(int)Errno.EINVAL;

        // Linux auto-binds an unbound socket on its first send. Netlink
        // replies identify the requesting socket's local port, not the
        // caller-supplied nlmsg_pid field in the request header.
        uint portId;
        using (EnterStateScope())
        {
            if (Address.PortId == 0 && task != null)
                Address = Address with { PortId = (uint)task.Process.TGID };
            portId = Address.PortId;
        }

        var responses = new List<byte[]>();
        var offset = 0;
        while (offset + 16 <= payload.Length)
        {
            var nlmsgLen = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(offset, 4));
            if (nlmsgLen < 16 || nlmsgLen > payload.Length - offset)
                return -(int)Errno.EINVAL;

            var rc = ProcessRequest(task, payload.Slice(offset, (int)nlmsgLen), portId, responses);
            if (rc < 0) return rc;
            offset += Align4((int)nlmsgLen);
        }

        if (responses.Count > 0)
        {
            AsyncWaitQueue waitQueue;
            using (EnterStateScope())
            {
                foreach (var response in responses)
                    _responses.Enqueue((response, 0));
                waitQueue = _readWaitQueue;
            }

            waitQueue.Set();
        }

        return payload.Length;
    }

    private int ProcessRequest(FiberTask? task, ReadOnlySpan<byte> msg, uint pid, List<byte[]> responses)
    {
        var type = BinaryPrimitives.ReadUInt16LittleEndian(msg.Slice(4, 2));
        var flags = BinaryPrimitives.ReadUInt16LittleEndian(msg.Slice(6, 2));
        var seq = BinaryPrimitives.ReadUInt32LittleEndian(msg.Slice(8, 4));
        var wantsAck = (flags & LinuxConstants.NLM_F_ACK) != 0;
        var isDump = (flags & LinuxConstants.NLM_F_DUMP) == LinuxConstants.NLM_F_DUMP;

        if ((flags & LinuxConstants.NLM_F_REQUEST) == 0)
            return -(int)Errno.EINVAL;

        var result = type switch
        {
            LinuxConstants.RTM_GETLINK => HandleGetLink(msg, seq, pid, isDump, responses),
            LinuxConstants.RTM_GETADDR => HandleGetAddr(msg, seq, pid, isDump, responses),
            LinuxConstants.RTM_GETROUTE => HandleGetRoute(msg, seq, pid, isDump, responses),
            LinuxConstants.RTM_GETRULE => HandleGetRule(msg, seq, pid, isDump, responses),
            LinuxConstants.RTM_GETNEIGH => HandleGetNeigh(msg, seq, pid, isDump, responses),
            LinuxConstants.RTM_NEWROUTE => HandleNewRoute(task, msg, flags),
            LinuxConstants.RTM_DELROUTE => HandleDelRoute(task, msg),
            LinuxConstants.RTM_NEWRULE => HandleNewRule(task, msg, flags),
            LinuxConstants.RTM_DELRULE => HandleDelRule(task, msg),
            LinuxConstants.RTM_NEWNEIGH => HandleNewNeigh(task, msg),
            LinuxConstants.RTM_DELNEIGH => HandleDelNeigh(task, msg),
            LinuxConstants.RTM_NEWADDR => HandleNewAddr(task, msg),
            LinuxConstants.RTM_DELADDR => HandleDelAddr(task, msg),
            LinuxConstants.RTM_NEWLINK => HandleNewLink(task, msg),
            LinuxConstants.RTM_DELLINK => -(int)Errno.EOPNOTSUPP,
            _ => -(int)Errno.EOPNOTSUPP
        };

        // Linux reports every failure and, when asked, every success. Nothing is silently dropped.
        if (result < 0 || wantsAck)
            responses.Add(BuildErrorMessage(msg, seq, pid, result));

        return 0;
    }

    private int HandleGetLink(ReadOnlySpan<byte> msg, uint seq, uint pid, bool isDump, List<byte[]> responses)
    {
        if (_state == null) return -(int)Errno.EOPNOTSUPP;

        if (isDump)
        {
            foreach (var iface in _state.GetInterfaces())
                responses.Add(BuildLinkMessage(iface, LinuxConstants.RTM_NEWLINK, LinuxConstants.NLM_F_MULTI, seq,
                    pid));
            responses.Add(BuildDone(seq, pid));
            return 0;
        }

        if (msg.Length < 16 + 16) return -(int)Errno.EINVAL;
        var ifindex = BinaryPrimitives.ReadInt32LittleEndian(msg.Slice(16 + 4, 4));
        if (ifindex == 0) return -(int)Errno.EINVAL;

        var match = _state.GetInterfaces().FirstOrDefault(i => i.IfIndex == ifindex);
        if (match == null) return -(int)Errno.ENODEV;

        responses.Add(BuildLinkMessage(match, LinuxConstants.RTM_NEWLINK, 0, seq, pid));
        return 0;
    }

    private int HandleGetAddr(ReadOnlySpan<byte> msg, uint seq, uint pid, bool isDump, List<byte[]> responses)
    {
        if (_state == null) return -(int)Errno.EOPNOTSUPP;

        if (isDump)
        {
            var requestedFamily = msg.Length > 16 ? msg[16] : (byte)0;
            if (requestedFamily == 0 || requestedFamily == LinuxConstants.AF_INET)
            {
                foreach (var iface in _state.GetInterfaces())
                {
                    if (iface.Ipv4Address == null) continue;
                    responses.Add(BuildAddrMessage(iface.Name, iface.IfIndex, iface.Ipv4Address,
                        iface.Ipv4PrefixLength, LinuxConstants.RTM_NEWADDR, LinuxConstants.NLM_F_MULTI, seq, pid));
                }
            }

            responses.Add(BuildDone(seq, pid));
            return 0;
        }

        if (msg.Length < 16 + 8) return -(int)Errno.EINVAL;
        var ifindex = BinaryPrimitives.ReadInt32LittleEndian(msg.Slice(16 + 4, 4));
        if (ifindex == 0) return -(int)Errno.EINVAL;

        var match = _state.GetInterfaces().FirstOrDefault(i => i.IfIndex == ifindex);
        if (match == null) return -(int)Errno.ENODEV;
        if (match.Ipv4Address == null) return -(int)Errno.EADDRNOTAVAIL;

        responses.Add(BuildAddrMessage(match.Name, match.IfIndex, match.Ipv4Address, match.Ipv4PrefixLength,
            LinuxConstants.RTM_NEWADDR, 0, seq, pid));
        return 0;
    }

    private int HandleGetRoute(ReadOnlySpan<byte> msg, uint seq, uint pid, bool isDump, List<byte[]> responses)
    {
        if (_state == null) return -(int)Errno.EOPNOTSUPP;
        if (!isDump) return -(int)Errno.EOPNOTSUPP;

        var requestedFamily = msg.Length > 16 ? msg[16] : (byte)0;
        foreach (var route in _state.GetRoutes())
        {
            if (requestedFamily != 0 && route.Family != requestedFamily) continue;
            responses.Add(BuildRouteMessage(route, LinuxConstants.RTM_NEWROUTE, LinuxConstants.NLM_F_MULTI, seq,
                pid));
        }

        responses.Add(BuildDone(seq, pid));
        return 0;
    }

    private int HandleGetRule(ReadOnlySpan<byte> msg, uint seq, uint pid, bool isDump, List<byte[]> responses)
    {
        if (_state == null) return -(int)Errno.EOPNOTSUPP;
        if (!isDump) return -(int)Errno.EOPNOTSUPP;

        var requestedFamily = msg.Length > 16 ? msg[16] : (byte)0;
        foreach (var rule in _state.GetRules())
        {
            if (requestedFamily != 0 && rule.Family != requestedFamily) continue;
            responses.Add(BuildRuleMessage(rule, LinuxConstants.RTM_NEWRULE, LinuxConstants.NLM_F_MULTI, seq, pid));
        }

        responses.Add(BuildDone(seq, pid));
        return 0;
    }

    private int HandleGetNeigh(ReadOnlySpan<byte> msg, uint seq, uint pid, bool isDump, List<byte[]> responses)
    {
        if (_state == null) return -(int)Errno.EOPNOTSUPP;
        if (!isDump) return -(int)Errno.EOPNOTSUPP;

        var requestedFamily = msg.Length > 16 ? msg[16] : (byte)0;
        foreach (var neigh in _state.GetNeighbors())
        {
            if (requestedFamily != 0 && neigh.Family != requestedFamily) continue;
            responses.Add(BuildNeighborMessage(neigh, LinuxConstants.RTM_NEWNEIGH, LinuxConstants.NLM_F_MULTI, seq,
                pid));
        }

        responses.Add(BuildDone(seq, pid));
        return 0;
    }

    private int HandleNewNeigh(FiberTask? task, ReadOnlySpan<byte> msg)
    {
        if (!HasNetAdmin(task)) return -(int)Errno.EPERM;
        if (msg.Length < 16 + 12) return -(int)Errno.EINVAL;

        var body = msg.Slice(16);
        var family = body[0];
        if (family != LinuxConstants.AF_INET) return -(int)Errno.EAFNOSUPPORT;

        var ifindex = BinaryPrimitives.ReadInt32LittleEndian(body.Slice(4, 4));
        var attrs = ParseAttributes(msg, 16 + 12);
        if (!attrs.TryGetValue(LinuxConstants.NDA_DST, out var dstAttr) || dstAttr.Length < 4)
            return -(int)Errno.EINVAL;

        var ip = new IPAddress(dstAttr.AsSpan(0, 4).ToArray());
        return _state!.ProbeNeighbor(ifindex, ip);
    }

    private int HandleDelNeigh(FiberTask? task, ReadOnlySpan<byte> msg)
    {
        if (!HasNetAdmin(task)) return -(int)Errno.EPERM;
        if (msg.Length < 16 + 12) return -(int)Errno.EINVAL;
        return 0;
    }

    private int HandleNewRoute(FiberTask? task, ReadOnlySpan<byte> msg, ushort flags)
    {
        if (!HasNetAdmin(task)) return -(int)Errno.EPERM;
        if (!TryParseRoute(msg, out var route, out var parseError)) return parseError;

        var exclusive = (flags & LinuxConstants.NLM_F_EXCL) != 0;
        var replace = (flags & LinuxConstants.NLM_F_REPLACE) != 0;
        var create = (flags & LinuxConstants.NLM_F_CREATE) != 0;

        if (replace)
        {
            _state!.DeleteRoute(route);
            return _state.AddRoute(route, false);
        }

        if (exclusive) return _state!.AddRoute(route, true);
        if (create) return _state!.AddRoute(route, false);

        // Without NLM_F_CREATE/NLM_F_REPLACE Linux only updates an existing entry.
        if (!_state!.GetRoutes().Any(r => r.MatchesKey(route)))
            return -(int)Errno.ENOENT;

        _state.DeleteRoute(route);
        return _state.AddRoute(route, false);
    }

    private int HandleDelRoute(FiberTask? task, ReadOnlySpan<byte> msg)
    {
        if (!HasNetAdmin(task)) return -(int)Errno.EPERM;
        if (!TryParseRoute(msg, out var route, out var parseError)) return parseError;
        return _state!.DeleteRoute(route);
    }

    private int HandleNewRule(FiberTask? task, ReadOnlySpan<byte> msg, ushort flags)
    {
        if (!HasNetAdmin(task)) return -(int)Errno.EPERM;
        if (!TryParseRule(msg, isDelete: false, out var rule, out var parseError)) return parseError;

        var exclusive = (flags & LinuxConstants.NLM_F_EXCL) != 0;
        return _state!.AddRule(rule, exclusive);
    }

    private int HandleDelRule(FiberTask? task, ReadOnlySpan<byte> msg)
    {
        if (!HasNetAdmin(task)) return -(int)Errno.EPERM;
        if (!TryParseRule(msg, isDelete: true, out var rule, out var parseError)) return parseError;
        return _state!.DeleteRule(rule);
    }

    private int HandleNewAddr(FiberTask? task, ReadOnlySpan<byte> msg)
    {
        if (!HasNetAdmin(task)) return -(int)Errno.EPERM;
        if (!TryParseAddr(msg, out var ifindex, out var address, out var prefix, out var parseError))
            return parseError;

        var iface = _state!.GetInterfaces().FirstOrDefault(i => i.IfIndex == ifindex);
        if (iface == null) return -(int)Errno.ENODEV;

        return _state.SetInterfaceIpv4Address(iface.Name, address, prefix);
    }

    private int HandleDelAddr(FiberTask? task, ReadOnlySpan<byte> msg)
    {
        if (!HasNetAdmin(task)) return -(int)Errno.EPERM;
        if (!TryParseAddr(msg, out var ifindex, out var address, out _, out var parseError))
            return parseError;

        var iface = _state!.GetInterfaces().FirstOrDefault(i => i.IfIndex == ifindex);
        if (iface == null) return -(int)Errno.ENODEV;
        return _state.ClearInterfaceAddress(iface.Name, address);
    }

    private int HandleNewLink(FiberTask? task, ReadOnlySpan<byte> msg)
    {
        if (!HasNetAdmin(task)) return -(int)Errno.EPERM;
        if (msg.Length < 16 + 16) return -(int)Errno.EINVAL;

        var ifindex = BinaryPrimitives.ReadInt32LittleEndian(msg.Slice(16 + 4, 4));
        if (ifindex == 0) return -(int)Errno.EINVAL;

        var iface = _state!.GetInterfaces().FirstOrDefault(i => i.IfIndex == ifindex);
        if (iface == null) return -(int)Errno.ENODEV;

        var ifiFlags = BinaryPrimitives.ReadUInt32LittleEndian(msg.Slice(16 + 8, 4));
        var ifiChange = BinaryPrimitives.ReadUInt32LittleEndian(msg.Slice(16 + 12, 4));
        var attrs = ParseAttributes(msg, 16 + 16);
        var hasMtu = attrs.TryGetValue(LinuxConstants.IFLA_MTU, out var mtuAttr);
        if (hasMtu && (mtuAttr == null || mtuAttr.Length < 4))
            return -(int)Errno.EINVAL;
        if (ifiChange == 0 && !hasMtu)
            return -(int)Errno.EOPNOTSUPP;

        if (ifiChange != 0)
        {
            var newFlags = (iface.Flags & ~ifiChange) | (ifiFlags & ifiChange);
            var flagsRc = _state.SetInterfaceFlags(iface.Name, newFlags);
            if (flagsRc != 0) return flagsRc;
        }

        if (hasMtu)
        {
            var mtu = BinaryPrimitives.ReadInt32LittleEndian(mtuAttr);
            return _state.SetInterfaceMtu(iface.Name, mtu);
        }

        return 0;
    }

    private static bool HasNetAdmin(FiberTask? task)
    {
        return task != null && task.Process.HasEffectiveCapabilityOrRoot(Process.CapabilityNetAdmin);
    }

    // ── parsing ─────────────────────────────────────────────────────────────

    private static bool TryParseRoute(ReadOnlySpan<byte> msg, out NetworkRouteEntry route, out int error)
    {
        route = null!;
        error = 0;
        if (msg.Length < 16 + 12)
        {
            error = -(int)Errno.EINVAL;
            return false;
        }

        var body = msg.Slice(16);
        var family = body[0];
        if (family != LinuxConstants.AF_INET && family != LinuxConstants.AF_INET6)
        {
            error = -(int)Errno.EAFNOSUPPORT;
            return false;
        }

        var addrLen = family == LinuxConstants.AF_INET6 ? 16 : 4;
        var maxPrefixLen = addrLen * 8;
        var dstLen = body[1];
        if (dstLen > maxPrefixLen)
        {
            error = -(int)Errno.EINVAL;
            return false;
        }

        var table = (int)body[4];
        var protocol = body[5];
        var scope = body[6];
        var routeType = body[7];
        var routeFlags = BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(8, 4));

        var attrs = ParseAttributes(msg, 16 + 12);
        if (attrs.TryGetValue(LinuxConstants.RTA_TABLE, out var tableAttr) && tableAttr.Length >= 4)
            table = (int)BinaryPrimitives.ReadUInt32LittleEndian(tableAttr);

        IPAddress? destination = null;
        if (dstLen > 0)
        {
            if (!attrs.TryGetValue(LinuxConstants.RTA_DST, out var dstAttr) || dstAttr.Length < addrLen)
            {
                error = -(int)Errno.EINVAL;
                return false;
            }

            destination = new IPAddress(dstAttr.AsSpan(0, addrLen).ToArray());
        }

        IPAddress? gateway = null;
        if (attrs.TryGetValue(LinuxConstants.RTA_GATEWAY, out var gwAttr))
        {
            if (gwAttr.Length < addrLen)
            {
                error = -(int)Errno.EINVAL;
                return false;
            }

            gateway = new IPAddress(gwAttr.AsSpan(0, addrLen).ToArray());
        }

        var oif = 0;
        if (attrs.TryGetValue(LinuxConstants.RTA_OIF, out var oifAttr) && oifAttr.Length >= 4)
            oif = BinaryPrimitives.ReadInt32LittleEndian(oifAttr);

        var priority = 0;
        if (attrs.TryGetValue(LinuxConstants.RTA_PRIORITY, out var prioAttr) && prioAttr.Length >= 4)
            priority = BinaryPrimitives.ReadInt32LittleEndian(prioAttr);

        route = new NetworkRouteEntry
        {
            Family = family,
            Table = table == LinuxConstants.RT_TABLE_UNSPEC ? LinuxConstants.RT_TABLE_MAIN : table,
            Destination = destination,
            DestinationPrefixLength = dstLen,
            Gateway = gateway,
            OutputInterfaceIndex = oif,
            Priority = priority,
            Scope = scope,
            Type = routeType == 0 ? LinuxConstants.RTN_UNICAST : routeType,
            Protocol = protocol == 0 ? LinuxConstants.RTPROT_BOOT : protocol,
            Flags = routeFlags
        };
        return true;
    }

    private static bool TryParseRule(ReadOnlySpan<byte> msg, bool isDelete, out NetworkRuleEntry rule, out int error)
    {
        rule = null!;
        error = 0;
        if (msg.Length < 16 + 12)
        {
            error = -(int)Errno.EINVAL;
            return false;
        }

        var body = msg.Slice(16);
        var family = body[0];
        if (family != LinuxConstants.AF_INET && family != LinuxConstants.AF_INET6)
        {
            error = -(int)Errno.EAFNOSUPPORT;
            return false;
        }

        var table = (int)body[4];
        // struct fib_rule_hdr: [7]=action (u8), [8..11]=flags (u32).
        var action = (int)body[7];
        var attrs = ParseAttributes(msg, 16 + 12);

        if (attrs.TryGetValue(LinuxConstants.FRA_TABLE, out var tableAttr) && tableAttr.Length >= 4)
            table = (int)BinaryPrimitives.ReadUInt32LittleEndian(tableAttr);

        var priority = 0;
        if (attrs.TryGetValue(LinuxConstants.FRA_PRIORITY, out var prioAttr) && prioAttr.Length >= 4)
            priority = BinaryPrimitives.ReadInt32LittleEndian(prioAttr);

        var fwMark = 0u;
        if (attrs.TryGetValue(LinuxConstants.FRA_FWMARK, out var markAttr) && markAttr.Length >= 4)
            fwMark = BinaryPrimitives.ReadUInt32LittleEndian(markAttr);

        var fwMask = 0u;
        if (attrs.TryGetValue(LinuxConstants.FRA_FWMASK, out var maskAttr) && maskAttr.Length >= 4)
            fwMask = BinaryPrimitives.ReadUInt32LittleEndian(maskAttr);

        string? iifName = attrs.TryGetValue(LinuxConstants.FRA_IIFNAME, out var iifAttr)
            ? ParseIfNameAttr(iifAttr)
            : null;
        string? oifName = attrs.TryGetValue(LinuxConstants.FRA_OIFNAME, out var oifAttr)
            ? ParseIfNameAttr(oifAttr)
            : null;

        uint? uidStart = null;
        uint? uidEnd = null;
        if (attrs.TryGetValue(LinuxConstants.FRA_UID_RANGE, out var uidAttr))
        {
            if (uidAttr.Length < 8)
            {
                error = -(int)Errno.EINVAL;
                return false;
            }

            uidStart = BinaryPrimitives.ReadUInt32LittleEndian(uidAttr.AsSpan(0, 4));
            uidEnd = BinaryPrimitives.ReadUInt32LittleEndian(uidAttr.AsSpan(4, 4));
        }

        var effectiveAction = action == 0 && !isDelete ? LinuxConstants.FR_ACT_TO_TBL : action;
        var effectiveTable = !isDelete &&
                             effectiveAction == LinuxConstants.FR_ACT_TO_TBL &&
                             table == LinuxConstants.RT_TABLE_UNSPEC
            ? LinuxConstants.RT_TABLE_MAIN
            : table;

        rule = new NetworkRuleEntry
        {
            Family = family,
            Priority = priority,
            Table = effectiveTable,
            FwMark = fwMark,
            FwMask = fwMask,
            Action = effectiveAction,
            InputInterfaceName = iifName,
            OutputInterfaceName = oifName,
            UidStart = uidStart,
            UidEnd = uidEnd
        };
        return true;
    }

    private static string? ParseIfNameAttr(byte[] attr)
    {
        var nul = Array.IndexOf(attr, (byte)0);
        var len = nul >= 0 ? nul : attr.Length;
        return len == 0 ? null : Encoding.ASCII.GetString(attr, 0, len);
    }

    private static bool TryParseAddr(ReadOnlySpan<byte> msg, out int ifindex, out IPAddress address, out byte prefix,
        out int error)
    {
        ifindex = 0;
        address = IPAddress.Any;
        prefix = 0;
        error = 0;
        if (msg.Length < 16 + 8)
        {
            error = -(int)Errno.EINVAL;
            return false;
        }

        var body = msg.Slice(16);
        if (body[0] != LinuxConstants.AF_INET)
        {
            error = -(int)Errno.EAFNOSUPPORT;
            return false;
        }

        prefix = body[1];
        ifindex = BinaryPrimitives.ReadInt32LittleEndian(body.Slice(4, 4));

        var attrs = ParseAttributes(msg, 16 + 8);
        if (!attrs.TryGetValue(LinuxConstants.IFA_LOCAL, out var local) || local.Length < 4)
            if (!attrs.TryGetValue(LinuxConstants.IFA_ADDRESS, out local) || local.Length < 4)
            {
                error = -(int)Errno.EINVAL;
                return false;
            }

        address = new IPAddress(local.AsSpan(0, 4).ToArray());
        return true;
    }

    private static Dictionary<ushort, byte[]> ParseAttributes(ReadOnlySpan<byte> msg, int offset)
    {
        var attrs = new Dictionary<ushort, byte[]>();
        while (offset + 4 <= msg.Length)
        {
            var len = BinaryPrimitives.ReadUInt16LittleEndian(msg.Slice(offset, 2));
            var type = BinaryPrimitives.ReadUInt16LittleEndian(msg.Slice(offset + 2, 2));
            if (len < 4 || offset + len > msg.Length) break;
            attrs[type] = msg.Slice(offset + 4, len - 4).ToArray();
            offset += Align4(len);
        }

        return attrs;
    }

    // ── message construction ────────────────────────────────────────────────

    private static byte[] BuildLinkMessage(GuestNetworkInterface iface, ushort type, ushort flags, uint seq,
        uint pid)
    {
        var attrs = new List<byte[]>(3)
        {
            BuildAttr(LinuxConstants.IFLA_IFNAME, iface.Name + "\0"),
            BuildAttr(LinuxConstants.IFLA_ADDRESS, iface.MacAddress),
            BuildAttrU32(LinuxConstants.IFLA_MTU, (uint)iface.Mtu)
        };

        var payloadLen = 16 + attrs.Sum(a => a.Length);
        var totalLen = 16 + payloadLen;
        var msg = new byte[Align4(totalLen)];
        WriteNlmsgHeader(msg, (uint)totalLen, type, flags, seq, pid);
        var off = 16;
        msg[off] = 0; // AF_UNSPEC (required by IpClientLinkObserver.java)
        msg[off + 1] = 0;
        BinaryPrimitives.WriteUInt16LittleEndian(msg.AsSpan(off + 2, 2), iface.HardwareType);
        BinaryPrimitives.WriteInt32LittleEndian(msg.AsSpan(off + 4, 4), iface.IfIndex);
        var ifiFlags = iface.Flags | ((iface.Flags & LinuxConstants.IFF_UP) != 0 ? LinuxConstants.IFF_LOWER_UP : 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(msg.AsSpan(off + 8, 4), ifiFlags);
        BinaryPrimitives.WriteUInt32LittleEndian(msg.AsSpan(off + 12, 4), 0xffffffffu);
        off += 16;

        foreach (var attr in attrs)
        {
            attr.CopyTo(msg, off);
            off += attr.Length;
        }

        return msg.AsSpan(0, totalLen).ToArray();
    }

    private static byte[] BuildAddrMessage(string name, int ifindex, IPAddress address, byte prefix, ushort type,
        ushort flags, uint seq, uint pid)
    {
        var attrs = new List<byte[]>(4)
        {
            BuildAttr(LinuxConstants.IFA_LOCAL, address.GetAddressBytes()),
            BuildAttr(LinuxConstants.IFA_ADDRESS, address.GetAddressBytes()),
            BuildAttr(LinuxConstants.IFA_LABEL, name + "\0"),
            BuildAttrU32(LinuxConstants.IFA_FLAGS, LinuxConstants.IFA_F_PERMANENT)
        };

        var payloadLen = 8 + attrs.Sum(a => a.Length);
        var totalLen = 16 + payloadLen;
        var msg = new byte[Align4(totalLen)];
        WriteNlmsgHeader(msg, (uint)totalLen, type, flags, seq, pid);
        var off = 16;
        msg[off] = LinuxConstants.AF_INET;
        msg[off + 1] = prefix;
        msg[off + 2] = (byte)LinuxConstants.IFA_F_PERMANENT;
        msg[off + 3] = string.Equals(name, "lo", StringComparison.Ordinal)
            ? LinuxConstants.RT_SCOPE_HOST
            : LinuxConstants.RT_SCOPE_UNIVERSE;
        BinaryPrimitives.WriteInt32LittleEndian(msg.AsSpan(off + 4, 4), ifindex);
        off += 8;

        foreach (var attr in attrs)
        {
            attr.CopyTo(msg, off);
            off += attr.Length;
        }

        return msg.AsSpan(0, totalLen).ToArray();
    }

    private static byte[] BuildRouteMessage(NetworkRouteEntry route, ushort type, ushort flags, uint seq, uint pid)
    {
        var attrs = new List<byte[]>(4);
        if (route.Destination != null && route.DestinationPrefixLength > 0)
            attrs.Add(BuildAttr(LinuxConstants.RTA_DST, route.Destination.GetAddressBytes()));
        if (route.Gateway != null)
            attrs.Add(BuildAttr(LinuxConstants.RTA_GATEWAY, route.Gateway.GetAddressBytes()));
        if (route.OutputInterfaceIndex != 0)
            attrs.Add(BuildAttrU32(LinuxConstants.RTA_OIF, (uint)route.OutputInterfaceIndex));
        if (route.Priority != 0)
            attrs.Add(BuildAttrU32(LinuxConstants.RTA_PRIORITY, (uint)route.Priority));
        if (route.Table > 255)
            attrs.Add(BuildAttrU32(LinuxConstants.RTA_TABLE, (uint)route.Table));

        var payloadLen = 12 + attrs.Sum(a => a.Length);
        var totalLen = 16 + payloadLen;
        var msg = new byte[Align4(totalLen)];
        WriteNlmsgHeader(msg, (uint)totalLen, type, flags, seq, pid);
        var off = 16;
        msg[off] = route.Family;
        msg[off + 1] = route.DestinationPrefixLength;
        msg[off + 2] = 0;
        msg[off + 3] = 0;
        msg[off + 4] = route.Table <= 255 ? (byte)route.Table : (byte)LinuxConstants.RT_TABLE_UNSPEC;
        msg[off + 5] = route.Protocol;
        msg[off + 6] = route.Scope;
        msg[off + 7] = route.Type;
        BinaryPrimitives.WriteUInt32LittleEndian(msg.AsSpan(off + 8, 4), route.Flags);
        off += 12;

        foreach (var attr in attrs)
        {
            attr.CopyTo(msg, off);
            off += attr.Length;
        }

        return msg.AsSpan(0, totalLen).ToArray();
    }

    private static byte[] BuildRuleMessage(NetworkRuleEntry rule, ushort type, ushort flags, uint seq, uint pid)
    {
        var attrs = new List<byte[]>(7)
        {
            BuildAttrU32(LinuxConstants.FRA_PRIORITY, (uint)rule.Priority)
        };
        if (rule.Table != 0) attrs.Add(BuildAttrU32(LinuxConstants.FRA_TABLE, (uint)rule.Table));
        if (rule.FwMark != 0) attrs.Add(BuildAttrU32(LinuxConstants.FRA_FWMARK, rule.FwMark));
        if (rule.FwMask != 0) attrs.Add(BuildAttrU32(LinuxConstants.FRA_FWMASK, rule.FwMask));
        if (!string.IsNullOrEmpty(rule.InputInterfaceName))
            attrs.Add(BuildAttr(LinuxConstants.FRA_IIFNAME, rule.InputInterfaceName + "\0"));
        if (!string.IsNullOrEmpty(rule.OutputInterfaceName))
            attrs.Add(BuildAttr(LinuxConstants.FRA_OIFNAME, rule.OutputInterfaceName + "\0"));
        if (rule.UidStart.HasValue && rule.UidEnd.HasValue)
        {
            var uidRange = new byte[8];
            BinaryPrimitives.WriteUInt32LittleEndian(uidRange.AsSpan(0, 4), rule.UidStart.Value);
            BinaryPrimitives.WriteUInt32LittleEndian(uidRange.AsSpan(4, 4), rule.UidEnd.Value);
            attrs.Add(BuildAttr(LinuxConstants.FRA_UID_RANGE, uidRange));
        }

        var payloadLen = 12 + attrs.Sum(a => a.Length);
        var totalLen = 16 + payloadLen;
        var msg = new byte[Align4(totalLen)];
        WriteNlmsgHeader(msg, (uint)totalLen, type, flags, seq, pid);
        var off = 16;
        msg[off] = rule.Family;
        msg[off + 1] = 0;
        msg[off + 2] = 0;
        msg[off + 3] = 0;
        msg[off + 4] = rule.Table <= 255 ? (byte)rule.Table : (byte)LinuxConstants.RT_TABLE_UNSPEC;
        msg[off + 5] = 0;
        msg[off + 6] = 0;
        msg[off + 7] = (byte)rule.Action;
        BinaryPrimitives.WriteUInt32LittleEndian(msg.AsSpan(off + 8, 4), 0);
        off += 12;

        foreach (var attr in attrs)
        {
            attr.CopyTo(msg, off);
            off += attr.Length;
        }

        return msg.AsSpan(0, totalLen).ToArray();
    }

    private static byte[] BuildNeighborMessage(NetworkNeighborEntry neighbor, ushort type, ushort flags, uint seq,
        uint pid)
    {
        var attrs = new List<byte[]>(2)
        {
            BuildAttr(LinuxConstants.NDA_DST, neighbor.Address.GetAddressBytes())
        };
        if (neighbor.LinkLayerAddress.Length > 0)
            attrs.Add(BuildAttr(LinuxConstants.NDA_LLADDR, neighbor.LinkLayerAddress));

        var payloadLen = 12 + attrs.Sum(a => a.Length);
        var totalLen = 16 + payloadLen;
        var msg = new byte[Align4(totalLen)];
        WriteNlmsgHeader(msg, (uint)totalLen, type, flags, seq, pid);
        var off = 16;
        msg[off] = neighbor.Family;
        msg[off + 1] = 0;
        msg[off + 2] = 0;
        msg[off + 3] = 0;
        BinaryPrimitives.WriteInt32LittleEndian(msg.AsSpan(off + 4, 4), neighbor.IfIndex);
        BinaryPrimitives.WriteUInt16LittleEndian(msg.AsSpan(off + 8, 2), neighbor.State);
        msg[off + 10] = neighbor.Flags;
        msg[off + 11] = neighbor.Type;
        off += 12;

        foreach (var attr in attrs)
        {
            attr.CopyTo(msg, off);
            off += attr.Length;
        }

        return msg.AsSpan(0, totalLen).ToArray();
    }

    private static byte[] BuildDone(uint seq, uint pid)
    {
        // Multipart completion carries the same sequence and recipient port as
        // the preceding replies, plus a signed status word (zero on success).
        // Clients that filter by both fields would otherwise wait indefinitely.
        var done = new byte[20];
        WriteNlmsgHeader(done, (uint)done.Length, LinuxConstants.NLMSG_DONE, LinuxConstants.NLM_F_MULTI, seq, pid);
        return done;
    }

    private static byte[] BuildErrorMessage(ReadOnlySpan<byte> original, uint seq, uint pid, int errno)
    {
        var origLen = Math.Min(original.Length, MaxAckOriginalLength);
        var totalLen = 16 + 4 + origLen;
        var msg = new byte[Align4(totalLen)];
        WriteNlmsgHeader(msg, (uint)totalLen, LinuxConstants.NLMSG_ERROR, 0, seq, pid);
        BinaryPrimitives.WriteInt32LittleEndian(msg.AsSpan(16, 4), errno);
        original[..origLen].CopyTo(msg.AsSpan(20));
        return msg.AsSpan(0, totalLen).ToArray();
    }

    private static void WriteNlmsgHeader(Span<byte> dst, uint len, ushort type, ushort flags, uint seq, uint pid)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(0, 4), len);
        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(4, 2), type);
        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(6, 2), flags);
        BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(8, 4), seq);
        BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(12, 4), pid);
    }

    private static byte[] BuildAttr(ushort type, string ascii)
    {
        return BuildAttr(type, Encoding.ASCII.GetBytes(ascii));
    }

    private static byte[] BuildAttrU32(ushort type, uint value)
    {
        var payload = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(payload, value);
        return BuildAttr(type, payload);
    }

    private static byte[] BuildAttr(ushort type, byte[] payload)
    {
        var len = 4 + payload.Length;
        var aligned = Align4(len);
        var attr = new byte[aligned];
        BinaryPrimitives.WriteUInt16LittleEndian(attr.AsSpan(0, 2), (ushort)len);
        BinaryPrimitives.WriteUInt16LittleEndian(attr.AsSpan(2, 2), type);
        payload.CopyTo(attr, 4);
        return attr;
    }

    private static int Align4(int value)
    {
        return (value + 3) & ~3;
    }

    private readonly struct StateScope : IDisposable
    {
        private readonly Lock _gate;

        public StateScope(Lock gate)
        {
            _gate = gate;
            _gate.Enter();
        }

        public void Dispose()
        {
            _gate.Exit();
        }
    }
}
