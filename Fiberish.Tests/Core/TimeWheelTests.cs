using Fiberish.Core;
using Xunit;

namespace Fiberish.Tests.Core;

public class TimeWheelTests
{
    [Fact]
    public void Advance_CanCancelASiblingAndScheduleInsideTheTargetWindow()
    {
        var wheel = new TimeWheel();
        var ticks = new List<long>();
        var sibling = wheel.ScheduleAbsolute(7, () => ticks.Add(-1));
        wheel.ScheduleAbsolute(7, () =>
        {
            ticks.Add(wheel.CurrentTick);
            sibling.Cancel();
            wheel.Schedule(300, () => ticks.Add(wheel.CurrentTick));
        });
        wheel.Advance(500);
        Assert.Equal(new long[] { 7, 307 }, ticks);
        Assert.Equal(500, wheel.CurrentTick);
        Assert.False(wheel.HasTimers);
    }

    [Fact]
    public void AdvanceAndDeadlineQueries_AfterWarmup_DoNotAllocateManagedMemory()
    {
        var wheel = new TimeWheel();
        var fired = 0;
        for (var i = 0; i < 1024; i++) wheel.Schedule(i, () => fired++);

        long allocated = 0;
        for (var i = 0; i < 1024; i++)
        {
            if (i == 128) allocated = GC.GetAllocatedBytesForCurrentThread();
            if (!wheel.HasLiveTimerDueWithinTwoTicks() || wheel.GetNextExpiration() != i ||
                wheel.GetNextIdleExpiration() != i) throw new InvalidOperationException();
            wheel.Advance(i + 1);
        }
        var bytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
        Assert.Equal(0, bytes);
        Assert.Equal(1024, fired);
        Assert.False(wheel.HasTimers);
    }

    [Fact]
    public void Schedule_FiresAtCorrectTick()
    {
        var wheel = new TimeWheel();
        var fired1 = false;
        var fired2 = false;

        wheel.Schedule(50, () => fired1 = true);
        wheel.Schedule(100, () => fired2 = true);

        Assert.True(wheel.HasTimers);

        wheel.Advance(50);
        Assert.False(fired1);
        Assert.False(fired2);

        wheel.Advance(51);
        Assert.True(fired1);
        Assert.False(fired2);

        wheel.Advance(101);
        Assert.True(fired2);
    }

    [Fact]
    public void Schedule_Rollover_CascadesProperly()
    {
        var wheel = new TimeWheel();
        var firedTv2 = false;
        var firedTv3 = false;
        var firedTv4 = false;

        long delayTv2 = 300; // Requires _tv2 (1 << 8 = 256)
        long delayTv3 = 20000; // Requires _tv3 (1 << 14 = 16384)
        long delayTv4 = 2000000; // Requires _tv4 (1 << 20 = 1048576)

        wheel.Schedule(delayTv2, () => firedTv2 = true);
        wheel.Schedule(delayTv3, () => firedTv3 = true);
        wheel.Schedule(delayTv4, () => firedTv4 = true);

        wheel.Advance(delayTv2);
        Assert.False(firedTv2);
        wheel.Advance(delayTv2 + 1);
        Assert.True(firedTv2);

        wheel.Advance(delayTv3);
        Assert.False(firedTv3);
        wheel.Advance(delayTv3 + 1);
        Assert.True(firedTv3);

        wheel.Advance(delayTv4);
        Assert.False(firedTv4);
        wheel.Advance(delayTv4 + 1);
        Assert.True(firedTv4);
    }

    [Fact]
    public void Cancel_Timer_DoesNotFire()
    {
        var wheel = new TimeWheel();
        var fired = false;

        var timer = wheel.Schedule(100, () => fired = true);
        timer.Cancel();

        wheel.Advance(101);
        Assert.False(fired); // Should not have fired
        Assert.False(wheel.HasTimers); // Swept
    }

    [Fact]
    public void HasTimers_Accurate()
    {
        var wheel = new TimeWheel();
        Assert.False(wheel.HasTimers);

        var timer = wheel.Schedule(10, () => { });
        Assert.True(wheel.HasTimers);

        wheel.Advance(11);
        Assert.False(wheel.HasTimers);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(120_000)]
    public void NearDeadlineIgnoresCanceledTimersStillIndexed(long delay)
    {
        var wheel = new TimeWheel();
        var fired = false;
        wheel.Schedule(delay, () => fired = true).Cancel();

        Assert.True(wheel.HasTimers);
        Assert.False(wheel.HasLiveTimerDueWithinTwoTicks());

        wheel.Advance(delay + 1);
        Assert.False(fired);
        Assert.False(wheel.HasTimers);
    }

