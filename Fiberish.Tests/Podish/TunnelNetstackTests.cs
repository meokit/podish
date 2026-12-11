using System.Buffers.Binary;
using System.Collections;
using System.Net;
using System.Reflection;
using Fiberish.Core.Native;
using Fiberish.Core.Net;
using Fiberish.Native;
using Fiberish.Syscalls;
using Fiberish.Tests.Syscalls;
using Fiberish.VFS;
using Xunit;
using Xunit.Abstractions;

namespace Fiberish.Tests.Podish;

public sealed class TunnelNetstackTests
{
    private const uint LocalIp = 0x64400002;
    private const uint RemoteIp = 0x64400001;
    private const ushort Mtu = 1280;
    private const ushort EchoIdentifier = 0x1234;
    private const ushort EchoSequence = 7;
    private static readonly IPAddress ExternalIp = IPAddress.Parse("1.1.1.1");
    private readonly ITestOutputHelper _output;

    public TunnelNetstackTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public unsafe void Tunnel_EchoRequestReturnsCompleteIpv4ReplyThroughNativeAbi()
    {
        var handle = NetstackNative.CreateTunnel(LocalIp, 24, Mtu);
        Assert.NotEqual(0UL, handle);
        try
        {
            Assert.Equal(0, NetstackNative.GetIpv4(handle, out var ip, out var prefix));
            Assert.Equal(LocalIp, ip);
            Assert.Equal((byte)24, prefix);

            byte[] payload = [0x41, 0x42, 0x43, 0x44, 0x45];
            var packet = CreateEchoRequest(payload);
            var buffer = new byte[Mtu];
            fixed (byte* input = packet)
            fixed (byte* output = buffer)
            {
                Assert.Equal(0, NetstackNative.TunnelRx(handle, input, (nuint)packet.Length));
                Assert.Equal(0, NetstackNative.Poll(handle, 1, out _));

                // A short destination reports the required length but must not
                // consume the queued packet.
                Assert.Equal(-7, NetstackNative.TunnelTx(handle, output, 8, out var required));
                Assert.Equal((nuint)packet.Length, required);
                Assert.Equal(1, NetstackNative.TunnelTx(handle, output, (nuint)buffer.Length, out var length));
                Assert.Equal(required, length);

                var reply = buffer.AsSpan(0, checked((int)length));
                Assert.Equal(0x45, reply[0]);
                Assert.Equal((ushort)reply.Length, BinaryPrimitives.ReadUInt16BigEndian(reply[2..]));
                Assert.Equal(1, reply[9]); // ICMPv4
                Assert.Equal(LocalIp, BinaryPrimitives.ReadUInt32BigEndian(reply[12..]));
                Assert.Equal(RemoteIp, BinaryPrimitives.ReadUInt32BigEndian(reply[16..]));
                Assert.Equal((ushort)0, Checksum(reply[..20]));
                Assert.Equal(0, reply[20]); // Echo reply
                Assert.Equal(0, reply[21]); // Code
                Assert.Equal(EchoIdentifier, BinaryPrimitives.ReadUInt16BigEndian(reply[24..]));
                Assert.Equal(EchoSequence, BinaryPrimitives.ReadUInt16BigEndian(reply[26..]));
                Assert.Equal(payload, reply[28..].ToArray());
                Assert.Equal((ushort)0, Checksum(reply[20..]));

                Assert.Equal(0, NetstackNative.TunnelTx(handle, output, (nuint)buffer.Length, out length));
                Assert.Equal((nuint)0, length);
            }
        }
        finally
        {
            Assert.Equal(0, NetstackNative.Destroy(handle));
        }
    }

