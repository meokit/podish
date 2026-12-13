using Fiberish.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Fiberish.Core;

public class Timer
{
    public Action? Callback { get; set; }
#if FIBER_NATIVE_KERNEL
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
#else
    public long ExpirationTick { get; set; }
    public bool Canceled { get; set; }
#endif
    public Timer? Next { get; set; }
    public Timer? Prev { get; set; }

    public void Cancel()
    {
        Canceled = true;
    }
}

#if !FIBER_NATIVE_KERNEL
/// <summary>
///     A hierarchical time wheel implementation optimized for fast insertion and tick processing.
///     Tick size is assumed to be 1 millisecond.
/// </summary>
public class TimeWheel
{
    private const int TVR_BITS = 8;
    private const int TVN_BITS = 6;
    private const int TVR_SIZE = 1 << TVR_BITS;
    private const int TVN_SIZE = 1 << TVN_BITS;
    private const int TVR_MASK = TVR_SIZE - 1;
    private const int TVN_MASK = TVN_SIZE - 1;
    private static readonly ILogger Logger = Logging.CreateLogger<TimeWheel>();

    private readonly Timer?[] _tv1 = new Timer?[TVR_SIZE];
    private readonly Timer?[] _tv2 = new Timer?[TVN_SIZE];
    private readonly Timer?[] _tv3 = new Timer?[TVN_SIZE];
    private readonly Timer?[] _tv4 = new Timer?[TVN_SIZE];
    private readonly Timer?[] _tv5 = new Timer?[TVN_SIZE];
    private int _count;

    public TimeWheel(long startTick = 0)
    {
        CurrentTick = startTick;
    }

    public long CurrentTick { get; private set; } // Milliseconds

    public bool HasTimers => _count > 0;

    public Timer Schedule(long delayTicks, Action callback)
    {
        return ScheduleAbsolute(CurrentTick + delayTicks, callback);
    }

    public Timer ScheduleAbsolute(long targetTick, Action callback)
    {
        var timer = new Timer { ExpirationTick = targetTick, Callback = callback };
        AddTimer(timer);
        _count++;
        return timer;
    }

    private void AddTimer(Timer timer)
    {
        var expires = timer.ExpirationTick;
        var idx = expires - CurrentTick;
        Timer?[] vec;
        int slot;

        if (idx < 0)
        {
            vec = _tv1;
            slot = (int)(CurrentTick & TVR_MASK);
        }
        else if (idx < TVR_SIZE)
        {
            vec = _tv1;
            slot = (int)(expires & TVR_MASK);
        }
        else if (idx < 1 << (TVR_BITS + TVN_BITS))
        {
            vec = _tv2;
            slot = (int)((expires >> TVR_BITS) & TVN_MASK);
        }
        else if (idx < 1 << (TVR_BITS + 2 * TVN_BITS))
        {
            vec = _tv3;
            slot = (int)((expires >> (TVR_BITS + TVN_BITS)) & TVN_MASK);
        }
        else if (idx < 1 << (TVR_BITS + 3 * TVN_BITS))
        {
            vec = _tv4;
            slot = (int)((expires >> (TVR_BITS + 2 * TVN_BITS)) & TVN_MASK);
        }
        else
        {
            vec = _tv5;
            slot = (int)((expires >> (TVR_BITS + 3 * TVN_BITS)) & TVN_MASK);
        }

        var head = vec[slot];
        timer.Next = head;
        timer.Prev = null;
        if (head != null) head.Prev = timer;
        vec[slot] = timer;
    }

    public void Advance(long targetTick)
    {
        while (CurrentTick < targetTick)
        {
            var index = (int)(CurrentTick & TVR_MASK);
            if (index == 0 && CurrentTick != 0) CascadeIfNecessary();

            var timer = _tv1[index];
            _tv1[index] = null;

            while (timer != null)
            {
                var next = timer.Next;
                if (!timer.Canceled)
                {
                    Logger.LogTraceDeferred(
                        "[TimeWheel] Fire timer currentTick={CurrentTick} expiration={Expiration} callback={Callback}",
                        $"{CurrentTick}{timer.ExpirationTick}{timer.Callback?.Method.Name ?? "<null>"}");
                    timer.Callback?.Invoke();
                }

                _count--;
                timer = next;
            }

            CurrentTick++;
        }
    }

    internal bool HasLiveTimerDueWithinTwoTicks()
    {
        if (!HasTimers) return false;

        var firstTick = CurrentTick;
        var lastTick = firstTick <= long.MaxValue - 2 ? firstTick + 2 : long.MaxValue;
        for (var tick = firstTick; ; ++tick)
        {
            var slot = (int)(tick & TVR_MASK);
            if (HasLiveDeadline(_tv1[slot], lastTick)) return true;
            // CurrentTick has yet to be processed. Its upper buckets still
            // participate if this window reaches a cascade boundary.
            if (slot == 0 && tick != 0 && HasLiveCascadeDeadline(tick, lastTick)) return true;
            if (tick == lastTick) return false;
        }
    }

    private bool HasLiveCascadeDeadline(long tick, long lastTick)
    {
        var index = (int)((tick >> TVR_BITS) & TVN_MASK);
        if (HasLiveDeadline(_tv2[index], lastTick)) return true;
        if (index != 0) return false;

        index = (int)((tick >> (TVR_BITS + TVN_BITS)) & TVN_MASK);
        if (HasLiveDeadline(_tv3[index], lastTick)) return true;
        if (index != 0) return false;

        index = (int)((tick >> (TVR_BITS + 2 * TVN_BITS)) & TVN_MASK);
        if (HasLiveDeadline(_tv4[index], lastTick)) return true;
        if (index != 0) return false;

        index = (int)((tick >> (TVR_BITS + 3 * TVN_BITS)) & TVN_MASK);
        return HasLiveDeadline(_tv5[index], lastTick);
    }

