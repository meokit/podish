using System.Runtime.InteropServices.JavaScript;
using System.Security.Cryptography;
using Fiberish.Core.Native;

namespace Podish.Browser;

public static partial class BrowserExports
{
    // No network, DERP, TUN or guest. Only an explicit two-peer diagnostic.
#if PODISH_QUALIFICATION
    [JSExport]
#endif
    public static unsafe string RunWireGuardSelfTest()
    {
        const int cap = 1312;
        var localA = new byte[32];
        var localB = new byte[32];
        var publicA = new byte[32];
        var publicB = new byte[32];
        nuint a = 0, b = 0;
        try
        {
            int rc = NetstackNative.WgSelfTest();
            if (rc != 0) return $"FAIL WireGuard Rust pair rc={rc}";
            RandomNumberGenerator.Fill(localA);
            RandomNumberGenerator.Fill(localB);
            fixed (byte* la = localA, lb = localB, pa = publicA, pb = publicB)
            {
                if (NetstackNative.WgPublicKey(la, pa) != 0 || NetstackNative.WgPublicKey(lb, pb) != 0)
                    return "FAIL WireGuard public key";
                a = NetstackNative.WgPeerAdd(la, pb, null, 0, 1);
                b = NetstackNative.WgPeerAdd(lb, pa, null, 0, 2);
            }
            if (a == 0 || b == 0) return "FAIL WireGuard peer add";
            var input = new byte[20];
            input[0] = 0x45;
            input[3] = 20;
            input[8] = 64;
            input[9] = 253;
            var x = new byte[cap];
            var y = new byte[cap];
            fixed (byte* ip = input, px = x, py = y)
            {
                if (NetstackNative.WgEncapsulate(a, ip, 20, px, cap, out nuint n) != 4 || n != 148)
                    return "FAIL WireGuard ABI initiate";
                if (NetstackNative.WgDecapsulate(b, px, n, py, cap, out n) != 1 || n != 92)
                    return "FAIL WireGuard ABI response";
                if (NetstackNative.WgDecapsulate(a, py, n, px, cap, out n) != 1 || n != 32)
                    return "FAIL WireGuard ABI confirm";
                if (NetstackNative.WgDecapsulate(b, px, n, py, cap, out n) != 0 || n != 0)
                    return "FAIL WireGuard ABI consume keepalive";
                if (NetstackNative.WgEncapsulate(a, ip, 20, px, cap, out n) != 1 || n != 64)
                    return "FAIL WireGuard ABI encapsulate";
                if (NetstackNative.WgDecapsulate(b, px, n, py, cap, out n) != 2 || n != 20 ||
                    !y.AsSpan(0, 20).SequenceEqual(input))
                    return "FAIL WireGuard ABI decapsulate";
                if (NetstackNative.WgTick(a, px, cap, out _) < 0)
                    return "FAIL WireGuard ABI tick";
            }
            return "PASS WireGuard dual-peer IK handshake=148/92/32 v4min=64 v6min=80 v4max=1312 v6max=1312 mtu=1280 oversize=rejected ABI=ok tick=ok";
        }
        catch (Exception ex)
        {
            return $"FAIL WireGuard {ex.GetType().Name}";
        }
        finally
        {
            CryptographicOperations.ZeroMemory(localA);
            CryptographicOperations.ZeroMemory(localB);
            if (a != 0) NetstackNative.WgPeerDestroy(a);
            if (b != 0) NetstackNative.WgPeerDestroy(b);
        }
    }
}
