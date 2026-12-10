using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.JavaScript;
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
