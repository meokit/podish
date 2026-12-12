using System.Net;
using System.Net.Sockets;
using Fiberish.Core.Net;
using Fiberish.Syscalls;
using Fiberish.Native;
using Fiberish.Core;

namespace Fiberish.VFS;

/// <summary>Option state for a private-network socket with no native socket or pending work.</summary>
public sealed class NetstackIdleSocketCheckpoint
{
    public SocketType SocketType { get; set; }
    public AddressFamily AddressFamily { get; set; }
    public NetworkNamespaceTransport Transport { get; set; }
    public bool Icmp { get; set; }
    public uint NamespaceIpv4 { get; set; }
    public byte NamespacePrefixLength { get; set; }
    public ushort NamespaceMtu { get; set; }
    public ulong Inode { get; set; }
    public int Mode { get; set; }
    public int Uid { get; set; }
    public int Gid { get; set; }
    public DateTime ATime { get; set; }
    public DateTime MTime { get; set; }
    public DateTime CTime { get; set; }
    public bool ReuseAddress { get; set; }
    public bool Broadcast { get; set; }
    public bool MulticastAll { get; set; }
    public bool Ipv6Only { get; set; }
    public int? ReceiveTimeoutMs { get; set; }
    public int? SendTimeoutMs { get; set; }
    public int SendBufferBytes { get; set; }
    public int ReceiveBufferBytes { get; set; }
    public bool NoDelay { get; set; }
    public bool KeepAlive { get; set; }
    public int KeepAliveIdleSeconds { get; set; }
    public bool LingerEnabled { get; set; }
    public int LingerSeconds { get; set; }
    public uint SocketMark { get; set; }
}

public sealed class NetstackFreshListenerCheckpoint
{
    public NetstackIdleSocketCheckpoint Options { get; set; } = new();
    public string LocalAddress { get; set; } = "";
    public ushort Port { get; set; }
    public int Backlog { get; set; }
}

/// <summary>An explicitly lossy external TCP disconnect. Host queues are not captured.</summary>
/// <summary>Connected UDP with explicitly discarded host-side datagrams.</summary>
public sealed class NetstackLostExternalDatagramCheckpoint
{
    public NetstackIdleSocketCheckpoint Options { get; set; } = new();
    public string LocalAddress { get; set; } = "";
    public ushort LocalPort { get; set; }
    public string RemoteAddress { get; set; } = "";
    public ushort RemotePort { get; set; }
    public string? LastPeerAddress { get; set; }
    public ushort LastPeerPort { get; set; }
    public int DrainCursor { get; set; }
    public bool HostTrafficLost { get; set; }
}

public sealed class NetstackLostExternalStreamCheckpoint
{
    public NetstackIdleSocketCheckpoint Options { get; set; } = new();
    public string LocalAddress { get; set; } = "";
    public ushort LocalPort { get; set; }
    public string RemoteAddress { get; set; } = "";
    public ushort RemotePort { get; set; }
    public bool PendingConnect { get; set; }
}

public sealed partial class NetstackSocketInode
{
    private readonly List<FiberTask> _checkpointAcceptWaiters = [];
    private readonly HashSet<PollingWaitRegistration> _checkpointReadinessTargets = [];
    private readonly HashSet<LoopbackNetNamespace.INetstackWaitTarget> _checkpointAcceptTargets = [];
    internal LoopbackNetNamespace CheckpointNamespace => _namespace;
    internal LoopbackNetNamespace.TcpListenerSocket? CheckpointListener => _listener;
    internal LoopbackNetNamespace.UdpDatagramSocket? CheckpointUdp => _udp;
    internal ushort CheckpointReservedTcpPort => _reservedTcpPort;
    internal LoopbackNetNamespace.INetstackWaitTarget[] CheckpointAcceptTargets
    { get { lock (_edgeWaitGate) return _checkpointAcceptTargets.ToArray(); } }
    internal LoopbackNetNamespace.INetstackWaitTarget[] CheckpointGraphReadinessTargets
    { get { lock (_edgeWaitGate) return _checkpointReadinessTargets.Cast<LoopbackNetNamespace.INetstackWaitTarget>().ToArray(); } }
    internal bool IsCheckpointExternalDatagram => _socketType == SocketType.Dgram && _udp != null &&
        _connectedDatagramPeer != null && _egressDatagrams.Count != 0;
    internal bool IsCheckpointHostlessDatagram => _socketType == SocketType.Dgram && _udp != null &&
        _connectedDatagramPeer != null && _egressDatagrams.Count == 0;
    internal bool IsCheckpointExternalStream => _egressStream != null;
    internal bool IsCheckpointLostStream => _checkpointExternalStreamLost;
    internal bool IsCheckpointLossReady => _checkpointExternalStreamLost || (_checkpointExternalDatagramLost && _socketError != 0);
    internal void ValidateCheckpointGraphReadiness()
    {
        lock (_edgeWaitGate)
            if (_checkpointWaitRegistrations != _checkpointReadinessTargets.Count ||
                _checkpointReadinessTargets.Any(registration => !EpollCheckpointRegistrations.Includes(
                    registration.CheckpointOwner, registration.CheckpointPollTask)))
                throw new NotSupportedException("Private socket has unsupported readiness registrations.");
    }

