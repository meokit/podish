#if FIBER_NATIVE_KERNEL
using Fiberish.Memory;
using Xunit;

namespace Fiberish.Tests.Memory;

public class NativePressureTests
{
    [Fact]
    public void AccountingTracksClassesAndMaintenanceClaims()
    {
        using var state = new NativePressureAccounting();
        state.Track(1, 0, 2);
        state.Track(2, 1, 3);
        state.Delta(2, 2);
        Assert.Equal((7L, 5L, 0L), state.Counts());
        state.Writeback(3, true);
        state.Writeback(4, false);
        Assert.Equal((7L, 5L, 0L), state.Counts());
        Assert.True(state.Claim(100, 10));
        Assert.False(state.Claim(109, 10));
        Assert.True(state.Claim(110, 10));
        state.Untrack(2);
        Assert.Equal((2L, 0L, 0L), state.Counts());
    }

    [Fact]
    public void HostLockStateTracksSharedPagesAndDisposal()
    {
        using var locks = new NativeHostLocks();
        Assert.Equal(2, locks.Acquire((nint)4096));
        locks.Commit((nint)4096);
        Assert.Equal(1, locks.Acquire((nint)4096));
        Assert.False(locks.Release((nint)4096));
        Assert.True(locks.Release((nint)4096));
        Assert.False(locks.Release((nint)4096));
        Assert.Empty(locks.Drain());
        Assert.Equal(0, locks.Acquire((nint)4096));
    }
}
#endif
