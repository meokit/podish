using System.Buffers.Binary;
using System.Collections;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using Fiberish.Core.Net;
using Fiberish.Native;
using Fiberish.Syscalls;
using Fiberish.Tests.Syscalls;
using Fiberish.VFS;
using Podish.Core;
using Xunit;

namespace Fiberish.Tests.Podish;

/// <summary>
///     Coverage for native <c>--network private</c> socket-level egress NAT (Option A) and guest
///     <c>SO_MARK</c>. Every test is offline: "external" destinations are routed to in-process
///     host listeners through <see cref="PrivateEgressPolicy.EndpointResolver" />, which keeps the
///     default policy (host loopback and link-local blocked) intact.
/// </summary>
public sealed class PrivateEgressNatTests
{
    private const int SoMark = 36;
    private static readonly IPAddress ExternalIp = IPAddress.Parse("203.0.113.10");
    private static readonly IPAddress OtherExternalIp = IPAddress.Parse("198.51.100.7");

    // ── TCP egress ──────────────────────────────────────────────────────────

    [Fact]
    public async Task TcpEgress_ConnectsThroughHostSocket_AndTransfersDataBothWays()
    {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(4);
        var hostEndpoint = (IPEndPoint)listener.LocalEndPoint!;

        using var env = NewPrivateEnv(out var ns);
        ns.EgressPolicy.EndpointResolver = (_, _) => hostEndpoint;
        ns.EgressPolicy.AllowHostLoopbackEndpoints = true;

        var (fd, file, inode) = CreateSocket(env, LinuxConstants.SOCK_STREAM | LinuxConstants.SOCK_NONBLOCK);
        var destination = new IPEndPoint(ExternalIp, 4444);

        var connect = await inode.ConnectAsync(file, env.Task, destination);
        Assert.True(connect is 0 or -(int)Errno.EINPROGRESS, $"unexpected connect rc {connect}");
        WaitUntil(() => (inode.Poll(file, PollEvents.POLLOUT) & PollEvents.POLLOUT) != 0);

        // getsockname stays inside the private namespace, getpeername reports the guest target.
        var local = Assert.IsType<IPEndPoint>(inode.GetSockName(file, env.Task).EndPoint);
        Assert.Equal(ns.PrivateIpv4Address, local.Address);
        Assert.NotEqual(0, local.Port);
        Assert.Equal(destination, Assert.IsType<IPEndPoint>(inode.GetPeerName(file, env.Task).EndPoint));

        using var accepted = listener.Accept();
        var payload = Encoding.ASCII.GetBytes("ping-egress");
        Assert.Equal(payload.Length,
            await inode.SendAsync(file, env.Task, payload, LinuxConstants.MSG_DONTWAIT));

        var hostBuffer = new byte[64];
        var hostRead = accepted.Receive(hostBuffer);
        Assert.Equal(payload, hostBuffer[..hostRead]);

        accepted.Send(Encoding.ASCII.GetBytes("pong-egress"));
        var guestBuffer = new byte[64];
        var received = -1;
        WaitUntil(() =>
        {
            received = inode.RecvAsync(file, env.Task, guestBuffer, LinuxConstants.MSG_DONTWAIT)
                .GetAwaiter().GetResult();
            return received > 0;
        });
        Assert.Equal("pong-egress", Encoding.ASCII.GetString(guestBuffer, 0, received));

        // Clean close tears down the host socket and the private port reservation.
        Assert.Equal(0, inode.Shutdown(file, env.Task, 1));
        env.Invoke("SysClose", (uint)fd);
        Assert.Equal(0, accepted.Receive(hostBuffer));
    }

