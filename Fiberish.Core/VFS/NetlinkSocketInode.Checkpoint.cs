using System.Security.Cryptography;
using Fiberish.Core;
using Fiberish.Core.Net;
using Fiberish.Native;

namespace Fiberish.VFS;

public sealed class NetlinkCheckpointPacket
{
    public byte[] Data { get; set; } = [];
    public uint MulticastGroup { get; set; }
}

public sealed class NetlinkSocketCheckpoint
{
    // Runtime currently implements route for non-null network state and uevent
    // for null state; it does not retain the original SOCK_RAW/SOCK_DGRAM bit.
    public int Protocol { get; set; }
    public byte[]? NetworkDigest { get; set; }
    public uint? ManagedNatGeneration { get; set; }
    public uint PortId { get; set; }
    public uint Groups { get; set; }
    public bool HasPeer { get; set; }
    public uint PeerGroups { get; set; }
    public uint[] Memberships { get; set; } = [];
    public int ReceiveBufferBytes { get; set; }
    public int SendBufferBytes { get; set; }
    public bool PassCredentials { get; set; }
    public ulong Ino { get; set; }
    public DateTime ATime { get; set; }
    public DateTime MTime { get; set; }
    public DateTime CTime { get; set; }
    public int Mode { get; set; }
    public int Uid { get; set; }
    public int Gid { get; set; }
    public List<NetlinkCheckpointPacket> Packets { get; set; } = [];
}

public sealed partial class NetlinkSocketInode
{
    internal bool CanStartCheckpointReceive
    {
        get { lock (_queueGate) return _responses.Count == 0; }
    }
    internal IDisposable RegisterCheckpointReceive(FiberTask task, Action ready)
    {
        using var scope = EpollCheckpointRegistrations.PipeReadScope(task);
        return _readWaitQueue.RegisterCancelable(ready, task.CommonKernel)
            ?? throw new InvalidOperationException("Cannot register netlink receive wait.");
    }
    internal int CheckpointReceiveOrdinal(FiberTask task) => _readWaitQueue.CheckpointPipeReaderOrdinal(task);
    internal int CheckpointReceiveWaiterCount => _readWaitQueue.CheckpointPipeReaderCount;
    internal void ValidateCheckpointReceiveQueue() => _readWaitQueue.ValidateExclusivePipeReaderQueue();

    private const int MaximumCheckpointPackets = 65536;
    private const long MaximumCheckpointBytes = 64L * 1024 * 1024;

    /// <summary>Call with guest networking and external producers quiesced.
    /// Private NAT requires explicit proof that its managed control plane is captured.</summary>
    public int CheckpointProtocol => _state == null ? LinuxConstants.NETLINK_KOBJECT_UEVENT : LinuxConstants.NETLINK_ROUTE;

