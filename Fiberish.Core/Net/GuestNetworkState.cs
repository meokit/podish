using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Fiberish.Native;

namespace Fiberish.Core.Net;

/// <summary>
///     Mutable guest network interface. Unlike <see cref="NetDeviceSnapshot" /> this is the
///     live model the control plane mutates; snapshots are produced from it on demand.
/// </summary>
public sealed class GuestNetworkInterface
{
    public required string Name { get; init; }
    public required int IfIndex { get; init; }
    public required ushort HardwareType { get; init; }
    public uint Flags { get; set; }
    public int Mtu { get; set; }
    public int TxQueueLen { get; set; }
    public byte[] MacAddress { get; init; } = [];
    public IPAddress? Ipv4Address { get; set; }
    public byte Ipv4PrefixLength { get; set; }

    public GuestNetworkInterface Clone()
    {
        return new GuestNetworkInterface
        {
            Name = Name,
            IfIndex = IfIndex,
            HardwareType = HardwareType,
            Flags = Flags,
            Mtu = Mtu,
            TxQueueLen = TxQueueLen,
            MacAddress = (byte[])MacAddress.Clone(),
            Ipv4Address = Ipv4Address,
            Ipv4PrefixLength = Ipv4PrefixLength
        };
    }

    public NetDeviceSnapshot ToSnapshot()
    {
        return new NetDeviceSnapshot
        {
            Name = Name,
            IfIndex = IfIndex,
            Flags = Flags,
            Mtu = Mtu,
            TxQueueLen = TxQueueLen,
            MacAddress = (byte[])MacAddress.Clone(),
            Ipv4Address = Ipv4Address,
            Ipv4PrefixLength = Ipv4PrefixLength
        };
    }
}

/// <summary>One IPv4 or IPv6 route in a guest routing table.</summary>
public sealed class NetworkRouteEntry
{
    public int Table { get; init; } = LinuxConstants.RT_TABLE_MAIN;

    /// <summary>Null means the default route (0.0.0.0/0 or ::/0).</summary>
    public IPAddress? Destination { get; init; }

    public byte DestinationPrefixLength { get; init; }
    public IPAddress? Gateway { get; init; }
    public int OutputInterfaceIndex { get; init; }
    public int Priority { get; init; }
    public byte Scope { get; init; } = LinuxConstants.RT_SCOPE_UNIVERSE;
    public byte Type { get; init; } = LinuxConstants.RTN_UNICAST;
    public byte Protocol { get; init; } = LinuxConstants.RTPROT_KERNEL;
    public uint Flags { get; init; }

    public byte Family { get; init; } = LinuxConstants.AF_INET;

    public NetworkRouteEntry Clone()
    {
        return new NetworkRouteEntry
        {
            Table = Table,
            Destination = Destination,
            DestinationPrefixLength = DestinationPrefixLength,
            Gateway = Gateway,
            OutputInterfaceIndex = OutputInterfaceIndex,
            Priority = Priority,
            Scope = Scope,
            Type = Type,
            Protocol = Protocol,
            Flags = Flags,
            Family = Family
        };
    }

    /// <summary>
    ///     Identity used by RTM_DELROUTE: the attributes a caller normally echoes back from a
    ///     dump. Linux matches on family/destination/table/metric/oif/type rather than the full attribute set.
    /// </summary>
    internal bool MatchesKey(NetworkRouteEntry other)
    {
        return Family == other.Family &&
               Table == other.Table &&
               DestinationPrefixLength == other.DestinationPrefixLength &&
               OutputInterfaceIndex == other.OutputInterfaceIndex &&
               Priority == other.Priority &&
               Type == other.Type &&
               AddressEquals(Destination, other.Destination) &&
               AddressEquals(Gateway, other.Gateway);
    }

    private static bool AddressEquals(IPAddress? left, IPAddress? right)
    {
        if (left == null || right == null) return left == null && right == null;
        return left.Equals(right);
    }
}

