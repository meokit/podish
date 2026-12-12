using System.Net;

namespace Fiberish.Core.Net;

public sealed class CheckpointIpv4Cidr
{
    public uint Network { get; set; }
    public byte PrefixLength { get; set; }
}

public sealed class CheckpointNetworkEndpoint
{
    public string Address { get; set; } = "";
    public int Port { get; set; }
}

/// <summary>Serializable security policy only. This does not capture native
/// sockets, bridge state, published ports, DNS sessions, or live connections.</summary>
public sealed class PrivateEgressPolicyCheckpoint
{
    public bool Enabled { get; set; }
    public bool RequireInternetGroup { get; set; }
    public bool AllowHostLoopbackEndpoints { get; set; }
    public uint? RequiredSocketMark { get; set; }
    public List<uint> DeniedSocketMarks { get; set; } = [];
    public List<CheckpointIpv4Cidr> AllowedCidrs { get; set; } = [];
    public List<CheckpointIpv4Cidr> BlockedCidrs { get; set; } = [];
    public CheckpointNetworkEndpoint? GatewayDnsForwarder { get; set; }
    public CheckpointNetworkEndpoint? GatewayDnsHostEndpoint { get; set; }

    /// <summary>Caller must quiesce policy mutation. Arbitrary executable
    /// endpoint resolvers cannot be serialized and are rejected.</summary>
    public static PrivateEgressPolicyCheckpoint Capture(PrivateEgressPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (policy.EndpointResolver != null) throw new NotSupportedException("Custom private egress resolver is not checkpointable.");
        if (policy.DeniedSocketMarks.Count > 65536 || policy.AllowedCidrs.Count > 65536 || policy.BlockedCidrs.Count > 65536)
            throw new NotSupportedException("Private egress policy exceeds checkpoint limits.");
        return new PrivateEgressPolicyCheckpoint {
            Enabled = policy.Enabled, RequireInternetGroup = policy.RequireInternetGroup,
            AllowHostLoopbackEndpoints = policy.AllowHostLoopbackEndpoints, RequiredSocketMark = policy.RequiredSocketMark,
            DeniedSocketMarks = policy.DeniedSocketMarks.Order().ToList(),
            AllowedCidrs = policy.AllowedCidrs.Select(c => new CheckpointIpv4Cidr { Network = c.NetworkBe, PrefixLength = c.PrefixLength }).ToList(),
            BlockedCidrs = policy.BlockedCidrs.Select(c => new CheckpointIpv4Cidr { Network = c.NetworkBe, PrefixLength = c.PrefixLength }).ToList(),
            GatewayDnsForwarder = CaptureEndpoint(policy.GatewayDnsForwarder), GatewayDnsHostEndpoint = CaptureEndpoint(policy.GatewayDnsHostEndpoint)
        };
    }

    /// <summary>Builds an unpublished policy. The caller must separately
    /// validate namespace identity, endpoints, external environment and all
    /// transports before installing it or allowing guest execution.</summary>
    public PrivateEgressPolicy Restore()
    {
        if (DeniedSocketMarks == null || AllowedCidrs == null || BlockedCidrs == null ||
            DeniedSocketMarks.Count > 65536 || AllowedCidrs.Count > 65536 || BlockedCidrs.Count > 65536 ||
            DeniedSocketMarks.Distinct().Count() != DeniedSocketMarks.Count ||
            AllowedCidrs.Any(c => c == null || c.PrefixLength > 32) || BlockedCidrs.Any(c => c == null || c.PrefixLength > 32))
            throw new InvalidDataException("Invalid private egress policy checkpoint.");
        var guestDns = RestoreEndpoint(GatewayDnsForwarder);
        var hostDns = RestoreEndpoint(GatewayDnsHostEndpoint);
        var result = new PrivateEgressPolicy { Enabled = Enabled, RequireInternetGroup = RequireInternetGroup,
            AllowHostLoopbackEndpoints = AllowHostLoopbackEndpoints, RequiredSocketMark = RequiredSocketMark,
            GatewayDnsForwarder = guestDns, GatewayDnsHostEndpoint = hostDns };
        result.AllowedCidrs.Clear(); result.BlockedCidrs.Clear();
        foreach (var c in AllowedCidrs) result.AllowedCidrs.Add(new Ipv4Cidr(c.Network, c.PrefixLength));
        foreach (var c in BlockedCidrs) result.BlockedCidrs.Add(new Ipv4Cidr(c.Network, c.PrefixLength));
        foreach (var mark in DeniedSocketMarks) result.DeniedSocketMarks.Add(mark);
        return result;
    }

    private static CheckpointNetworkEndpoint? CaptureEndpoint(IPEndPoint? endpoint) => endpoint == null ? null :
        new CheckpointNetworkEndpoint { Address = endpoint.Address.ToString(), Port = endpoint.Port };

    private static IPEndPoint? RestoreEndpoint(CheckpointNetworkEndpoint? endpoint)
    {
        if (endpoint == null) return null;
        if (endpoint.Address == null || endpoint.Address.Length > 128 || !IPAddress.TryParse(endpoint.Address, out var address) ||
            endpoint.Port is < 0 or > 65535)
            throw new InvalidDataException("Invalid private egress policy endpoint.");
        return new IPEndPoint(address, endpoint.Port);
    }
}
