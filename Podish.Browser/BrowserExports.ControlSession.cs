using System.Runtime.InteropServices.JavaScript;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Fiberish.Core.Native;

namespace Podish.Browser;

public static partial class BrowserExports
{
    // One explicitly opened session on this owner worker, separate from the guest.
    private static nuint _controlHandle;
    private static readonly byte[] ControlInput = new byte[64 * 1024];
    private static readonly byte[] ControlOutput = new byte[64 * 1024];

    [JSExport]
    public static unsafe string StartControlSession(string authority, string hostname,
        string controlPublicHex, string auth, string privateIdentityHex)
    {
        if (_controlHandle != 0) return "FAIL control already active";
        byte[] identity = [], credential = [];
        try
        {
            if (privateIdentityHex.Length is not (0 or 128) || controlPublicHex.Length != 64 ||
                auth.Length > 4096 || authority.Length > 255 || hostname.Length > 253)
                return "FAIL invalid control configuration";
            identity = Convert.FromHexString(privateIdentityHex);
            credential = Encoding.UTF8.GetBytes(auth);
            byte[] remote = Convert.FromHexString(controlPublicHex);
            byte[] host = Encoding.UTF8.GetBytes(authority);
            byte[] name = Encoding.UTF8.GetBytes(hostname);
            fixed (byte* i = identity, r = remote, a = credential, h = host, n = name)
                _controlHandle = NetstackNative.ControlStart(i, (nuint)identity.Length, r,
                    a, (nuint)credential.Length, h, (nuint)host.Length, n, (nuint)name.Length);
            if (_controlHandle == 0) return "FAIL control initialization";
            byte[] init = new byte[101], keys = new byte[64];
            fixed (byte* p = init, k = keys)
            {
                if (NetstackNative.ControlInitCopy(_controlHandle, p, 101, out nuint size) != 0 || size != 101 ||
                    NetstackNative.ControlPublicCopy(_controlHandle, k, 64, out size) != 0 || size != 64)
                {
                    StopControlSession();
                    return "FAIL control initiation copy";
                }
            }
            return Convert.ToHexString(init) + ":" + Convert.ToHexString(keys);
        }
        catch
        {
            StopControlSession();
            // Exception text/arguments may contain credentials; never return them.
            return "FAIL control initialization exception";
        }
        finally
        {
            CryptographicOperations.ZeroMemory(identity);
            CryptographicOperations.ZeroMemory(credential);
        }
    }

    [JSExport]
    public static unsafe int PollControlSession(int waitMs)
    {
        if (_controlHandle == 0 || waitMs is < 0 or > 250) return -1;
        int result = StepControlSession(out bool progress, out _);
        if (result != 0 || progress || waitMs == 0) return result;
        BrowserSabInterop.WaitForInterrupt(BrowserSabInterop.IrqControl, waitMs);
        return StepControlSession(out _, out _);
    }

    // The same nonblocking control pump is used before any strict relay
    // forwarding. Do not schedule a competing JS poll while the guest owns it.
    private static unsafe int StepControlSession(out bool progress, out int read)
    {
        progress = false;
        read = 0;
        if (_controlHandle == 0) return -1;
        fixed (byte* p = ControlInput, q = ControlOutput)
        {
            int status = BrowserSabInterop.ControlStatus();
            read = BrowserSabInterop.ControlRxIntoMemory((nint)p, ControlInput.Length);
            int writable = BrowserSabInterop.ControlTxWritable();
            if (read < 0 || writable < 0) return -1;
            int rc = NetstackNative.ControlPoll(_controlHandle, status, p, (nuint)read, q,
                (nuint)Math.Min(writable, ControlOutput.Length), out nuint written);
            progress = read > 0 || written > 0;
            if (written > 0 && BrowserSabInterop.ControlTxFromMemory((nint)q, (int)written) != (int)written)
                return -2; // unrecoverable stream write; caller closes transport
            return rc;
        }
    }