/// <summary>One IPv4 or IPv6 routing rule (fib_rule) entry.</summary>
public sealed class NetworkRuleEntry
{
    public int Priority { get; init; }
    public int Table { get; init; } = LinuxConstants.RT_TABLE_MAIN;
    public uint FwMark { get; init; }
    public uint FwMask { get; init; }
    public int Action { get; init; } = LinuxConstants.FR_ACT_TO_TBL;
    public byte Family { get; init; } = LinuxConstants.AF_INET;
    public string? InputInterfaceName { get; init; }
    public string? OutputInterfaceName { get; init; }
    public uint? UidStart { get; init; }
    public uint? UidEnd { get; init; }

    public NetworkRuleEntry Clone()
    {
        return new NetworkRuleEntry
        {
            Priority = Priority,
            Table = Table,
            FwMark = FwMark,
            FwMask = FwMask,
            Action = Action,
            Family = Family,
            InputInterfaceName = InputInterfaceName,
            OutputInterfaceName = OutputInterfaceName,
            UidStart = UidStart,
            UidEnd = UidEnd
        };
    }

    internal bool MatchesKey(NetworkRuleEntry other)
    {
        return Family == other.Family &&
               Priority == other.Priority &&
               Table == other.Table &&
               FwMark == other.FwMark &&
               FwMask == other.FwMask &&
               Action == other.Action &&
               string.Equals(InputInterfaceName, other.InputInterfaceName, StringComparison.Ordinal) &&
               string.Equals(OutputInterfaceName, other.OutputInterfaceName, StringComparison.Ordinal) &&
               UidStart == other.UidStart &&
               UidEnd == other.UidEnd;
    }

    internal bool MatchesDeleteFilter(NetworkRuleEntry filter)
    {
        return Family == filter.Family &&
               Priority == filter.Priority &&
               (filter.Table == 0 || Table == filter.Table) &&
               FwMark == filter.FwMark &&
               FwMask == filter.FwMask &&
               (filter.Action == 0 || Action == filter.Action) &&
               string.Equals(InputInterfaceName, filter.InputInterfaceName, StringComparison.Ordinal) &&
               string.Equals(OutputInterfaceName, filter.OutputInterfaceName, StringComparison.Ordinal) &&
               UidStart == filter.UidStart &&
               UidEnd == filter.UidEnd;
    }
}

/// <summary>Neighbor (ARP/ND) entry used by NETLINK_ROUTE neighbor events.</summary>
public sealed class NetworkNeighborEntry
{
    public byte Family { get; init; } = LinuxConstants.AF_INET;
    public int IfIndex { get; init; }
    public required IPAddress Address { get; init; }
    public byte[] LinkLayerAddress { get; init; } = [];
    public ushort State { get; init; } = LinuxConstants.NUD_REACHABLE;
    public byte Flags { get; init; }
    public byte Type { get; init; } = LinuxConstants.RTN_UNICAST;

    public NetworkNeighborEntry Clone()
    {
        return new NetworkNeighborEntry
        {
            Family = Family,
            IfIndex = IfIndex,
            Address = Address,
            LinkLayerAddress = (byte[])LinkLayerAddress.Clone(),
            State = State,
            Flags = Flags,
            Type = Type
        };
    }
}

/// <summary>A netlink-visible change emitted by <see cref="GuestNetworkState" />.</summary>
public readonly record struct GuestNetworkEvent(
    ushort MessageType,
    uint MulticastGroup,
    NetDeviceSnapshot? Device,
    IPAddress? Address,
    byte PrefixLength,
    NetworkRouteEntry? Route,
    NetworkRuleEntry? Rule,
    NetworkNeighborEntry? Neighbor = null);

public interface IGuestNetworkListener
{
    void OnGuestNetworkChanged(GuestNetworkEvent evt);
}

/// <summary>
///     The mutable per-network-state guest network model backing interface ioctls, the
///     NETLINK_ROUTE control plane and the /proc/net views. Mutations bump
///     <see cref="Generation" /> and notify subscribed listeners so bound netlink sockets can
///     deliver multicast change notifications.
/// </summary>
public sealed partial class GuestNetworkState
{
    public const int MinMtu = 68;
    public const int MaxMtu = 65536;

    private readonly Lock _gate = new();
    private readonly List<GuestNetworkInterface> _interfaces = [];
    private readonly List<WeakReference<IGuestNetworkListener>> _listeners = [];
    private readonly List<NetworkRouteEntry> _routes = [];
    private readonly List<NetworkRuleEntry> _rules = [];
    private readonly List<string> _dnsServers = [];
    private uint _generation;

