#if FIBER_AARCH64_SMP
using System.Diagnostics;
using Fiberish.Core;
using Xunit;

namespace Fiberish.Tests.Core;

public sealed class BrowserSmpBackoffTests
{
    [Theory]
    [InlineData(99, true, 5, 32)]
    [InlineData(100, true, 8, 0)]
    [InlineData(1, false, 8, 0)]
    [InlineData(1, true, 4, 0)]
    public void OnlyFrequentShortServicesPauseParallelDispatch(int us, bool deferred, int count, int expected)
    {
        var policy = new BrowserSmpBackoff();
        for (int i = 0; i < 8; i++)
        {
            Assert.False(policy.TrySolo(0));
            policy.Observe((uint)us, i < count && deferred);
        }
        for (int i = 0; i < expected; i++) Assert.True(policy.TrySolo(0));
        Assert.False(policy.TrySolo(0));
        for (int i = 0; i < 8; i++) policy.Observe(2000, false);
        Assert.False(policy.TrySolo(0));
    }

    [Fact]
    public void AdaptiveBurstRequiresTwoShortProbesAndStillExpires()
    {
        var policy = new BrowserSmpBackoff();
        for (int i = 0; i < 8; ++i)
        {
            Assert.False(policy.TrySolo(0));
            policy.Observe(99, true, adaptive: true);
        }
        for (int burst = 0; burst < 3; ++burst)
        {
            for (int i = 0; i < 32; ++i) Assert.True(policy.TrySolo(0));
            Assert.False(policy.TrySolo(0));
            policy.Observe(99, true, adaptive: true);
            Assert.False(policy.TrySolo(0));
            policy.Observe(99, true, adaptive: true);
        }
        Assert.False(policy.TrySolo(Stopwatch.Frequency / 500));
    }

    [Theory]
    [InlineData(100, true)]
    [InlineData(1, false)]
    public void OneNonServiceOrLongProbeRestoresFullObservationWindow(int us, bool service)
    {
        var policy = new BrowserSmpBackoff();
        for (int i = 0; i < 8; ++i) policy.Observe(1, true, adaptive: true);
        Assert.False(policy.TrySolo(Stopwatch.Frequency / 500));
        policy.Observe(1, true, adaptive: true);
        policy.Observe((uint)us, service, adaptive: true);
        for (int i = 0; i < 6; ++i)
        {
            Assert.False(policy.TrySolo(0));
            policy.Observe(1, i < 4, adaptive: true);
        }
        Assert.True(policy.TrySolo(0));
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(4096, 4096)]
    [InlineData(250_000, 8192)]
    [InlineData(1_000_000, 8192)]
    public void BackoffBoundsSoloWorkWithoutExtendingShortSlices(int requested, int expected)
    {
        var policy = new BrowserSmpBackoff();
        for (var i = 0; i < 8; ++i) policy.Observe(1, true);
        Assert.True(policy.TrySolo(0));
        Assert.Equal(expected, policy.LimitSoloSlice(requested));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RepeatedBurstsGrowTheSliceUntilParallelWorkResumes(bool adaptive)
    {
        var policy = new BrowserSmpBackoff();
        const int normal = 1_000_000;
        foreach (var expected in new[] { 8192, 32768, 131072, 524288, normal, normal })
        {
            var probes = adaptive && expected != 8192 ? 2 : 8;
            for (int i = 0; i < probes; ++i) policy.Observe(1, true, adaptive);
            Assert.True(policy.TrySolo(0));
            Assert.Equal(expected, policy.LimitSoloSlice(normal));
            Assert.False(policy.TrySolo(Stopwatch.Frequency / 500));
        }
        for (var i = 0; i < 8; ++i) policy.Observe(2000, false, adaptive);
        Assert.False(policy.TrySolo(0));
        for (var i = 0; i < 8; ++i) policy.Observe(1, true, adaptive);
        Assert.True(policy.TrySolo(0));
        Assert.Equal(8192, policy.LimitSoloSlice(normal));
    }

    [Fact]
    public void TimeBudgetExpiresEvenWithUnusedDispatches()
    {
        var policy = new BrowserSmpBackoff();
        for (int i = 0; i < 8; i++) policy.Observe(1, true);
        Assert.True(policy.TrySolo(Stopwatch.Frequency / 500 - 1));
        Assert.False(policy.TrySolo(Stopwatch.Frequency / 500));
        Assert.False(policy.TrySolo(0));
    }
}
#endif
