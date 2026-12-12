using System.Net;
using Fiberish.Core.Net;
using Xunit;

namespace Fiberish.Tests.VFS;

public sealed class PrivateEgressPolicyCheckpointTests
{
    [Fact]
    public void RoundTripPreservesRestrictionsAndDnsForwarding()
    {
        var policy = PrivateEgressPolicy.CreateDefault();
        policy.AllowedCidrs.Add(Ipv4Cidr.Parse("10.88.0.0/24"));
        policy.AllowedCidrs.Add(Ipv4Cidr.Parse("8.8.8.0/24"));
        policy.BlockedCidrs.Add(Ipv4Cidr.Parse("192.0.2.0/24"));
        policy.RequiredSocketMark = 7; policy.DeniedSocketMarks.Add(42);
        policy.AllowHostLoopbackEndpoints = true;
        policy.GatewayDnsForwarder = new IPEndPoint(IPAddress.Parse("10.88.0.1"), 53);
        policy.GatewayDnsHostEndpoint = new IPEndPoint(IPAddress.Loopback, 5353);
        var snapshot = PrivateEgressPolicyCheckpoint.Capture(policy);
        snapshot = System.Text.Json.JsonSerializer.Deserialize<PrivateEgressPolicyCheckpoint>(System.Text.Json.JsonSerializer.Serialize(snapshot))!;
        var restored = snapshot.Restore();
        foreach (var (address, port, mark) in new[] { ("10.88.0.1", 53, 7u), ("8.8.8.8", 443, 7u),
                     ("127.0.0.1", 80, 7u), ("8.8.8.8", 443, 42u), ("1.1.1.1", 443, 7u) })
        {
            var ip = IPAddress.Parse(address);
            var expected = policy.Evaluate(ip, port, mark, null, out var originalEndpoint);
            var actual = restored.Evaluate(ip, port, mark, null, out var restoredEndpoint);
            Assert.Equal(expected, actual); Assert.Equal(originalEndpoint, restoredEndpoint);
        }
        Assert.Equal(policy.BlockedCidrs, restored.BlockedCidrs);
        Assert.Equal(policy.AllowedCidrs, restored.AllowedCidrs);
        Assert.Equal(policy.DeniedSocketMarks, restored.DeniedSocketMarks);
        Assert.Equal(policy.GatewayDnsHostEndpoint, restored.GatewayDnsHostEndpoint);
        policy.Enabled = false; policy.RequireInternetGroup = true;
        var disabled = PrivateEgressPolicyCheckpoint.Capture(policy).Restore();
        Assert.False(disabled.Enabled); Assert.True(disabled.RequireInternetGroup);
    }

    [Fact]
    public void UnsupportedResolverAndMalformedPolicyFailClosed()
    {
        var policy = PrivateEgressPolicy.CreateDefault();
        policy.EndpointResolver = (_, _) => new IPEndPoint(IPAddress.Loopback, 1);
        Assert.Throws<NotSupportedException>(() => PrivateEgressPolicyCheckpoint.Capture(policy));
        var snapshot = PrivateEgressPolicyCheckpoint.Capture(PrivateEgressPolicy.CreateDefault());
        snapshot.BlockedCidrs[0].PrefixLength = 33;
        Assert.Throws<InvalidDataException>(() => snapshot.Restore());
        snapshot.BlockedCidrs[0].PrefixLength = 8;
        snapshot.DeniedSocketMarks = [1, 1];
        Assert.Throws<InvalidDataException>(() => snapshot.Restore());
        snapshot.DeniedSocketMarks = [];
        snapshot.GatewayDnsHostEndpoint = new CheckpointNetworkEndpoint { Address = "invalid host", Port = 53 };
        Assert.Throws<InvalidDataException>(() => snapshot.Restore());
    }
}
