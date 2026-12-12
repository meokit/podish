using System.Net;
using System.Text.Json;
using Fiberish.Core.Net;
using Fiberish.Native;
using Xunit;

namespace Fiberish.Tests.Net;

public sealed class GuestNetworkCheckpointTests
{
    [Fact]
    public void RoundTripsAndroidPrivateControlPlaneWithoutNotifications()
    {
        using var source = LoopbackNetNamespace.Create(0x0A580002, 24);
        using var target = LoopbackNetNamespace.Create(0x0A580002, 24);
        var original = new GuestNetworkState(NetworkMode.Private, source);
        Assert.Equal(0, original.SetInterfaceFlags("eth0", LinuxConstants.IFF_UP));
        Assert.Equal(0, original.SetInterfaceMtu("eth0", 1400));
        Assert.Equal(0, original.SetInterfaceIpv4Address("eth0", IPAddress.Parse("10.88.0.3"), 24));
        Assert.Equal(0, original.AddRoute(new NetworkRouteEntry { Family = LinuxConstants.AF_INET, Table = 100,
            Destination = IPAddress.Parse("192.0.2.0"), DestinationPrefixLength = 24, OutputInterfaceIndex = 2, Priority = 10 }, false));
        Assert.Equal(0, original.AddRule(new NetworkRuleEntry { Priority = 100, Table = 100, FwMark = 42, FwMask = 255 }, false));
        original.SetDnsServers(["8.8.8.8", "2001:4860:4860::8888"]);
        var saved = original.CaptureCheckpoint();
        var serialized = JsonSerializer.Serialize(saved);
        var restored = GuestNetworkState.RestoreCheckpoint(target, JsonSerializer.Deserialize<GuestNetworkCheckpoint>(serialized)!);
        Assert.Equal(serialized, JsonSerializer.Serialize(restored.CaptureCheckpoint()));
        Assert.Same(target, restored.SourceNamespace);
        Assert.Equal(original.Generation, restored.Generation);
        Assert.Equal("10.88.0.3", restored.TryGetInterface("eth0")!.Ipv4Address!.ToString());
        Assert.Equal(100, restored.LookupIpv4Route(IPAddress.Parse("192.0.2.1"))!.Table);
    }

    [Fact]
    public void RejectsWrongNamespaceMalformedAndOccupiedTarget()
    {
        using var source = LoopbackNetNamespace.Create(0x0A580002, 24);
        using var target = LoopbackNetNamespace.Create(0x0A580002, 24);
        using var wrong = LoopbackNetNamespace.Create(0x0A590002, 24);
        var state = new GuestNetworkState(NetworkMode.Private, source).CaptureCheckpoint();
        Assert.Throws<InvalidDataException>(() => GuestNetworkState.RestoreCheckpoint(wrong, state));
        state.Interfaces[1].MacAddress[0] ^= 1;
        Assert.Throws<InvalidDataException>(() => GuestNetworkState.RestoreCheckpoint(target, state));
        state = new GuestNetworkState(NetworkMode.Private, source).CaptureCheckpoint();
        state.Routes[0].Destination = "bad";
        Assert.Throws<InvalidDataException>(() => GuestNetworkState.RestoreCheckpoint(target, state));
        state = new GuestNetworkState(NetworkMode.Private, source).CaptureCheckpoint();
        using var busy = target.CreateUdpSocket();
        Assert.Throws<InvalidDataException>(() => GuestNetworkState.RestoreCheckpoint(target, state));
    }
}
