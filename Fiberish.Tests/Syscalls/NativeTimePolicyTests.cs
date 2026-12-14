#if FIBER_NATIVE_KERNEL
using Fiberish.Syscalls;
using Xunit;

namespace Fiberish.Tests.Syscalls;

public class NativeTimePolicyTests
{
    [Fact]
    public void TimestampActionsAndAccessPolicyCrossNativeAbi()
    {
        const int now = 0x3fffffff;
        const int omit = 0x3ffffffe;
        Assert.Equal(0, NativeNameiPolicy.TimeAction(false, 999_999_999));
        Assert.Equal(-22, NativeNameiPolicy.TimeAction(false, 1_000_000_000));
        Assert.Equal(1, NativeNameiPolicy.TimeAction(false, now));
        Assert.Equal(2, NativeNameiPolicy.TimeAction(false, omit));
        Assert.Equal(1, NativeNameiPolicy.TimeAction(true, -1));
        Assert.Equal(0, NativeNameiPolicy.TimePermission(true, true, false, 0, 0));
        Assert.Equal(1, NativeNameiPolicy.TimePermission(true, false, false, now, now));
        Assert.Equal(-1, NativeNameiPolicy.TimePermission(true, false, false, now, omit));
        Assert.True(NativeNameiPolicy.TimevalValid(0, 999_999));
        Assert.False(NativeNameiPolicy.TimevalValid(-1, 0));
    }
}
#endif