    public GuestNetworkState(NetworkMode mode, LoopbackNetNamespace? privateNamespace)
    {
        SourceMode = mode;
        SourceNamespace = privateNamespace;

        _interfaces.Add(new GuestNetworkInterface
        {
            Name = "lo",
            IfIndex = 1,
            HardwareType = LinuxConstants.ARPHRD_LOOPBACK,
            Flags = LinuxConstants.IFF_UP | LinuxConstants.IFF_RUNNING | LinuxConstants.IFF_LOOPBACK,
            Mtu = 65536,
            TxQueueLen = 1000,
            MacAddress = [0, 0, 0, 0, 0, 0],
            Ipv4Address = IPAddress.Loopback,
            Ipv4PrefixLength = 8
        });

        // Local-table and main-table entries for the loopback subnet.
        _routes.Add(new NetworkRouteEntry
        {
            Table = LinuxConstants.RT_TABLE_LOCAL,
            Destination = IPAddress.Parse("127.0.0.0"),
            DestinationPrefixLength = 8,
            OutputInterfaceIndex = 1,
            Scope = LinuxConstants.RT_SCOPE_HOST,
            Type = LinuxConstants.RTN_LOCAL
        });
        _routes.Add(new NetworkRouteEntry
        {
            Table = LinuxConstants.RT_TABLE_MAIN,
            Destination = IPAddress.Parse("127.0.0.0"),
            DestinationPrefixLength = 8,
            OutputInterfaceIndex = 1,
            Scope = LinuxConstants.RT_SCOPE_LINK
        });

        if (mode == NetworkMode.Private && privateNamespace != null)
        {
            var ip = privateNamespace.PrivateIpv4Address;
            var bytes = ip.GetAddressBytes();
            var prefix = privateNamespace.PrefixLength;
            _interfaces.Add(new GuestNetworkInterface
            {
                Name = "eth0",
                IfIndex = 2,
                HardwareType = LinuxConstants.ARPHRD_ETHER,
                Flags = LinuxConstants.IFF_UP | LinuxConstants.IFF_RUNNING,
                Mtu = privateNamespace.Mtu,
                TxQueueLen = 1000,
                MacAddress = [0x02, 0x42, bytes[0], bytes[1], bytes[2], bytes[3]],
                Ipv4Address = ip,
                Ipv4PrefixLength = prefix
            });

            _routes.Add(new NetworkRouteEntry
            {
                Table = LinuxConstants.RT_TABLE_LOCAL,
                Destination = ip,
                DestinationPrefixLength = 32,
                OutputInterfaceIndex = 2,
                Scope = LinuxConstants.RT_SCOPE_HOST,
                Type = LinuxConstants.RTN_LOCAL
            });
            _routes.Add(new NetworkRouteEntry
            {
                Table = LinuxConstants.RT_TABLE_MAIN,
                Destination = NetworkAddress(ip, prefix),
                DestinationPrefixLength = prefix,
                OutputInterfaceIndex = 2,
                Scope = LinuxConstants.RT_SCOPE_LINK
            });

            // NAT's synthetic gateway remains unchanged. Tunnel routes (including
            // an exit-node default) must be installed explicitly by its owner.
            var gateway = privateNamespace.Transport == NetworkNamespaceTransport.Nat
                ? DeriveGateway(ip, prefix)
                : null;
            if (gateway != null)
                _routes.Add(new NetworkRouteEntry
                {
                    Table = LinuxConstants.RT_TABLE_MAIN,
                    Destination = null,
                    DestinationPrefixLength = 0,
                    Gateway = gateway,
                    OutputInterfaceIndex = 2,
                    Scope = LinuxConstants.RT_SCOPE_UNIVERSE,
                    Protocol = LinuxConstants.RTPROT_BOOT,
                    Flags = LinuxConstants.RTF_GATEWAY
                });
        }

        // Default policy rules, matching an unmodified Linux IPv4 ruleset.
        _rules.Add(new NetworkRuleEntry { Priority = 0, Table = LinuxConstants.RT_TABLE_LOCAL });
        _rules.Add(new NetworkRuleEntry { Priority = 32766, Table = LinuxConstants.RT_TABLE_MAIN });
        _rules.Add(new NetworkRuleEntry { Priority = 32767, Table = LinuxConstants.RT_TABLE_DEFAULT });
    }

