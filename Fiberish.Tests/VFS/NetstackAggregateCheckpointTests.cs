using Fiberish.Core.Net;
using Xunit;

namespace Fiberish.Tests.VFS;

public sealed class NetstackAggregateCheckpointTests
{
    [Fact]
    public void ExactNativeInventoryRoundTripsCursorAndRejectsUnknownState()
    {
        using var source = LoopbackNetNamespace.Create(0x0a590002, 24);
        using var listener = source.CreateTcpListener();
        using var udp = source.CreateUdpSocket();
        Assert.True(source.TryReserveTcpPort(5555));
        Assert.Equal(0, listener.TryListen(5555, 4));
        Assert.Equal(0, udp.TryBind(5353));
        Assert.True(source.TryAllocateEphemeralPort(out var hostPort));
        Assert.Equal((ushort)49152, hostPort);
        Assert.False(listener.IsCheckpointFresh());
        Assert.True(listener.IsCheckpointLocallyEmpty());
        var listeners = new[] { listener }; var datagrams = new[] { udp }; var ports = new ushort[] { 5555, hostPort };
        Assert.Equal((ushort)49153, source.CaptureAggregateCheckpoint(listeners, datagrams, ports));
        var missing = Assert.Throws<NotSupportedException>(() => source.CaptureAggregateCheckpoint(listeners, [], ports));
        Assert.Contains("socket coverage", missing.Message);
        Assert.Throws<NotSupportedException>(() => source.CaptureAggregateCheckpoint([listener, listener], datagrams, ports));
        var portsError = Assert.Throws<NotSupportedException>(() => source.CaptureAggregateCheckpoint(listeners, datagrams, [5555]));
        Assert.Contains("port map mismatch", portsError.Message);

        using var target = LoopbackNetNamespace.Create(0x0a590002, 24);
        using var targetListener = target.CreateTcpListener();
        using var targetUdp = target.CreateUdpSocket();
        Assert.True(target.TryReserveTcpPort(5555));
        Assert.Equal(0, targetListener.TryListen(5555, 4));
        Assert.Equal(0, targetUdp.TryBind(5353));
        Assert.True(target.TryReserveTcpPort(hostPort));
        Assert.Throws<InvalidDataException>(() => target.InstallAggregateCheckpointCursor([targetListener], [targetUdp], [5555], 49153));
        Assert.Equal((ushort)49152, target.CaptureAggregateCheckpoint([targetListener], [targetUdp], ports));
        target.InstallAggregateCheckpointCursor([targetListener], [targetUdp], ports, 49153);
        Assert.Equal((ushort)49153, target.CaptureAggregateCheckpoint([targetListener], [targetUdp], ports));
        Assert.Throws<NotSupportedException>(() => target.CaptureAggregateCheckpoint(listeners, datagrams, ports));
        using (var unknown = source.CreateUdpSocket())
            Assert.Throws<NotSupportedException>(() => source.CaptureAggregateCheckpoint(listeners, datagrams, ports));
        Assert.Equal((ushort)49153, source.CaptureAggregateCheckpoint(listeners, datagrams, ports));
        Assert.Equal(0, udp.TrySendTo(0x0a590002, 5353, [42], out var written));
        Assert.Equal(1, written);
        Assert.Throws<NotSupportedException>(() => source.CaptureAggregateCheckpoint(listeners, datagrams, ports));
    }
}