    [Fact]
    public async Task TcpEgress_ClosedHostPort_ReportsEconnrefusedThroughSoError()
    {
        int closedPort;
        using (var probe = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
        {
            probe.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            closedPort = ((IPEndPoint)probe.LocalEndPoint!).Port;
        }

        using var env = NewPrivateEnv(out var ns);
        ns.EgressPolicy.EndpointResolver = (_, port) => new IPEndPoint(IPAddress.Loopback, port);
        ns.EgressPolicy.AllowHostLoopbackEndpoints = true;

        var (_, file, inode) = CreateSocket(env, LinuxConstants.SOCK_STREAM | LinuxConstants.SOCK_NONBLOCK);
        var connect = await inode.ConnectAsync(file, env.Task, new IPEndPoint(ExternalIp, closedPort));
        Assert.True(connect is 0 or -(int)Errno.EINPROGRESS, $"unexpected connect rc {connect}");

        WaitUntil(() => (inode.Poll(file, PollEvents.POLLOUT) &
                          (PollEvents.POLLERR | PollEvents.POLLHUP | PollEvents.POLLOUT)) != 0);

        var value = new byte[4];
        Assert.Equal(0, inode.GetSocketOption(file, env.Task, LinuxConstants.SOL_SOCKET,
            LinuxConstants.SO_ERROR, value, out _));
        Assert.Equal((int)Errno.ECONNREFUSED, BinaryPrimitives.ReadInt32LittleEndian(value));
    }

    [Fact]
    public async Task TcpEgress_ExplicitBindIsPreservedForGetsockname()
    {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(4);
        var hostEndpoint = (IPEndPoint)listener.LocalEndPoint!;

        using var env = NewPrivateEnv(out var ns);
        ns.EgressPolicy.EndpointResolver = (_, _) => hostEndpoint;
        ns.EgressPolicy.AllowHostLoopbackEndpoints = true;

        var (_, file, inode) = CreateSocket(env, LinuxConstants.SOCK_STREAM | LinuxConstants.SOCK_NONBLOCK);
        Assert.Equal(0, inode.Bind(file, env.Task, new IPEndPoint(ns.PrivateIpv4Address, 0)));
        var bound = Assert.IsType<IPEndPoint>(inode.GetSockName(file, env.Task).EndPoint);

        var connect = await inode.ConnectAsync(file, env.Task, new IPEndPoint(ExternalIp, 443));
        Assert.True(connect is 0 or -(int)Errno.EINPROGRESS, $"unexpected connect rc {connect}");
        WaitUntil(() => (inode.Poll(file, PollEvents.POLLOUT) & PollEvents.POLLOUT) != 0);

        var local = Assert.IsType<IPEndPoint>(inode.GetSockName(file, env.Task).EndPoint);
        Assert.Equal(bound, local);
        using var accepted = listener.Accept();
        Assert.True(accepted.Connected);
    }

    // ── UDP egress + mixed bind(0.0.0.0) ────────────────────────────────────

    [Fact]
    public async Task UdpEgress_MixedBindAnySocket_RoutesPrivateAndExternalDatagrams()
    {
        using var hostServer = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        hostServer.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        hostServer.ReceiveTimeout = 5000;
        var hostEndpoint = (IPEndPoint)hostServer.LocalEndPoint!;

        using var env = NewPrivateEnv(out var ns);
        ns.EgressPolicy.EndpointResolver = (_, _) => hostEndpoint;
        ns.EgressPolicy.AllowHostLoopbackEndpoints = true;

        // Private receiver inside the namespace.
        var (_, receiverFile, receiver) = CreateSocket(env, LinuxConstants.SOCK_DGRAM);
        Assert.Equal(0, receiver.Bind(receiverFile, env.Task, new IPEndPoint(IPAddress.Loopback, 0)));
        var privateDestination = Assert.IsType<IPEndPoint>(receiver.GetSockName(receiverFile, env.Task).EndPoint);

        // Mixed socket bound to 0.0.0.0, exactly like a resolver that talks to both worlds.
        var (_, mixedFile, mixed) = CreateSocket(env, LinuxConstants.SOCK_DGRAM);
        Assert.Equal(0, mixed.Bind(mixedFile, env.Task, new IPEndPoint(IPAddress.Any, 0)));

        var privatePayload = Encoding.ASCII.GetBytes("private-datagram");
        var externalPayload = Encoding.ASCII.GetBytes("external-datagram");
        var externalDestination = new IPEndPoint(ExternalIp, 53);

        Assert.Equal(privatePayload.Length,
            await mixed.SendToAsync(mixedFile, env.Task, privatePayload, LinuxConstants.MSG_DONTWAIT,
                privateDestination));
        Assert.Equal(externalPayload.Length,
            await mixed.SendToAsync(mixedFile, env.Task, externalPayload, LinuxConstants.MSG_DONTWAIT,
                externalDestination));

        // The private datagram must still be delivered by smoltcp on the same socket.
        var privateBuffer = new byte[64];
        var privateResult = await receiver.RecvFromAsync(receiverFile, env.Task, privateBuffer,
            LinuxConstants.MSG_DONTWAIT);
        Assert.Equal(privatePayload.Length, privateResult.BytesRead);
        Assert.Equal("private-datagram", Encoding.ASCII.GetString(privateBuffer, 0, privateResult.BytesRead));

        // The external datagram reached the host listener through a real host socket.
        var hostBuffer = new byte[64];
        EndPoint hostRemote = new IPEndPoint(IPAddress.Any, 0);
        var hostRead = hostServer.ReceiveFrom(hostBuffer, ref hostRemote);
        Assert.Equal("external-datagram", Encoding.ASCII.GetString(hostBuffer, 0, hostRead));
        hostServer.SendTo(Encoding.ASCII.GetBytes("external-reply"), hostRemote);

        // Readiness is aggregated across both queues and the source endpoint is preserved.
        WaitUntil(() => (mixed.Poll(mixedFile, PollEvents.POLLIN) & PollEvents.POLLIN) != 0);
        var mixedBuffer = new byte[64];
        var reply = await mixed.RecvFromAsync(mixedFile, env.Task, mixedBuffer, LinuxConstants.MSG_DONTWAIT);
        Assert.Equal("external-reply", Encoding.ASCII.GetString(mixedBuffer, 0, reply.BytesRead));
        Assert.Equal(externalDestination, Assert.IsType<IPEndPoint>(reply.SourceEndPoint));

        // Private traffic still works after the egress path was used.
        Assert.Equal(privatePayload.Length,
            await mixed.SendToAsync(mixedFile, env.Task, privatePayload, LinuxConstants.MSG_DONTWAIT,
                privateDestination));
        var second = await receiver.RecvFromAsync(receiverFile, env.Task, privateBuffer,
            LinuxConstants.MSG_DONTWAIT);
        Assert.Equal("private-datagram", Encoding.ASCII.GetString(privateBuffer, 0, second.BytesRead));
    }

    [Fact]
    public async Task UdpEgress_ConnectedSocket_UsesEgressPath()
    {
        using var hostServer = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        hostServer.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        hostServer.ReceiveTimeout = 5000;
        var hostEndpoint = (IPEndPoint)hostServer.LocalEndPoint!;

        using var env = NewPrivateEnv(out var ns);
        ns.EgressPolicy.EndpointResolver = (_, _) => hostEndpoint;
        ns.EgressPolicy.AllowHostLoopbackEndpoints = true;

        var (_, file, inode) = CreateSocket(env, LinuxConstants.SOCK_DGRAM);
        var destination = new IPEndPoint(ExternalIp, 53);
        Assert.Equal(0, await inode.ConnectAsync(file, env.Task, destination));
        Assert.Equal(destination, Assert.IsType<IPEndPoint>(inode.GetPeerName(file, env.Task).EndPoint));

        var payload = Encoding.ASCII.GetBytes("connected-udp");
        Assert.Equal(payload.Length, await inode.SendAsync(file, env.Task, payload, LinuxConstants.MSG_DONTWAIT));

        var hostBuffer = new byte[64];
        EndPoint hostRemote = new IPEndPoint(IPAddress.Any, 0);
        var hostRead = hostServer.ReceiveFrom(hostBuffer, ref hostRemote);
        Assert.Equal("connected-udp", Encoding.ASCII.GetString(hostBuffer, 0, hostRead));
    }

    [Fact]
    public async Task GatewayDnsForwarder_ForwardsConfiguredGatewayEndpoint()
    {
        using var hostResolver = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        hostResolver.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        hostResolver.ReceiveTimeout = 5000;
        var hostEndpoint = (IPEndPoint)hostResolver.LocalEndPoint!;

        using var env = NewPrivateEnv(out var ns);
        var gateway = new IPEndPoint(IPAddress.Parse("10.88.0.1"), 53);
        ns.EgressPolicy.GatewayDnsForwarder = gateway;
        ns.EgressPolicy.GatewayDnsHostEndpoint = hostEndpoint;
        ns.EgressPolicy.AllowHostLoopbackEndpoints = true;

        var (_, file, inode) = CreateSocket(env, LinuxConstants.SOCK_DGRAM);
        var query = Encoding.ASCII.GetBytes("dns-query");
        Assert.Equal(query.Length,
            await inode.SendToAsync(file, env.Task, query, LinuxConstants.MSG_DONTWAIT, gateway));

        var hostBuffer = new byte[64];
        EndPoint hostRemote = new IPEndPoint(IPAddress.Any, 0);
        var hostRead = hostResolver.ReceiveFrom(hostBuffer, ref hostRemote);
        Assert.Equal("dns-query", Encoding.ASCII.GetString(hostBuffer, 0, hostRead));
    }

    // ── Policy ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task Policy_DefaultBlocksLinkLocal_AndEgressRefusesHostLoopback()
    {
        using var env = NewPrivateEnv(out var ns);

        var (_, streamFile, stream) = CreateSocket(env, LinuxConstants.SOCK_STREAM | LinuxConstants.SOCK_NONBLOCK);
        var (_, dgramFile, dgram) = CreateSocket(env, LinuxConstants.SOCK_DGRAM);

        var linkLocal = new IPEndPoint(IPAddress.Parse("169.254.169.254"), 80);
        Assert.Equal(-(int)Errno.EACCES, await stream.ConnectAsync(streamFile, env.Task, linkLocal));
        Assert.Equal(-(int)Errno.EACCES,
            await dgram.SendToAsync(dgramFile, env.Task, new byte[] { 1 }, LinuxConstants.MSG_DONTWAIT, linkLocal));
        Assert.Equal(-(int)Errno.EACCES,
            await dgram.SendMsgAsync(dgramFile, env.Task, new byte[] { 1 }, null, LinuxConstants.MSG_DONTWAIT,
                linkLocal));

        // The egress decision itself refuses host loopback, so no configuration can accidentally
        // hand a private guest the host loopback.
        Assert.Equal(-(int)Errno.EACCES,
            ns.EgressPolicy.Evaluate(IPAddress.Loopback, 80, 0, env.Process, out _));
        Assert.Equal(-(int)Errno.EACCES,
            ns.EgressPolicy.Evaluate(IPAddress.Parse("127.0.0.53"), 53, 0, env.Process, out _));

        // A loopback destination never reaches the egress path at all: it stays on smoltcp.
        var (_, serverFile, server) = CreateSocket(env, LinuxConstants.SOCK_STREAM);
        Assert.Equal(0, server.Bind(serverFile, env.Task, new IPEndPoint(IPAddress.Loopback, 0)));
        Assert.Equal(0, server.Listen(serverFile, env.Task, 4));
        var local = Assert.IsType<IPEndPoint>(server.GetSockName(serverFile, env.Task).EndPoint);
        var connect = await stream.ConnectAsync(streamFile, env.Task, local);
        Assert.True(connect is 0 or -(int)Errno.EINPROGRESS, $"unexpected connect rc {connect}");
        Assert.Null(EgressStreamField(stream));
    }

    [Fact]
    public async Task LoopbackDestinations_NeverCreateHostSockets()
    {
        using var env = NewPrivateEnv(out _);

        var (_, streamFile, stream) = CreateSocket(env, LinuxConstants.SOCK_STREAM | LinuxConstants.SOCK_NONBLOCK);
        await stream.ConnectAsync(streamFile, env.Task, new IPEndPoint(IPAddress.Parse("127.42.0.1"), 80));
        Assert.Null(EgressStreamField(stream));

        var (_, dgramFile, dgram) = CreateSocket(env, LinuxConstants.SOCK_DGRAM);
        await dgram.SendToAsync(dgramFile, env.Task, new byte[] { 1 }, LinuxConstants.MSG_DONTWAIT,
            new IPEndPoint(IPAddress.Parse("127.42.0.1"), 80));
        Assert.Empty(EgressDatagramsField(dgram));
    }

    [Fact]
    public async Task Policy_BlocklistAndAllowlist_AreConfigurable()
    {
        using var env = NewPrivateEnv(out var ns);
        ns.EgressPolicy.BlockedCidrs.Add(Ipv4Cidr.Parse("10.0.0.0/8"));

        var (_, file, inode) = CreateSocket(env, LinuxConstants.SOCK_STREAM | LinuxConstants.SOCK_NONBLOCK);
        Assert.Equal(-(int)Errno.EACCES,
            await inode.ConnectAsync(file, env.Task, new IPEndPoint(IPAddress.Parse("10.1.2.3"), 80)));

        // Allowlist mode: only listed destinations may egress.
        ns.EgressPolicy.AllowedCidrs.Add(Ipv4Cidr.Parse("203.0.113.0/24"));
        Assert.Equal(-(int)Errno.EACCES,
            await inode.ConnectAsync(file, env.Task, new IPEndPoint(OtherExternalIp, 80)));
        Assert.Equal(0, ns.EgressPolicy.Evaluate(ExternalIp, 80, 0, env.Process, out var allowed));
        Assert.Equal(ExternalIp, allowed.Address);

        // An explicit allowlist entry overrides the default blocklist.
        ns.EgressPolicy.AllowedCidrs.Add(Ipv4Cidr.Parse("169.254.0.0/16"));
        Assert.Equal(0, ns.EgressPolicy.Evaluate(IPAddress.Parse("169.254.169.254"), 80, 0, env.Process, out _));
    }

    [Fact]
    public async Task Policy_DisabledEgress_ReportsEnetunreach()
    {
        using var env = NewPrivateEnv(out var ns);
        ns.EgressPolicy.Enabled = false;

        var (_, streamFile, stream) = CreateSocket(env, LinuxConstants.SOCK_STREAM | LinuxConstants.SOCK_NONBLOCK);
        var (_, dgramFile, dgram) = CreateSocket(env, LinuxConstants.SOCK_DGRAM);
        var destination = new IPEndPoint(ExternalIp, 80);

        Assert.Equal(-(int)Errno.ENETUNREACH, await stream.ConnectAsync(streamFile, env.Task, destination));
        Assert.Equal(-(int)Errno.ENETUNREACH,
            await dgram.SendToAsync(dgramFile, env.Task, new byte[] { 1 }, LinuxConstants.MSG_DONTWAIT,
                destination));
    }

    [Fact]
    public async Task Policy_SocketMarkRules_GateEgress()
    {
        using var env = NewPrivateEnv(out var ns);
        ns.EgressPolicy.DeniedSocketMarks.Add(0x1234);
        // Decline every destination so an allowed connect never touches the real network.
        ns.EgressPolicy.EndpointResolver = (_, _) => null;

        var (_, file, inode) = CreateSocket(env, LinuxConstants.SOCK_STREAM | LinuxConstants.SOCK_NONBLOCK);
        var destination = new IPEndPoint(ExternalIp, 80);

        Assert.Equal(-(int)Errno.ENETUNREACH, await inode.ConnectAsync(file, env.Task, destination));

        Assert.Equal(0, inode.SetSocketOption(file, env.Task, LinuxConstants.SOL_SOCKET, SoMark,
            BitConverter.GetBytes(0x1234u)));
        Assert.Equal(-(int)Errno.EACCES, await inode.ConnectAsync(file, env.Task, destination));

        Assert.Equal(0, inode.SetSocketOption(file, env.Task, LinuxConstants.SOL_SOCKET, SoMark,
            BitConverter.GetBytes(0u)));
        ns.EgressPolicy.RequiredSocketMark = 0x99;
        Assert.Equal(-(int)Errno.EACCES, await inode.ConnectAsync(file, env.Task, destination));

        ns.EgressPolicy.RequiredSocketMark = null;
        Assert.Equal(-(int)Errno.ENETUNREACH, await inode.ConnectAsync(file, env.Task, destination));
        Assert.Null(EgressStreamField(inode));
    }

    [Fact]
    public void Policy_InternetGroupEnforcement_OnlyWhenEnabled()
    {
        using var env = NewPrivateEnv(out var ns);

        // Default: plain unprivileged Linux containers keep working.
        Assert.Equal(0, ns.EgressPolicy.Evaluate(ExternalIp, 80, 0, env.Process, out _));

        ns.EgressPolicy.RequireInternetGroup = true;
        env.Process.EUID = 1000;
        Assert.Equal(-(int)Errno.EACCES, ns.EgressPolicy.Evaluate(ExternalIp, 80, 0, env.Process, out _));

        env.Process.SupplementaryGroups.Add(PrivateEgressPolicy.AndroidInternetGroupId);
        Assert.Equal(0, ns.EgressPolicy.Evaluate(ExternalIp, 80, 0, env.Process, out _));

        env.Process.SupplementaryGroups.Clear();
        env.Process.EUID = 0;
        Assert.Equal(0, ns.EgressPolicy.Evaluate(ExternalIp, 80, 0, env.Process, out _));
    }

    [Fact]
    public async Task AndroidPrivateEgress_RequiresInternetGroup_ForTcpAndUdp()
    {
        using var env = NewPrivateEnv(out var ns);
        // Configure through the production entry, not by assigning the flag here.
        ContainerRuntimeService.ConfigureAndroidPrivateEgress(ns.EgressPolicy, androidContainer: true);
        // Decline every destination so an admitted packet never touches the host:
        // EACCES then means the policy denied it, ENETUNREACH means it was admitted.
        ns.EgressPolicy.EndpointResolver = (_, _) => null;

        var destination = new IPEndPoint(ExternalIp, 443);

        async Task<(int Tcp, int Udp)> Attempts()
        {
            var (tcpFd, tcpFile, tcp) = CreateSocket(env,
                LinuxConstants.SOCK_STREAM | LinuxConstants.SOCK_NONBLOCK);
            var tcpRc = await tcp.ConnectAsync(tcpFile, env.Task, destination);
            var (udpFd, udpFile, udp) = CreateSocket(env, LinuxConstants.SOCK_DGRAM);
            var udpRc = await udp.SendToAsync(udpFile, env.Task, new byte[] { 1 },
                LinuxConstants.MSG_DONTWAIT, destination);
            env.Invoke("SysClose", (uint)tcpFd);
            env.Invoke("SysClose", (uint)udpFd);
            return (tcpRc, udpRc);
        }

        // No AID_INET: both transports are denied.
        env.Process.EUID = 1000;
        Assert.Equal((-(int)Errno.EACCES, -(int)Errno.EACCES), await Attempts());

        // AID_INET admits both transports (the resolver decline is a later stage).
        env.Process.SupplementaryGroups.Add(PrivateEgressPolicy.AndroidInternetGroupId);
        Assert.Equal((-(int)Errno.ENETUNREACH, -(int)Errno.ENETUNREACH), await Attempts());

        // A system service (root) is admitted without the group.
        env.Process.SupplementaryGroups.Clear();
        env.Process.EUID = 0;
        Assert.Equal((-(int)Errno.ENETUNREACH, -(int)Errno.ENETUNREACH), await Attempts());
    }

    [Fact]
    public void AndroidPrivateEgress_IsOffForPlainLinuxContainers()
    {
        var policy = PrivateEgressPolicy.CreateDefault();
        ContainerRuntimeService.ConfigureAndroidPrivateEgress(policy, androidContainer: false);
        Assert.False(policy.RequireInternetGroup);

        ContainerRuntimeService.ConfigureAndroidPrivateEgress(policy, androidContainer: true);
        Assert.True(policy.RequireInternetGroup);
    }

    // ── SO_MARK ─────────────────────────────────────────────────────────────

    [Fact]
    public void SoMark_UnprivilegedSetReturnsEperm_AndAuthorizedRoundTrips()
    {
        using var env = NewPrivateEnv(out _);
        var (_, file, inode) = CreateSocket(env, LinuxConstants.SOCK_DGRAM);

        var value = new byte[4];
        Assert.Equal(0,
            inode.GetSocketOption(file, env.Task, LinuxConstants.SOL_SOCKET, SoMark, value, out var written));
        Assert.Equal(4, written);
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(value));

        env.Process.EUID = 1000;
        Assert.Equal(-(int)Errno.EPERM,
            inode.SetSocketOption(file, env.Task, LinuxConstants.SOL_SOCKET, SoMark, BitConverter.GetBytes(0xCAFEu)));

        env.Process.EUID = 0;
        Assert.Equal(-(int)Errno.EINVAL,
            inode.SetSocketOption(file, env.Task, LinuxConstants.SOL_SOCKET, SoMark, new byte[2]));
        Assert.Equal(0,
            inode.SetSocketOption(file, env.Task, LinuxConstants.SOL_SOCKET, SoMark, BitConverter.GetBytes(0xCAFEu)));
        Assert.Equal(0, inode.GetSocketOption(file, env.Task, LinuxConstants.SOL_SOCKET, SoMark, value, out _));
        Assert.Equal(0xCAFEu, BinaryPrimitives.ReadUInt32LittleEndian(value));

        // CAP_NET_ADMIN without root is enough.
        env.Process.EUID = 1000;
        env.Process.SetCapability(Fiberish.Core.Process.CapabilityNetAdmin, true, true, false);
        Assert.Equal(0,
            inode.SetSocketOption(file, env.Task, LinuxConstants.SOL_SOCKET, SoMark, BitConverter.GetBytes(7u)));
        Assert.Equal(0, inode.GetSocketOption(file, env.Task, LinuxConstants.SOL_SOCKET, SoMark, value, out _));
        Assert.Equal(7u, BinaryPrimitives.ReadUInt32LittleEndian(value));
    }

