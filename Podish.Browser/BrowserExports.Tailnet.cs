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
    private static bool _tailnetLive;

    // Hand over the authorized snapshot and node key inside Rust. No private
    // key crosses the managed/JS boundary for the data plane.
#if PODISH_QUALIFICATION
    [JSExport]
#endif
    public static bool PrepareTailnetDataPlane(int region)
    {
        if (_tailnetHandle != 0 || _controlHandle == 0 || region <= 0) return false;
        _tailnetHandle = NetstackNative.TailnetCreate(_controlHandle, (uint)region);
        _tailnetLive = false;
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
            _tailnetLive = false;
            _tailnetFailed = false;
            _tailnetNextLog = 0;
            return _tailnetHandle != 0;
        }
        catch { return false; }
    }

    // Strict, outbound-only, live authorization path. Retain the same control
    // handle throughout relay preflight and guest execution.
    [JSExport]
    public static unsafe bool PrepareLiveTailnetDataPlane(int region, string exitNodeKey)
    {
        if (_tailnetHandle != 0 || _controlHandle == 0 || region <= 0) return false;
        if (exitNodeKey.Length != 0 &&
            (exitNodeKey.Length != 72 || !exitNodeKey.StartsWith("nodekey:", StringComparison.Ordinal)))
            return false;
        try
        {
            if (PumpLiveControl() != 1) return false;
            if (exitNodeKey.Length == 0)
                _tailnetHandle = NetstackNative.TailnetCreateLive(_controlHandle, (uint)region, null);
            else
            {
                var key = Convert.FromHexString(exitNodeKey[8..]);
                fixed (byte* p = key)
                    _tailnetHandle = NetstackNative.TailnetCreateLive(_controlHandle, (uint)region, p);
            }
            _tailnetLive = _tailnetHandle != 0;
            _tailnetFailed = false;
            _tailnetNextLog = 0;
            if (!_tailnetLive) return false;
            BrowserSabInterop.ResetTailnetTransport(relay: true);
            return true;
        }
        catch
        {
            StopTailnetDataPlane();
            return false;
        }
    }

    private static int FailLiveTailnet()
    {
        NetstackNative.TailnetRevoke(_tailnetHandle);
        _tailnetFailed = true;
        BrowserSabInterop.DerpRevoke();
        return -2;
    }

    private static int PumpLiveControl()
    {
        // Drain bounded control input ahead of guest/DERP packets. A burst
        // larger than this budget gets another scheduler turn, without
        // forwarding on the old policy in the meantime.
        for (int i = 0; i < 32; i++)
        {
            int control = StepControlSession(out _, out int bytesRead);
            if (control < 0 || control >= 5) return -1;
            if (bytesRead < ControlInput.Length) break;
            if (i == 31) return 2;
        }
        return NetstackNative.ControlLiveStatus(_controlHandle);
    }

    private static unsafe int StepTailnet(ulong netns)
    {
        if (_tailnetHandle == 0 || _tailnetFailed) return -1;
        if (_tailnetLive)
        {
            int live = PumpLiveControl();
            if (live < 0) return FailLiveTailnet();
            if (live == 0) return 0; // partial map/control frame, wait for completion
            if (live == 2) return 1; // input budget exhausted, pump again before forwarding
        }
        fixed (byte* p = TailnetInput, q = TailnetOutput)
        {
            int read = BrowserSabInterop.DerpRxIntoMemory((nint)p, TailnetInput.Length);
            int writable = BrowserSabInterop.DerpTxWritable();
            if (read < 0 || writable < 0)
            {
                if (_tailnetLive) return FailLiveTailnet();
                return -1;
            }
            int rc = NetstackNative.TailnetStep(_tailnetHandle, netns, BrowserSabInterop.DerpStatus(),
                p, (nuint)read, Environment.TickCount64, q,
                (nuint)Math.Min(writable, TailnetOutput.Length), out nuint written);
            if (written > 0 && BrowserSabInterop.DerpTxFromMemory((nint)q, (int)written) != (int)written)
            {
                if (_tailnetLive) return FailLiveTailnet();
                return -2;
            }
            if (rc < 0 && _tailnetLive) return FailLiveTailnet();
            return rc;
        }
    }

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
    [JSExport]
    public static string PollTailnetRelay(int waitMs)
    {
        if (waitMs is < 0 or > 250) return "{\"ready\":false,\"error\":\"invalid wait\"}";
        int rc = StepTailnet(0);
        if (rc == 0 && waitMs > 0)
        {
            BrowserSabInterop.WaitForInterrupt(BrowserSabInterop.IrqDerp | (_tailnetLive ? BrowserSabInterop.IrqControl : 0), waitMs);
            rc = StepTailnet(0);
        }
        if (rc < 0) _tailnetFailed = true;
        return CopyTailnetStats();
    }

    private static bool ServiceTailnetGuest(LoopbackNetNamespace ns)
    {
        if (_tailnetHandle == 0 || _tailnetFailed)
            return DrainDisconnectedTunnel(ns);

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

    // Keep the network namespace alive and discard outbound packets while
    // disconnected. A later relay must start with an empty IP queue.
    private static unsafe bool DrainDisconnectedTunnel(LoopbackNetNamespace ns)
    {
        if (NetstackNative.Poll(ns.Handle, Environment.TickCount64, out _) != 0)
            return false;
        bool progress = false;
        fixed (byte* packet = TailnetInput)
        {
            for (int i = 0; i < BrowserSabInterop.TunnelSlotCount; i++)
            {
                if (NetstackNative.TunnelTx(ns.Handle, packet, BrowserSabInterop.TunnelPacketCapacity, out _) != 1)
                    break;
                progress = true;
            }
        }
        if (progress) ns.NudgeWaitPumps();
        return progress;
    }

    [JSExport]
    public static void StopTailnetDataPlane()
    {
        if (_tailnetHandle == 0) return;
        NetstackNative.TailnetDestroy(_tailnetHandle);
        _tailnetHandle = 0;
        _tailnetFailed = false;
        _tailnetLive = false;
    }
}