    internal bool IsCheckpointListener => _listener != null;
    internal bool CanCheckpointAccept => _socketType == SocketType.Stream && _listener != null &&
        !_listener.AcceptPending;
    internal bool PrepareCheckpointAcceptWait()
    {
        if (_socketType != SocketType.Stream || _listener == null) return false;
        Drive();
        if (_listener.AcceptPending) return false;
        ClearEdgeBits(PollEvents.POLLIN);
        return true;
    }
    internal int CheckpointAcceptWaiterCount { get { lock (_edgeWaitGate) return _checkpointAcceptWaiters.Count; } }
    internal int CheckpointAcceptOrdinal(FiberTask task)
    {
        lock (_edgeWaitGate)
        {
            ValidateCheckpointAcceptWaiters();
            int ordinal = _checkpointAcceptWaiters.IndexOf(task);
            if (ordinal < 0) throw new CheckpointNotQuiescentException("Netstack accept waiter is not registered.");
            return ordinal;
        }
    }
    internal void ValidateCheckpointAcceptWaiters()
    {
        lock (_edgeWaitGate)
            if (_checkpointWaitRegistrations != _checkpointAcceptWaiters.Count ||
                _checkpointAcceptTargets.Count != _checkpointAcceptWaiters.Count ||
                _checkpointAcceptWaiters.Distinct(ReferenceEqualityComparer.Instance).Count() != _checkpointAcceptWaiters.Count)
                throw new NotSupportedException("Netstack listener has unsupported mixed waiters.");
    }
    internal void ValidateCheckpointAcceptTasks(IReadOnlySet<FiberTask> capturedTasks)
    {
        lock (_edgeWaitGate)
            if (_checkpointAcceptWaiters.Any(task => !capturedTasks.Contains(task)))
                throw new NotSupportedException("Netstack listener has an excluded accept waiter.");
    }
    internal IDisposable RegisterCheckpointAccept(LinuxFile file, FiberTask task, Action ready)
    {
        lock (_edgeWaitGate)
            if (!_checkpointAcceptWaiters.Contains(task)) _checkpointAcceptWaiters.Add(task);
        var registration = new PollingWaitRegistration(this, file, task.CommonKernel, () =>
        {
            lock (_edgeWaitGate)
                if (_checkpointAcceptWaiters.Count == 0 || !ReferenceEquals(_checkpointAcceptWaiters[0], task)) return;
            ready();
        }, PollEvents.POLLIN, edgeTriggered: false, readinessGate: () =>
        {
            lock (_edgeWaitGate)
                return _checkpointAcceptWaiters.Count != 0 && ReferenceEquals(_checkpointAcceptWaiters[0], task);
        });
        lock (_edgeWaitGate) _checkpointAcceptTargets.Add(registration);
        registration.Arm();
        return new CheckpointAcceptRegistration(this, registration);
    }
    private sealed class CheckpointAcceptRegistration(NetstackSocketInode inode, PollingWaitRegistration registration) : IDisposable
    {
        private NetstackSocketInode? _inode = inode;
        public void Dispose()
        {
            var owner = Interlocked.Exchange(ref _inode, null);
            if (owner == null) return;
            lock (owner._edgeWaitGate) owner._checkpointAcceptTargets.Remove(registration);
            registration.Dispose();
        }
    }
    internal void ReleaseCheckpointAccept(FiberTask task)
    {
        lock (_edgeWaitGate) _checkpointAcceptWaiters.Remove(task);
        _namespace.NudgeWaitPumps();
    }
    internal AcceptedSocketResult TryCheckpointAccept(LinuxFile file, FiberTask task, int flags)
    {
        var result = AcceptAsync(file, task, flags);
        if (!result.IsCompletedSuccessfully)
            throw new InvalidOperationException("Netstack accept was called without readiness.");
        return result.Result;
    }
    internal bool CheckpointAcceptReady => _listener == null || _listener.AcceptPending;
    internal bool CheckpointAcceptInterruptIsEintr => _receiveTimeoutMs > 0;
    /// <summary>Capture connected external UDP without reading host sockets or native packets.
    /// The coordinator must quiesce all guest operations and namespace mutations, exclude native
    /// packet producers, and explicitly accept loss of all host datagrams and in-flight traffic.</summary>
    public NetstackLostExternalDatagramCheckpoint CaptureLostExternalDatagramCheckpoint(LinuxFile file, bool acceptExternalLoss,
        bool nativeProducersExcluded, bool allowCheckpointReadiness = false) =>
        CaptureExternalDatagramCheckpoint(file, acceptExternalLoss, nativeProducersExcluded, expectHost: true, allowCheckpointReadiness);

