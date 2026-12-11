using Podish.Core.Graphics;
using Xunit;

namespace Fiberish.Tests.Podish;

public sealed class NativeGpuRetirementPumpTests
{
    [Fact(Timeout = 10000)]
    public async Task OnePollWorkerRetiresIndependentFencesWithoutHeadOfLineBlocking()
    {
        var pump = new NativeGpuRetirementPump();
        int slowReady = 0;
        int slowRetired = 0;
        int fastRetired = 0;
        var slow = pump.Enqueue(() => Volatile.Read(ref slowReady) == 0 ? NativeGpuRetirementPump.Pending : 0,
            result => { Assert.Equal(0, result); Interlocked.Increment(ref slowRetired); });
        try
        {
            var fast = Enumerable.Range(0, 256).Select(i => pump.Enqueue(
                () => i % 2 == 0 ? 0 : -2,
                result => { Assert.Equal(i % 2 == 0 ? 0 : -2, result); Interlocked.Increment(ref fastRetired); })).ToArray();

            await Task.WhenAll(fast).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(256, fastRetired);
            Assert.False(slow.IsCompleted);
            Assert.Equal(0, slowRetired);
            Assert.Equal(1, pump.WorkerStarts);
        }
        finally
        {
            Volatile.Write(ref slowReady, 1);
            await slow.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.Equal(1, slowRetired);
    }

    [Fact(Timeout = 10000)]
    public async Task InvalidPollAndRetirementCallbackFailureDoNotStopOtherFences()
    {
        var pump = new NativeGpuRetirementPump();
        var failedPoll = pump.Enqueue(() => throw new InvalidOperationException("native failure"),
            result => Assert.Equal(-1, result));
        var failedCallback = pump.Enqueue(() => 0, _ => throw new InvalidOperationException("callback failure"));
        var good = pump.Enqueue(() => 0, result => Assert.Equal(0, result));
        await failedPoll.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<InvalidOperationException>(() => failedCallback.WaitAsync(TimeSpan.FromSeconds(5)));
        await good.WaitAsync(TimeSpan.FromSeconds(5));
    }
}
