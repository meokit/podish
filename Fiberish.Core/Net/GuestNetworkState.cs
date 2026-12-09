using System.Net;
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

/// <summary>One IPv4 route in a guest routing table.</summary>
public sealed class NetworkRouteEntry
{
    public int Table { get; init; } = LinuxConstants.RT_TABLE_MAIN;

    /// <summary>Null means the default route (0.0.0.0/0).</summary>
    public IPAddress? Destination { get; init; }

    public byte DestinationPrefixLength { get; init; }
    public IPAddress? Gateway { get; init; }
    public int OutputInterfaceIndex { get; init; }
    public int Priority { get; init; }
    public byte Scope { get; init; } = LinuxConstants.RT_SCOPE_UNIVERSE;
    public byte Type { get; init; } = LinuxConstants.RTN_UNICAST;
    public byte Protocol { get; init; } = LinuxConstants.RTPROT_KERNEL;
    public uint Flags { get; init; }

    public byte Family => LinuxConstants.AF_INET;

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
            Flags = Flags
        };
    }

    /// <summary>
    ///     Identity used by RTM_DELROUTE: the attributes a caller normally echoes back from a
    ///     dump. Linux matches on destination/table/metric/oif rather than the full attribute set.
    /// </summary>
    internal bool MatchesKey(NetworkRouteEntry other)
    {
        return Table == other.Table &&
               DestinationPrefixLength == other.DestinationPrefixLength &&
               OutputInterfaceIndex == other.OutputInterfaceIndex &&
               Priority == other.Priority &&
               AddressEquals(Destination, other.Destination) &&
               AddressEquals(Gateway, other.Gateway);
    }

    private static bool AddressEquals(IPAddress? left, IPAddress? right)
    {
        if (left == null || right == null) return left == null && right == null;
        return left.Equals(right);
    }
}

/// <summary>One IPv4 routing rule (fib_rule) entry.</summary>
public sealed class NetworkRuleEntry
{
    public int Priority { get; init; }
    public int Table { get; init; } = LinuxConstants.RT_TABLE_MAIN;
    public uint FwMark { get; init; }
    public uint FwMask { get; init; }
    public int Action { get; init; } = LinuxConstants.FR_ACT_TO_TBL;

    public byte Family => LinuxConstants.AF_INET;

    public NetworkRuleEntry Clone()
    {
        return new NetworkRuleEntry
        {
            Priority = Priority,
            Table = Table,
            FwMark = FwMark,
            FwMask = FwMask,
            Action = Action
        };
    }

    internal bool MatchesKey(NetworkRuleEntry other)
    {
        return Priority == other.Priority &&
               Table == other.Table &&
               FwMark == other.FwMark &&
               FwMask == other.FwMask &&
               Action == other.Action;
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
    NetworkRuleEntry? Rule);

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
public sealed class GuestNetworkState
{
    public const int MinMtu = 68;
    public const int MaxMtu = 65536;

    private readonly Lock _gate = new();
    private readonly List<GuestNetworkInterface> _interfaces = [];
    private readonly List<WeakReference<IGuestNetworkListener>> _listeners = [];
    private readonly List<NetworkRouteEntry> _routes = [];
    private readonly List<NetworkRuleEntry> _rules = [];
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
                Mtu = 1500,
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

            var gateway = DeriveGateway(ip, prefix);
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
            iface.Ipv4Address = null;
            _generation++;
            evt = new GuestNetworkEvent(LinuxConstants.RTM_DELADDR,
                LinuxConstants.RTMGRP_IPV4_IFADDR, iface.ToSnapshot(), previous, iface.Ipv4PrefixLength, null, null);
        }

        Notify(evt);
        return 0;
    }

    public int SetInterfaceNetmask(string name, IPAddress netmask)
    {
        if (!TryNetmaskToPrefix(netmask, out var prefix))
            return -(int)Errno.EINVAL;

        GuestNetworkEvent evt;
        lock (_gate)
        {
            var iface = FindInterface(name);
            if (iface == null) return -(int)Errno.ENODEV;
            if (iface.Ipv4PrefixLength == prefix) return 0;
            iface.Ipv4PrefixLength = prefix;
            _generation++;
            evt = new GuestNetworkEvent(LinuxConstants.RTM_NEWADDR,
                LinuxConstants.RTMGRP_IPV4_IFADDR, iface.ToSnapshot(), iface.Ipv4Address, prefix, null, null);
        }

        Notify(evt);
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

    public int AddRoute(NetworkRouteEntry route, bool exclusive)
    {
        ArgumentNullException.ThrowIfNull(route);
        GuestNetworkEvent evt;
        lock (_gate)
        {
            if (exclusive && _routes.Any(r => r.MatchesKey(route)))
                return -(int)Errno.EEXIST;

            _routes.Add(route.Clone());
            _generation++;
            evt = new GuestNetworkEvent(LinuxConstants.RTM_NEWROUTE,
                LinuxConstants.RTMGRP_IPV4_ROUTE, null, null, 0, route.Clone(), null);
        }

        Notify(evt);
        return 0;
    }

    public int DeleteRoute(NetworkRouteEntry route)
    {
        ArgumentNullException.ThrowIfNull(route);
        GuestNetworkEvent evt;
        lock (_gate)
        {
            var index = _routes.FindIndex(r => r.MatchesKey(route));
            if (index < 0) return -(int)Errno.ESRCH;

            var removed = _routes[index];
            _routes.RemoveAt(index);
            _generation++;
            evt = new GuestNetworkEvent(LinuxConstants.RTM_DELROUTE,
                LinuxConstants.RTMGRP_IPV4_ROUTE, null, null, 0, removed.Clone(), null);
        }

        Notify(evt);
        return 0;
    }

    public int AddRule(NetworkRuleEntry rule, bool exclusive)
    {
        ArgumentNullException.ThrowIfNull(rule);
        GuestNetworkEvent evt;
        lock (_gate)
        {
            if (exclusive && _rules.Any(r => r.MatchesKey(rule)))
                return -(int)Errno.EEXIST;

            _rules.Add(rule.Clone());
            _rules.Sort((a, b) => a.Priority.CompareTo(b.Priority));
            _generation++;
            evt = new GuestNetworkEvent(LinuxConstants.RTM_NEWRULE,
                LinuxConstants.RTMGRP_IPV4_RULE, null, null, 0, null, rule.Clone());
        }

        Notify(evt);
        return 0;
    }

    public int DeleteRule(NetworkRuleEntry rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        GuestNetworkEvent evt;
        lock (_gate)
        {
            var index = _rules.FindIndex(r => r.MatchesKey(rule));
            if (index < 0) return -(int)Errno.ESRCH;

            var removed = _rules[index];
            _rules.RemoveAt(index);
            _generation++;
            evt = new GuestNetworkEvent(LinuxConstants.RTM_DELRULE,
                LinuxConstants.RTMGRP_IPV4_RULE, null, null, 0, null, removed.Clone());
        }

        Notify(evt);
        return 0;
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

    private static IPAddress? DeriveGateway(IPAddress address, byte prefixLength)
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