    /// <summary>Capture a hostless external UDP probe, including a port-zero peer, without reporting a loss.</summary>
    public NetstackLostExternalDatagramCheckpoint CaptureHostlessDatagramCheckpoint(LinuxFile file, bool nativeProducersExcluded,
        bool allowCheckpointReadiness = false) =>
        CaptureExternalDatagramCheckpoint(file, false, nativeProducersExcluded, expectHost: false, allowCheckpointReadiness);

    private NetstackLostExternalDatagramCheckpoint CaptureExternalDatagramCheckpoint(LinuxFile file, bool acceptExternalLoss,
        bool nativeProducersExcluded, bool expectHost, bool allowCheckpointReadiness)
    {
        ArgumentNullException.ThrowIfNull(file);
        if ((expectHost && !acceptExternalLoss) || !nativeProducersExcluded || file.IsClosed || !ReferenceEquals(file.OpenedInode, this) ||
            file.IsPathOnly || file.PrivateData != null || _namespace.Handle == 0 || _namespace.Transport != NetworkNamespaceTransport.Nat ||
            _socketType != SocketType.Dgram || _icmp || _udp == null || _boundEndPoint == null || _boundEndPoint.Port == 0 ||
            _connectedDatagramPeer == null || IsLocalDestination(_connectedDatagramPeer.Address) ||
            ((_egressDatagrams.Count != 0) != expectHost) || (expectHost && _connectedDatagramPeer.Port == 0) ||
            _stream != null || _listener != null || _egressStream != null || _pendingDatagram != null ||
            _pendingDatagramLength != 0 || _pendingDatagramPeer != null || _multicastGroups.Count != 0 ||
            _shutdownRead || _shutdownWrite || _socketError != 0 || _egressErrorLatched || _streamConnectPending ||
            HasSnapshotUnsupportedLocks())
            throw new NotSupportedException("External datagram state or producer isolation is unsupported.");
        lock (_edgeWaitGate)
        {
            if (!allowCheckpointReadiness && _checkpointWaitRegistrations != 0)
                throw new NotSupportedException("External datagram readiness registrations require graph restoration.");
            if (allowCheckpointReadiness) ValidateCheckpointGraphReadiness();
        }
        if (!_udp.IsCheckpointEmpty() || _udp.LocalEndPoint.Port != _boundEndPoint.Port)
            throw new NotSupportedException("Native datagram queue, loopback history, or binding is not checkpointable.");
        return new NetstackLostExternalDatagramCheckpoint { Options = CaptureSocketOptions(),
            LocalAddress = _boundEndPoint.Address.ToString(), LocalPort = checked((ushort)_boundEndPoint.Port),
            RemoteAddress = _connectedDatagramPeer.Address.ToString(), RemotePort = checked((ushort)_connectedDatagramPeer.Port),
            LastPeerAddress = _lastDatagramPeer?.Address.ToString(), LastPeerPort = checked((ushort)(_lastDatagramPeer?.Port ?? 0)),
            DrainCursor = _egressDrainCursor, HostTrafficLost = expectHost };
    }

