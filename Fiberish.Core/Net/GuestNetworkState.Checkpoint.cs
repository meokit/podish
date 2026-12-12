using System.Net;
using System.Net.Sockets;
using Fiberish.Native;

namespace Fiberish.Core.Net;

/// <summary>Managed control-plane state only; excludes native transport and network sysctls.</summary>
public sealed class GuestNetworkCheckpoint
{
    public uint NamespaceIpv4 { get; set; }
    public byte NamespacePrefixLength { get; set; }
    public ushort NamespaceMtu { get; set; }
    public uint Generation { get; set; }
    public List<GuestNetworkCheckpointInterface> Interfaces { get; set; } = [];
    public List<GuestNetworkCheckpointRoute> Routes { get; set; } = [];
    public List<NetworkRuleEntry> Rules { get; set; } = [];
    public List<string> DnsServers { get; set; } = [];
}

public sealed class GuestNetworkCheckpointInterface
{
    public string Name { get; set; } = "";
    public int IfIndex { get; set; }
    public ushort HardwareType { get; set; }
    public uint Flags { get; set; }
    public int Mtu { get; set; }
    public int TxQueueLen { get; set; }
    public byte[] MacAddress { get; set; } = [];
    public string? Ipv4Address { get; set; }
    public byte Ipv4PrefixLength { get; set; }
}

public sealed class GuestNetworkCheckpointRoute
{
    public int Table { get; set; }
    public string? Destination { get; set; }
    public byte DestinationPrefixLength { get; set; }
    public string? Gateway { get; set; }
    public int OutputInterfaceIndex { get; set; }
    public int Priority { get; set; }
    public byte Scope { get; set; }
    public byte Type { get; set; }
    public byte Protocol { get; set; }
    public uint Flags { get; set; }
    public byte Family { get; set; }
}

public sealed partial class GuestNetworkState
{
    /// <summary>Caller must quiesce namespace/control-plane mutations and socket operations.</summary>
    public GuestNetworkCheckpoint CaptureCheckpoint()
    {
        if (SourceMode != NetworkMode.Private || SourceNamespace is not { Transport: NetworkNamespaceTransport.Nat } ns || ns.Handle == 0)
            throw new NotSupportedException("Only a live private NAT control plane is checkpointable.");
        lock (_gate)
        {
            return new GuestNetworkCheckpoint
            {
                NamespaceIpv4 = ns.Ipv4AddressBe, NamespacePrefixLength = ns.PrefixLength, NamespaceMtu = ns.Mtu,
                Generation = _generation,
                Interfaces = _interfaces.Select(i => new GuestNetworkCheckpointInterface { Name = i.Name, IfIndex = i.IfIndex,
                    HardwareType = i.HardwareType, Flags = i.Flags, Mtu = i.Mtu, TxQueueLen = i.TxQueueLen,
                    MacAddress = (byte[])i.MacAddress.Clone(), Ipv4Address = i.Ipv4Address?.ToString(), Ipv4PrefixLength = i.Ipv4PrefixLength }).ToList(),
                Routes = _routes.Select(r => new GuestNetworkCheckpointRoute { Table = r.Table, Destination = r.Destination?.ToString(),
                    DestinationPrefixLength = r.DestinationPrefixLength, Gateway = r.Gateway?.ToString(), OutputInterfaceIndex = r.OutputInterfaceIndex,
                    Priority = r.Priority, Scope = r.Scope, Type = r.Type, Protocol = r.Protocol, Flags = r.Flags, Family = r.Family }).ToList(),
                Rules = _rules.Select(r => r.Clone()).ToList(), DnsServers = [.. _dnsServers]
            };
        }
    }

