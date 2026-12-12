using System.Buffers.Binary;
using System.Runtime.InteropServices.JavaScript;
using Fiberish.Core.Native;
using Fiberish.Core.Net;

namespace Podish.Browser;

public static partial class BrowserExports
{
    private const uint TunnelLocalIp = 0x0a400002;
    private const uint TunnelRemoteIp = 0x0a400001;
    private const ushort TunnelMtu = 1280;
    private const ushort SeedIdentifier = 0x544e;
    private const ushort SeedSequence = 1;

    // Runs on the idle Browser owner worker. This is not a guest scheduler or
    // a transport implementation; stopping must use the SAB control flag + IRQ
    // because JS messages on the blocked owner worker cannot be dispatched.
#if PODISH_QUALIFICATION
    [JSExport]
#endif
    public static unsafe string RunTunnelPump(bool seedEcho)
    {
        ulong handle = 0;
        string result;
        try
        {
            handle = NetstackNative.CreateTunnel(TunnelLocalIp, 24, TunnelMtu);
            result = handle == 0 ? "FAIL create_tunnel returned 0" : Pump();
        }
        catch (Exception ex)
        {
            result = $"FAIL tunnel pump: {ex.GetType().Name}: {ex.Message}";
        }

        if (handle != 0)
        {
            try
            {
                var rc = NetstackNative.Destroy(handle);
                if (rc != 0) result = $"FAIL destroy rc={rc}; {result}";
            }
            catch (Exception ex)
            {
                result = $"FAIL destroy: {ex.GetType().Name}: {ex.Message}; {result}";
            }
        }
        return result;

        string Pump()
        {
            var service = new BrowserTunnelService(handle, seedEcho);
            service.EmitSeed();
            while (!BrowserSabInterop.TunnelStopRequested())
            {
                if (!service.Step() && !BrowserSabInterop.TunnelStopRequested())
                    BrowserSabInterop.WaitForTunnelInterrupt();
            }
            return service.Summary();
        }
    }

    private static Func<bool> CreateGuestTunnelService(LoopbackNetNamespace ns)
    {
        bool usesTailnet = _tailnetHandle != 0;
        var service = new BrowserTunnelService(ns.Handle, false);
        return () =>
        {
            usesTailnet |= _tailnetHandle != 0;
            if (usesTailnet) return ServiceTailnetGuest(ns);
            var progressed = service.Step();
            if (progressed) ns.NudgeWaitPumps();
            return progressed;
        };
    }

    // One bounded nonblocking step, shared by the real guest scheduler and
    // the isolated diagnostic. Only the scheduler owns park/wake in a guest.
    private sealed class BrowserTunnelService(ulong handle, bool seedEcho)
    {
        private readonly byte[] rx = new byte[BrowserSabInterop.TunnelPacketCapacity];
        private readonly byte[] tx = new byte[BrowserSabInterop.TunnelPacketCapacity];
        private int pendingLength, rxCount, txCount, rxBackpressure, txBackpressure;
        private bool seedVerified;

        internal unsafe void EmitSeed()
        {
            if (!seedEcho) return;
            var seed = CreateTunnelSeedEcho();
            fixed (byte* ptr = seed)
                if (BrowserSabInterop.TunnelTxFromMemory((nint)ptr, seed.Length) != seed.Length)
                    throw new InvalidOperationException("tunnel seed write failed");
        }