    public NetworkMode SourceMode { get; }
    public LoopbackNetNamespace? SourceNamespace { get; }

    /// <summary>
    ///     Resolver addresses as the runtime would advertise them to the guest.
    ///     Android consumes them through <c>ipconfigstore</c>'s static
    ///     <c>ipconfig.txt</c> (link properties); this is the managed-side view shared
    ///     with the netlink/ioctl control plane and tests.
    /// </summary>
    public IReadOnlyList<string> DnsServers
    {
        get
        {
            lock (_gate) return [.. _dnsServers];
        }
    }

    public void SetDnsServers(IEnumerable<string> servers)
    {
        ArgumentNullException.ThrowIfNull(servers);
        var normalized = servers.Select(static server =>
        {
            if (!IPAddress.TryParse(server, out var address))
                throw new ArgumentException("Guest DNS servers must be numeric addresses.", nameof(servers));
            return address.ToString();
        }).Distinct(StringComparer.Ordinal).ToArray();
        if (normalized.Length > 3)
            throw new ArgumentException("At most three guest DNS servers are supported.", nameof(servers));
        lock (_gate)
        {
            _dnsServers.Clear();
            _dnsServers.AddRange(normalized);
        }
    }

    public uint Generation
    {
        get
        {
            lock (_gate) return _generation;
        }
    }

    public void Subscribe(IGuestNetworkListener listener)
    {
        ArgumentNullException.ThrowIfNull(listener);
        lock (_gate) _listeners.Add(new WeakReference<IGuestNetworkListener>(listener));
    }

    public void Unsubscribe(IGuestNetworkListener listener)
    {
        lock (_gate)
            _listeners.RemoveAll(reference => !reference.TryGetTarget(out var target) ||
                                              ReferenceEquals(target, listener));
    }

    public NetDeviceSetSnapshot Capture()
    {
        return new NetDeviceSetSnapshot { Devices = GetDevices() };
    }

    public IReadOnlyList<NetDeviceSnapshot> GetDevices()
    {
        lock (_gate) return _interfaces.Select(i => i.ToSnapshot()).ToList();
    }

    public IReadOnlyList<GuestNetworkInterface> GetInterfaces()
    {
        lock (_gate) return _interfaces.Select(i => i.Clone()).ToList();
    }

    public IReadOnlyList<NetworkRouteEntry> GetRoutes()
    {
        lock (_gate) return _routes.Select(r => r.Clone()).ToList();
    }

    /// <summary>
    ///     Read-only IPv4 longest-prefix lookup for tunnel admission. Prefer a
    ///     lower metric on equal prefixes. Return the selected route even if it
    ///     is unreachable/blackhole, so a specific reject overrides a default.
    ///     This P0 lookup does not evaluate policy-routing rules or select a table by mark/UID.
    /// </summary>
    public NetworkRouteEntry? LookupIpv4Route(IPAddress destination)
    {
        if (destination.AddressFamily != AddressFamily.InterNetwork) return null;

        var address = BinaryPrimitives.ReadUInt32BigEndian(destination.GetAddressBytes());
        lock (_gate)
        {
            NetworkRouteEntry? best = null;
            foreach (var route in _routes)
            {
                var prefix = route.DestinationPrefixLength;
                if (route.Family != LinuxConstants.AF_INET || prefix > 32) continue;
                if (route.Destination == null)
                {
                    if (prefix != 0) continue;
                }
                else
                {
                    if (route.Destination.AddressFamily != AddressFamily.InterNetwork) continue;
                    var network = BinaryPrimitives.ReadUInt32BigEndian(route.Destination.GetAddressBytes());
                    var mask = prefix == 0 ? 0u : uint.MaxValue << (32 - prefix);
                    if ((address & mask) != (network & mask)) continue;
                }

                if (best == null || prefix > best.DestinationPrefixLength ||
                    (prefix == best.DestinationPrefixLength && route.Priority < best.Priority))
                    best = route;
            }

            return best?.Clone();
        }
    }