    private unsafe delegate int ControlCopy(nuint handle, byte* output, nuint capacity, out nuint written);

    private static unsafe string CopyControlText(ControlCopy copy, int max, bool sensitive = false)
    {
        if (_controlHandle == 0) return "";
        int rc = copy(_controlHandle, null, 0, out nuint size);
        if (size == 0) return "";
        if (rc != -2 || size > (nuint)max) return "";
        byte[] bytes = new byte[(int)size];
        try
        {
            fixed (byte* p = bytes)
                if (copy(_controlHandle, p, size, out nuint actual) != 0 || actual != size) return "";
            return Encoding.UTF8.GetString(bytes);
        }
        finally
        {
            if (sensitive) CryptographicOperations.ZeroMemory(bytes);
        }
    }

    [JSExport]
    public static unsafe string CopyControlNetmap() => CopyControlText(NetstackNative.ControlNetmapCopy, 8 << 20);

    // Tailnet DNS is part of the tailnet data plane: MagicDNS answers and the
    // 100.100.100.100 resolver only exist inside the relay's tunnel namespace,
    // which a Release publish must not start. Keep the DNS entry points behind the
    // same qualification switch as startTailnetRelay until ACL/withdrawal exist.
#if PODISH_QUALIFICATION
    [JSExport]
#endif
    public static unsafe string CopyControlDns() => CopyControlText(NetstackNative.ControlDnsCopy, 64 * 1024);

    // Only the presence of an authenticated netmap DNSConfig is needed before the
    // guest starts: the responder itself lives in the tunnel namespace.
#if PODISH_QUALIFICATION
    internal static string[] TailnetDnsServers()
    {
        try
        {
            var json = _controlHandle != 0 ? CopyControlDns() : "";
            // startTailnetRelay releases the control session before the guest starts,
            // so the relay's own snapshot is the surviving source of truth.
            if (json.Length == 0 && _tailnetHandle != 0)
            {
                var bytes = new byte[64 * 1024];
                unsafe
                {
                    fixed (byte* p = bytes)
                    {
                        if (NetstackNative.TailnetDnsCopy(_tailnetHandle, p, (nuint)bytes.Length,
                                out var written) != 0) return [];
                        json = Encoding.UTF8.GetString(bytes, 0, (int)written);
                    }
                }
            }
            if (json.Length == 0) return [];
            using var document = JsonDocument.Parse(json);
            return document.RootElement.TryGetProperty("Present", out var present) &&
                   present.ValueKind == JsonValueKind.True
                ? ["100.100.100.100"]
                : [];
        }
        catch
        {
            return [];
        }
    }
#endif

    [JSExport]
    public static unsafe string CopyControlError() => CopyControlText(NetstackNative.ControlErrorCopy, 4096);

    // Both sensitive exports are opt-in. Never include them in status or console.
    [JSExport]
    public static unsafe string CopyControlAuthUrl() =>
        CopyControlText(NetstackNative.ControlAuthUrlCopy, 4096, sensitive: true);

    // Continue the same registration on the same control session. No URL or
    // credential from the page is sent back: Rust owns the authenticated URL.
    [JSExport]
    public static bool ContinueControlAuthorization() =>
        _controlHandle != 0 && NetstackNative.ControlAuthFollowup(_controlHandle) == 0;

    [JSExport]
    public static unsafe string ExportControlPrivateIdentity()
    {
        if (_controlHandle == 0) return "";
        byte[] keys = new byte[64];
        try
        {
            fixed (byte* p = keys)
                if (NetstackNative.ControlPrivateCopy(_controlHandle, p, 64, out nuint size) != 0 || size != 64)
                    return "";
            return Convert.ToHexString(keys);
        }
        finally { CryptographicOperations.ZeroMemory(keys); }
    }

    [JSExport]
    public static int StopControlSession()
    {
        if (_controlHandle == 0) return 0;
        nuint handle = _controlHandle;
        _controlHandle = 0;
        return NetstackNative.ControlStop(handle);
    }
}