    [Fact]
    public void SoMark_SyscallPath_EnforcesCapabilityAndLength()
    {
        using var env = NewPrivateEnv(out _);
        var (fd, _, _) = CreateSocket(env, LinuxConstants.SOCK_DGRAM);

        Assert.True(env.Engine.CopyToUser(0x10000, BitConverter.GetBytes(0xABCDu)));
        env.Process.EUID = 1000;
        Assert.Equal(-(int)Errno.EPERM,
            env.Invoke("SysSetSockOpt", (uint)fd, LinuxConstants.SOL_SOCKET, SoMark, 0x10000, 4, 0));

        env.Process.EUID = 0;
        Assert.Equal(-(int)Errno.EINVAL,
            env.Invoke("SysSetSockOpt", (uint)fd, LinuxConstants.SOL_SOCKET, SoMark, 0x10000, 2, 0));
        Assert.Equal(0, env.Invoke("SysSetSockOpt", (uint)fd, LinuxConstants.SOL_SOCKET, SoMark, 0x10000, 4, 0));

        Assert.True(env.Engine.CopyToUser(0x11000, BitConverter.GetBytes(4)));
        Assert.Equal(0, env.Invoke("SysGetSockOpt", (uint)fd, LinuxConstants.SOL_SOCKET, SoMark, 0x12000, 0x11000, 0));
        var result = new byte[4];
        Assert.True(env.Engine.CopyFromUser(0x12000, result));
        Assert.Equal(0xABCDu, BinaryPrimitives.ReadUInt32LittleEndian(result));
    }

