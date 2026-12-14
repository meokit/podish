#if FIBER_NATIVE_KERNEL
using Fiberish.VFS;
using Xunit;

namespace Fiberish.Tests.VFS;

public class NativeNotifierTests
{
    [Fact]
    public void CloseBarrierWaitsForBothSidesAndEmitsOnce()
    {
        using var barrier = new NativeNotificationBarrier();
        Assert.False(barrier.Event(0));
        Assert.False(barrier.Event(0));
        Assert.False(barrier.Event(1));
        Assert.False(barrier.Event(2));
        Assert.True(barrier.Event(2));
        Assert.False(barrier.Event(1));
        Assert.False(barrier.Event(2));
    }

    [Fact]
    public void NotificationStateAndEligibility()
    {
        using var state = new NativeFileNotifier();
        Assert.Equal(-1, state.Get(4));
        state.Set(1, 42);
        Assert.Equal(42, state.Get(1));
        Assert.True(NativeFileNotifier.Async(0x2000, 42));
        Assert.False(NativeFileNotifier.Async(0x2001, 42));
        Assert.Equal(3, NativeFileNotifier.Dnotify(1, 1, true, 42));
        Assert.Equal(1, NativeFileNotifier.Dnotify(unchecked((int)0x80000001), 1, true, 42));
        Assert.Equal(0, NativeFileNotifier.Dnotify(1, 1, false, 42));
    }
}
#endif
