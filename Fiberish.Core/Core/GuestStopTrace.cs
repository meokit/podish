using System.Globalization;
using System.Runtime.InteropServices;

namespace Fiberish.Core;

// Managed mirror of StopTraceV1 in Fiberish.Kernel/src/resident/stop_trace.rs.
// Explicit offsets keep the fixed 80-byte ABI identical on Native and wasm32.
[StructLayout(LayoutKind.Explicit, Size = 80)]
internal struct GuestStopTraceV1
{
    internal const uint AbiSize = 80;
    internal const uint AbiVersion = 1;
    internal const uint PhaseTerminal = 2;
    internal const uint LaneNone = uint.MaxValue;

    [FieldOffset(0)] internal uint Size;
    [FieldOffset(4)] internal uint Version;
    [FieldOffset(8)] internal uint Phase;
    [FieldOffset(12)] internal uint Reason;
    [FieldOffset(16)] internal ulong Generation;
    [FieldOffset(24)] internal ulong InitialActiveMask;
    [FieldOffset(32)] internal ulong ObservedPeerMask;
    [FieldOffset(40)] internal ulong RemainingTicketMask;
    [FieldOffset(48)] internal ulong DurationNs;
    [FieldOffset(56)] internal uint TerminalState;
    [FieldOffset(60)] internal uint Failed;
    [FieldOffset(64)] internal uint ObservedLane;
    [FieldOffset(68)] internal int LogicalTid;
    [FieldOffset(72)] internal uint ObservedStopBits;
    [FieldOffset(76)] internal uint FailedLane;
}

internal static class GuestStopTrace
{
    internal const string EnvironmentVariable = "FIBERISH_TRACE_GUEST_STOPS";

    internal static bool EnabledFromEnvironment() =>
        Environment.GetEnvironmentVariable(EnvironmentVariable) == "1";

    internal static bool Validate(in GuestStopTraceV1 snapshot, ulong generation) =>
        snapshot.Size == GuestStopTraceV1.AbiSize &&
        snapshot.Version == GuestStopTraceV1.AbiVersion &&
        snapshot.Phase == GuestStopTraceV1.PhaseTerminal &&
        generation != 0 && snapshot.Generation == generation;

    internal static string Format(in GuestStopTraceV1 snapshot)
    {
        var lane = snapshot.ObservedLane == GuestStopTraceV1.LaneNone ? -1L : snapshot.ObservedLane;
        var failedLane = snapshot.FailedLane == GuestStopTraceV1.LaneNone ? -1L : snapshot.FailedLane;
        var tid = snapshot.LogicalTid > 0 ? snapshot.LogicalTid : -1;
        return string.Create(CultureInfo.InvariantCulture,
            $"[guest-stop] version={snapshot.Version} generation={snapshot.Generation} " +
            $"reason={snapshot.Reason} active={snapshot.InitialActiveMask} " +
            $"peers={snapshot.ObservedPeerMask} remaining={snapshot.RemainingTicketMask} " +
            $"duration_ns={snapshot.DurationNs} terminal={snapshot.TerminalState} " +
            $"failed={snapshot.Failed} lane={lane} tid={tid} " +
            $"bits={snapshot.ObservedStopBits} failed_lane={failedLane}");
    }

    internal static void WriteNative(in GuestStopTraceV1 snapshot)
    {
        try { Console.Error.WriteLine(Format(in snapshot)); }
        catch { /* diagnostics never alter drain or cleanup proof */ }
    }

    internal static void WriteBrowser(in GuestStopTraceV1 snapshot)
    {
        try { Console.WriteLine(Format(in snapshot)); }
        catch { /* diagnostics never alter drain or cleanup proof */ }
    }
}
