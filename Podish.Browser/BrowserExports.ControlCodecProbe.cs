using System.Runtime.InteropServices.JavaScript;
using Fiberish.Core.Native;

namespace Podish.Browser;

public static partial class BrowserExports
{
    // Explicit codec qualification; no server, credentials or guest attachment.
#if PODISH_QUALIFICATION
    [JSExport]
#endif
    public static string RunControlCodecSelfTest()
    {
        try
        {
            int rc = NetstackNative.ControlCodecSelfTest();
            return rc == 0
                ? "PASS control codec Noise IK and HTTP/2 HPACK"
                : $"FAIL control codec rc={rc}";
        }
        catch (Exception ex)
        {
            return $"FAIL control codec {ex.GetType().Name}";
        }
    }
}