    /// <summary>Constructs an unpublished state without notifications, host connections or native mutations.
    /// The caller must own the destination namespace exclusively and publish only after the entire restore succeeds.</summary>
    public static GuestNetworkState RestoreCheckpoint(LoopbackNetNamespace ns, GuestNetworkCheckpoint state)
    {
        ArgumentNullException.ThrowIfNull(ns);
        ArgumentNullException.ThrowIfNull(state);
        if (ns.Handle == 0 || ns.Transport != NetworkNamespaceTransport.Nat ||
            state.NamespaceIpv4 != ns.Ipv4AddressBe || state.NamespacePrefixLength != ns.PrefixLength || state.NamespaceMtu != ns.Mtu ||
            !ns.IsCheckpointFreshEmpty() || state.Interfaces == null || state.Routes == null || state.Rules == null || state.DnsServers == null ||
            state.Interfaces.Count != 2 || state.Routes.Count > 65536 || state.Rules.Count > 65536 || state.DnsServers.Count > 3)
            throw new InvalidDataException("Invalid private network checkpoint or destination namespace.");
        var restored = new GuestNetworkState(NetworkMode.Private, ns);
        var interfaces = new List<GuestNetworkInterface>();
        for (var i = 0; i < state.Interfaces.Count; i++)
        {
            var item = state.Interfaces[i]; var expected = restored._interfaces[i];
            if (item == null || item.Name != expected.Name || item.IfIndex != expected.IfIndex || item.HardwareType != expected.HardwareType ||
                item.MacAddress == null || !item.MacAddress.SequenceEqual(expected.MacAddress) || item.Mtu < MinMtu || item.Mtu > MaxMtu ||
                item.TxQueueLen != expected.TxQueueLen || item.Ipv4PrefixLength > 32 ||
                !TryParseAddress(item.Ipv4Address, AddressFamily.InterNetwork, out var address))
                throw new InvalidDataException("Invalid network interface state or identity.");
            interfaces.Add(new GuestNetworkInterface { Name = item.Name, IfIndex = item.IfIndex, HardwareType = item.HardwareType,
                Flags = item.Flags, Mtu = item.Mtu, TxQueueLen = item.TxQueueLen, MacAddress = (byte[])item.MacAddress.Clone(),
                Ipv4Address = address, Ipv4PrefixLength = item.Ipv4PrefixLength });
        }
        var routes = new List<NetworkRouteEntry>();
        foreach (var item in state.Routes)
        {
            if (item == null || item.Family is not (LinuxConstants.AF_INET or LinuxConstants.AF_INET6))
                throw new InvalidDataException("Invalid route family.");
            var family = item.Family == LinuxConstants.AF_INET ? AddressFamily.InterNetwork : AddressFamily.InterNetworkV6;
            if (item.DestinationPrefixLength > (family == AddressFamily.InterNetwork ? 32 : 128) ||
                !TryParseAddress(item.Destination, family, out var dest) || !TryParseAddress(item.Gateway, family, out var gateway))
                throw new InvalidDataException("Invalid route address.");
            routes.Add(new NetworkRouteEntry { Table = item.Table, Destination = dest, DestinationPrefixLength = item.DestinationPrefixLength,
                Gateway = gateway, OutputInterfaceIndex = item.OutputInterfaceIndex, Priority = item.Priority, Scope = item.Scope,
                Type = item.Type, Protocol = item.Protocol, Flags = item.Flags, Family = item.Family });
        }
        var rules = new List<NetworkRuleEntry>();
        foreach (var rule in state.Rules)
        {
            if (rule == null || rule.Family is not (LinuxConstants.AF_INET or LinuxConstants.AF_INET6) ||
                (rules.Count != 0 && rules[^1].Priority > rule.Priority))
                throw new InvalidDataException("Invalid network rule order or family.");
            rules.Add(rule.Clone());
        }
        var dns = new List<string>();
        foreach (var text in state.DnsServers)
        {
            if (text == null || !IPAddress.TryParse(text, out var address) || address.ToString() != text || dns.Contains(text, StringComparer.Ordinal))
                throw new InvalidDataException("Invalid network DNS state.");
            dns.Add(text);
        }
        restored._interfaces.Clear(); restored._interfaces.AddRange(interfaces);
        restored._routes.Clear(); restored._routes.AddRange(routes);
        restored._rules.Clear(); restored._rules.AddRange(rules);
        restored._dnsServers.AddRange(dns); restored._generation = state.Generation;
        return restored;
    }

    private static bool TryParseAddress(string? value, AddressFamily family, out IPAddress? result)
    {
        result = null;
        if (value == null) return true;
        return value.Length <= 64 && IPAddress.TryParse(value, out result) && result.AddressFamily == family && result.ToString() == value;
    }
}