    private static bool HasLiveDeadline(Timer? timer, long lastTick)
    {
        for (; timer != null; timer = timer.Next)
            if (!timer.Canceled && timer.ExpirationTick <= lastTick) return true;
        return false;
    }

    public long? GetNextExpiration() => FindNextExpirations(includeCanceled: false).Live;

    // Enumerate in insertion order within each current wheel bucket. Re-inserting
    // in this order recreates the bucket traversal order, including equal deadlines.
    internal List<Timer> CaptureLiveTimers()
    {
        var result = new List<Timer>();
        foreach (var level in new[] { _tv1, _tv2, _tv3, _tv4, _tv5 })
            foreach (var head in level)
            {
                var bucket = new List<Timer>();
                for (var timer = head; timer != null; timer = timer.Next)
                    if (!timer.Canceled) bucket.Add(timer);
                bucket.Reverse();
                result.AddRange(bucket);
            }
        return result;
    }

    internal void RemoveCheckpointTimers(IEnumerable<Timer> timers)
    {
        var remove = timers.ToHashSet(ReferenceEqualityComparer.Instance);
        foreach (var level in new[] { _tv1, _tv2, _tv3, _tv4, _tv5 })
            for (var i = 0; i < level.Length; i++)
                for (var timer = level[i]; timer != null;)
                {
                    var next = timer.Next;
                    if (remove.Contains(timer))
                    {
                        if (timer.Prev == null) level[i] = next;
                        else timer.Prev.Next = next;
                        if (next != null) next.Prev = timer.Prev;
                        timer.Next = timer.Prev = null;
                        timer.Cancel();
                        _count--;
                    }
                    timer = next;
                }
    }

    internal long? GetNextIdleExpiration()
    {
        var deadlines = FindNextExpirations(includeCanceled: true);
        // A wheel containing only canceled entries still needs to advance
        // past their expiration ticks so it can release their callbacks.
        return deadlines.Live ?? deadlines.Canceled;
    }

    private struct PendingDeadlines
    {
        public long? Live;
        public long? Canceled;
    }

    private PendingDeadlines FindNextExpirations(bool includeCanceled)
    {
        var deadlines = new PendingDeadlines();
        if (!HasTimers) return deadlines;

        FindEarlierExpirations(_tv1, 0, includeCanceled, ref deadlines);
        FindEarlierExpirations(_tv2, TVR_BITS, includeCanceled, ref deadlines);
        FindEarlierExpirations(_tv3, TVR_BITS + TVN_BITS, includeCanceled, ref deadlines);
        FindEarlierExpirations(_tv4, TVR_BITS + 2 * TVN_BITS, includeCanceled, ref deadlines);
        FindEarlierExpirations(_tv5, TVR_BITS + 3 * TVN_BITS, includeCanceled, ref deadlines);
        return deadlines;
    }

    private void FindEarlierExpirations(Timer?[] level, int shift, bool includeCanceled, ref PendingDeadlines deadlines)
    {
        var bucket = CurrentTick >> shift;
        var tickMask = (1L << shift) - 1;
        // The current tick is still pending. An aligned upper slot can
        // cascade now; otherwise its next eligible slot is one bucket ahead.
        if (shift != 0 && (CurrentTick == 0 || (CurrentTick & tickMask) != 0)) ++bucket;

        var lastBucket = long.MaxValue >> shift;
        for (var scanned = 0; scanned < level.Length && bucket <= lastBucket; ++scanned)
        {
            // Remaining buckets cannot contain an earlier deadline.
            if (deadlines.Live is { } deadline && (bucket << shift) >= deadline) break;
            for (var timer = level[(int)(bucket & (level.Length - 1))]; timer != null; timer = timer.Next)
            {
                var expires = timer.ExpirationTick;
                if (!timer.Canceled)
                {
                    if (!deadlines.Live.HasValue || expires < deadlines.Live.Value) deadlines.Live = expires;
                }
                else if (includeCanceled && !deadlines.Live.HasValue &&
                         (!deadlines.Canceled.HasValue || expires < deadlines.Canceled.Value))
                    deadlines.Canceled = expires;
            }
            if (bucket == lastBucket) break;
            ++bucket;
        }
    }

    private void Cascade(Timer?[] vec, int index)
    {
        var timer = vec[index];
        vec[index] = null;
        while (timer != null)
        {
            var next = timer.Next;
            AddTimer(timer);
            timer = next;
        }
    }

    private void CascadeIfNecessary()
    {
        var tick = CurrentTick;
        var idx1 = (int)((tick >> TVR_BITS) & TVN_MASK);
        Cascade(_tv2, idx1);
        if (idx1 != 0) return;

        var idx2 = (int)((tick >> (TVR_BITS + TVN_BITS)) & TVN_MASK);
        Cascade(_tv3, idx2);
        if (idx2 != 0) return;

        var idx3 = (int)((tick >> (TVR_BITS + 2 * TVN_BITS)) & TVN_MASK);
        Cascade(_tv4, idx3);
        if (idx3 != 0) return;

        var idx4 = (int)((tick >> (TVR_BITS + 3 * TVN_BITS)) & TVN_MASK);
        Cascade(_tv5, idx4);
    }
}
#endif
