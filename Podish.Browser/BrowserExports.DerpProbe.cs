using System.Diagnostics;
using System.Runtime.InteropServices.JavaScript;
using Fiberish.Core.Native;

namespace Podish.Browser;

public static partial class BrowserExports
{
    // Diagnostic only: real DERP requires an authenticated ClientInfo before
    // ServerInfo/Ping/Pong. Simulation is explicitly selected by the page and
    // never used by the Android guest networking path.
#if PODISH_QUALIFICATION
    [JSExport]
#endif
    public static unsafe string RunDerpTransportProbe(bool simulation, int timeoutMs)
    {
        if (timeoutMs is < 100 or > 60000) return "FAIL invalid DERP timeout";
        try
        {
            if (!BrowserSabInterop.DerpRequestConnect()) return "FAIL no DERP sidecar";
            var buffer = new byte[(1 << 20) + 5];
            var size = 0;
            var clock = Stopwatch.StartNew();
            long pingStart = 0;
            bool serverKey = false, serverInfo = false;
            int unknown = 0, keepalives = 0;
            string keyHex = "", infoHex = "";
            ReadOnlySpan<byte> ping = "podish01"u8;
            while (clock.ElapsedMilliseconds < timeoutMs)
            {
                int status = BrowserSabInterop.DerpStatus();
                if (status < 0 || status >= 2)
                    return $"FAIL DERP transport status={status} close={BrowserSabInterop.DerpCloseCode()} elapsedMs={clock.Elapsed.TotalMilliseconds:F3}";
                int read;
                fixed (byte* p = buffer)
                    read = BrowserSabInterop.DerpRxIntoMemory((nint)(p + size), buffer.Length - size);
                if (read < 0 || read > buffer.Length - size) return "FAIL DERP ingress read";
                size += read;
                int offset = 0;
                while (offset < size)
                {
                    int consumed;
                    byte kind;
                    fixed (byte* p = buffer)
                        consumed = NetstackNative.DerpFrameDecode(p + offset, (nuint)(size - offset), out kind);
                    if (consumed < 0) return $"FAIL DERP malformed frame rc={consumed}";
                    if (consumed == 0) break;
                    var payload = buffer.AsSpan(offset + 5, consumed - 5);
                    offset += consumed;
                    switch (kind)
                    {
                        case 0:
                            unknown++;
                            break;
                        case 1 when !serverKey:
                            serverKey = true;
                            keyHex = Convert.ToHexString(payload.Slice(8, 32));
                            if (!simulation)
                                return $"PASS DERP server-key (no login) key={keyHex} elapsedMs={clock.Elapsed.TotalMilliseconds:F3}";
                            break;
                        case 3 when simulation && serverKey && !serverInfo:
                            // Opaque mock ciphertext, not a decrypted ServerInfo.
                            serverInfo = true;
                            infoHex = Convert.ToHexString(payload);
                            pingStart = Stopwatch.GetTimestamp();
                            if (!TrySendDerpFrame(0x12, ping)) return "FAIL DERP ping write rejected";
                            break;
                        case 6 when simulation:
                            keepalives++;
                            break;
                        case 0x12 when simulation && serverInfo:
                            if (!TrySendDerpFrame(0x13, payload)) return "FAIL DERP pong write rejected";
                            break;
                        case 0x13 when simulation && serverInfo:
                            if (!payload.SequenceEqual(ping)) return "FAIL DERP pong payload mismatch";
                            return $"PASS DERP simulated ping-pong rttMs={Stopwatch.GetElapsedTime(pingStart).TotalMilliseconds:F3} " +
                                $"key={keyHex} serverInfoOpaque={infoHex} unknown={unknown} keepalive={keepalives}";
                        default:
                            return $"FAIL DERP unexpected frame type=0x{kind:x2}";
                    }
                }
                if (offset != 0)
                {
                    buffer.AsSpan(offset, size - offset).CopyTo(buffer);
                    size -= offset;
                }
                if (size == buffer.Length) return "FAIL DERP frame exceeds receive capacity";
                if (read == 0)
                {
                    int remaining = (int)Math.Max(0, timeoutMs - clock.ElapsedMilliseconds);
                    if (remaining > 0) BrowserSabInterop.WaitForInterrupt(BrowserSabInterop.IrqDerp, remaining);
                }
            }
            return $"FAIL DERP timeout elapsedMs={clock.Elapsed.TotalMilliseconds:F3} partialBytes={size}";
        }
        catch (Exception ex)
        {
            return $"FAIL DERP {ex.GetType().Name}: {ex.Message}";
        }
    }

    private static unsafe bool TrySendDerpFrame(byte type, ReadOnlySpan<byte> payload)
    {
        Span<byte> frame = stackalloc byte[13];
        fixed (byte* p = payload)
        fixed (byte* output = frame)
        {
            int count = NetstackNative.DerpFrameEncode(type, p, (nuint)payload.Length, output, (nuint)frame.Length);
            return count > 0 && BrowserSabInterop.DerpTxFromMemory((nint)output, count) == count;
        }
    }
}