    [Fact]
    public void SoMark_HostSocket_StoresGuestMarkWithoutTouchingHostSocket()
    {
        using var env = new SyscallTestEnv();
        var fd = env.Invoke("SysSocket", LinuxConstants.AF_INET, LinuxConstants.SOCK_DGRAM, 0);
        Assert.True(fd >= 0);
        var file = env.Sm.GetFD(fd)!;
        var inode = Assert.IsType<HostSocketInode>(file.OpenedInode);

        var value = new byte[4];
        Assert.Equal(0, inode.GetSocketOption(file, env.Task, LinuxConstants.SOL_SOCKET, SoMark, value, out _));
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(value));

        env.Process.EUID = 1000;
        Assert.Equal(-(int)Errno.EPERM,
            inode.SetSocketOption(file, env.Task, LinuxConstants.SOL_SOCKET, SoMark, BitConverter.GetBytes(7u)));

        env.Process.EUID = 0;
        Assert.Equal(0,
            inode.SetSocketOption(file, env.Task, LinuxConstants.SOL_SOCKET, SoMark, BitConverter.GetBytes(7u)));
        Assert.Equal(0, inode.GetSocketOption(file, env.Task, LinuxConstants.SOL_SOCKET, SoMark, value, out _));
        Assert.Equal(7u, BinaryPrimitives.ReadUInt32LittleEndian(value));
    }

    // ── Regression: local smoltcp paths ─────────────────────────────────────

    [Fact]
    public async Task LocalSmoltcpStreamAndDatagram_StillWork()
    {
        using var env = NewPrivateEnv(out _);

        var (_, serverFile, server) = CreateSocket(env, LinuxConstants.SOCK_STREAM);
        Assert.Equal(0, server.Bind(serverFile, env.Task, new IPEndPoint(IPAddress.Loopback, 0)));
        Assert.Equal(0, server.Listen(serverFile, env.Task, 4));
        var serverEndpoint = Assert.IsType<IPEndPoint>(server.GetSockName(serverFile, env.Task).EndPoint);

        var (_, clientFile, client) = CreateSocket(env, LinuxConstants.SOCK_STREAM | LinuxConstants.SOCK_NONBLOCK);
        var connect = await client.ConnectAsync(clientFile, env.Task, serverEndpoint);
        Assert.True(connect is 0 or -(int)Errno.EINPROGRESS, $"unexpected connect rc {connect}");
        WaitUntil(() => (server.Poll(serverFile, PollEvents.POLLIN) & PollEvents.POLLIN) != 0);

        var accepted = await server.AcceptAsync(serverFile, env.Task, 0);
        Assert.Equal(0, accepted.Rc);
        var acceptedInode = Assert.IsType<NetstackSocketInode>(accepted.Inode);
        using var acceptedFile = new LinuxFile(new Dentry("accepted", acceptedInode, null, acceptedInode.SuperBlock),
            FileFlags.O_RDWR | FileFlags.O_NONBLOCK, null);

        var payload = Encoding.ASCII.GetBytes("loopback");
        var sent = -1;
        WaitUntil(() =>
        {
            sent = client.SendAsync(clientFile, env.Task, payload, LinuxConstants.MSG_DONTWAIT)
                .GetAwaiter().GetResult();
            return sent == payload.Length;
        });

        var buffer = new byte[32];
        var received = -1;
        WaitUntil(() =>
        {
            received = acceptedInode.RecvAsync(acceptedFile, env.Task, buffer, LinuxConstants.MSG_DONTWAIT)
                .GetAwaiter().GetResult();
            return received > 0;
        });
        Assert.Equal("loopback", Encoding.ASCII.GetString(buffer, 0, received));

        // Datagram loopback.
        var (_, receiverFile, receiver) = CreateSocket(env, LinuxConstants.SOCK_DGRAM);
        Assert.Equal(0, receiver.Bind(receiverFile, env.Task, new IPEndPoint(IPAddress.Loopback, 0)));
        var datagramEndpoint = Assert.IsType<IPEndPoint>(receiver.GetSockName(receiverFile, env.Task).EndPoint);
        var (_, senderFile, sender) = CreateSocket(env, LinuxConstants.SOCK_DGRAM);
        Assert.Equal(payload.Length,
            await sender.SendToAsync(senderFile, env.Task, payload, LinuxConstants.MSG_DONTWAIT, datagramEndpoint));

        var datagram = await receiver.RecvFromAsync(receiverFile, env.Task, buffer, LinuxConstants.MSG_DONTWAIT);
        Assert.Equal("loopback", Encoding.ASCII.GetString(buffer, 0, datagram.BytesRead));
    }

    [Fact]
    public void SocketOptions_ReportSoDomainAndSoProtocol_ForTcpAndUdp()
    {
        using var env = NewPrivateEnv(out _);
        var (_, streamFile, stream) = CreateSocket(env, LinuxConstants.SOCK_STREAM);
        var (_, dgramFile, dgram) = CreateSocket(env, LinuxConstants.SOCK_DGRAM);

        Span<byte> buf = stackalloc byte[4];
        Assert.Equal(0, stream.GetSocketOption(streamFile, env.Task, LinuxConstants.SOL_SOCKET,
            LinuxConstants.SO_DOMAIN, buf, out var written));
        Assert.Equal(4, written);
        Assert.Equal(LinuxConstants.AF_INET, BinaryPrimitives.ReadInt32LittleEndian(buf));

        Assert.Equal(0, stream.GetSocketOption(streamFile, env.Task, LinuxConstants.SOL_SOCKET,
            LinuxConstants.SO_PROTOCOL, buf, out written));
        Assert.Equal(4, written);
        Assert.Equal(LinuxConstants.IPPROTO_TCP, BinaryPrimitives.ReadInt32LittleEndian(buf));

        Assert.Equal(0, dgram.GetSocketOption(dgramFile, env.Task, LinuxConstants.SOL_SOCKET,
            LinuxConstants.SO_PROTOCOL, buf, out written));
        Assert.Equal(4, written);
        Assert.Equal(LinuxConstants.IPPROTO_UDP, BinaryPrimitives.ReadInt32LittleEndian(buf));
    }

    [Fact]
    public async Task Dgram_Connect_ExternalPortZeroProbe_SucceedsAndHonorsEgressPolicy()
    {
        using var env = NewPrivateEnv(out _);
        var (_, probeFile, probe) = CreateSocket(env, LinuxConstants.SOCK_DGRAM);

        var probeTarget = new IPEndPoint(ExternalIp, 0);
        Assert.Equal(0, await probe.ConnectAsync(probeFile, env.Task, probeTarget));

        var local = Assert.IsType<IPEndPoint>(probe.GetSockName(probeFile, env.Task).EndPoint);
        Assert.InRange(local.Port, 1, ushort.MaxValue);
        Assert.Equal(probeTarget, probe.GetPeerName(probeFile, env.Task).EndPoint);
        Assert.Empty(EgressDatagramsField(probe));
        Assert.Equal(-(int)Errno.EINVAL,
            await probe.SendAsync(probeFile, env.Task, new byte[] { 0x01 }, LinuxConstants.MSG_DONTWAIT));

        var (_, blockedFile, blocked) = CreateSocket(env, LinuxConstants.SOCK_DGRAM);
        Assert.Equal(-(int)Errno.EACCES,
            await blocked.ConnectAsync(blockedFile, env.Task, new IPEndPoint(IPAddress.Parse("169.254.1.1"), 0)));
    }

    [Fact]
    public async Task Ipv6MappedTcp_UsesIpv4EgressAndReportsMappedEndpoints()
    {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);
        using var env = NewPrivateEnv(out var ns);
        ns.EgressPolicy.EndpointResolver = (_, _) => (IPEndPoint)listener.LocalEndPoint!;
        ns.EgressPolicy.AllowHostLoopbackEndpoints = true;
        var (_, file, inode) = CreateSocket(env,
            LinuxConstants.SOCK_STREAM | LinuxConstants.SOCK_NONBLOCK, LinuxConstants.AF_INET6);

        Assert.Equal(new IPEndPoint(IPAddress.IPv6Any, 0), inode.GetSockName(file, env.Task).EndPoint);
        var target = new IPEndPoint(ExternalIp.MapToIPv6(), 443);
        var rc = await inode.ConnectAsync(file, env.Task, target);
        Assert.True(rc is 0 or -(int)Errno.EINPROGRESS, $"unexpected connect rc {rc}");
        WaitUntil(() => (inode.Poll(file, PollEvents.POLLOUT) & PollEvents.POLLOUT) != 0);
        using var accepted = listener.Accept();
        var local = Assert.IsType<IPEndPoint>(inode.GetSockName(file, env.Task).EndPoint);
        Assert.Equal(ns.PrivateIpv4Address.MapToIPv6(), local.Address);
        Assert.NotEqual(0, local.Port);
        Assert.Equal(target, inode.GetPeerName(file, env.Task).EndPoint);
        var value = new byte[4];
        Assert.Equal(0, inode.GetSocketOption(file, env.Task, LinuxConstants.SOL_SOCKET,
            LinuxConstants.SO_DOMAIN, value, out _));
        Assert.Equal(LinuxConstants.AF_INET6, BinaryPrimitives.ReadInt32LittleEndian(value));
    }

    [Fact]
    public async Task Ipv6Only_RejectsMappedDestinationsWithoutCreatingEgress()
    {
        using var env = NewPrivateEnv(out _);
        var (_, file, inode) = CreateSocket(env, LinuxConstants.SOCK_DGRAM, LinuxConstants.AF_INET6);
        Assert.Equal(0, inode.SetSocketOption(file, env.Task, LinuxConstants.IPPROTO_IPV6,
            LinuxConstants.IPV6_V6ONLY, BitConverter.GetBytes(1)));
        var endpoint = new IPEndPoint(ExternalIp.MapToIPv6(), 53);
        Assert.Equal(-(int)Errno.ENETUNREACH, await inode.ConnectAsync(file, env.Task, endpoint));
        Assert.Empty(EgressDatagramsField(inode));
    }

