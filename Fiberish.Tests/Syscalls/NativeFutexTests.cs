#if FIBER_NATIVE_KERNEL
using Fiberish.Core;
using Xunit;

namespace Fiberish.Tests.Syscalls;

public class NativeFutexTests
{
    [Fact]
    public void RequeuePublishesEveryMovedKeyBeforeFirstCallback()
    {
        using var env = new SyscallTestEnv();
        var f = env.Sm.Futex;
        var a = FutexKey.Private(env.Mem, 0x10000, 0);
        var b = FutexKey.Private(env.Mem, 0x10000, 4);
        var first = f.PrepareWait(a);
        var moved = Enumerable.Range(0, 130).Select(_ => f.PrepareWait(a, 2)).ToArray();
        var registration = f.CreateWaitRegistration(a, moved[^1]);
        var called = false;
        first.BindSuccessCallback(() =>
        {
            called = true;
            Assert.Equal(0, f.GetWaiterCount(a));
            Assert.Equal(moved.Length, f.GetWaiterCount(b));
            Assert.Equal(moved.Length - 1, f.CheckpointOrdinal(moved[^1]));
            registration.Cancel();
            Assert.Equal(0, f.Wake(b, int.MaxValue, 1));
            Assert.Equal(moved.Length - 1, f.Wake(b, int.MaxValue, 2));
        });
        var result = f.Select(a, b, uint.MaxValue, 1, int.MaxValue, true);
        Assert.True(called);
        Assert.Equal(1, result.First);
        Assert.Equal(moved.Length, result.Second);
        Assert.False(moved[^1].Result);
        Assert.Equal(0, f.CheckpointTotalWaiterCount);
    }

#if FIBER_AARCH64_SMP
    [Fact]
    public void AClaimedTicketBeatsCancellationAndCallbacksRunOnlyAtJoin()
    {
        using var env = new SyscallTestEnv();
        var f = env.Sm.Futex;
        var key = FutexKey.Private(env.Mem, 0x10000, 0);
        var epoch = f.ReadEpoch(key);
        Assert.Equal(0, f.WakeParallel(key, 1, 1));
        Assert.Null(f.TryParkParallel(key, 1, epoch));
        var callbacks = new List<int>();
        var waiters = Enumerable.Range(0, 130).Select(i =>
        {
            var w = f.TryParkParallel(key, 1, f.ReadEpoch(key))!;
            w.BindSuccessCallback(() => callbacks.Add(i));
            return w;
        }).ToArray();
        Assert.Equal(130, f.WakeParallel(key, int.MaxValue, 1));
        foreach (var w in waiters) f.PublishWait(w);
        foreach (var w in waiters) f.CancelWait(key, w);
        Assert.Empty(callbacks);
        f.DrainParallel(key);
        Assert.Equal(Enumerable.Range(0, 130), callbacks);
        Assert.Equal(0, f.CheckpointTotalWaiterCount);
    }
#endif
}
#endif
