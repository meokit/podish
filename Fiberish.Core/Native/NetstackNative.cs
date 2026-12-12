using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Fiberish.Core.Native;

internal static partial class NetstackNative
{
    private const string LibName = "fiberish_netstack";

#pragma warning disable CA2255
    [ModuleInitializer]
    internal static void Initialize()
    {
        NativeLibraryResolver.Register(typeof(NetstackNative), LibName);
    }
#pragma warning restore CA2255

    [LibraryImport(LibName, EntryPoint = "fiber_native_tailnet_supported")]
    internal static partial int NativeTailnetSupported();

    [LibraryImport(LibName, EntryPoint = "fiber_native_tailnet_start")]
    internal static partial nuint NativeTailnetStart();

    [LibraryImport(LibName, EntryPoint = "fiber_native_tailnet_status")]
    internal static unsafe partial int NativeTailnetStatus(nuint session, byte* output, nuint capacity);

    [LibraryImport(LibName, EntryPoint = "fiber_native_tailnet_stop")]
    internal static partial void NativeTailnetStop(nuint session);

    [LibraryImport(LibName, EntryPoint = "fiber_native_tailnet_open")]
    internal static partial nuint NativeTailnetOpen(nuint session, uint ip, ushort port, int udp);

    [LibraryImport(LibName, EntryPoint = "fiber_native_tailnet_poll")]
    internal static partial int NativeTailnetPoll(nuint flow);

    [LibraryImport(LibName, EntryPoint = "fiber_native_tailnet_send")]
    internal static unsafe partial int NativeTailnetSend(nuint flow, byte* data, nuint length);

    [LibraryImport(LibName, EntryPoint = "fiber_native_tailnet_recv")]
    internal static unsafe partial int NativeTailnetReceive(nuint flow, byte* output, nuint capacity);

    [LibraryImport(LibName, EntryPoint = "fiber_native_tailnet_close")]
    internal static partial void NativeTailnetClose(nuint flow);

    [LibraryImport(LibName, EntryPoint = "fiber_derp_frame_decode")]
    internal static unsafe partial int DerpFrameDecode(byte* input, nuint length, out byte kind);

    [LibraryImport(LibName, EntryPoint = "fiber_derp_frame_encode")]
    internal static unsafe partial int DerpFrameEncode(byte kind, byte* payload, nuint length, byte* output, nuint capacity);

    [LibraryImport(LibName, EntryPoint = "fiber_derp_session_create")]
    internal static partial nuint DerpSessionCreate();

    [LibraryImport(LibName, EntryPoint = "fiber_derp_session_destroy")]
    internal static partial void DerpSessionDestroy(nuint handle);

    [LibraryImport(LibName, EntryPoint = "fiber_derp_session_receive")]
    internal static unsafe partial int DerpSessionReceive(nuint handle, byte* input, nuint length,
        byte* output, nuint capacity, out nuint written);

    [LibraryImport(LibName, EntryPoint = "fiber_derp_session_ready")]
    internal static partial int DerpSessionReady(nuint handle);

    [LibraryImport(LibName, EntryPoint = "fiber_derp_session_ping")]
    internal static unsafe partial int DerpSessionPing(nuint handle, byte* output, nuint capacity);

    [LibraryImport(LibName, EntryPoint = "fiber_wg_public_key")]
    internal static unsafe partial int WgPublicKey(byte* local, byte* output);

    [LibraryImport(LibName, EntryPoint = "fiber_wg_peer_add")]
    internal static unsafe partial nuint WgPeerAdd(byte* local, byte* remote, byte* psk, ushort keepalive, uint index);

    [LibraryImport(LibName, EntryPoint = "fiber_wg_peer_destroy")]
    internal static partial void WgPeerDestroy(nuint handle);

    [LibraryImport(LibName, EntryPoint = "fiber_wg_encapsulate")]
    internal static unsafe partial int WgEncapsulate(nuint handle, byte* input, nuint length, byte* output, nuint capacity, out nuint written);

