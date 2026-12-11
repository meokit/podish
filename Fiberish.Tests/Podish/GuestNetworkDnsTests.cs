using System.Net;
using Fiberish.Core.Net;
using Xunit;

namespace Fiberish.Tests.Podish;

public sealed class GuestNetworkDnsTests
{
    [Fact]
    public void DnsServersAreAValidatedSharedView()
    {
        var state = new GuestNetworkState(NetworkMode.Private, null);
        Assert.Empty(state.DnsServers);
        state.SetDnsServers(["100.100.100.100", "100.100.100.100", "8.8.8.8"]);
        Assert.Equal(["100.100.100.100", "8.8.8.8"], state.DnsServers);
        Assert.Throws<ArgumentException>(() => state.SetDnsServers(["example.com"]));
        Assert.Throws<ArgumentException>(() =>
            state.SetDnsServers(["1.1.1.1", "1.0.0.1", "8.8.8.8", "9.9.9.9"]));
        // A rejected update leaves the previous configuration intact.
        Assert.Equal(["100.100.100.100", "8.8.8.8"], state.DnsServers);
        Assert.Equal(IPAddress.Parse("100.100.100.100").ToString(), state.DnsServers[0]);
    }
}
