using System.Buffers.Binary;
using Fiberish.Core.Native;
using Xunit;

namespace Fiberish.Tests.Podish;

public sealed class TunnelNetstackTests
{
    private const uint LocalIp = 0x64400002;
    private const uint RemoteIp = 0x64400001;
    private const ushort Mtu = 1280;
    private const ushort EchoIdentifier = 0x1234;
    private const ushort EchoSequence = 7;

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