    [Fact]
    public void NearDeadlineIncludesOverdueCurrentAndSecondTick()
    {
        var wheel = new TimeWheel(startTick: 17);
        var fired = new List<int>();
        wheel.ScheduleAbsolute(21, () => fired.Add(21));
        Assert.False(wheel.HasLiveTimerDueWithinTwoTicks());

        wheel.ScheduleAbsolute(16, () => fired.Add(16));
        Assert.True(wheel.HasLiveTimerDueWithinTwoTicks());
        wheel.Advance(18);
        Assert.Equal(new[] { 16 }, fired);
        Assert.False(wheel.HasLiveTimerDueWithinTwoTicks());

        wheel.ScheduleAbsolute(20, () => fired.Add(20));
        Assert.True(wheel.HasLiveTimerDueWithinTwoTicks());
        wheel.Advance(20);
        Assert.Equal(new[] { 16 }, fired);
        Assert.True(wheel.HasLiveTimerDueWithinTwoTicks());
        wheel.Advance(22);
        Assert.Equal(new[] { 16, 20, 21 }, fired);
        Assert.False(wheel.HasLiveTimerDueWithinTwoTicks());
    }

    [Theory]
    [InlineData(1L << 8)]
    [InlineData(1L << 14)]
    [InlineData(1L << 20)]
    [InlineData(1L << 26)]
    public void NearDeadlineIncludesEachCascadeBoundary(long boundary)
    {
        var wheel = new TimeWheel();
        var fired = false;
        wheel.ScheduleAbsolute(boundary, () => fired = true);

        wheel.Advance(boundary - 3);
        Assert.False(wheel.HasLiveTimerDueWithinTwoTicks());
        wheel.Advance(boundary - 2);
        Assert.True(wheel.HasLiveTimerDueWithinTwoTicks());
        wheel.Advance(boundary);
        Assert.False(fired);
        Assert.True(wheel.HasLiveTimerDueWithinTwoTicks());
        wheel.Advance(boundary + 1);
        Assert.True(fired);
        Assert.False(wheel.HasLiveTimerDueWithinTwoTicks());
    }

    [Fact]
    public void NearDeadlineChecksExpiryInsideCascadeBucket()
    {
        var wheel = new TimeWheel();
        wheel.ScheduleAbsolute(259, () => { });
        wheel.ScheduleAbsolute(256, () => { }).Cancel();

        wheel.Advance(256);
        Assert.False(wheel.HasLiveTimerDueWithinTwoTicks());
        wheel.Advance(257);
        Assert.True(wheel.HasLiveTimerDueWithinTwoTicks());
    }

    [Fact]
    public void NearDeadlineSaturatesAtTheLastTick()
    {
        var wheel = new TimeWheel(long.MaxValue - 1);
        var timer = wheel.ScheduleAbsolute(long.MaxValue, () => { });

        Assert.True(wheel.HasLiveTimerDueWithinTwoTicks());
        wheel.Advance(long.MaxValue);
        Assert.True(wheel.HasLiveTimerDueWithinTwoTicks());
        timer.Cancel();
        Assert.False(wheel.HasLiveTimerDueWithinTwoTicks());
    }

    [Fact]
    public void EarliestExpirationIncludesCurrentCascadeBeforeLaterLowerSlot()
    {
        var wheel = new TimeWheel();
        var fired = new List<int>();
        wheel.ScheduleAbsolute(256, () => fired.Add(256));
        wheel.Advance(256);
        wheel.ScheduleAbsolute(257, () => fired.Add(257));

        Assert.Equal(256, wheel.GetNextExpiration());
        wheel.Advance(257);
        Assert.Equal(new[] { 256 }, fired);
        Assert.Equal(257, wheel.GetNextExpiration());
        wheel.Advance(258);
        Assert.Equal(new[] { 256, 257 }, fired);
        Assert.Null(wheel.GetNextExpiration());
    }

    [Fact]
    public void EarliestExpirationFindsFutureWrapInTheCurrentUpperSlot()
    {
        var wheel = new TimeWheel(startTick: 255);
        wheel.ScheduleAbsolute(1 << 14, () => { });

        Assert.Equal(1 << 14, wheel.GetNextExpiration());
    }

    [Fact]
    public void EarliestExpirationChecksOtherTopSlotsWhenFirstHasFutureRotation()
    {
        var wheel = new TimeWheel();
        wheel.ScheduleAbsolute((1L << 32) + (1 << 26), () => { });
        var nearer = wheel.ScheduleAbsolute(2 << 26, () => { });

        Assert.Equal(2 << 26, wheel.GetNextExpiration());
        nearer.Cancel();
        Assert.Equal((1L << 32) + (1 << 26), wheel.GetNextExpiration());
    }

