using System.Runtime.InteropServices;
using Fiberish.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.Core;

public class Timer
{
    public Action? Callback { get; set; }
    internal NativeTimers? Wheel;
    internal ulong Id;
    private long _expiration;
    private volatile bool _canceled;

    public long ExpirationTick
    {
        get => _expiration;
        set
        {
            _expiration = value;
            if (Wheel is { } wheel) NativeTimers.Reschedule(wheel, Id, value);
        }
    }

    public bool Canceled
    {
        get => _canceled;
        set
        {
            _canceled = value;
            if (Wheel is { } wheel) NativeTimers.Cancel(wheel, Id, value ? 1 : 0);
        }
    }

    public void Cancel()
    {
        Canceled = true;
    }
}

internal sealed partial class NativeTimers : SafeHandleZeroOrMinusOneIsInvalid
{
    internal NativeTimers(long start) : base(true) => SetHandle(Create(start));

    protected override bool ReleaseHandle()
    {
        Free(handle);
        return true;
    }

    [LibraryImport(NativeKernel.Library, EntryPoint = "fk_timer_new")]
    private static partial nint Create(long start);

    [LibraryImport(NativeKernel.Library, EntryPoint = "fk_timer_free")]
    private static partial void Free(nint timers);

    [LibraryImport(NativeKernel.Library, EntryPoint = "fk_timer_add")]
    internal static partial void Add(NativeTimers timers, ulong id, long deadline);

    [LibraryImport(NativeKernel.Library, EntryPoint = "fk_timer_cancel")]
    internal static partial void Cancel(NativeTimers timers, ulong id, int canceled);

    [LibraryImport(NativeKernel.Library, EntryPoint = "fk_timer_reschedule")]
    internal static partial void Reschedule(NativeTimers timers, ulong id, long deadline);

    [LibraryImport(NativeKernel.Library, EntryPoint = "fk_timer_remove")]
    internal static partial int Remove(NativeTimers timers, ulong id);

    [LibraryImport(NativeKernel.Library, EntryPoint = "fk_timer_advance")]
    internal static partial ulong Advance(NativeTimers timers, long target, out long tick);

    [LibraryImport(NativeKernel.Library, EntryPoint = "fk_timer_deadline")]
    internal static partial int Deadline(NativeTimers timers, int idle, out long tick);

    [LibraryImport(NativeKernel.Library, EntryPoint = "fk_timer_near")]
    internal static partial int Near(NativeTimers timers);

    [LibraryImport(NativeKernel.Library, EntryPoint = "fk_timer_capture")]
    internal static unsafe partial int Capture(NativeTimers timers, ulong* output, nuint capacity);
}

/// <summary>Rust deadline wheel with scheduler-owned callback dispatch.</summary>
public class TimeWheel
{
    private static readonly ILogger Logger = Logging.CreateLogger<TimeWheel>();
    private readonly NativeTimers _timers;
    private readonly Dictionary<ulong, Timer> _callbacks = [];
    private ulong _next;

    public TimeWheel(long startTick = 0)
    {
        _timers = new NativeTimers(startTick);
        CurrentTick = startTick;
    }

    public long CurrentTick { get; private set; }
    public bool HasTimers => _callbacks.Count != 0;

    public Timer Schedule(long delayTicks, Action callback) =>
        ScheduleAbsolute(TickMath.SaturatingAddTick(CurrentTick, delayTicks), callback);

    public Timer ScheduleAbsolute(long targetTick, Action callback)
    {
        var timer = new Timer
        {
            ExpirationTick = targetTick, Callback = callback, Id = checked(++_next), Wheel = _timers
        };
        _callbacks.Add(timer.Id, timer);
        NativeTimers.Add(_timers, timer.Id, targetTick);
        return timer;
    }

    public void Advance(long targetTick)
    {
        // Rust releases its wheel lock before returning each due ID. Advance
        // one callback at a time so callbacks can cancel, remove, reschedule
        // siblings or arm new timers between the current tick and target.
        while (CurrentTick < targetTick)
        {
            var id = NativeTimers.Advance(_timers, targetTick, out var tick);
            CurrentTick = tick;
            if (id == 0) break;
            if (!_callbacks.Remove(id, out var timer)) throw new InvalidOperationException("Unknown timer.");
            timer.Wheel = null;
            if (timer.Canceled) continue;
            Logger.LogTraceDeferred(
                "[TimeWheel] Fire timer currentTick={CurrentTick} expiration={Expiration} callback={Callback}",
                $"{tick}{timer.ExpirationTick}{timer.Callback?.Method.Name ?? "<null>"}");
            timer.Callback?.Invoke();
        }
    }

    internal bool HasLiveTimerDueWithinTwoTicks() => HasTimers && NativeTimers.Near(_timers) != 0;

    public long? GetNextExpiration() =>
        HasTimers && NativeTimers.Deadline(_timers, 0, out var tick) != 0 ? tick : null;

    internal long? GetNextIdleExpiration() =>
        HasTimers && NativeTimers.Deadline(_timers, 1, out var tick) != 0 ? tick : null;

    internal unsafe List<Timer> CaptureLiveTimers()
    {
        var ids = new ulong[_callbacks.Count];
        fixed (ulong* output = ids)
        {
            var count = NativeTimers.Capture(_timers, output, (nuint)ids.Length);
            if (count < 0) throw new InvalidOperationException("Inconsistent timer registry.");
            var result = new List<Timer>(count);
            for (var i = 0; i < count; i++) result.Add(_callbacks[ids[i]]);
            return result;
        }
    }

    internal void RemoveCheckpointTimers(IEnumerable<Timer> timers)
    {
        foreach (var timer in timers)
        {
            if (timer.Wheel != _timers || NativeTimers.Remove(_timers, timer.Id) == 0) continue;
            _callbacks.Remove(timer.Id);
            timer.Wheel = null;
            timer.Cancel();
        }
    }
}

internal static class TickMath
{
    internal static long SaturatingAddTick(long left, long right)
    {
        if (right > 0 && left > long.MaxValue - right) return long.MaxValue;
        if (right < 0 && left < long.MinValue - right) return long.MinValue;
        return left + right;
    }
}