#if FIBER_GUEST_AARCH64
    [Theory]
    [InlineData(LinuxConstants.SO_RCVTIMEO)]
    [InlineData(LinuxConstants.SO_RCVTIMEO_NEW)]
    public void Aarch64SocketTimeout_RoundTripsTimeval64(int option)
    {
        using var env = new SyscallTestEnv(architecture: Fiberish.Core.GuestArchitecture.AArch64);
        env.Sm.NetworkMode = NetworkMode.Private;
        var (_, file, inode) = CreateSocket(env, LinuxConstants.SOCK_DGRAM);
        var input = new byte[16];
        BinaryPrimitives.WriteInt64LittleEndian(input, 2);
        BinaryPrimitives.WriteInt64LittleEndian(input.AsSpan(8), 345000);
        Assert.Equal(0, inode.SetSocketOption(file, env.Task, LinuxConstants.SOL_SOCKET, option, input));
        var output = new byte[16];
        Assert.Equal(0, inode.GetSocketOption(file, env.Task, LinuxConstants.SOL_SOCKET, option, output,
            out var written));
        Assert.Equal(16, written);
        Assert.Equal(input, output);
    }
#endif

    [Theory]
    [InlineData(LinuxConstants.SOCK_STREAM)]
    [InlineData(LinuxConstants.SOCK_DGRAM)]
    public async Task TailnetEgress_RefusalDoesNotFallBackToHost(uint socketType)
    {
        using var host = new Socket(AddressFamily.InterNetwork,
            socketType == LinuxConstants.SOCK_STREAM ? SocketType.Stream : SocketType.Dgram,
            socketType == LinuxConstants.SOCK_STREAM ? ProtocolType.Tcp : ProtocolType.Udp);
        host.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        if (socketType == LinuxConstants.SOCK_STREAM) host.Listen(1);
        var hostEndpoint = (IPEndPoint)host.LocalEndPoint!;
        using var env = NewPrivateEnv(out var ns);
        var transport = new RefusingTailnet();
        ns.Tailnet = transport;
        ns.EgressPolicy.EndpointResolver = (_, _) => hostEndpoint;
        ns.EgressPolicy.AllowHostLoopbackEndpoints = true;
        var (_, file, inode) = CreateSocket(env, socketType | LinuxConstants.SOCK_NONBLOCK);
        var peer = new IPEndPoint(IPAddress.Parse("100.64.0.42"), 443);
        Assert.Equal(-(int)Errno.ENETUNREACH, await inode.ConnectAsync(file, env.Task, peer));
        Assert.Equal(1, transport.OpenCount);
        Assert.False(host.Poll(0, SelectMode.SelectRead));
    }

    [Fact]
    public async Task TailnetEgress_PrivatePolicyStillPrecedesTransportSelection()
    {
        using var env = NewPrivateEnv(out var ns);
        var transport = new RefusingTailnet();
        ns.Tailnet = transport;
        ns.EgressPolicy.BlockedCidrs.Add(Ipv4Cidr.Parse("100.64.0.0/10"));
        var (_, file, inode) = CreateSocket(env, LinuxConstants.SOCK_STREAM | LinuxConstants.SOCK_NONBLOCK);
        Assert.Equal(-(int)Errno.EACCES, await inode.ConnectAsync(file, env.Task,
            new IPEndPoint(IPAddress.Parse("100.64.0.42"), 443)));
        Assert.Equal(0, transport.OpenCount);
    }

    [Fact]
    public async Task TailnetEgress_PublicTrafficRetainsPrivateNat()
    {
        using var env = NewPrivateEnv(out var ns);
        var transport = new RefusingTailnet();
        ns.Tailnet = transport;
        using var host = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        host.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        host.Listen(1);
        ns.EgressPolicy.EndpointResolver = (_, _) => (IPEndPoint)host.LocalEndPoint!;
        ns.EgressPolicy.AllowHostLoopbackEndpoints = true;
        var (_, file, inode) = CreateSocket(env, LinuxConstants.SOCK_STREAM | LinuxConstants.SOCK_NONBLOCK);
        var rc = await inode.ConnectAsync(file, env.Task, new IPEndPoint(ExternalIp, 443));
        Assert.True(rc is 0 or -(int)Errno.EINPROGRESS);
        WaitUntil(() => host.Poll(0, SelectMode.SelectRead));
        using var accepted = host.Accept();
        Assert.Equal(0, transport.OpenCount);
    }

    [Fact]
    public void TailnetEgress_DoesNotInheritHostTailnetDns()
    {
        Assert.Equal<string[]>(["192.0.2.53"], ContainerRuntimeService.SelectNativeTailnetDnsServers(
            ["100.100.100.100", "fd7a:115c:a1e0::53", "192.0.2.53"], android: false));
        Assert.Equal<string[]>(["8.8.8.8"], ContainerRuntimeService.SelectNativeTailnetDnsServers(
            ["100.100.100.100"], android: true));
    }

    private sealed class RefusingTailnet : IPrivateTailnetTransport
    {
        public int OpenCount { get; private set; }
        public int OpenStream(IPEndPoint guest, IPEndPoint remote, out IPrivateEgressStream? stream)
        {
            OpenCount++;
            stream = null;
            return -(int)Errno.ENETUNREACH;
        }

        public int OpenDatagram(IPEndPoint guest, IPEndPoint remote, out IPrivateEgressDatagram? datagram)
        {
            OpenCount++;
            datagram = null;
            return -(int)Errno.ENETUNREACH;
        }

        public void Dispose() { }
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    private static SyscallTestEnv NewPrivateEnv(out LoopbackNetNamespace ns)
    {
        var env = new SyscallTestEnv();
        env.Sm.NetworkMode = NetworkMode.Private;
        ns = env.Sm.GetOrCreatePrivateNetNamespace();
        return env;
    }

    private static (int Fd, LinuxFile File, NetstackSocketInode Inode) CreateSocket(SyscallTestEnv env, uint type, uint family = LinuxConstants.AF_INET)
    {
        var fd = env.Invoke("SysSocket", family, type, 0);
        Assert.True(fd >= 0, $"socket() failed with {fd}");
        var file = env.Sm.GetFD(fd)!;
        return (fd, file, Assert.IsType<NetstackSocketInode>(file.OpenedInode));
    }

    private static object? EgressStreamField(NetstackSocketInode inode)
    {
        return PrivateField(inode, "_egressStream");
    }

    private static IEnumerable EgressDatagramsField(NetstackSocketInode inode)
    {
        return (IEnumerable)PrivateField(inode, "_egressDatagrams")!;
    }

    private static object? PrivateField(NetstackSocketInode inode, string name)
    {
        return typeof(NetstackSocketInode)
            .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(inode);
    }

    private static void WaitUntil(Func<bool> condition, int timeoutMs = 5000)
    {
        var elapsed = Stopwatch.StartNew();
        while (elapsed.ElapsedMilliseconds < timeoutMs)
        {
            if (condition()) return;
            Thread.Sleep(5);
        }

        Assert.Fail($"condition not met within {timeoutMs} ms");
    }
}