    [LibraryImport(LibName, EntryPoint = "fiber_wg_decapsulate")]
    internal static unsafe partial int WgDecapsulate(nuint handle, byte* input, nuint length, byte* output, nuint capacity, out nuint written);

    [LibraryImport(LibName, EntryPoint = "fiber_wg_tick")]
    internal static unsafe partial int WgTick(nuint handle, byte* output, nuint capacity, out nuint written);

    [LibraryImport(LibName, EntryPoint = "fiber_control_codec_self_test")]
    internal static partial int ControlCodecSelfTest();

    [LibraryImport(LibName, EntryPoint = "fiber_ctl_start")]
    internal static unsafe partial nuint ControlStart(byte* identity, nuint identityLen, byte* controlPublic,
        byte* auth, nuint authLen, byte* authority, nuint authorityLen, byte* hostname, nuint hostnameLen);

    [LibraryImport(LibName, EntryPoint = "fiber_ctl_init_copy")]
    internal static unsafe partial int ControlInitCopy(nuint handle, byte* output, nuint capacity, out nuint written);

    [LibraryImport(LibName, EntryPoint = "fiber_ctl_public_copy")]
    internal static unsafe partial int ControlPublicCopy(nuint handle, byte* output, nuint capacity, out nuint written);

    [LibraryImport(LibName, EntryPoint = "fiber_ctl_private_copy")]
    internal static unsafe partial int ControlPrivateCopy(nuint handle, byte* output, nuint capacity, out nuint written);

    [LibraryImport(LibName, EntryPoint = "fiber_ctl_poll")]
    internal static unsafe partial int ControlPoll(nuint handle, int transport, byte* input, nuint inputLen,
        byte* output, nuint capacity, out nuint written);

    [LibraryImport(LibName, EntryPoint = "fiber_ctl_netmap_copy")]
    internal static unsafe partial int ControlNetmapCopy(nuint handle, byte* output, nuint capacity, out nuint written);

    [LibraryImport(LibName, EntryPoint = "fiber_ctl_dns_copy")]
    internal static unsafe partial int ControlDnsCopy(nuint handle, byte* output, nuint capacity, out nuint written);

    [LibraryImport(LibName, EntryPoint = "fiber_ctl_error_copy")]
    internal static unsafe partial int ControlErrorCopy(nuint handle, byte* output, nuint capacity, out nuint written);

    [LibraryImport(LibName, EntryPoint = "fiber_ctl_auth_url_copy")]
    internal static unsafe partial int ControlAuthUrlCopy(nuint handle, byte* output, nuint capacity, out nuint written);

    [LibraryImport(LibName, EntryPoint = "fiber_ctl_auth_followup")]
    internal static partial int ControlAuthFollowup(nuint handle);

    [LibraryImport(LibName, EntryPoint = "fiber_ctl_stop")]
    internal static partial int ControlStop(nuint handle);

    // Snapshot relay constructors remain qualification-only. The strict live
    // relay and DNS are also available in the explicit Browser preview build.
    // Keep the declarations aligned with the matching Rust features.
#if PODISH_QUALIFICATION || PODISH_BROWSER_TAILNET
    [LibraryImport(LibName, EntryPoint = "fiber_ctl_live_status")]
    internal static partial int ControlLiveStatus(nuint handle);

    [LibraryImport(LibName, EntryPoint = "fiber_tailnet_create_live")]
    internal static unsafe partial nuint TailnetCreateLive(nuint controlHandle, uint region, byte* exitNodePublic);

    [LibraryImport(LibName, EntryPoint = "fiber_tailnet_revoke")]
    internal static partial void TailnetRevoke(nuint handle);
#endif

#if PODISH_QUALIFICATION
    [LibraryImport(LibName, EntryPoint = "fiber_tailnet_create")]
    internal static partial nuint TailnetCreate(nuint controlHandle, uint region);