        internal unsafe bool Step()
        {
            var progressed = false;
            if (BrowserSabInterop.TunnelTxWritable() > 0)
            {
                fixed (byte* rxPtr = rx)
                fixed (byte* txPtr = tx)
                {
                    for (var i = 0; i < BrowserSabInterop.TunnelSlotCount; i++)
                    {
                        if (pendingLength == 0)
                        {
                            pendingLength = BrowserSabInterop.TunnelRxIntoMemory((nint)rxPtr, rx.Length);
                            if (pendingLength < 0) throw new InvalidOperationException($"SAB ingress rc={pendingLength}");
                            if (pendingLength == 0) break;
                            progressed = true;
                        }
                        var rc = NetstackNative.TunnelRx(handle, rxPtr, (nuint)pendingLength);
                        if (rc == -4) { rxBackpressure++; break; }
                        if (rc != 0) throw new InvalidOperationException($"tunnel_rx rc={rc}");
                        pendingLength = 0;
                        rxCount++;
                        progressed = true;
                    }

                    var poll = NetstackNative.Poll(handle, Environment.TickCount64, out _);
                    if (poll != 0) throw new InvalidOperationException($"poll rc={poll}");
                    while (BrowserSabInterop.TunnelTxWritable() > 0)
                    {
                        var rc = NetstackNative.TunnelTx(handle, txPtr, (nuint)tx.Length, out var length);
                        if (rc == 0) break;
                        if (rc != 1 || length == 0 || length > (nuint)tx.Length)
                            throw new InvalidOperationException($"tunnel_tx rc={rc} bytes={length}");
                        var packet = tx.AsSpan(0, (int)length);
                        if (seedEcho && packet.Length >= 28 && packet[9] == 1 &&
                            BinaryPrimitives.ReadUInt16BigEndian(packet[24..]) == SeedIdentifier)
                        {
                            if (!IsTunnelSeedReply(packet))
                                throw new InvalidOperationException("invalid reflected seed reply");
                            seedVerified = true;
                        }
                        var written = BrowserSabInterop.TunnelTxFromMemory((nint)txPtr, (int)length);
                        if (written != (int)length) throw new InvalidOperationException($"SAB egress rc={written}");
                        txCount++;
                        progressed = true;
                    }
                    // Poll may have consumed RX without creating TX. Retry a
                    // retained packet once before declaring no progress.
                    if (pendingLength > 0 && !progressed && BrowserSabInterop.TunnelTxWritable() > 0)
                    {
                        var rc = NetstackNative.TunnelRx(handle, rxPtr, (nuint)pendingLength);
                        if (rc == 0) { pendingLength = 0; rxCount++; progressed = true; }
                        else if (rc != -4) throw new InvalidOperationException($"tunnel_rx retry rc={rc}");
                    }
                }
            }
            if (!progressed && BrowserSabInterop.TunnelTxWritable() == 0) txBackpressure++;
            return progressed;
        }

        internal string Summary() => seedEcho && !seedVerified
            ? "FAIL seed echo reply not observed by managed pump"
            : $"PASS tunnel-pump rx={rxCount} tx={txCount} seedReply={(seedVerified ? 1 : 0)} " +
              $"rxBackpressure={rxBackpressure} txBackpressure={txBackpressure} pending={pendingLength}";
    }

    private static byte[] CreateTunnelSeedEcho()
    {
        ReadOnlySpan<byte> payload = "sab-tunnel-echo"u8;
        var packet = new byte[28 + payload.Length];
        packet[0] = 0x45;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), (ushort)packet.Length);
        packet[8] = 64;
        packet[9] = 1;
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(12), TunnelLocalIp);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(16), TunnelRemoteIp);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(10), TunnelChecksum(packet.AsSpan(0, 20)));
        packet[20] = 8;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(24), SeedIdentifier);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(26), SeedSequence);
        payload.CopyTo(packet.AsSpan(28));
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(22), TunnelChecksum(packet.AsSpan(20)));
        return packet;
    }

    private static bool IsTunnelSeedReply(ReadOnlySpan<byte> packet) =>
        packet.Length == 28 + "sab-tunnel-echo"u8.Length && packet[0] == 0x45 &&
        BinaryPrimitives.ReadUInt16BigEndian(packet[2..]) == packet.Length && packet[9] == 1 &&
        BinaryPrimitives.ReadUInt32BigEndian(packet[12..]) == TunnelLocalIp &&
        BinaryPrimitives.ReadUInt32BigEndian(packet[16..]) == TunnelRemoteIp &&
        TunnelChecksum(packet[..20]) == 0 && packet[20] == 0 && packet[21] == 0 &&
        BinaryPrimitives.ReadUInt16BigEndian(packet[24..]) == SeedIdentifier &&
        BinaryPrimitives.ReadUInt16BigEndian(packet[26..]) == SeedSequence &&
        packet[28..].SequenceEqual("sab-tunnel-echo"u8) && TunnelChecksum(packet[20..]) == 0;
}