    public IReadOnlyList<NetworkRuleEntry> GetRules()
    {
        lock (_gate) return _rules.Select(r => r.Clone()).ToList();
    }

    public NetDeviceSnapshot? TryGetDevice(string name)
    {
        lock (_gate)
        {
            var match = FindInterface(name);
            return match?.ToSnapshot();
        }
    }

    /// <summary>Returns a copy of the live interface, including its hardware type.</summary>
    public GuestNetworkInterface? TryGetInterface(string name)
    {
        lock (_gate) return FindInterface(name)?.Clone();
    }

    public int SetInterfaceFlags(string name, uint flags)
    {
        GuestNetworkEvent evt;
        lock (_gate)
        {
            var iface = FindInterface(name);
            if (iface == null) return -(int)Errno.ENODEV;
            if (iface.Flags == flags) return 0;
            iface.Flags = flags;
            _generation++;
            evt = new GuestNetworkEvent(LinuxConstants.RTM_NEWLINK, LinuxConstants.RTMGRP_LINK,
                iface.ToSnapshot(), iface.Ipv4Address, iface.Ipv4PrefixLength, null, null);
        }

        Notify(evt);
        return 0;
    }

    public int SetInterfaceAddress(string name, IPAddress address)
    {
        if (address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            return -(int)Errno.EINVAL;

        if (address.Equals(IPAddress.Any))
        {
            GuestNetworkEvent? clearEvt = null;
            lock (_gate)
            {
                var iface = FindInterface(name);
                if (iface == null) return -(int)Errno.ENODEV;
                if (iface.Ipv4Address == null) return 0;

                var previous = iface.Ipv4Address;
                var prevPrefix = iface.Ipv4PrefixLength;
                iface.Ipv4Address = null;
                iface.Ipv4PrefixLength = 0;
                _generation++;
                clearEvt = new GuestNetworkEvent(LinuxConstants.RTM_DELADDR,
                    LinuxConstants.RTMGRP_IPV4_IFADDR, iface.ToSnapshot(), previous, prevPrefix, null, null);
            }

            if (clearEvt.HasValue) Notify(clearEvt.Value);
            return 0;
        }

        List<GuestNetworkEvent> events = [];
        lock (_gate)
        {
            var iface = FindInterface(name);
            if (iface == null) return -(int)Errno.ENODEV;
            if (Equals(iface.Ipv4Address, address)) return 0;

            if (iface.Ipv4Address != null)
                events.Add(new GuestNetworkEvent(LinuxConstants.RTM_DELADDR,
                    LinuxConstants.RTMGRP_IPV4_IFADDR, iface.ToSnapshot(), iface.Ipv4Address,
                    iface.Ipv4PrefixLength, null, null));

            iface.Ipv4Address = address;
            _generation++;
            events.Add(new GuestNetworkEvent(LinuxConstants.RTM_NEWADDR,
                LinuxConstants.RTMGRP_IPV4_IFADDR, iface.ToSnapshot(), iface.Ipv4Address,
                iface.Ipv4PrefixLength, null, null));
        }

        foreach (var evt in events) Notify(evt);
        return 0;
    }

    public int SetInterfaceIpv4Address(string name, IPAddress address, byte prefixLength)
    {
        if (address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork || prefixLength > 32)
            return -(int)Errno.EINVAL;

        List<GuestNetworkEvent> events = [];
        lock (_gate)
        {
            var iface = FindInterface(name);
            if (iface == null) return -(int)Errno.ENODEV;
            if (Equals(iface.Ipv4Address, address) && iface.Ipv4PrefixLength == prefixLength) return 0;

            if (iface.Ipv4Address != null)
                events.Add(new GuestNetworkEvent(LinuxConstants.RTM_DELADDR,
                    LinuxConstants.RTMGRP_IPV4_IFADDR, iface.ToSnapshot(), iface.Ipv4Address,
                    iface.Ipv4PrefixLength, null, null));

            iface.Ipv4Address = address;
            iface.Ipv4PrefixLength = prefixLength;
            _generation++;
            events.Add(new GuestNetworkEvent(LinuxConstants.RTM_NEWADDR,
                LinuxConstants.RTMGRP_IPV4_IFADDR, iface.ToSnapshot(), iface.Ipv4Address,
                iface.Ipv4PrefixLength, null, null));
        }

        foreach (var evt in events) Notify(evt);
        return 0;
    }

    /// <summary>
    ///     Removes the interface address when it still matches <paramref name="expected" />,
    ///     emitting RTM_DELADDR. Used by RTM_DELADDR.
    /// </summary>
    public int ClearInterfaceAddress(string name, IPAddress expected)
    {
        ArgumentNullException.ThrowIfNull(expected);

        GuestNetworkEvent evt;
        lock (_gate)
        {
            var iface = FindInterface(name);
            if (iface == null) return -(int)Errno.ENODEV;
            if (iface.Ipv4Address == null || !iface.Ipv4Address.Equals(expected))
                return -(int)Errno.EADDRNOTAVAIL;

            var previous = iface.Ipv4Address;
            var prevPrefix = iface.Ipv4PrefixLength;
            iface.Ipv4Address = null;
            iface.Ipv4PrefixLength = 0;
            _generation++;
            evt = new GuestNetworkEvent(LinuxConstants.RTM_DELADDR,
                LinuxConstants.RTMGRP_IPV4_IFADDR, iface.ToSnapshot(), previous, prevPrefix, null, null);
        }

        Notify(evt);
        return 0;
    }

    public int SetInterfaceNetmask(string name, IPAddress netmask)
    {
        if (!TryNetmaskToPrefix(netmask, out var prefix))
            return -(int)Errno.EINVAL;

        GuestNetworkEvent? evt = null;
        lock (_gate)
        {
            var iface = FindInterface(name);
            if (iface == null) return -(int)Errno.ENODEV;
            if (iface.Ipv4PrefixLength == prefix) return 0;
            iface.Ipv4PrefixLength = prefix;
            _generation++;
            if (iface.Ipv4Address != null)
                evt = new GuestNetworkEvent(LinuxConstants.RTM_NEWADDR,
                    LinuxConstants.RTMGRP_IPV4_IFADDR, iface.ToSnapshot(), iface.Ipv4Address, prefix, null, null);
        }

        if (evt.HasValue) Notify(evt.Value);
        return 0;
    }

    public int SetInterfaceMtu(string name, int mtu)
    {
        GuestNetworkEvent evt;
        lock (_gate)
        {
            var iface = FindInterface(name);
            if (iface == null) return -(int)Errno.ENODEV;
            if (mtu < MinMtu || mtu > MaxMtu)
                return -(int)Errno.EINVAL;
            if (iface.Mtu == mtu) return 0;
            iface.Mtu = mtu;
            _generation++;
            evt = new GuestNetworkEvent(LinuxConstants.RTM_NEWLINK, LinuxConstants.RTMGRP_LINK,
                iface.ToSnapshot(), iface.Ipv4Address, iface.Ipv4PrefixLength, null, null);
        }

        Notify(evt);
        return 0;
    }

    // The route list is authoritative. The raw-IP device has a fixed connected
    // CIDR and an optional default; project exactly the winning IPv4 default
    // on mutation, including deletion and guest netlink updates. No NAT change.
    private int ProjectTunnelDefaultLocked()
    {
        if (SourceNamespace is not { Transport: NetworkNamespaceTransport.Tunnel } ns)
            return 0;
        NetworkRouteEntry? best = null;
        foreach (var route in _routes)
        {
            if (route.Family != LinuxConstants.AF_INET || route.DestinationPrefixLength != 0 ||
                (route.Destination != null && route.Destination.AddressFamily != AddressFamily.InterNetwork))
                continue;
            if (best == null || route.Priority < best.Priority) best = route;
        }
        uint gatewayBe = 0;
        if (best?.Type == LinuxConstants.RTN_UNICAST && best.OutputInterfaceIndex == 2)
        {
            var gateway = best.Gateway ?? DeriveGateway(ns.PrivateIpv4Address, ns.PrefixLength);
            if (gateway == null || gateway.AddressFamily != AddressFamily.InterNetwork)
                return -(int)Errno.EINVAL;
            gatewayBe = Ipv4Cidr.ToBe(gateway);
            if (gatewayBe == 0) return -(int)Errno.EINVAL;
        }
        return ns.SetTunnelDefaultGateway(gatewayBe) == 0 ? 0 : -(int)Errno.EINVAL;
    }

    public int AddRoute(NetworkRouteEntry route, bool exclusive)
    {
        ArgumentNullException.ThrowIfNull(route);
        GuestNetworkEvent evt;
        var mcastGroup = route.Family == LinuxConstants.AF_INET ? LinuxConstants.RTMGRP_IPV4_ROUTE : 0u;
        lock (_gate)
        {
            if (exclusive && _routes.Any(r => r.MatchesKey(route)))
                return -(int)Errno.EEXIST;

            _routes.Add(route.Clone());
            if (route.Family == LinuxConstants.AF_INET && route.DestinationPrefixLength == 0)
            {
                var rc = ProjectTunnelDefaultLocked();
                if (rc != 0)
                {
                    _routes.RemoveAt(_routes.Count - 1);
                    return rc;
                }
            }
            _generation++;
            evt = new GuestNetworkEvent(LinuxConstants.RTM_NEWROUTE,
                mcastGroup, null, null, 0, route.Clone(), null);
        }

        Notify(evt);
        return 0;
    }

    public int DeleteRoute(NetworkRouteEntry route)
    {
        ArgumentNullException.ThrowIfNull(route);
        GuestNetworkEvent evt;
        var mcastGroup = route.Family == LinuxConstants.AF_INET ? LinuxConstants.RTMGRP_IPV4_ROUTE : 0u;
        lock (_gate)
        {
            var index = _routes.FindIndex(r => r.MatchesKey(route));
            if (index < 0) return -(int)Errno.ESRCH;

            var removed = _routes[index];
            _routes.RemoveAt(index);
            if (removed.Family == LinuxConstants.AF_INET && removed.DestinationPrefixLength == 0)
            {
                var rc = ProjectTunnelDefaultLocked();
                if (rc != 0)
                {
                    _routes.Insert(index, removed);
                    return rc;
                }
            }
            _generation++;
            evt = new GuestNetworkEvent(LinuxConstants.RTM_DELROUTE,
                mcastGroup, null, null, 0, removed.Clone(), null);
        }

        Notify(evt);
        return 0;
    }

    public int AddRule(NetworkRuleEntry rule, bool exclusive)
    {
        ArgumentNullException.ThrowIfNull(rule);
        GuestNetworkEvent evt;
        var mcastGroup = rule.Family == LinuxConstants.AF_INET ? LinuxConstants.RTMGRP_IPV4_RULE : 0u;
        lock (_gate)
        {
            if (exclusive && _rules.Any(r => r.MatchesKey(rule)))
                return -(int)Errno.EEXIST;

            _rules.Add(rule.Clone());
            _rules.Sort((a, b) => a.Priority.CompareTo(b.Priority));
            _generation++;
            evt = new GuestNetworkEvent(LinuxConstants.RTM_NEWRULE,
                mcastGroup, null, null, 0, null, rule.Clone());
        }

        Notify(evt);
        return 0;
    }

    public int DeleteRule(NetworkRuleEntry rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        GuestNetworkEvent evt;
        var mcastGroup = rule.Family == LinuxConstants.AF_INET ? LinuxConstants.RTMGRP_IPV4_RULE : 0u;
        lock (_gate)
        {
            var index = _rules.FindIndex(r => r.MatchesDeleteFilter(rule));
            if (index < 0) return -(int)Errno.ENOENT;

            var removed = _rules[index];
            _rules.RemoveAt(index);
            _generation++;
            evt = new GuestNetworkEvent(LinuxConstants.RTM_DELRULE,
                mcastGroup, null, null, 0, null, removed.Clone());
        }

        Notify(evt);
        return 0;
    }

    public IReadOnlyList<NetworkNeighborEntry> GetNeighbors()
    {
        lock (_gate)
        {
            var result = new List<NetworkNeighborEntry>();
            if (SourceMode != NetworkMode.Private) return result;
            foreach (var iface in _interfaces)
            {
                if (iface.IfIndex <= 1 || iface.Ipv4Address == null) continue;
                var gateway = DeriveGateway(iface.Ipv4Address, iface.Ipv4PrefixLength);
                if (gateway == null) continue;
                result.Add(BuildVirtualNeighbor(iface.IfIndex, gateway, iface));
            }

            return result;
        }
    }

    public int ProbeNeighbor(int ifIndex, IPAddress ip)
    {
        ArgumentNullException.ThrowIfNull(ip);
        if (ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            return -(int)Errno.EAFNOSUPPORT;

        GuestNetworkEvent evt;
        lock (_gate)
        {
            var iface = _interfaces.FirstOrDefault(i => i.IfIndex == ifIndex);
            if (iface == null) return -(int)Errno.ENODEV;
            var neighbor = BuildVirtualNeighbor(ifIndex, ip, iface);
            evt = new GuestNetworkEvent(LinuxConstants.RTM_NEWNEIGH,
                LinuxConstants.RTMGRP_NEIGH, null, null, 0, null, null, neighbor);
        }

        Notify(evt);
        return 0;
    }

    private static NetworkNeighborEntry BuildVirtualNeighbor(int ifIndex, IPAddress ip, GuestNetworkInterface iface)
    {
        byte[] mac;
        if (iface.Ipv4Address != null && iface.Ipv4Address.Equals(ip) && iface.MacAddress.Length == 6)
        {
            mac = (byte[])iface.MacAddress.Clone();
        }
        else
        {
            var bytes = ip.GetAddressBytes();
            mac = [0x02, 0x42, bytes[0], bytes[1], bytes[2], bytes[3]];
        }

        return new NetworkNeighborEntry
        {
            Family = LinuxConstants.AF_INET,
            IfIndex = ifIndex,
            Address = ip,
            LinkLayerAddress = mac,
            State = LinuxConstants.NUD_REACHABLE,
            Flags = 0,
            Type = LinuxConstants.RTN_UNICAST
        };
    }

    public static IPAddress PrefixToNetmask(byte prefixLen)
    {
        if (prefixLen == 0) return IPAddress.Any;
        var mask = uint.MaxValue << (32 - prefixLen);
        return new IPAddress(
        [
            (byte)((mask >> 24) & 0xff),
            (byte)((mask >> 16) & 0xff),
            (byte)((mask >> 8) & 0xff),
            (byte)(mask & 0xff)
        ]);
    }

    public static bool TryNetmaskToPrefix(IPAddress netmask, out byte prefixLength)
    {
        prefixLength = 0;
        if (netmask.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) return false;

        var bytes = netmask.GetAddressBytes();
        var seenZero = false;
        for (var i = 0; i < 4; i++)
        for (var bit = 7; bit >= 0; bit--)
        {
            var set = (bytes[i] & (1 << bit)) != 0;
            if (set)
            {
                if (seenZero) return false;
                prefixLength++;
            }
            else
            {
                seenZero = true;
            }
        }

        return true;
    }

    private static IPAddress NetworkAddress(IPAddress address, byte prefixLength)
    {
        var bytes = address.GetAddressBytes();
        var mask = PrefixToNetmask(prefixLength).GetAddressBytes();
        var result = new byte[4];
        for (var i = 0; i < 4; i++) result[i] = (byte)(bytes[i] & mask[i]);
        return new IPAddress(result);
    }

    internal static IPAddress? DeriveGateway(IPAddress address, byte prefixLength)
    {
        if (prefixLength >= 31) return null;

        var network = NetworkAddress(address, prefixLength);
        var bytes = network.GetAddressBytes();
        for (var i = 3; i >= 0; i--)
            if (bytes[i] != 0xff)
            {
                bytes[i]++;
                return new IPAddress(bytes);
            }

        return null;
    }

    private GuestNetworkInterface? FindInterface(string name)
    {
        return _interfaces.FirstOrDefault(i => string.Equals(i.Name, name, StringComparison.Ordinal));
    }

    private void Notify(GuestNetworkEvent evt)
    {
        List<IGuestNetworkListener> targets = [];
        lock (_gate)
        {
            for (var i = _listeners.Count - 1; i >= 0; i--)
            {
                if (_listeners[i].TryGetTarget(out var listener))
                    targets.Add(listener);
                else
                    _listeners.RemoveAt(i);
            }
        }

        // Notify outside the state lock: listeners re-read the state to build their message.
        foreach (var listener in targets) listener.OnGuestNetworkChanged(evt);
    }
}