    [LibraryImport(LibName, EntryPoint = "fiber_tailnet_create_exit")]
    internal static unsafe partial nuint TailnetCreateExit(nuint controlHandle, uint region, byte* exitNodePublic);
#endif

#if PODISH_QUALIFICATION || PODISH_BROWSER_TAILNET
    [LibraryImport(LibName, EntryPoint = "fiber_tailnet_step")]
    internal static unsafe partial int TailnetStep(nuint handle, ulong netns, int transport,
        byte* input, nuint inputLen, long nowMs, byte* output, nuint capacity, out nuint written);

#endif

#if !PODISH_QUALIFICATION
    // Non-qualification builds cannot construct a snapshot-only relay.
    internal static nuint TailnetCreate(nuint controlHandle, uint region) => 0;

    internal static unsafe nuint TailnetCreateExit(nuint controlHandle, uint region, byte* exitNodePublic) => 0;
#endif

#if !PODISH_QUALIFICATION && !PODISH_BROWSER_TAILNET
    internal static unsafe int TailnetStep(nuint handle, ulong netns, int transport,
        byte* input, nuint inputLen, long nowMs, byte* output, nuint capacity, out nuint written)
    {
        written = 0;
        return -95; // ENOTSUP
    }

#endif

    [LibraryImport(LibName, EntryPoint = "fiber_tailnet_destroy")]
    internal static partial void TailnetDestroy(nuint handle);

    [LibraryImport(LibName, EntryPoint = "fiber_tailnet_stats")]
    internal static unsafe partial int TailnetStats(nuint handle, byte* output, nuint capacity, out nuint written);

    [LibraryImport(LibName, EntryPoint = "fiber_wg_self_test")]
    internal static partial int WgSelfTest();

    [LibraryImport(LibName, EntryPoint = "fiber_netns_set_notify_callback")]
    internal static partial int SetNotifyCallback(ulong handle, nint cb, nint userdata);

    [LibraryImport(LibName, EntryPoint = "fiber_netns_clear_notify")]
    internal static partial int ClearNotify(ulong handle);

    [LibraryImport(LibName, EntryPoint = "fiber_netns_create_loopback")]
    internal static partial ulong CreateLoopback(uint ipv4Be, byte prefixLen);

    [LibraryImport(LibName, EntryPoint = "fiber_netns_create_tunnel")]
    internal static partial ulong CreateTunnel(uint ipv4Be, byte prefixLen, ushort mtu);

    [LibraryImport(LibName, EntryPoint = "fiber_netns_tunnel_rx")]
    internal static unsafe partial int TunnelRx(ulong netnsHandle, byte* packet, nuint len);

    [LibraryImport(LibName, EntryPoint = "fiber_netns_tunnel_tx")]
    internal static unsafe partial int TunnelTx(ulong netnsHandle, byte* buffer, nuint capacity, out nuint length);

    [LibraryImport(LibName, EntryPoint = "fiber_netns_destroy")]
    internal static partial int Destroy(ulong handle);

    [LibraryImport(LibName, EntryPoint = "fiber_netns_get_ipv4")]
    internal static partial int GetIpv4(ulong handle, out uint ipv4Be, out byte prefixLen);

    [LibraryImport(LibName, EntryPoint = "fiber_netns_poll")]
    internal static partial int Poll(ulong handle, long nowMillis, out long nextPollMillis);

    [LibraryImport(LibName, EntryPoint = "fiber_netns_allocate_ephemeral_port")]
    internal static partial int AllocateEphemeralPort(ulong handle, out ushort port);

    [LibraryImport(LibName, EntryPoint = "fiber_netns_reserve_tcp_port")]
    internal static partial int ReserveTcpPort(ulong handle, ushort port);

    [LibraryImport(LibName, EntryPoint = "fiber_netns_release_tcp_port")]
    internal static partial int ReleaseTcpPort(ulong handle, ushort port);

    [LibraryImport(LibName, EntryPoint = "fiber_tcp_stream_create")]
    internal static partial ulong CreateTcpStream(ulong netnsHandle);

    [LibraryImport(LibName, EntryPoint = "fiber_tcp_stream_create_sized")]
    internal static partial ulong CreateTcpStreamSized(ulong netnsHandle, nuint sendBytes, nuint recvBytes);