    /// <summary>Restore the guest UDP binding and peer without opening a host socket.
    /// Future sends may create a new host datagram socket under the restored policy.</summary>
    public static NetstackSocketInode RestoreLostExternalDatagramCheckpoint(SuperBlock superBlock,
        LoopbackNetNamespace netNamespace, NetstackLostExternalDatagramCheckpoint state, bool acceptExternalLoss,
        bool nativeProducersExcluded)
    {
        if (!nativeProducersExcluded || state?.Options == null || (state.HostTrafficLost && !acceptExternalLoss) ||
            state.Options.Transport != NetworkNamespaceTransport.Nat || state.Options.SocketType != SocketType.Dgram ||
            state.Options.Icmp || state.LocalPort == 0 || (state.HostTrafficLost && state.RemotePort == 0) ||
            state.LocalAddress == null || state.LocalAddress.Length > 64 || !IPAddress.TryParse(state.LocalAddress, out var local) ||
            state.RemoteAddress == null || state.RemoteAddress.Length > 64 || !IPAddress.TryParse(state.RemoteAddress, out var remote) ||
            local.AddressFamily != AddressFamily.InterNetwork || remote.AddressFamily != AddressFamily.InterNetwork ||
            (state.LastPeerAddress == null && state.LastPeerPort != 0))
            throw new InvalidDataException("Invalid external datagram loss checkpoint.");
        IPAddress? last = null;
        if (state.LastPeerAddress != null && (state.LastPeerAddress.Length > 64 ||
            !IPAddress.TryParse(state.LastPeerAddress, out last) || last.AddressFamily != AddressFamily.InterNetwork))
            throw new InvalidDataException("Invalid last datagram peer.");
        var inode = RestoreIdleCheckpoint(superBlock, netNamespace, state.Options);
        if (!inode.IsValidBindAddress(local) || inode.IsLocalDestination(remote))
            throw new InvalidDataException("Invalid external datagram endpoints.");
        try
        {
            inode._udp = inode.CreateUdpSocket();
            if (inode._udp.TryBind(state.LocalPort) != 0 || inode._udp.LocalEndPoint.Port != state.LocalPort || !inode._udp.IsCheckpointEmpty())
                throw new InvalidDataException("External datagram guest port is unavailable or namespace has native traffic.");
            inode._boundEndPoint = new IPEndPoint(local, state.LocalPort);
            inode._connectedDatagramPeer = new IPEndPoint(remote, state.RemotePort);
            inode._lastDatagramPeer = last == null ? null : new IPEndPoint(last, state.LastPeerPort);
            inode._egressDrainCursor = state.DrainCursor;
            if (state.HostTrafficLost)
            {
                inode._socketError = (int)Errno.ECONNRESET;
                inode._checkpointExternalDatagramLost = true;
            }
            return inode;
        }
        catch { inode._udp?.Dispose(); inode._udp = null; throw; }
    }

