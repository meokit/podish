using Podish.Core;
using Xunit;

namespace Fiberish.Tests.Podish;

public sealed class TerminalDeliveryTests
{
    [Fact]
    public void TerminalPacket_IsDeliveredExactlyOnceWhenTheOutputRingIsFull()
    {
        // The ring is full for the first two attempts, then the drain interrupt
        // frees a slot: the packet must be written once and only once.
        var attempts = 0;
        var waits = 0;
        var delivered = TerminalDelivery.Deliver(
            () => ++attempts > 2,
            () => waits++,
            () => waits * 10L,
            timeoutMs: 5000);

        Assert.True(delivered);
        Assert.Equal(3, attempts);
        Assert.Equal(2, waits);

        // The same packet still reports the storage outcome that preceded it.
        var payload = PodishExitNotice.Build(2, 7, PodishExitNotice.Failed, "flush failed");
        var (code, status, message) = PodishExitNotice.Parse(payload);
        Assert.Equal(7, code);
        Assert.Equal(PodishExitNotice.Failed, status);
        Assert.Equal("flush failed", message);
    }

    [Fact]
    public void TerminalPacket_StopsAtTheDeadlineInsteadOfSpinningForever()
    {
        var attempts = 0;
        var now = 0L;
        var delivered = TerminalDelivery.Deliver(
            () => { attempts++; return false; },
            () => now += 100,
            () => now,
            timeoutMs: 300);

        Assert.False(delivered);
        Assert.InRange(attempts, 3, 5);
    }

    [Fact]
    public void TerminalPacket_SucceedsImmediatelyOnAnEmptyRing()
    {
        var delivered = TerminalDelivery.Deliver(() => true, () => throw new Xunit.Sdk.XunitException("waited"),
            () => 0L, timeoutMs: 1000);
        Assert.True(delivered);
    }
}