    [LibraryImport(LibName, EntryPoint = "fiber_tcp_listener_create")]
    internal static partial ulong CreateTcpListener(ulong netnsHandle);

    [LibraryImport(LibName, EntryPoint = "fiber_tcp_listener_create_sized")]
    internal static partial ulong CreateTcpListenerSized(ulong netnsHandle, nuint sendBytes, nuint recvBytes);

    [LibraryImport(LibName, EntryPoint = "fiber_udp_socket_create")]
    internal static partial ulong CreateUdpSocket(ulong netnsHandle);

    [LibraryImport(LibName, EntryPoint = "fiber_udp_socket_create_sized")]
    internal static partial ulong CreateUdpSocketSized(ulong netnsHandle, nuint sendBytes, nuint recvBytes);

    [LibraryImport(LibName, EntryPoint = "fiber_socket_set_buffers")]
    internal static partial int SocketSetBuffers(ulong netnsHandle, ulong socketHandle, nuint sendBytes,
        nuint recvBytes);

    [LibraryImport(LibName, EntryPoint = "fiber_socket_get_buffers")]
    internal static partial int SocketGetBuffers(ulong netnsHandle, ulong socketHandle, out nuint sendBytes,
        out nuint recvBytes);

    [LibraryImport(LibName, EntryPoint = "fiber_tcp_stream_set_nodelay")]
    internal static partial int TcpStreamSetNoDelay(ulong netnsHandle, ulong socketHandle, int enabled);

    [LibraryImport(LibName, EntryPoint = "fiber_tcp_stream_get_nodelay")]
    internal static partial int TcpStreamGetNoDelay(ulong netnsHandle, ulong socketHandle);

    [LibraryImport(LibName, EntryPoint = "fiber_tcp_stream_set_keepalive")]
    internal static partial int TcpStreamSetKeepAlive(ulong netnsHandle, ulong socketHandle, long intervalMillis);

    [LibraryImport(LibName, EntryPoint = "fiber_tcp_stream_get_keepalive")]
    internal static partial int TcpStreamGetKeepAlive(ulong netnsHandle, ulong socketHandle,
        out long intervalMillis);

    [LibraryImport(LibName, EntryPoint = "fiber_tcp_stream_abort")]
    internal static partial int TcpStreamAbort(ulong netnsHandle, ulong socketHandle);

    [LibraryImport(LibName, EntryPoint = "fiber_netns_join_multicast")]
    internal static partial int JoinMulticast(ulong netnsHandle, uint groupIpv4Be);

    [LibraryImport(LibName, EntryPoint = "fiber_netns_leave_multicast")]
    internal static partial int LeaveMulticast(ulong netnsHandle, uint groupIpv4Be);

    [LibraryImport(LibName, EntryPoint = "fiber_tcp_listener_listen")]
    internal static partial int
        TcpListenerListen(ulong netnsHandle, ulong socketHandle, ushort localPort, uint backlog);

    [LibraryImport(LibName, EntryPoint = "fiber_tcp_listener_get_local_port")]
    internal static partial int
        TcpListenerGetLocalPort(ulong netnsHandle, ulong socketHandle, out ushort localPort);

    [LibraryImport(LibName, EntryPoint = "fiber_tcp_stream_connect")]
    internal static partial int TcpStreamConnect(ulong netnsHandle, ulong socketHandle, uint remoteIpv4Be,
        ushort remotePort);

    [LibraryImport(LibName, EntryPoint = "fiber_tcp_listener_accept")]
    internal static partial int
        TcpListenerAccept(ulong netnsHandle, ulong socketHandle, out ulong acceptedSocketHandle);

    [LibraryImport(LibName, EntryPoint = "fiber_tcp_stream_send")]
    internal static unsafe partial int TcpStreamSend(ulong netnsHandle, ulong socketHandle, byte* data, nuint len,
        out nuint written);