    /// <summary>Capture is read-only. The coordinator must stop guest socket operations and explicitly
    /// accept loss of all host queued/in-flight data and the external connection. No host socket is queried.</summary>
    public NetstackLostExternalStreamCheckpoint CaptureLostExternalStreamCheckpoint(LinuxFile file, bool acceptExternalLoss,
        bool allowCheckpointReadiness = false)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (!acceptExternalLoss || file.IsClosed || !ReferenceEquals(file.OpenedInode, this) || file.IsPathOnly ||
            file.PrivateData != null || _namespace.Handle == 0 || _namespace.Transport != NetworkNamespaceTransport.Nat ||
            _socketType != SocketType.Stream || _icmp || _egressStream is not PrivateEgressStream stream ||
            (stream.IsConnectSettled ? !stream.IsConnected :
                !stream.IsConnectPending || (file.Flags & FileFlags.O_NONBLOCK) == 0) ||
            _boundEndPoint == null || _boundEndPoint.Port == 0 ||
            _reservedTcpPort != _boundEndPoint.Port || _listener != null || _stream != null || _udp != null ||
            _egressDatagrams.Count != 0 || _pendingDatagram != null || _multicastGroups.Count != 0 ||
            _shutdownRead || _shutdownWrite || _socketError != 0 || _egressErrorLatched || _streamConnectPending ||
            HasSnapshotUnsupportedLocks())
            throw new NotSupportedException($"External stream cannot be represented by the loss checkpoint: " +
                $"admitted={acceptExternalLoss}, fileClosed={file.IsClosed}, inodeMatches={ReferenceEquals(file.OpenedInode, this)}, " +
                $"pathOnly={file.IsPathOnly}, nonblocking={(file.Flags & FileFlags.O_NONBLOCK) != 0}, privateData={file.PrivateData != null}, namespaceAlive={_namespace.Handle != 0}, " +
                $"transport={_namespace.Transport}, socketType={_socketType}, icmp={_icmp}, egressPresent={_egressStream != null}, " +
                $"connectSettled={_egressStream?.IsConnectSettled}, connected={_egressStream?.IsConnected}, " +
                $"localPresent={_boundEndPoint != null}, localPortSet={_boundEndPoint is { Port: > 0 }}, " +
                $"reservationMatches={_boundEndPoint != null && _reservedTcpPort == _boundEndPoint.Port}, " +
                $"listener={_listener != null}, nativeStream={_stream != null}, nativeUdp={_udp != null}, " +
                $"egressDatagrams={_egressDatagrams.Count}, pendingDatagram={_pendingDatagram != null}, multicast={_multicastGroups.Count}, " +
                $"shutdownRead={_shutdownRead}, shutdownWrite={_shutdownWrite}, socketError={_socketError}, " +
                $"egressErrorLatched={_egressErrorLatched}, connectPending={_streamConnectPending}, locks={HasSnapshotUnsupportedLocks()}.");
        lock (_edgeWaitGate)
        {
            if (!allowCheckpointReadiness && _checkpointWaitRegistrations != 0)
                throw new NotSupportedException("External stream readiness registrations require graph restoration.");
            if (allowCheckpointReadiness) ValidateCheckpointGraphReadiness();
        }
        var pending = stream.IsConnectPending;
        if ((pending && ((file.Flags & FileFlags.O_NONBLOCK) == 0 || stream.IsConnected)) ||
            (!pending && !stream.IsConnected))
            throw new CheckpointNotQuiescentException("External connect changed during checkpoint.");
        var remote = stream.GuestRemoteEndPoint;
        if (pending && !stream.IsConnectPending)
            throw new CheckpointNotQuiescentException("External connect completed during checkpoint.");
        var result = new NetstackLostExternalStreamCheckpoint { Options = CaptureSocketOptions(),
            LocalAddress = _boundEndPoint.Address.ToString(), LocalPort = checked((ushort)_boundEndPoint.Port),
            RemoteAddress = remote.Address.ToString(), RemotePort = checked((ushort)remote.Port), PendingConnect = pending };
        if (pending && !stream.IsConnectPending)
            throw new CheckpointNotQuiescentException("External connect completed during checkpoint.");
        return result;
    }

    /// <summary>Restore a disconnected guest-only socket; no host connection is created. The caller
    /// restores the exact namespace and must explicitly accept the external data loss.</summary>
    public static NetstackSocketInode RestoreLostExternalStreamCheckpoint(SuperBlock superBlock,
        LoopbackNetNamespace netNamespace, NetstackLostExternalStreamCheckpoint state, bool acceptExternalLoss)
    {
        if (!acceptExternalLoss || state?.Options == null || state.Options.Transport != NetworkNamespaceTransport.Nat ||
            state.Options.SocketType != SocketType.Stream || state.Options.Icmp || state.LocalPort == 0 || state.RemotePort == 0 ||
            state.LocalAddress == null || state.LocalAddress.Length > 64 || !IPAddress.TryParse(state.LocalAddress, out var local) ||
            state.RemoteAddress == null || state.RemoteAddress.Length > 64 || !IPAddress.TryParse(state.RemoteAddress, out var remote) ||
            local.AddressFamily != AddressFamily.InterNetwork || remote.AddressFamily != AddressFamily.InterNetwork)
            throw new InvalidDataException("Invalid external stream loss checkpoint.");
        var inode = RestoreIdleCheckpoint(superBlock, netNamespace, state.Options);
        if (!inode.IsValidBindAddress(local) || inode.IsLocalDestination(remote))
            throw new InvalidDataException("Invalid external stream endpoints.");
        if (!netNamespace.TryReserveTcpPort(state.LocalPort))
            throw new InvalidDataException("External stream guest port is unavailable.");
        inode._reservedTcpPort = state.LocalPort;
        inode._boundEndPoint = new IPEndPoint(local, state.LocalPort);
        inode._lastDatagramPeer = new IPEndPoint(remote, state.RemotePort);
        inode._checkpointExternalStreamLost = true;
        inode._checkpointLostPendingConnect = state.PendingConnect;
        inode._socketError = (int)Errno.ECONNRESET;
        return inode;
    }

    /// <summary>Read-only inventory for a scheduler-quiescent diagnostic probe;
    /// does not claim transport state is checkpointable.</summary>
    public string InspectCheckpointInventory()
    {
        int waits;
        lock (_edgeWaitGate) waits = _checkpointWaitRegistrations;
        string local = _boundEndPoint?.ToString() ?? "none";
        string peer = (_egressStream?.GuestRemoteEndPoint ?? _connectedDatagramPeer ?? _lastDatagramPeer)?.ToString() ?? "none";
        try
        {
            if (_stream != null) { local = _stream.LocalEndPoint.ToString(); peer = _stream.RemoteEndPoint.ToString(); }
            else if (_udp != null) local = _udp.LocalEndPoint.ToString();
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        { local = "unavailable"; peer = "unavailable"; }
        return $"type={_socketType} family={_addressFamily} transport={_namespace.Transport} icmp={_icmp} " +
            $"local={local} peer={peer} native_listener={_listener != null} native_stream={_stream != null} native_udp={_udp != null} " +
            $"host_tcp={_egressStream != null} host_udp={_egressDatagrams.Count} " +
            $"pending_datagram_present={_pendingDatagram != null} pending_datagram_bytes={_pendingDatagramLength} " +
            $"connect_pending={_streamConnectPending} backlog={_backlog} reserved_tcp_port={_reservedTcpPort} wait_registrations={waits} " +
            $"multicast_groups={_multicastGroups.Count} shutdown_read={_shutdownRead} shutdown_write={_shutdownWrite} error={_socketError}";
    }

    internal bool IsInCheckpointNamespace(LoopbackNetNamespace? expected) => ReferenceEquals(_namespace, expected);

    /// <summary>The caller must quiesce socket operations and namespace mutation.</summary>
    public NetstackIdleSocketCheckpoint CaptureIdleCheckpoint(LinuxFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (file.IsClosed || !ReferenceEquals(file.OpenedInode, this) || (file.Flags & FileFlags.O_PATH) != 0 ||
            file.PrivateData != null || _namespace.Handle == 0 ||
            _socketType is not (SocketType.Stream or SocketType.Dgram) ||
            _addressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6) ||
            (_icmp && (_socketType != SocketType.Dgram || _addressFamily != AddressFamily.InterNetwork ||
                _namespace.Transport != NetworkNamespaceTransport.Tunnel)) ||
            _boundEndPoint != null || _connectedDatagramPeer != null || _lastDatagramPeer != null ||
            _listener != null || _stream != null || _udp != null || _egressStream != null ||
            _egressDatagrams.Count != 0 || _egressDrainCursor != 0 || _backlog != 0 || _reservedTcpPort != 0 ||
            _pendingDatagram != null || _pendingDatagramLength != 0 || _pendingDatagramPeer != null ||
            _multicastGroups.Count != 0 || _shutdownRead || _shutdownWrite || _socketError != 0 ||
            _egressErrorLatched || _streamConnectPending || _checkpointExternalStreamLost)
            throw new NotSupportedException($"Private network socket has unsupported state ({InspectCheckpointInventory()}).");
        lock (_edgeWaitGate)
            if (_checkpointWaitRegistrations != 0)
                throw new NotSupportedException("Private network socket has active readiness registrations.");
        return CaptureSocketOptions();
    }

    private NetstackIdleSocketCheckpoint CaptureSocketOptions()
    {
        return new NetstackIdleSocketCheckpoint
        {
            SocketType = _socketType, AddressFamily = _addressFamily, Transport = _namespace.Transport, Icmp = _icmp,
            NamespaceIpv4 = _namespace.Ipv4AddressBe, NamespacePrefixLength = _namespace.PrefixLength, NamespaceMtu = _namespace.Mtu,
            Inode = Ino, Mode = Mode, Uid = Uid, Gid = Gid, ATime = ATime, MTime = MTime, CTime = CTime,
            ReuseAddress = _reuseAddress, Broadcast = _broadcast, MulticastAll = _multicastAll, Ipv6Only = _ipv6Only,
            ReceiveTimeoutMs = _receiveTimeoutMs, SendTimeoutMs = _sendTimeoutMs, SendBufferBytes = _sendBufferBytes,
            ReceiveBufferBytes = _recvBufferBytes, NoDelay = _noDelay, KeepAlive = _keepAlive,
            KeepAliveIdleSeconds = _keepAliveIdleSeconds, LingerEnabled = _lingerEnabled, LingerSeconds = _lingerSeconds,
            SocketMark = _socketMark
        };
    }

    /// <summary>Captures only an internal NAT listener in a namespace whose
    /// native witness proves it never emitted packets and contains no other
    /// native sockets, queued accepts, DNS, or reserved ports. The coordinator
    /// must also quiesce the scheduler and attest that no external producer,
    /// host bridge, or published port can target this namespace.</summary>
    public NetstackFreshListenerCheckpoint CaptureFreshListenerCheckpoint(LinuxFile file, bool externalProducersExcluded,
        bool allowCheckpointAcceptWaiters = false)
        => CaptureListenerCheckpoint(file, externalProducersExcluded, allowCheckpointAcceptWaiters, aggregate: false);

    // Only valid inside a coordinator that verifies the namespace-wide inventory
    // before and after all per-socket captures.
    internal NetstackFreshListenerCheckpoint CaptureAggregateListenerCheckpoint(LinuxFile file, bool externalProducersExcluded)
        => CaptureListenerCheckpoint(file, externalProducersExcluded, allowCheckpointAcceptWaiters: true, aggregate: true);

    private NetstackFreshListenerCheckpoint CaptureListenerCheckpoint(LinuxFile file, bool externalProducersExcluded,
        bool allowCheckpointAcceptWaiters, bool aggregate)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (!externalProducersExcluded || file.IsClosed || !ReferenceEquals(file.OpenedInode, this) ||
            file.IsPathOnly || file.PrivateData != null || _namespace.Handle == 0 ||
            _namespace.Transport != NetworkNamespaceTransport.Nat || _socketType != SocketType.Stream || _icmp ||
            _addressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6) ||
            _boundEndPoint == null || _boundEndPoint.Port == 0 || _listener == null ||
            _reservedTcpPort != _boundEndPoint.Port || _listener.LocalPort != _boundEndPoint.Port ||
            !IsValidBindAddress(_boundEndPoint.Address) || _connectedDatagramPeer != null || _lastDatagramPeer != null ||
            _stream != null || _udp != null || _egressStream != null || _egressDatagrams.Count != 0 ||
            _egressDrainCursor != 0 || _pendingDatagram != null || _pendingDatagramLength != 0 || _pendingDatagramPeer != null ||
            _multicastGroups.Count != 0 || _shutdownRead || _shutdownWrite || _socketError != 0 ||
            _egressErrorLatched || _streamConnectPending || HasSnapshotUnsupportedLocks())
            throw new NotSupportedException("Private listener has unsupported state or an unverified external producer.");
        lock (_edgeWaitGate)
        {
            if (!allowCheckpointAcceptWaiters && _checkpointWaitRegistrations != 0)
                throw new NotSupportedException("Private listener has readiness registrations.");
            if (allowCheckpointAcceptWaiters) ValidateCheckpointAcceptWaiters();
        }
        if (aggregate ? !_listener.IsCheckpointLocallyEmpty() : !_listener.IsCheckpointFresh())
            throw new NotSupportedException("Private listener namespace is not fresh and empty of traffic.");
        return new NetstackFreshListenerCheckpoint { Options = CaptureSocketOptions(), LocalAddress = _boundEndPoint.Address.ToString(),
            Port = checked((ushort)_boundEndPoint.Port), Backlog = _backlog };
    }

    /// <summary>Creates one virtual listener in a fresh matching NAT namespace.
    /// No host socket, external connection or packet is created. On any failure
    /// the native listener and its port reservation are removed.</summary>
    public static NetstackSocketInode RestoreFreshListenerCheckpoint(SuperBlock superBlock, LoopbackNetNamespace netNamespace,
        NetstackFreshListenerCheckpoint state, bool externalProducersExcluded)
    {
        if (!externalProducersExcluded || state?.Options == null || state.Options.Transport != NetworkNamespaceTransport.Nat ||
            state.Options.SocketType != SocketType.Stream || state.Options.Icmp || state.Port == 0 ||
            state.LocalAddress == null || state.LocalAddress.Length > 64 || !IPAddress.TryParse(state.LocalAddress, out var address) ||
            address.AddressFamily != AddressFamily.InterNetwork || !netNamespace.IsCheckpointFreshEmpty())
            throw new InvalidDataException("Invalid or non-fresh private listener restore target.");
        var inode = RestoreIdleCheckpoint(superBlock, netNamespace, state.Options);
        if (!inode.IsValidBindAddress(address)) throw new InvalidDataException("Invalid private listener address.");
        if (!netNamespace.TryReserveTcpPort(state.Port)) throw new InvalidDataException("Private listener port is unavailable.");
        inode._reservedTcpPort = state.Port;
        try
        {
            inode._listener = inode.CreateListenerSocket();
            if (inode._listener.TryListen(state.Port, (uint)Math.Max(state.Backlog, 1)) != 0 ||
                inode._listener.LocalPort != state.Port || !inode._listener.IsCheckpointFresh())
                throw new InvalidDataException("Cannot restore a fresh private listener.");
            inode._boundEndPoint = new IPEndPoint(address, state.Port); inode._backlog = state.Backlog;
            return inode;
        }
        catch
        {
            inode._listener?.Dispose(); inode._listener = null;
            netNamespace.ReleaseTcpPort(state.Port); inode._reservedTcpPort = 0; throw;
        }
    }

    /// <summary>Constructs an unbound socket in a separately restored namespace; no native transport is opened.</summary>
    public static NetstackSocketInode RestoreIdleCheckpoint(SuperBlock superBlock, LoopbackNetNamespace netNamespace,
        NetstackIdleSocketCheckpoint state, GuestNetworkState? tunnelRoutes = null)
    {
        ArgumentNullException.ThrowIfNull(superBlock);
        ArgumentNullException.ThrowIfNull(netNamespace);
        ArgumentNullException.ThrowIfNull(state);
        if (netNamespace.Handle == 0 || state.Transport != netNamespace.Transport ||
            state.NamespaceIpv4 != netNamespace.Ipv4AddressBe || state.NamespacePrefixLength != netNamespace.PrefixLength ||
            state.NamespaceMtu != netNamespace.Mtu ||
            state.SocketType is not (SocketType.Stream or SocketType.Dgram) ||
            state.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6) ||
            (state.Icmp && (state.SocketType != SocketType.Dgram || state.AddressFamily != AddressFamily.InterNetwork ||
                state.Transport != NetworkNamespaceTransport.Tunnel)) ||
            (state.Ipv6Only && state.AddressFamily != AddressFamily.InterNetworkV6) ||
            (state.Transport == NetworkNamespaceTransport.Tunnel &&
                (tunnelRoutes == null || !ReferenceEquals(tunnelRoutes.SourceNamespace, netNamespace))) ||
            state.ReceiveTimeoutMs is < 0 || state.SendTimeoutMs is < 0 ||
            state.SendBufferBytes is < SocketMinSendBuffer or > MaximumForcedBufferBytes ||
            state.ReceiveBufferBytes is < SocketMinReceiveBuffer or > MaximumForcedBufferBytes ||
            state.KeepAliveIdleSeconds is < 1 or > 32767 || state.LingerSeconds < 0 ||
            state.Mode < 0 || state.Uid < 0 || state.Gid < 0)
            throw new InvalidDataException("Invalid private network socket checkpoint.");
        return new NetstackSocketInode(state.Inode, superBlock, netNamespace, state.SocketType,
            state.AddressFamily, tunnelRoutes, state.Icmp)
        {
            Mode = state.Mode, Uid = state.Uid, Gid = state.Gid, ATime = state.ATime, MTime = state.MTime, CTime = state.CTime,
            _reuseAddress = state.ReuseAddress, _broadcast = state.Broadcast, _multicastAll = state.MulticastAll,
            _ipv6Only = state.Ipv6Only, _receiveTimeoutMs = state.ReceiveTimeoutMs, _sendTimeoutMs = state.SendTimeoutMs,
            _sendBufferBytes = state.SendBufferBytes, _recvBufferBytes = state.ReceiveBufferBytes,
            _noDelay = state.NoDelay, _keepAlive = state.KeepAlive, _keepAliveIdleSeconds = state.KeepAliveIdleSeconds,
            _lingerEnabled = state.LingerEnabled, _lingerSeconds = state.LingerSeconds, _socketMark = state.SocketMark
        };
    }
}