    public NetlinkSocketCheckpoint CaptureCheckpoint(GuestNetworkState? expectedNetwork, bool capturedManagedNat = false)
    {
        if (!ReferenceEquals(_state, expectedNetwork))
            throw new NotSupportedException("Netlink socket belongs to a different guest network state.");
        if (Type != InodeType.Socket || Size != 0 || Rdev != 0 || HasSnapshotUnsupportedLocks())
            throw new NotSupportedException("Unsupported netlink inode state.");
        if (_state?.SourceNamespace != null && !IsCapturedManagedNat(_state, capturedManagedNat))
            throw new NotSupportedException("Native network namespace state is not checkpointed.");
        if (_readWaitQueue.HasCheckpointWaiters) throw new NotSupportedException("Netlink read waiters are not checkpointed.");
        var generation = _state?.SourceNamespace != null ? _state.Generation : (uint?)null;
        var digest = _state == null ? null : NetworkDigest(_state, capturedManagedNat);
        if (generation != null && generation != _state!.Generation)
            throw new InvalidOperationException("Guest network changed during netlink capture.");
        lock (_queueGate)
        {
            long total = 0;
            if (_responses.Count > MaximumCheckpointPackets || _memberships.Count > MaximumCheckpointPackets) throw new NotSupportedException("Too many queued netlink packets.");
            var packets = new List<NetlinkCheckpointPacket>();
            foreach (var packet in _responses)
            {
                total += packet.Data.Length;
                if (total > MaximumCheckpointBytes) throw new NotSupportedException("Netlink packet queue exceeds checkpoint limit.");
                packets.Add(new NetlinkCheckpointPacket { Data = packet.Data.ToArray(), MulticastGroup = packet.MulticastGroup });
            }
            return new NetlinkSocketCheckpoint { Protocol = _state == null ? LinuxConstants.NETLINK_KOBJECT_UEVENT : LinuxConstants.NETLINK_ROUTE,
                NetworkDigest = digest, ManagedNatGeneration = generation, PortId = Address.PortId, Groups = Address.Groups, HasPeer = Peer != null,
                PeerGroups = Peer?.Groups ?? 0, Memberships = _memberships.Order().ToArray(),
                ReceiveBufferBytes = _recvBufferBytes, SendBufferBytes = _sendBufferBytes, PassCredentials = _passCred,
                Ino = Ino, ATime = ATime, MTime = MTime, CTime = CTime,
                Mode = Mode, Uid = Uid, Gid = Gid, Packets = packets };
        }
    }

    /// <summary>Restores against the same virtual network configuration. The
    /// constructor registers a new weak listener for this socket on that state.</summary>
    public static NetlinkSocketInode RestoreCheckpoint(NetlinkSocketCheckpoint state, SuperBlock superBlock,
        KernelScheduler scheduler, GuestNetworkState? network, bool capturedManagedNat = false)
    {
        if (state == null || state.Protocol is not (LinuxConstants.NETLINK_ROUTE or LinuxConstants.NETLINK_KOBJECT_UEVENT) ||
            state.Memberships == null || state.Memberships.Any(g => g == 0) || state.Memberships.Distinct().Count() != state.Memberships.Length ||
            state.Memberships.Length > MaximumCheckpointPackets || state.Packets == null || state.Packets.Count > MaximumCheckpointPackets ||
            state.Mode < 0 || (state.Mode & ~0xfff) != 0 || (!state.HasPeer && state.PeerGroups != 0) ||
            state.ReceiveBufferBytes is < 256 or > MaxSocketBufferBytes || state.SendBufferBytes is < 256 or > MaxSocketBufferBytes)
            throw new InvalidDataException("Invalid netlink socket checkpoint.");
        long total = 0;
        foreach (var packet in state.Packets)
        {
            if (packet?.Data == null || (total += packet.Data.Length) > MaximumCheckpointBytes)
                throw new InvalidDataException("Invalid netlink packet queue.");
        }
        if (state.Protocol == LinuxConstants.NETLINK_ROUTE)
        {
            if (network == null || (network.SourceNamespace != null && !IsCapturedManagedNat(network, capturedManagedNat)) ||
                (network.SourceNamespace == null ? state.ManagedNatGeneration != null : state.ManagedNatGeneration != network.Generation) ||
                state.NetworkDigest?.Length != 32 ||
                !CryptographicOperations.FixedTimeEquals(state.NetworkDigest, NetworkDigest(network, capturedManagedNat)))
                throw new InvalidDataException("Netlink guest network configuration differs from checkpoint.");
        }
        else if (state.NetworkDigest != null || state.ManagedNatGeneration != null || network != null)
            throw new InvalidDataException("Invalid uevent netlink network state.");
        var inode = new NetlinkSocketInode(state.Ino, superBlock, scheduler, network) {
            Address = new NetlinkSocketAddress(state.PortId, state.Groups),
            Peer = state.HasPeer ? new NetlinkSocketAddress(0, state.PeerGroups) : null,
            _recvBufferBytes = state.ReceiveBufferBytes, _sendBufferBytes = state.SendBufferBytes,
            _passCred = state.PassCredentials, Mode = state.Mode, Uid = state.Uid, Gid = state.Gid,
            ATime = state.ATime, MTime = state.MTime, CTime = state.CTime
        };
        foreach (var group in state.Memberships) inode._memberships.Add(group);
        foreach (var packet in state.Packets) inode._responses.Enqueue((packet.Data.ToArray(), packet.MulticastGroup));
        if (inode._responses.Count != 0) inode._readWaitQueue.Set();
        return inode;
    }