    [Fact]
    public void IdleExpirationUsesCanceledSweepOnlyWithoutALiveDeadline()
    {
        var wheel = new TimeWheel();
        var fired = false;
        wheel.ScheduleAbsolute(256, () => fired = true).Cancel();
        wheel.Advance(256);
        var later = wheel.ScheduleAbsolute(257, () => fired = true);

        Assert.Equal(257, wheel.GetNextExpiration());
        Assert.Equal(257, wheel.GetNextIdleExpiration());
        later.Cancel();
        Assert.Null(wheel.GetNextExpiration());
        Assert.Equal(256, wheel.GetNextIdleExpiration());

        wheel.Advance(257);
        Assert.Equal(257, wheel.GetNextIdleExpiration());
        wheel.Advance(258);
        Assert.Null(wheel.GetNextIdleExpiration());
        Assert.False(wheel.HasTimers);
        Assert.False(fired);
    }

    [Fact]
    public void Callback_CanRearmPeriodically()
    {
        var wheel = new TimeWheel();
        var ticks = new List<long>();
        void Tick()
        {
            ticks.Add(wheel.CurrentTick);
            if (ticks.Count < 3) wheel.Schedule(10, Tick);
        }

        wheel.Schedule(10, Tick);
        wheel.Advance(100);
        Assert.Equal(new long[] { 10, 20, 30 }, ticks);
        Assert.Equal(100, wheel.CurrentTick);
        Assert.False(wheel.HasTimers);
    }

    [Fact]
    public void Callback_ReschedulesAnotherDueTimerInTheFiringChain()
    {
        var wheel = new TimeWheel();
        var fired = new List<string>();
        var later = wheel.ScheduleAbsolute(7, () => fired.Add($"later@{wheel.CurrentTick}"));
        wheel.ScheduleAbsolute(7, () =>
        {
            fired.Add($"first@{wheel.CurrentTick}");
            later.ExpirationTick = 20;
        });

        wheel.Advance(30);
        Assert.Equal(new[] { "first@7", "later@20" }, fired);
        Assert.False(wheel.HasTimers);
    }

    [Fact]
    public void Callback_RemovesAnotherDueTimerInTheFiringChain()
    {
        var wheel = new TimeWheel();
        var fired = new List<string>();
        var later = wheel.ScheduleAbsolute(7, () => fired.Add("later"));
        wheel.ScheduleAbsolute(7, () =>
        {
            fired.Add("first");
            wheel.RemoveCheckpointTimers([later]);
        });

        wheel.Advance(8);
        Assert.Equal(new[] { "first" }, fired);
        Assert.False(wheel.HasTimers);
        Assert.True(later.Canceled);
    }

    [Fact]
    public void Callback_SchedulingAtTheDrainedTickFiresNextTick()
    {
        var wheel = new TimeWheel();
        var ticks = new List<long>();
        wheel.ScheduleAbsolute(7, () =>
        {
            ticks.Add(wheel.CurrentTick);
            wheel.ScheduleAbsolute(wheel.CurrentTick, () => ticks.Add(wheel.CurrentTick));
        });

        wheel.Advance(100);
        Assert.Equal(new long[] { 7, 8 }, ticks);
        Assert.False(wheel.HasTimers);
    }

    [Fact]
    public void CaptureLiveTimers_RestoresLogicalOrder()
    {
        var original = new TimeWheel(startTick: 17);
        var originalLog = new List<string>();
        var restoredLog = new List<string>();
        var labels = new Dictionary<Fiberish.Core.Timer, string>(ReferenceEqualityComparer.Instance);
        foreach (var (label, deadline, canceled) in new (string, long, bool)[]
                 {
                     ("a", 400, false), ("b", 400, false), ("c", 30, false), ("d", 30, false),
                     ("e", 400, true), ("f", 900, false), ("g", 30, true)
                 })
        {
            var timer = original.ScheduleAbsolute(deadline, () => originalLog.Add($"{label}@{original.CurrentTick}"));
            labels.Add(timer, label);
            if (canceled) timer.Cancel();
        }

        var live = original.CaptureLiveTimers();
        Assert.Equal(5, live.Count);
        Assert.DoesNotContain(live, timer => labels[timer] is "e" or "g");
        var restored = new TimeWheel(original.CurrentTick);
        foreach (var timer in live)
        {
            var label = labels[timer];
            restored.ScheduleAbsolute(timer.ExpirationTick, () => restoredLog.Add($"{label}@{restored.CurrentTick}"));
        }

        original.Advance(1000);
        restored.Advance(1000);
        Assert.Equal(5, originalLog.Count);
        Assert.Equal(originalLog, restoredLog);
        Assert.DoesNotContain(originalLog, entry => entry.StartsWith("e@") || entry.StartsWith("g@"));
        Assert.False(original.HasTimers);
        Assert.False(restored.HasTimers);
    }
}
