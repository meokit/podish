using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices.JavaScript;
using System.Text;
using System.Text.Json;
using Fiberish.Core.Native;

namespace Podish.Browser;

public static partial class BrowserExports
{
    // Explicit diagnostic. No guest connection, relay packet transmission,
    // Control Plane, or persistent identity. Keep the socket open long enough
    // to observe a real server KeepAlive and verify a subsequent Pong.
#if PODISH_QUALIFICATION
    [JSExport]
#endif
    public static unsafe string RunDerpSessionProbe(int timeoutMs)
    {
        if (timeoutMs is < 100 or > 180000) return "FAIL invalid DERP session timeout";
        nuint handle = 0;
        var clock = Stopwatch.StartNew();
        var samples = new List<double>(4);
        var keepalives = 0;
        double keepaliveAt = -1, readyAt = -1, pingStart = -1;
        int ignored = 0, serverPings = 0, health = 0;
        string state = "Connecting", serverKey = "", clientKey = "", serverInfo = "";
        string Summary()
        {
            static string F(double x) => x.ToString("F3", CultureInfo.InvariantCulture);
            var rtts = string.Join(",", samples.Select(F));
            return $"state={state} elapsedMs={F(clock.Elapsed.TotalMilliseconds)} readyMs={F(readyAt)} " +
                $"keepalive={keepalives} keepaliveAtMs={F(keepaliveAt)} ignored={ignored} serverPings={serverPings} health={health} " +
                $"rttMs=[{rtts}] minMs={F(samples.Count == 0 ? -1 : samples.Min())} " +
                $"avgMs={F(samples.Count == 0 ? -1 : samples.Average())} maxMs={F(samples.Count == 0 ? -1 : samples.Max())} " +
                $"serverKey={serverKey} clientKey={clientKey} serverInfo={serverInfo}";
        }
        string Fail(string reason) => $"FAIL DERP session {reason} {Summary()}";
        try
        {
            handle = NetstackNative.DerpSessionCreate();
            if (handle == 0 || !BrowserSabInterop.DerpRequestConnect()) return Fail("no sidecar/session");
            var input = new byte[(1 << 20) + 5];
            var output = new byte[input.Length];
            var size = 0;
            int Send(int n)
            {
                fixed (byte* p = output)
                    return BrowserSabInterop.DerpTxFromMemory((nint)p, n);
            }
            bool StartPing()
            {
                int n;
                fixed (byte* p = output)
                    n = NetstackNative.DerpSessionPing(handle, p, (nuint)output.Length);
                if (n != 13) return false;
                pingStart = clock.Elapsed.TotalMilliseconds;
                return Send(n) == n;
            }
            while (clock.ElapsedMilliseconds < timeoutMs)
            {
                int status = BrowserSabInterop.DerpStatus();
                if (status < 0 || status >= 2)
                    return Fail($"transport status={status} close={BrowserSabInterop.DerpCloseCode()}");
                if (readyAt < 0 && clock.ElapsedMilliseconds >= 15000)
                    return Fail("handshake timeout");
                if (pingStart >= 0 && clock.Elapsed.TotalMilliseconds - pingStart >= 5000)
                    return Fail("pong timeout");
                int read;
                fixed (byte* p = input)
                    read = BrowserSabInterop.DerpRxIntoMemory((nint)(p + size), input.Length - size);
                if (read < 0 || read > input.Length - size) return Fail("ingress read");
                size += read;
                int offset = 0;
                while (offset < size)
                {
                    int consumed, result;
                    byte kind;
                    nuint written;
                    fixed (byte* p = input)
                    fixed (byte* q = output)
                    {
                        consumed = NetstackNative.DerpFrameDecode(p + offset, (nuint)(size - offset), out kind);
                        if (consumed < 0) return Fail($"malformed frame rc={consumed}");
                        if (consumed == 0) break;
                        result = NetstackNative.DerpSessionReceive(handle, p + offset, (nuint)consumed,
                            q, (nuint)output.Length, out written);
                    }
                    if (result < 0) return Fail($"frame type=0x{input[offset]:x2} rc={result} ({SessionError(result)})");
                    if (written > (nuint)output.Length) return Fail("invalid session output length");
                    if (kind == 1)
                        serverKey = Convert.ToHexString(input.AsSpan(offset + 13, 32));
                    offset += consumed;

                    switch (result)
                    {
                        case 1: // encoded ClientInfo, public key only (never log plaintext/box)
                            if (written < 37) return Fail("invalid ClientInfo");
                            clientKey = Convert.ToHexString(output.AsSpan(5, 32));
                            if (Send((int)written) != (int)written) return Fail("ClientInfo write rejected");
                            state = "SentClientInfo";
                            break;
                        case 2: // authenticated ServerInfo JSON
                            state = "ReceivedServerInfo";
                            using (var json = JsonDocument.Parse(output.AsMemory(0, (int)written)))
                            {
                                if (json.RootElement.ValueKind != JsonValueKind.Object ||
                                    !json.RootElement.TryGetProperty("version", out var version) ||
                                    version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out int v) || v != 2)
                                    return Fail("unsupported ServerInfo version");
                            }
                            serverInfo = Encoding.UTF8.GetString(output, 0, (int)written);
                            if (NetstackNative.DerpSessionReady(handle) != 0) return Fail("ready transition");
                            state = "Ready";
                            readyAt = clock.Elapsed.TotalMilliseconds;
                            if (!StartPing()) return Fail("ping write rejected");
                            break;
                        case 3:
                            keepalives++;
                            if (keepaliveAt < 0) keepaliveAt = clock.Elapsed.TotalMilliseconds;
                            // Enqueue the last Ping only after observing KeepAlive.
                            if (samples.Count == 3 && pingStart < 0 && !StartPing()) return Fail("post-keepalive ping write rejected");
                            break;
                        case 4:
                            serverPings++;
                            if (Send((int)written) != (int)written) return Fail("pong write rejected");
                            break;
                        case 5:
                            if (pingStart < 0) return Fail("pong without pending ping");
                            samples.Add(clock.Elapsed.TotalMilliseconds - pingStart);
                            pingStart = -1;
                            if (samples.Count == 4 && keepalives > 0)
                                return $"PASS DERP session {Summary()}";
                            if (samples.Count < 3 || (samples.Count == 3 && keepalives > 0))
                                if (!StartPing()) return Fail("ping write rejected");
                            break;
                        case 6:
                            ignored++;
                            break;
                        case 7:
                            health++;
                            break;
                        default:
                            return Fail($"unknown session event {result}");
                    }
                }

                if (offset != 0)
                {
                    input.AsSpan(offset, size - offset).CopyTo(input);
                    size -= offset;
                }
                if (size == input.Length) return Fail("frame exceeds receive capacity");
                if (read == 0)
                {
                    double deadline = timeoutMs;
                    if (readyAt < 0) deadline = Math.Min(deadline, 15000);
                    if (pingStart >= 0) deadline = Math.Min(deadline, pingStart + 5000);
                    int remaining = (int)Math.Max(0, Math.Ceiling(deadline - clock.Elapsed.TotalMilliseconds));
                    if (remaining > 0) BrowserSabInterop.WaitForInterrupt(BrowserSabInterop.IrqDerp, remaining);
                }
            }
            return Fail($"timeout partialBytes={size}");
        }
        catch (Exception ex)
        {
            // Never include exception text from crypto buffers or client identity.
            return Fail(ex.GetType().Name);
        }
        finally
        {
            if (handle != 0) NetstackNative.DerpSessionDestroy(handle);
        }
    }

    private static string SessionError(int code) => code switch
    {
        -10 => "illegal state",
        -11 => "invalid frame",
        -12 => "CSPRNG failed",
        -13 => "invalid server public key",
        -14 => "ClientInfo seal failed",
        -15 => "ServerInfo authentication failed",
        -16 => "output buffer too small",
        -17 => "pong payload mismatch",
        -18 => "server restarting",
        _ => "invalid argument",
    };
}