    // Include every network control-plane value consulted by route-netlink,
    // in source order. Network namespace identity is deliberately not inferred
    // from an IP address; only an explicitly captured managed NAT is admitted.
    private static bool IsCapturedManagedNat(GuestNetworkState network, bool capturedManagedNat) =>
        capturedManagedNat && network.SourceMode == NetworkMode.Private &&
        network.SourceNamespace is { Transport: NetworkNamespaceTransport.Nat, Handle: not 0 };

    public static byte[] NetworkDigest(GuestNetworkState network, bool capturedManagedNat = false)
    {
        ArgumentNullException.ThrowIfNull(network);
        if (network.SourceNamespace != null && !IsCapturedManagedNat(network, capturedManagedNat))
            throw new NotSupportedException("Native network namespace state is not checkpointed.");
        using var stream = new MemoryStream(); using var w = new BinaryWriter(stream);
        uint generation = network.Generation;
        w.Write((int)network.SourceMode);
        var ifaces = network.GetInterfaces(); w.Write(ifaces.Count);
        foreach (var i in ifaces)
        {
            w.Write(i.Name); w.Write(i.IfIndex); w.Write(i.HardwareType); w.Write(i.Flags); w.Write(i.Mtu); w.Write(i.TxQueueLen);
            w.Write(i.MacAddress.Length); w.Write(i.MacAddress); w.Write(i.Ipv4Address?.ToString() ?? ""); w.Write(i.Ipv4PrefixLength);
        }
        var routes = network.GetRoutes(); w.Write(routes.Count);
        foreach (var r in routes)
        {
            w.Write(r.Table); w.Write(r.Destination?.ToString() ?? ""); w.Write(r.DestinationPrefixLength);
            w.Write(r.Gateway?.ToString() ?? ""); w.Write(r.OutputInterfaceIndex); w.Write(r.Priority);
            w.Write(r.Scope); w.Write(r.Type); w.Write(r.Protocol); w.Write(r.Flags); w.Write(r.Family);
        }
        var rules = network.GetRules(); w.Write(rules.Count);
        foreach (var r in rules)
        {
            w.Write(r.Priority); w.Write(r.Table); w.Write(r.FwMark); w.Write(r.FwMask); w.Write(r.Action); w.Write(r.Family);
            w.Write(r.InputInterfaceName != null); if (r.InputInterfaceName != null) w.Write(r.InputInterfaceName);
            w.Write(r.OutputInterfaceName != null); if (r.OutputInterfaceName != null) w.Write(r.OutputInterfaceName);
            w.Write(r.UidStart.HasValue); if (r.UidStart.HasValue) w.Write(r.UidStart.Value);
            w.Write(r.UidEnd.HasValue); if (r.UidEnd.HasValue) w.Write(r.UidEnd.Value);
        }
        var neighbors = network.GetNeighbors(); w.Write(neighbors.Count);
        foreach (var n in neighbors)
        {
            w.Write(n.Family); w.Write(n.IfIndex); w.Write(n.Address.ToString()); w.Write(n.LinkLayerAddress.Length);
            w.Write(n.LinkLayerAddress); w.Write(n.State); w.Write(n.Flags); w.Write(n.Type);
        }
        var dns = network.DnsServers; w.Write(dns.Count); foreach (var server in dns) w.Write(server);
        if (generation != network.Generation || !dns.SequenceEqual(network.DnsServers))
            throw new InvalidOperationException("Guest network changed during checkpoint.");
        w.Flush(); return SHA256.HashData(stream.GetBuffer().AsSpan(0, checked((int)stream.Length)));
    }
}
