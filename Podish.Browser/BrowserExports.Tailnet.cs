using System.Runtime.InteropServices.JavaScript;
using System.Text;
using Fiberish.Core.Native;
using Fiberish.Core.Net;
using Microsoft.Extensions.Logging;

namespace Podish.Browser;

public static partial class BrowserExports
{
    private static nuint _tailnetHandle;
    private static readonly byte[] TailnetInput = new byte[64 * 1024];
    private static readonly byte[] TailnetOutput = new byte[64 * 1024];
    private static long _tailnetNextLog;
    private static bool _tailnetFailed;

    // Hand over the authorized snapshot and node key inside Rust. No private
    // key crosses the managed/JS boundary for the data plane.
#if PODISH_QUALIFICATION
    [JSExport]
#endif
    public static bool PrepareTailnetDataPlane(int region)
    {
        if (_tailnetHandle != 0 || _controlHandle == 0 || region <= 0) return false;
        _tailnetHandle = NetstackNative.TailnetCreate(_controlHandle, (uint)region);
        _tailnetFailed = false;
        _tailnetNextLog = 0;
        return _tailnetHandle != 0;
    }

    // An exit node is never selected implicitly. The Rust session independently
    // checks that this key has an approved IPv4 default in the fresh map.
#if PODISH_QUALIFICATION
    [JSExport]
#endif
    public static unsafe bool PrepareTailnetExitDataPlane(int region, string nodeKey)
    {
        if (_tailnetHandle != 0 || _controlHandle == 0 || region <= 0 ||
            nodeKey.Length != 72 || !nodeKey.StartsWith("nodekey:", StringComparison.Ordinal))
            return false;
        try
        {
            var key = Convert.FromHexString(nodeKey[8..]);
            fixed (byte* p = key)
                _tailnetHandle = NetstackNative.TailnetCreateExit(_controlHandle, (uint)region, p);
            _tailnetFailed = false;
            _tailnetNextLog = 0;
            return _tailnetHandle != 0;
        }
        catch { return false; }
    }

    private static unsafe int StepTailnet(ulong netns)
    {
        if (_tailnetHandle == 0 || _tailnetFailed) return -1;
        fixed (byte* p = TailnetInput, q = TailnetOutput)
        {
            int read = BrowserSabInterop.DerpRxIntoMemory((nint)p, TailnetInput.Length);
            int writable = BrowserSabInterop.DerpTxWritable();
            if (read < 0 || writable < 0) return -1;
            int rc = NetstackNative.TailnetStep(_tailnetHandle, netns, BrowserSabInterop.DerpStatus(),
                p, (nuint)read, Environment.TickCount64, q,
                (nuint)Math.Min(writable, TailnetOutput.Length), out nuint written);
            if (written > 0 && BrowserSabInterop.DerpTxFromMemory((nint)q, (int)written) != (int)written)
                return -2;
            return rc;
        }
    }

    // Not a JS export: PollTailnetRelay already returns these stats, and keeping
    // the name out of the export table lets the Release scan prove the data plane
    // is absent without a false positive from guest-path logging.
    internal static unsafe string CopyTailnetStats()
    {
        if (_tailnetHandle == 0) return "{\"ready\":false,\"error\":\"no relay\"}";
        byte[] data = new byte[4096];
        fixed (byte* p = data)
        {
            if (NetstackNative.TailnetStats(_tailnetHandle, p, (nuint)data.Length, out nuint size) != 0)
                return "{\"ready\":false,\"error\":\"stats copy\"}";
            return Encoding.UTF8.GetString(data, 0, (int)size);
        }
    }

    // Preflight only: no guest loop is running. The later guest uses exactly
    // the same bounded StepTailnet in the scheduler's park/poll hook.
#if PODISH_QUALIFICATION
    [JSExport]
#endif
    public static string PollTailnetRelay(int waitMs)
    {
        if (waitMs is < 0 or > 250) return "{\"ready\":false,\"error\":\"invalid wait\"}";
        int rc = StepTailnet(0);
        if (rc == 0 && waitMs > 0)
        {
            BrowserSabInterop.WaitForInterrupt(BrowserSabInterop.IrqDerp, waitMs);
            rc = StepTailnet(0);
        }
        if (rc < 0) _tailnetFailed = true;
        return CopyTailnetStats();
    }

    private static bool ServiceTailnetGuest(LoopbackNetNamespace ns)
    {
        if (_tailnetFailed) return false; // never fall back to reflector or host sockets
        int rc = StepTailnet(ns.Handle);
        long now = Environment.TickCount64;
        if (rc < 0 || now >= _tailnetNextLog)
        {
            EmitDiagnosticLog(rc < 0 ? LogLevel.Warning : LogLevel.Information,
                "TAILNET_STATS " + CopyTailnetStats());
            _tailnetNextLog = now + 1000;
        }
        if (rc < 0) _tailnetFailed = true;
        if (rc > 0) ns.NudgeWaitPumps();
        return rc > 0;
    }

    // Called only after the guest exits, or after failed preflight.
#if PODISH_QUALIFICATION
    [JSExport]
#endif
    public static void StopTailnetDataPlane()
    {
        if (_tailnetHandle == 0) return;
        NetstackNative.TailnetDestroy(_tailnetHandle);
        _tailnetHandle = 0;
        _tailnetFailed = false;
    }
}