    [Fact]
    public unsafe void Tunnel_InvalidArgumentsReturnErrorsThroughNativeAbi()
    {
        Assert.Equal(0UL, NetstackNative.CreateTunnel(LocalIp, 33, Mtu));
        var handle = NetstackNative.CreateTunnel(LocalIp, 24, Mtu);
        Assert.NotEqual(0UL, handle);
        try
        {
            var packet = new byte[Mtu + 1];
            fixed (byte* buffer = packet)
            {
                Assert.Equal(-1, NetstackNative.TunnelRx(handle, null, 20));
                Assert.Equal(-7, NetstackNative.TunnelRx(handle, buffer, (nuint)packet.Length));
                Assert.Equal(-2, NetstackNative.TunnelRx(0, buffer, 20));
                Assert.Equal(-1, NetstackNative.TunnelTx(handle, null, 20, out _));
                Assert.Equal(-2, NetstackNative.TunnelTx(0, buffer, (nuint)packet.Length, out _));
                Assert.Equal(0, NetstackNative.TunnelTx(handle, buffer, (nuint)packet.Length, out var length));
                Assert.Equal((nuint)0, length);
            }
        }
        finally
        {
            Assert.Equal(0, NetstackNative.Destroy(handle));
        }
    }

    [Fact]
    public async Task Tunnel_ExternalTcpConnectEmitsSynWithoutHostSocket()
    {
        using var env = NewTunnelEnv(out var ns);
        Assert.Equal(NetworkNamespaceTransport.Tunnel, ns.Transport);
        Assert.Equal((ushort)1280, ns.Mtu);
        InstallDefaultRoute(env);
        var (file, inode) = CreateSocket(env, LinuxConstants.SOCK_STREAM | LinuxConstants.SOCK_NONBLOCK);
        var destination = new IPEndPoint(ExternalIp, 80);
        Assert.Equal(-(int)Errno.EINPROGRESS, await inode.ConnectAsync(file, env.Task, destination));
        Assert.Equal(destination, inode.GetPeerName(file, env.Task).EndPoint);
        var local = Assert.IsType<IPEndPoint>(inode.GetSockName(file, env.Task).EndPoint);
        Assert.Equal(ns.PrivateIpv4Address, local.Address);
        AssertNoHostSockets(inode);

        var packet = TakePacket(ns);
        var tcp = AssertIpv4Packet(packet, 6, ExternalIp);
        Assert.Equal((ushort)local.Port, BinaryPrimitives.ReadUInt16BigEndian(tcp));
        Assert.Equal((ushort)80, BinaryPrimitives.ReadUInt16BigEndian(tcp.AsSpan(2)));
        Assert.Equal(0x02, tcp[13] & 0x12); // SYN, not ACK.
        _output.WriteLine($"tunnel_tx: IPv4 TCP SYN {local} -> {destination}, {packet.Length} bytes, flags=0x{tcp[13]:x2}");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Tunnel_NonblockingConnectRefusedByPeerReportsSocketErrorOnce(bool pollFirst)
    {
        using var env = NewTunnelEnv(out var ns);
        InstallDefaultRoute(env);
        // A second, wholly local namespace with no listener naturally rejects
        // the connection. No host socket or external network is involved.
        using var peer = LoopbackNetNamespace.CreateTunnel(RemoteIp, 24, Mtu);
        var (file, inode) = CreateSocket(env, LinuxConstants.SOCK_STREAM | LinuxConstants.SOCK_NONBLOCK);
        var destination = new IPEndPoint(IPAddress.Parse("100.64.0.1"), 443);
        Assert.Equal(-(int)Errno.EINPROGRESS, await inode.ConnectAsync(file, env.Task, destination));
        Assert.Equal(0, ReadSocketError(inode, file, env));
        Assert.Equal(0, inode.Poll(file, PollEvents.POLLOUT) & PollEvents.POLLOUT);

        Assert.Equal(0, Inject(peer, TakePacket(ns)));
        peer.Poll(Environment.TickCount64);
        Assert.Equal(0, Inject(ns, TakePacket(peer)));

        // Readiness must not look like a successful connection to a caller
        // that polls and then reads SOL_SOCKET/SO_ERROR (e.g. Chromium).
        if (pollFirst)
        {
            var ready = inode.Poll(file, PollEvents.POLLOUT);
            Assert.NotEqual(0, ready & PollEvents.POLLERR);
        }
        Assert.Equal((int)Errno.ECONNREFUSED, ReadSocketError(inode, file, env));
        Assert.Equal(0, ReadSocketError(inode, file, env));
        AssertNoHostSockets(inode);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Tunnel_FirstIoAfterRefusedConnectConsumesError(bool send)
    {
        using var env = NewTunnelEnv(out var ns);
        InstallDefaultRoute(env);
        using var peer = LoopbackNetNamespace.CreateTunnel(RemoteIp, 24, Mtu);
        var (file, inode) = CreateSocket(env, LinuxConstants.SOCK_STREAM | LinuxConstants.SOCK_NONBLOCK);
        Assert.Equal(-(int)Errno.EINPROGRESS,
            await inode.ConnectAsync(file, env.Task, new IPEndPoint(IPAddress.Parse("100.64.0.1"), 443)));
        Assert.Equal(0, Inject(peer, TakePacket(ns)));
        peer.Poll(Environment.TickCount64);
        Assert.Equal(0, Inject(ns, TakePacket(peer)));

        var rc = send
            ? await inode.SendAsync(file, env.Task, new byte[1], LinuxConstants.MSG_DONTWAIT)
            : await inode.RecvAsync(file, env.Task, new byte[1], LinuxConstants.MSG_DONTWAIT);
        Assert.Equal(-(int)Errno.ECONNREFUSED, rc);
        Assert.Equal(0, ReadSocketError(inode, file, env));
        AssertNoHostSockets(inode);
    }

    [Fact]
    public async Task Tunnel_NonblockingConnectAcceptedByPeerReportsZeroSocketError()
    {
        using var env = NewTunnelEnv(out var ns);
        InstallDefaultRoute(env);
        using var peer = LoopbackNetNamespace.CreateTunnel(RemoteIp, 24, Mtu);
        using var listener = peer.CreateTcpListener();
        Assert.Equal(0, listener.TryListen(443, 1));
        var (file, inode) = CreateSocket(env, LinuxConstants.SOCK_STREAM | LinuxConstants.SOCK_NONBLOCK);
        var destination = new IPEndPoint(IPAddress.Parse("100.64.0.1"), 443);
        Assert.Equal(-(int)Errno.EINPROGRESS, await inode.ConnectAsync(file, env.Task, destination));
        Assert.Equal(0, Inject(peer, TakePacket(ns)));
        peer.Poll(Environment.TickCount64);
        Assert.Equal(0, Inject(ns, TakePacket(peer)));
        var ready = inode.Poll(file, PollEvents.POLLOUT);
        Assert.NotEqual(0, ready & PollEvents.POLLOUT);
        Assert.Equal(0, ready & PollEvents.POLLERR);
        Assert.Equal(0, ReadSocketError(inode, file, env));
        // Deliver the final ACK to complete the peer's handshake.
        Assert.Equal(0, Inject(peer, TakePacket(ns)));
        peer.Poll(Environment.TickCount64);
        Assert.True(listener.AcceptPending);
        using var accepted = listener.Accept();
        AssertNoHostSockets(inode);
    }

    [Fact]
    public async Task Tunnel_StreamMsgPeekDoesNotConsumeBytesOrReadiness()
    {
        using var env = NewTunnelEnv(out var ns);
        InstallDefaultRoute(env);
        using var peer = LoopbackNetNamespace.CreateTunnel(RemoteIp, 24, Mtu);
        using var listener = peer.CreateTcpListener();
        Assert.Equal(0, listener.TryListen(443, 1));
        var (file, inode) = CreateSocket(env, LinuxConstants.SOCK_STREAM | LinuxConstants.SOCK_NONBLOCK);
        Assert.Equal(-(int)Errno.EINPROGRESS,
            await inode.ConnectAsync(file, env.Task, new IPEndPoint(IPAddress.Parse("100.64.0.1"), 443)));
        Assert.Equal(0, Inject(peer, TakePacket(ns)));
        peer.Poll(Environment.TickCount64);
        Assert.Equal(0, Inject(ns, TakePacket(peer)));
        Assert.NotEqual(0, inode.Poll(file, PollEvents.POLLOUT) & PollEvents.POLLOUT);
        Assert.Equal(0, Inject(peer, TakePacket(ns)));
        peer.Poll(Environment.TickCount64);
        using var accepted = listener.Accept();

        var body = new byte[] { 0x51, 0x52, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58 };
        Assert.Equal(0, accepted.TrySend(body, out var written));
        Assert.Equal(body.Length, written);
        peer.Poll(Environment.TickCount64);
        var packet = new byte[Mtu];
        while (Drain(peer, packet, out var length) == 1)
            Assert.Equal(0, Inject(ns, packet.AsSpan(0, checked((int)length)).ToArray()));
        Assert.NotEqual(0, inode.Poll(file, PollEvents.POLLIN) & PollEvents.POLLIN);

        var first = new byte[4];
        var entire = new byte[body.Length];
        var peek = LinuxConstants.MSG_PEEK | LinuxConstants.MSG_DONTWAIT;
        Assert.Equal(first.Length, await inode.RecvAsync(file, env.Task, first, peek));
        Assert.Equal(body[..4], first);
        Assert.NotEqual(0, inode.Poll(file, PollEvents.POLLIN) & PollEvents.POLLIN);
        Assert.Equal(body.Length, await inode.RecvAsync(file, env.Task, entire, peek));
        Assert.Equal(body, entire);
        Assert.NotEqual(0, inode.Poll(file, PollEvents.POLLIN) & PollEvents.POLLIN);
        Assert.Equal(body.Length, await inode.RecvAsync(file, env.Task, entire, LinuxConstants.MSG_DONTWAIT));
        Assert.Equal(body, entire);
        Assert.Equal(0, inode.Poll(file, PollEvents.POLLIN) & PollEvents.POLLIN);
        Assert.Equal(-(int)Errno.EAGAIN, await inode.RecvAsync(file, env.Task, first, peek));
        AssertNoHostSockets(inode);
    }

    private static int ReadSocketError(NetstackSocketInode inode, LinuxFile file, SyscallTestEnv env)
    {
        Span<byte> error = stackalloc byte[4];
        Assert.Equal(0, inode.GetSocketOption(file, env.Task, LinuxConstants.SOL_SOCKET, LinuxConstants.SO_ERROR,
            error, out var written));
        Assert.Equal(4, written);
        return BinaryPrimitives.ReadInt32LittleEndian(error);
    }

    [Fact]
    public async Task Tunnel_NoRouteRejectsConnectAndSendBeforeAnyHostOrTunnelTraffic()
    {
        using var env = NewTunnelEnv(out var ns);
        var (tcpFile, tcp) = CreateSocket(env, LinuxConstants.SOCK_STREAM | LinuxConstants.SOCK_NONBLOCK);
        var (udpFile, udp) = CreateSocket(env, LinuxConstants.SOCK_DGRAM);
        var destination = new IPEndPoint(ExternalIp, 80);
        Assert.Equal(0, tcp.Bind(tcpFile, env.Task, new IPEndPoint(ns.PrivateIpv4Address, 0)));
        Assert.NotEqual(0, Assert.IsType<IPEndPoint>(tcp.GetSockName(tcpFile, env.Task).EndPoint).Port);
        Assert.Null(env.Sm.GuestNetworkState.LookupIpv4Route(ExternalIp));
        Assert.Equal(-(int)Errno.ENETUNREACH, await tcp.ConnectAsync(tcpFile, env.Task, destination));
        Assert.Equal(-(int)Errno.ENETUNREACH, await udp.ConnectAsync(udpFile, env.Task, destination));
        Assert.Equal(-(int)Errno.ENETUNREACH,
            await udp.SendToAsync(udpFile, env.Task, new byte[] { 1 }, LinuxConstants.MSG_DONTWAIT, destination));
        AssertNoHostSockets(tcp);
        AssertNoHostSockets(udp);
        Assert.Equal(0, Drain(ns, new byte[Mtu], out _));
    }

    [Fact]
    public async Task Tunnel_UdpSendToAndCorkedSendMsgEmitPacketsAndRespectLiveRoutes()
    {
        using var env = NewTunnelEnv(out var ns);
        var route = InstallDefaultRoute(env);
        var (file, inode) = CreateSocket(env, LinuxConstants.SOCK_DGRAM);
        Assert.Equal(0, inode.Bind(file, env.Task, new IPEndPoint(IPAddress.Any, 0)));
        var local = Assert.IsType<IPEndPoint>(inode.GetSockName(file, env.Task).EndPoint);
        Assert.NotEqual(0, local.Port);

        var destination = new IPEndPoint(ExternalIp, 53);
        byte[] payload = [0x51, 0x52, 0x53];
        Assert.Equal(payload.Length, await inode.SendToAsync(file, env.Task, payload, LinuxConstants.MSG_DONTROUTE,
            destination));
        AssertNoHostSockets(inode);
        var packet = TakePacket(ns);
        var udp = AssertIpv4Packet(packet, 17, ExternalIp);
        Assert.Equal((ushort)local.Port, BinaryPrimitives.ReadUInt16BigEndian(udp));
        Assert.Equal((ushort)53, BinaryPrimitives.ReadUInt16BigEndian(udp.AsSpan(2)));
        Assert.Equal((ushort)udp.Length, BinaryPrimitives.ReadUInt16BigEndian(udp.AsSpan(4)));
        Assert.Equal(payload, udp[8..]);
        _output.WriteLine($"tunnel_tx: IPv4 UDP {ns.PrivateIpv4Address}:{local.Port} -> {destination}, {packet.Length} bytes, payload={Convert.ToHexString(payload)}");

        // Existing MSG_MORE destination ownership still applies in tunnel mode.
        Assert.Equal(1, await inode.SendToAsync(file, env.Task, new byte[] { 0x41 }, LinuxConstants.MSG_MORE,
            destination));
        Assert.Equal(0, Drain(ns, new byte[Mtu], out _));
        Assert.Equal(1, await inode.SendMsgAsync(file, env.Task, new byte[] { 0x42 }, null,
            LinuxConstants.MSG_DONTWAIT, new IPEndPoint(IPAddress.Parse("8.8.8.8"), 54)));
        udp = AssertIpv4Packet(TakePacket(ns), 17, ExternalIp);
        Assert.Equal((ushort)53, BinaryPrimitives.ReadUInt16BigEndian(udp.AsSpan(2)));
        Assert.Equal(new byte[] { 0x41, 0x42 }, udp[8..]);

        Assert.Equal(0, env.Sm.GuestNetworkState.DeleteRoute(route));
        Assert.Equal(-(int)Errno.ENETUNREACH,
            await inode.SendToAsync(file, env.Task, payload, LinuxConstants.MSG_DONTWAIT, destination));
        AssertNoHostSockets(inode);
        Assert.Equal(0, Drain(ns, new byte[Mtu], out _));
    }

    [Fact]
    public async Task Tunnel_LongestPrefixRejectOverridesDefaultRoute_AndLowerMetricWins()
    {
        using var env = NewTunnelEnv(out var ns);
        InstallDefaultRoute(env);
        var state = env.Sm.GuestNetworkState;
        var subnet = new NetworkRouteEntry
        {
            Destination = IPAddress.Parse("1.1.1.0"), DestinationPrefixLength = 24, OutputInterfaceIndex = 2,
            Priority = 10
        };
        var reject = new NetworkRouteEntry
        {
            Destination = ExternalIp, DestinationPrefixLength = 32, Type = LinuxConstants.RTN_UNREACHABLE,
            Priority = 20
        };
        Assert.Equal(0, state.AddRoute(subnet, false));
        Assert.Equal(0, state.AddRoute(reject, false));
        Assert.Equal((byte)32, state.LookupIpv4Route(ExternalIp)!.DestinationPrefixLength);
        var (file, inode) = CreateSocket(env, LinuxConstants.SOCK_DGRAM);
        var destination = new IPEndPoint(ExternalIp, 53);
        Assert.Equal(-(int)Errno.ENETUNREACH, await inode.ConnectAsync(file, env.Task, destination));

        var exact = new NetworkRouteEntry
        {
            Destination = ExternalIp, DestinationPrefixLength = 32, OutputInterfaceIndex = 2, Priority = 5
        };
        Assert.Equal(0, state.AddRoute(exact, false));
        Assert.Equal(5, state.LookupIpv4Route(ExternalIp)!.Priority);
        Assert.Equal(0, await inode.ConnectAsync(file, env.Task, destination));
        Assert.Equal(destination, inode.GetPeerName(file, env.Task).EndPoint);
        Assert.Equal(1, await inode.SendAsync(file, env.Task, new byte[] { 0x61 }, LinuxConstants.MSG_DONTWAIT));
        AssertIpv4Packet(TakePacket(ns), 17, ExternalIp);
        AssertNoHostSockets(inode);
        Assert.Equal(0, state.DeleteRoute(exact));
        Assert.Equal(0, state.DeleteRoute(reject));
        Assert.Equal((byte)24, state.LookupIpv4Route(ExternalIp)!.DestinationPrefixLength);
    }

    [Fact]
    public async Task Tunnel_ConnectedUdpReceivesInjectedReplyFromExternalPeer()
    {
        using var env = NewTunnelEnv(out var ns);
        InstallDefaultRoute(env);
        var (file, inode) = CreateSocket(env, LinuxConstants.SOCK_DGRAM | LinuxConstants.SOCK_NONBLOCK);
        var destination = new IPEndPoint(ExternalIp, 53);
        Assert.Equal(0, await inode.ConnectAsync(file, env.Task, destination));
        var local = Assert.IsType<IPEndPoint>(inode.GetSockName(file, env.Task).EndPoint);
        byte[] payload = [0x44, 0x55];
        var packet = new byte[28 + payload.Length];
        packet[0] = 0x45;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), (ushort)packet.Length);
        packet[8] = 64;
        packet[9] = 17;
        ExternalIp.GetAddressBytes().CopyTo(packet, 12);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(16), LocalIp);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(10), Checksum(packet.AsSpan(0, 20)));
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(20), (ushort)destination.Port);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(22), (ushort)local.Port);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(24), (ushort)(packet.Length - 20));
        payload.CopyTo(packet, 28); // IPv4 allows a zero UDP checksum.
        Assert.Equal(0, Inject(ns, packet));

        var buffer = new byte[16];
        Assert.Equal(payload.Length, await inode.RecvAsync(file, env.Task, buffer, LinuxConstants.MSG_DONTWAIT));
        Assert.Equal(payload, buffer[..payload.Length]);
        Assert.Equal(destination, inode.GetPeerName(file, env.Task).EndPoint);
        AssertNoHostSockets(inode);
    }

    private static unsafe int Inject(LoopbackNetNamespace ns, byte[] packet)
    {
        fixed (byte* bytes = packet)
            return NetstackNative.TunnelRx(ns.Handle, bytes, (nuint)packet.Length);
    }

    private static SyscallTestEnv NewTunnelEnv(out LoopbackNetNamespace ns)
    {
        var env = new SyscallTestEnv();
        ns = LoopbackNetNamespace.CreateTunnel(LocalIp, 24, Mtu);
        // If any tunnel send reaches the NAT resolver, fail before a host socket
        // can be created. The packet assertions independently prove smoltcp output.
        ns.EgressPolicy.EndpointResolver = (_, _) => throw new InvalidOperationException("Tunnel attempted host NAT");
        env.Sm.NetworkMode = NetworkMode.Private;
        var shared = new SharedLoopbackNetNamespace(ns);
        env.Sm.SetPrivateNetNamespace(shared);
        shared.Release();
        return env;
    }

    private static NetworkRouteEntry InstallDefaultRoute(SyscallTestEnv env)
    {
        var route = new NetworkRouteEntry { DestinationPrefixLength = 0, OutputInterfaceIndex = 2 };
        Assert.Equal(0, env.Sm.GuestNetworkState.AddRoute(route, true));
        return route;
    }

    private static (LinuxFile File, NetstackSocketInode Inode) CreateSocket(SyscallTestEnv env, uint type)
    {
        var fd = env.Invoke("SysSocket", LinuxConstants.AF_INET, type, 0);
        Assert.True(fd >= 0, $"socket() failed: {fd}");
        var file = env.Sm.GetFD(fd)!;
        return (file, Assert.IsType<NetstackSocketInode>(file.OpenedInode));
    }

    private static void AssertNoHostSockets(NetstackSocketInode inode)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        Assert.Null(typeof(NetstackSocketInode).GetField("_egressStream", flags)!.GetValue(inode));
        Assert.Empty((IEnumerable)typeof(NetstackSocketInode).GetField("_egressDatagrams", flags)!.GetValue(inode)!);
    }

    private static unsafe int Drain(LoopbackNetNamespace ns, byte[] buffer, out nuint length)
    {
        fixed (byte* bytes = buffer)
            return NetstackNative.TunnelTx(ns.Handle, bytes, (nuint)buffer.Length, out length);
    }

    private static byte[] TakePacket(LoopbackNetNamespace ns)
    {
        var buffer = new byte[Mtu];
        Assert.Equal(1, Drain(ns, buffer, out var length));
        return buffer.AsSpan(0, checked((int)length)).ToArray();
    }

    private static byte[] AssertIpv4Packet(byte[] packet, byte protocol, IPAddress destination)
    {
        Assert.Equal(4, packet[0] >> 4);
        var ihl = (packet[0] & 0x0f) * 4;
        Assert.Equal((ushort)packet.Length, BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(2)));
        Assert.Equal(protocol, packet[9]);
        Assert.Equal(LocalIp, BinaryPrimitives.ReadUInt32BigEndian(packet.AsSpan(12)));
        Assert.Equal(destination.GetAddressBytes(), packet[16..20]);
        Assert.Equal((ushort)0, Checksum(packet.AsSpan(0, ihl)));
        return packet[ihl..];
    }

    [Fact]
    public async Task Tunnel_PingDatagramUsesLiveDefaultRouteAndNeverHostNat()
    {
        using var env = NewTunnelEnv(out var ns);
        var fd = env.Invoke("SysSocket", LinuxConstants.AF_INET, LinuxConstants.SOCK_DGRAM, LinuxConstants.IPPROTO_ICMP);
        Assert.True(fd >= 0, $"ping socket failed: {fd}");
        var file = env.Sm.GetFD(fd)!;
        var inode = Assert.IsType<NetstackSocketInode>(file.OpenedInode);
        var peer = new IPEndPoint(IPAddress.Parse("192.0.2.1"), 0);
        byte[] request = [8, 0, 0, 0, 0, 0, 0, 1];
        var state = env.Sm.GuestNetworkState;
        Assert.Equal(-(int)Errno.ENETUNREACH, await inode.SendToAsync(file, env.Task, request, LinuxConstants.MSG_DONTWAIT, peer));
        var route = InstallDefaultRoute(env);
        Assert.Equal(request.Length, await inode.SendToAsync(file, env.Task, request, LinuxConstants.MSG_DONTWAIT, peer));
        var packet = TakePacket(ns);
        AssertIpv4Packet(packet, 1, peer.Address);
        Assert.Equal(8, packet[20]);
        Assert.Equal(0, state.DeleteRoute(route));
        Assert.Null(state.LookupIpv4Route(peer.Address));
        Assert.Equal(-(int)Errno.ENETUNREACH, await inode.SendToAsync(file, env.Task, request, LinuxConstants.MSG_DONTWAIT, peer));
        Assert.Equal(0, Drain(ns, new byte[Mtu], out _));
        AssertNoHostSockets(inode);
    }

    private static byte[] CreateEchoRequest(byte[] payload)
    {
        var packet = new byte[28 + payload.Length];
        packet[0] = 0x45;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), (ushort)packet.Length);
        packet[8] = 64;
        packet[9] = 1;
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(12), RemoteIp);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(16), LocalIp);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(10), Checksum(packet.AsSpan(0, 20)));
        packet[20] = 8;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(24), EchoIdentifier);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(26), EchoSequence);
        payload.CopyTo(packet, 28);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(22), Checksum(packet.AsSpan(20)));
        return packet;
    }

    private static ushort Checksum(ReadOnlySpan<byte> bytes)
    {
        uint sum = 0;
        while (bytes.Length >= 2)
        {
            sum += BinaryPrimitives.ReadUInt16BigEndian(bytes);
            bytes = bytes[2..];
        }

        if (!bytes.IsEmpty) sum += (uint)bytes[0] << 8;
        while (sum > ushort.MaxValue) sum = (sum & 0xffff) + (sum >> 16);
        return (ushort)~sum;
    }
}
