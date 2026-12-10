using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.JavaScript;
using System.Text;
using Fiberish.Core.Native;

namespace Podish.Browser;

public static partial class BrowserExports
{
    // A standalone in-memory test: no guest, OS socket, or host transport.
#if PODISH_QUALIFICATION
    [JSExport]
#endif
    public static unsafe string RunTunnelSelfTest()
    {
        const uint localIp = 0x0a400002;
        const uint remoteIp = 0x0a400001;
        const ushort mtu = 1280;
        const ushort identifier = 0x1234;
        const ushort sequence = 7;
        ulong handle = 0;
        var entryPoint = "fiber_netns_create_tunnel";

        string Check()
        {
            handle = NetstackNative.CreateTunnel(localIp, 24, mtu);
            if (handle == 0) return "FAIL create_tunnel returned 0";

            ReadOnlySpan<byte> payload = "tunnel-echo"u8;
            var packet = new byte[28 + payload.Length];
            packet[0] = 0x45;
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), (ushort)packet.Length);
            packet[8] = 64;
            packet[9] = 1;
            BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(12), remoteIp);
            BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(16), localIp);
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(10), TunnelChecksum(packet.AsSpan(0, 20)));
            packet[20] = 8;
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(24), identifier);
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(26), sequence);
            payload.CopyTo(packet.AsSpan(28));
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(22), TunnelChecksum(packet.AsSpan(20)));

            var buffer = new byte[mtu];
            nuint length;
            fixed (byte* input = packet)
            fixed (byte* output = buffer)
            {
                entryPoint = "fiber_netns_tunnel_rx";
                var rc = NetstackNative.TunnelRx(handle, input, (nuint)packet.Length);
                if (rc != 0) return $"FAIL tunnel_rx rc={rc}";
                entryPoint = "fiber_netns_poll";
                rc = NetstackNative.Poll(handle, 1, out _);
                if (rc != 0) return $"FAIL poll rc={rc}";
                entryPoint = "fiber_netns_tunnel_tx";
                rc = NetstackNative.TunnelTx(handle, output, (nuint)buffer.Length, out length);
                if (rc != 1 || length != (nuint)packet.Length)
                    return $"FAIL tunnel_tx rc={rc} bytes={length}";
            }

            var reply = buffer.AsSpan(0, (int)length);
            if (reply[0] != 0x45 || BinaryPrimitives.ReadUInt16BigEndian(reply[2..]) != reply.Length ||
                reply[9] != 1 || BinaryPrimitives.ReadUInt32BigEndian(reply[12..]) != localIp ||
                BinaryPrimitives.ReadUInt32BigEndian(reply[16..]) != remoteIp ||
                TunnelChecksum(reply[..20]) != 0)
                return "FAIL invalid IPv4 echo reply header";
            if (reply[20] != 0 || reply[21] != 0 ||
                BinaryPrimitives.ReadUInt16BigEndian(reply[24..]) != identifier ||
                BinaryPrimitives.ReadUInt16BigEndian(reply[26..]) != sequence ||
                !reply[28..].SequenceEqual(payload) || TunnelChecksum(reply[20..]) != 0)
                return "FAIL invalid ICMP echo reply";
            return $"PASS tunnel-echo bytes={length} payload=tunnel-echo";
        }

        string FormatFailure(Exception ex) =>
            ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException
                ? $"FAIL entrypoint {entryPoint}: {ex.GetType().Name}: {ex.Message}"
                : $"FAIL {entryPoint}: {ex.GetType().Name}: {ex.Message}";

        string result;
        try
        {
            result = Check();
        }
        catch (Exception ex)
        {
            result = FormatFailure(ex);
        }

        if (handle != 0)
        {
            entryPoint = "fiber_netns_destroy";
            try
            {
                var rc = NetstackNative.Destroy(handle);
                if (rc != 0) result = $"FAIL destroy rc={rc}; {result}";
            }
            catch (Exception ex)
            {
                result = $"{FormatFailure(ex)}; {result}";
            }
        }
        return result;
    }

    // Virtual tailnet DNS (MagicDNS + forwarding) inside a tunnel namespace:
    // no host socket, no full guest, no external network. A real namespace UDP
    // socket plays the guest; the probe plays the upstream resolver that the
    // selected exit would otherwise reach.
