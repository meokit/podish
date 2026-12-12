using Fiberish.Core;
using Fiberish.Core.Net;
using Fiberish.Memory;
using Fiberish.Native;
using Xunit;

namespace Fiberish.Tests.Core;

[CollectionDefinition("BrowserSchedulerHost", DisableParallelization = true)]
public sealed class BrowserSchedulerHostCollection
{
}

[Collection("BrowserSchedulerHost")]
public sealed class BrowserSchedulerIrqTests
{
    private const int InputReady = 1;
    private const int OutputDrained = 4;
    private const int Timer = 8;
    private const int SchedulerWake = 16;
    private const int HttpRpc = 64;

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void NativeDeadlineWaitDoesNotRoundTripPageTimer(bool completedJit, bool configureFallbackTimer)
    {
        const int jitReady = 1 << 14;
        int waits = 0;
        BrowserSchedulerHostBridge.Configure(InputReady, OutputDrained, Timer, SchedulerWake, HttpRpc,
            configureFallbackTimer ? _ => throw new InvalidOperationException("Native wait armed a page timer.") : null,
            configureFallbackTimer ? () => throw new InvalidOperationException("Native wait cancelled a page timer.") : null,
            _ => { },
            (mask, timeout) =>
            {
                Assert.NotEqual(0, mask & jitReady);
                Assert.InRange(timeout, 0, 40);
                waits++;
                return completedJit ? jitReady : 0;
            },
            _ => 0, _ => 0, _ => 0, irqJitReady: jitReady);
        Assert.Equal(configureFallbackTimer, BrowserSchedulerHostBridge.IsConfigured);
        BrowserSchedulerHostBridge.EnableNativeWaitTimeout();
        Assert.True(BrowserSchedulerHostBridge.IsConfigured);
        BrowserSchedulerHostBridge.WaitForEvent(40);
        Assert.Equal(1, waits);
    }

    [Fact]
    public void RunnableHostReplyObserverConsumesWakeOnlyWhenRequested()
    {
        int flags = SchedulerWake | Timer | HttpRpc | InputReady;
        int dispatched = 0;
        BrowserSchedulerHostBridge.Configure(InputReady, OutputDrained, Timer, SchedulerWake, HttpRpc,
            _ => { }, () => { }, bits => flags |= bits,
            (_, _) => throw new InvalidOperationException("Runnable poll must not block."),
            mask =>
            {
                int matched = flags & mask;
                flags &= ~matched;
                return matched;
            },
            _ => { dispatched++; return 1; }, _ => 0);

        Assert.False(BrowserSchedulerHostBridge.PollPendingInterrupts());
        Assert.Equal(1, dispatched);
        Assert.Equal(SchedulerWake | Timer | HttpRpc, flags);
        Assert.True(BrowserSchedulerHostBridge.PollPendingInterrupts(observeSchedulerWake: true));
        Assert.Equal(Timer | HttpRpc, flags);
        Assert.False(BrowserSchedulerHostBridge.PollPendingInterrupts(observeSchedulerWake: true));
        flags |= SchedulerWake;
        Assert.True(BrowserSchedulerHostBridge.PollPendingInterrupts(observeSchedulerWake: true));
    }

    [Fact]
    public void TunnelServiceSharesSchedulerParkAndRunnableTurns()
    {
        const int tunnel = 1 << 8;
        var calls = 0;
        var parks = 0;
        BrowserSchedulerHostBridge.Configure(InputReady, OutputDrained, Timer, SchedulerWake, HttpRpc,
            _ => { }, () => { }, _ => { },
            (mask, _) =>
            {
                Assert.NotEqual(0, mask & tunnel);
                Assert.Equal(1, calls); // pre-park service
                parks++;
                return tunnel;
            },
            _ => 0, _ => 0, _ => 0, tunnel, _ => () => { calls++; return false; });
        using var ns = LoopbackNetNamespace.CreateTunnel(0x0a580002, 24, 1280);
        using (BrowserSchedulerHostBridge.AttachTunnel(ns))
        {
            BrowserSchedulerHostBridge.WaitForEvent(-1);
            Assert.Equal(1, parks);
            Assert.Equal(2, calls); // service on actual IRQ wake
            BrowserSchedulerHostBridge.PollPendingInterrupts();
            Assert.Equal(3, calls); // runnable turn also drains egress
        }
        BrowserSchedulerHostBridge.PollPendingInterrupts();
        Assert.Equal(3, calls);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(257)]
    public void RunnableTaskServicesInputAndOutputInterruptsBetweenSlices(int packets)
    {
        using var memory = new MemoryRuntimeContext();
        using var kernel = new KernelScheduler();
        using var cpu = new Engine(memory);
        var task = new FiberTask(101, TestRuntimeFactory.CreateProcess(100, memory), cpu, kernel);
        var flags = 0;
        var pendingInput = 0;
        var pendingOutput = 0;
        var dispatched = 0;
        var flushed = 0;
        var progress = new List<(int Input, int Output)>();

        BrowserSchedulerHostBridge.Configure(InputReady, OutputDrained, Timer, SchedulerWake, HttpRpc,
            _ => { }, () => { }, bits => flags |= bits,
            (_, _) => throw new InvalidOperationException("The runnable IRQ poll must not block."),
            mask =>
            {
                var matched = flags & mask;
                flags &= ~matched;
                return matched;
            },
            budget =>
            {
                var count = Math.Min(budget, pendingInput);
                pendingInput -= count;
                dispatched += count;
                return count;
            },
            budget =>
            {
                var count = Math.Min(budget, pendingOutput);
                pendingOutput -= count;
                flushed += count;
                return count;
            });

        async void RunTask()
        {
            // Publish IRQs only after runnable work has begun. No producer
            // re-signals the coalesced bits while the task keeps yielding.
            pendingInput = pendingOutput = packets;
            flags |= InputReady | OutputDrained | Timer | SchedulerWake | HttpRpc;
            for (var slice = 0; slice < 4; slice++)
            {
                await new YieldAwaitable(task);
                progress.Add((dispatched, flushed));
            }
            task.Exited = true;
            task.Status = FiberTaskStatus.Terminated;
        }

        task.Continuation = RunTask;
        kernel.Run(1000, pollBrowserHost: true);

        Assert.Equal(4, progress.Count);
        for (var i = 0; i < progress.Count; i++)
        {
            var expected = Math.Min((i + 1) * 128, packets);
            Assert.Equal((expected, expected), progress[i]);
        }
        // Active polling does not steal an idle wake or an HTTP completion
        // that arrived before its waiter was registered.
        Assert.Equal(Timer | SchedulerWake | HttpRpc, flags);
    }
}