    [LibraryImport(LibName, EntryPoint = "fiber_tcp_stream_recv")]
    internal static unsafe partial int TcpStreamRecv(ulong netnsHandle, ulong socketHandle, byte* buffer, nuint len,
        out nuint read);

    [LibraryImport(LibName, EntryPoint = "fiber_tcp_stream_peek")]
    internal static unsafe partial int TcpStreamPeek(ulong netnsHandle, ulong socketHandle, byte* buffer, nuint len,
        out nuint read);

    [LibraryImport(LibName, EntryPoint = "fiber_tcp_stream_can_read")]
    internal static partial int TcpStreamCanRead(ulong netnsHandle, ulong socketHandle);

    [LibraryImport(LibName, EntryPoint = "fiber_tcp_stream_can_write")]
    internal static partial int TcpStreamCanWrite(ulong netnsHandle, ulong socketHandle);

    [LibraryImport(LibName, EntryPoint = "fiber_tcp_stream_send_available")]
    internal static partial int TcpStreamSendAvailable(ulong netnsHandle, ulong socketHandle);

    [LibraryImport(LibName, EntryPoint = "fiber_tcp_stream_may_read")]
    internal static partial int TcpStreamMayRead(ulong netnsHandle, ulong socketHandle);

    [LibraryImport(LibName, EntryPoint = "fiber_tcp_stream_may_write")]
    internal static partial int TcpStreamMayWrite(ulong netnsHandle, ulong socketHandle);

    [LibraryImport(LibName, EntryPoint = "fiber_tcp_stream_close")]
    internal static partial int TcpStreamClose(ulong netnsHandle, ulong socketHandle);

    [LibraryImport(LibName, EntryPoint = "fiber_netns_checkpoint_fresh_empty")]
    internal static partial int CheckpointFreshEmpty(ulong netnsHandle);

    [LibraryImport(LibName, EntryPoint = "fiber_netns_checkpoint_aggregate")]
    internal static unsafe partial int CheckpointAggregate(ulong netnsHandle, ulong* listeners, nuint listenerCount,
        ulong* udp, nuint udpCount, ushort* ports, nuint portCount, out ushort cursor);

    [LibraryImport(LibName, EntryPoint = "fiber_netns_checkpoint_aggregate_reason")]
    internal static unsafe partial int CheckpointAggregateReason(ulong netnsHandle, ulong* listeners, nuint listenerCount,
        ulong* udp, nuint udpCount, ushort* ports, nuint portCount);

    [LibraryImport(LibName, EntryPoint = "fiber_netns_checkpoint_install_cursor")]
    internal static unsafe partial int CheckpointInstallCursor(ulong netnsHandle, ulong* listeners, nuint listenerCount,
        ulong* udp, nuint udpCount, ushort* ports, nuint portCount, ushort cursor);

    [LibraryImport(LibName, EntryPoint = "fiber_tcp_listener_checkpoint_fresh")]
    internal static partial int TcpListenerCheckpointFresh(ulong netnsHandle, ulong socketHandle);

    [LibraryImport(LibName, EntryPoint = "fiber_tcp_listener_checkpoint_empty")]
    internal static partial int TcpListenerCheckpointEmpty(ulong netnsHandle, ulong socketHandle);

    [LibraryImport(LibName, EntryPoint = "fiber_tcp_listener_accept_pending")]
    internal static partial int TcpListenerAcceptPending(ulong netnsHandle, ulong socketHandle);

    [LibraryImport(LibName, EntryPoint = "fiber_socket_close")]
    internal static partial int CloseSocket(ulong netnsHandle, ulong socketHandle);

    [LibraryImport(LibName, EntryPoint = "fiber_tcp_stream_state")]
    internal static partial int TcpStreamState(ulong netnsHandle, ulong socketHandle);

    [LibraryImport(LibName, EntryPoint = "fiber_tcp_stream_get_local_endpoint")]
    internal static partial int TcpStreamGetLocalEndpoint(ulong netnsHandle, ulong socketHandle, out uint ipv4Be,
        out ushort port);