#if PODISH_QUALIFICATION
    [JSExport]
#endif
    public static unsafe string RunNetnsDnsSelfTest()
    {
        const uint localIp = 0x0a580002;
        const ushort mtu = 1280;
        ulong handle = 0;
        ulong socket = 0;
        var entryPoint = "fiber_netns_create_tunnel";
        const string config = """
            {"MagicDNS":true,"BaseDomain":"podish.test","Nameservers":["8.8.8.8"],
             "Self":{"Name":"guest.podish.test","IPv4":"100.64.0.2"},
             "Peers":[{"Names":["echo.podish.test","podish-official-echo"],"IPv4":"100.64.0.21"}]}
            """;

        string Check()
        {
            handle = NetstackNative.CreateTunnel(localIp, 24, mtu);
            if (handle == 0) return "FAIL create_tunnel returned 0";
            var cfg = Encoding.UTF8.GetBytes(config);
            fixed (byte* c = cfg)
            {
                entryPoint = "fiber_netns_dns_configure";
                var rc = NetstackNative.NetnsDnsConfigure(handle, c, (nuint)cfg.Length);
                if (rc != 0) return $"FAIL dns_configure rc={rc}";
            }
            entryPoint = "fiber_netns_tunnel_set_default_gateway";
            if (NetstackNative.TunnelSetDefaultGateway(handle, 0x0a580001) != 0)
                return "FAIL default gateway";
            entryPoint = "fiber_udp_socket_create_sized";
            socket = NetstackNative.CreateUdpSocketSized(handle, 4096, 4096);
            if (socket == 0) return "FAIL udp socket";
            if (NetstackNative.UdpSocketBind(handle, socket, 0) != 0) return "FAIL udp bind";
            entryPoint = "fiber_udp_socket_get_local_endpoint";
            if (NetstackNative.UdpSocketGetLocalEndpoint(handle, socket, out _, out var localPort) != 0)
                return "FAIL local endpoint";
            if (localPort == 0) return "FAIL ephemeral port";

            // Short MagicDNS name: answered entirely inside the namespace.
            var query = DnsQuery(0x1234, "echo", 1);
            var sent = DnsSend(handle, socket, query, 10, entryPoint, out var txRc);
            if (sent is not null) return $"FAIL magic egress rc={txRc}";
            var reply = DnsRecv(handle, socket, entryPoint, out var remote, out var remotePort);
            var answer = DnsAnswer(reply, 0x1234, out var problem);
            if (answer != 0x64400015 || problem != "")
                return $"FAIL magic answer {answer:x8}: {problem} len={reply?.Length} head={(reply is null ? "" : Convert.ToHexString(reply.AsSpan(0, Math.Min(40, reply.Length))))} remote={remote:x8}:{remotePort} txRc={txRc} canRead={NetstackNative.UdpSocketCanRead(handle, socket)} stats={DnsStats(handle, entryPoint)}";


            // Full name and self name share the same table.
            sent = DnsSend(handle, socket, DnsQuery(0x2345, "podish-official-echo.podish.test", 1), 20, entryPoint, out _);
            reply = DnsRecv(handle, socket, entryPoint, out _, out _);
            if (sent is not null || DnsAnswer(reply, 0x2345, out problem) != 0x64400015)
                return $"FAIL full-name answer: {problem}";

            // Unknown name inside the tailnet zone is authoritative NXDOMAIN.
            sent = DnsSend(handle, socket, DnsQuery(0x3456, "missing.podish.test", 1), 30, entryPoint, out _);
            reply = DnsRecv(handle, socket, entryPoint, out _, out _);
            if (sent is not null || reply is null || (reply[3] & 0x0f) != 3)
                return "FAIL expected NXDOMAIN";

            // Public name: rewritten to the netmap resolver and left to the exit.
            sent = DnsSend(handle, socket, DnsQuery(0x4567, "example.com", 1), 40, entryPoint, out _);
            if (sent is null) return "FAIL forward did not leave the namespace";
            if (!sent.AsSpan(16, 4).SequenceEqual(new byte[] { 8, 8, 8, 8 }) ||
                BinaryPrimitives.ReadUInt16BigEndian(sent.AsSpan(22)) != 53)
                return "FAIL forwarded query shape";
            if (!sent.AsSpan(12, 4).SequenceEqual(new byte[] { 10, 88, 0, 2 }))
                return "FAIL forwarded source";

            // Play the upstream resolver: deliver an A answer, expect MagicDNS relay.
            var upstream = DnsQuery(0x4567, "example.com", 1);
            upstream[2] = 0x81;
            upstream[3] = 0x80;
            BinaryPrimitives.WriteUInt16BigEndian(upstream.AsSpan(6), 1);
            var record = new byte[] { 0xc0, 0x0c, 0, 1, 0, 1, 0, 0, 0, 30, 0, 4, 93, 184, 216, 34 };
            var withAnswer = upstream.Concat(record).ToArray();
            var upstreamPacket = UdpPacket(0x08080808, localIp, 53, localPort, withAnswer);
            fixed (byte* input = upstreamPacket)
            {
                entryPoint = "fiber_netns_tunnel_rx";
                if (NetstackNative.TunnelRx(handle, input, (nuint)upstreamPacket.Length) != 0)
                    return "FAIL upstream injection";
            }
            NetstackNative.Poll(handle, 50, out _);
            reply = DnsRecv(handle, socket, entryPoint, out _, out _);
            if (reply is null || BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(0)) != 0x4567 ||
                !reply.AsSpan(reply.Length - 4).SequenceEqual(new byte[] { 93, 184, 216, 34 }))
                return "FAIL upstream relay";

            var stats = new byte[512];
            nuint written;
            fixed (byte* p = stats)
            {
                entryPoint = "fiber_netns_dns_stats";
                if (NetstackNative.NetnsDnsStats(handle, p, (nuint)stats.Length, out written) != 0)
                    return "FAIL dns_stats";
            }
            var text = Encoding.UTF8.GetString(stats, 0, (int)written);
            foreach (var field in new[] { "\"magicDns\":true", "\"nxdomain\":1", "\"upstreamAnswers\":1" })
                if (!text.Contains(field, StringComparison.Ordinal))
                    return $"FAIL stats missing {field}: {text}";
            return $"PASS netns-dns magic=100.64.0.21 forwarded=example.com nxdomain=1 names={text}";
        }

        string FormatFailure(Exception ex) =>
            ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException
                ? $"FAIL entrypoint {entryPoint}: {ex.GetType().Name}: {ex.Message}"
                : $"FAIL {entryPoint}: {ex.GetType().Name}: {ex.Message}";

        string result;
        try
        {
            result = Check();
        }
        catch (Exception ex)
        {
            result = FormatFailure(ex);
        }
        if (socket != 0) NetstackNative.CloseSocket(handle, socket);
        if (handle != 0)
        {
            entryPoint = "fiber_netns_destroy";
            if (NetstackNative.Destroy(handle) != 0) result = $"FAIL destroy; {result}";
        }
        return result;
    }

    private static unsafe string DnsStats(ulong handle, string entryPoint)
    {
        var buffer = new byte[512];
        fixed (byte* p = buffer)
        {
            entryPoint = "fiber_netns_dns_stats";
            if (NetstackNative.NetnsDnsStats(handle, p, (nuint)buffer.Length, out var written) != 0)
                return "stats-fail";
            return Encoding.UTF8.GetString(buffer, 0, (int)written);
        }
    }

    // Returns the tunnel egress packet (null when nothing left the namespace).
    private static unsafe byte[]? DnsSend(ulong handle, ulong socket, byte[] query, long nowMs, string entryPoint, out int txRc)
    {
        nuint written;
        fixed (byte* p = query)
        {
            entryPoint = "fiber_udp_socket_send_to";
            if (NetstackNative.UdpSocketSendTo(handle, socket, 0x64646464, 53, p, (nuint)query.Length,
                    out written) != 0)
                throw new InvalidOperationException("udp send_to failed");
        }
        NetstackNative.Poll(handle, nowMs, out _);
        var buffer = new byte[1280];
        nuint length;
        fixed (byte* p = buffer)
        {
            entryPoint = "fiber_netns_tunnel_tx";
            var rc = NetstackNative.TunnelTx(handle, p, (nuint)buffer.Length, out length);
            txRc = rc;
            if (rc == 0) return null;
            if (rc != 1) throw new InvalidOperationException($"tunnel_tx rc={rc}");
        }
        return buffer.AsSpan(0, (int)length).ToArray();
    }

    private static unsafe byte[]? DnsRecv(ulong handle, ulong socket, string entryPoint,
        out uint remote, out ushort port)
    {
        NetstackNative.Poll(handle, 100, out _);
        NetstackNative.Poll(handle, 101, out _);
        var buffer = new byte[1500];
        nuint read;
        fixed (byte* p = buffer)
        {
            entryPoint = "fiber_udp_socket_recv_from";
            var rc = NetstackNative.UdpSocketRecvFrom(handle, socket, p, (nuint)buffer.Length, out read,
                out remote, out port);
            if (rc != 0) return null;
        }
        return buffer.AsSpan(0, (int)read).ToArray();
    }

    private static byte[] DnsQuery(ushort id, string name, ushort qtype)
    {
        using var stream = new MemoryStream();
        stream.Write(new byte[] { (byte)(id >> 8), (byte)id, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0 });
        foreach (var label in name.Split('.'))
        {
            stream.WriteByte((byte)label.Length);
            stream.Write(Encoding.ASCII.GetBytes(label));
        }
        stream.WriteByte(0);
        stream.Write(new byte[] { (byte)(qtype >> 8), (byte)qtype, 0, 1 });
        return stream.ToArray();
    }

    private static byte[] UdpPacket(uint src, uint dst, ushort sport, ushort dport, byte[] payload)
    {
        var packet = new byte[28 + payload.Length];
        packet[0] = 0x45;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), (ushort)packet.Length);
        packet[8] = 64;
        packet[9] = 17;
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(12), src);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(16), dst);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(10), TunnelChecksum(packet.AsSpan(0, 20)));
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(20), sport);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(22), dport);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(24), (ushort)(payload.Length + 8));
        payload.CopyTo(packet.AsSpan(28));
        var pseudo = new byte[12 + 8 + payload.Length];
        packet.AsSpan(12, 8).CopyTo(pseudo);
        pseudo[9] = 17;
        BinaryPrimitives.WriteUInt16BigEndian(pseudo.AsSpan(10), (ushort)(payload.Length + 8));
        packet.AsSpan(20).CopyTo(pseudo.AsSpan(12));
        var sum = TunnelChecksum(pseudo);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(26), sum == 0 ? (ushort)0xffff : sum);
        return packet;
    }

    private static unsafe byte[]? DnsRoundTrip(ulong handle, byte[] input, long nowMs, string entryPoint, bool inject = true)
    {
        if (inject)
            fixed (byte* p = input)
            {
                if (NetstackNative.TunnelRx(handle, p, (nuint)input.Length) != 0) return null;
            }
        NetstackNative.Poll(handle, nowMs, out _);
        var buffer = new byte[1280];
        nuint length;
        fixed (byte* p = buffer)
        {
            var rc = NetstackNative.TunnelTx(handle, p, (nuint)buffer.Length, out length);
            if (rc != 1) return null;
        }
        return buffer.AsSpan(0, (int)length).ToArray();
    }

    private static uint DnsAnswer(byte[]? reply, ushort id, out string problem)
    {
        problem = "";
        if (reply is null || reply.Length < 16)
        {
            problem = "missing reply";
            return 0;
        }
        if (BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(0)) != id)
        {
            problem = "id mismatch";
            return 0;
        }
        if (BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(6)) != 1)
        {
            problem = "no answer";
            return 0;
        }
        var length = BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(reply.Length - 6));
        if (length != 4)
        {
            problem = "not an A record";
            return 0;
        }
        return BinaryPrimitives.ReadUInt32BigEndian(reply.AsSpan(reply.Length - 4));
    }

    private static ushort TunnelChecksum(ReadOnlySpan<byte> bytes)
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