    [LibraryImport(LibName, EntryPoint = "fiber_tcp_stream_get_remote_endpoint")]
    internal static partial int TcpStreamGetRemoteEndpoint(ulong netnsHandle, ulong socketHandle, out uint ipv4Be,
        out ushort port);

    [LibraryImport(LibName, EntryPoint = "fiber_udp_socket_bind")]
    internal static partial int UdpSocketBind(ulong netnsHandle, ulong socketHandle, ushort localPort);

    [LibraryImport(LibName, EntryPoint = "fiber_udp_socket_send_to")]
    internal static unsafe partial int UdpSocketSendTo(ulong netnsHandle, ulong socketHandle, uint remoteIpv4Be,
        ushort remotePort, byte* data, nuint len, out nuint written);

    [LibraryImport(LibName, EntryPoint = "fiber_udp_socket_recv_from")]
    internal static unsafe partial int UdpSocketRecvFrom(ulong netnsHandle, ulong socketHandle, byte* buffer, nuint len,
        out nuint read, out uint ipv4Be, out ushort port);

    [LibraryImport(LibName, EntryPoint = "fiber_udp_socket_checkpoint_empty")]
    internal static partial int UdpSocketCheckpointEmpty(ulong netnsHandle, ulong socketHandle);

    [LibraryImport(LibName, EntryPoint = "fiber_udp_socket_can_read")]
    internal static partial int UdpSocketCanRead(ulong netnsHandle, ulong socketHandle);

    [LibraryImport(LibName, EntryPoint = "fiber_udp_socket_can_write")]
    internal static partial int UdpSocketCanWrite(ulong netnsHandle, ulong socketHandle);

    [LibraryImport(LibName, EntryPoint = "fiber_udp_socket_get_local_endpoint")]
    internal static partial int UdpSocketGetLocalEndpoint(ulong netnsHandle, ulong socketHandle, out uint ipv4Be,
        out ushort port);

    [LibraryImport(LibName, EntryPoint = "fiber_netns_dns_configure")]
    internal static unsafe partial int NetnsDnsConfigure(ulong handle, byte* config, nuint length);

    [LibraryImport(LibName, EntryPoint = "fiber_netns_dns_stats")]
    internal static unsafe partial int NetnsDnsStats(ulong handle, byte* output, nuint capacity, out nuint written);

    [LibraryImport(LibName, EntryPoint = "fiber_netns_tunnel_set_default_gateway")]
    internal static partial int TunnelSetDefaultGateway(ulong handle, uint gatewayBe);

    [LibraryImport(LibName, EntryPoint = "fiber_icmp_socket_create_sized")]
    internal static partial ulong CreateIcmpSocketSized(ulong handle, nuint sendBytes, nuint recvBytes);

    [LibraryImport(LibName, EntryPoint = "fiber_icmp_socket_bind")]
    internal static partial int IcmpSocketBind(ulong handle, ulong socket, ushort ident);

    [LibraryImport(LibName, EntryPoint = "fiber_icmp_socket_send_to")]
    internal static unsafe partial int IcmpSocketSendTo(ulong handle, ulong socket, uint ipv4Be,
        byte* data, nuint len, out nuint written);

    [LibraryImport(LibName, EntryPoint = "fiber_icmp_socket_recv_from")]
    internal static unsafe partial int IcmpSocketRecvFrom(ulong handle, ulong socket, byte* data,
        nuint len, out nuint read, out uint ipv4Be);

    [LibraryImport(LibName, EntryPoint = "fiber_icmp_socket_can_read")]
    internal static partial int IcmpSocketCanRead(ulong handle, ulong socket);

    [LibraryImport(LibName, EntryPoint = "fiber_icmp_socket_can_write")]
    internal static partial int IcmpSocketCanWrite(ulong handle, ulong socket);

    [LibraryImport(LibName, EntryPoint = "fiber_icmp_socket_get_local_endpoint")]
    internal static partial int IcmpSocketGetLocalEndpoint(ulong handle, ulong socket, out uint ipv4Be, out ushort ident);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void NetnsNotifyCallback(nint userdata);
}
