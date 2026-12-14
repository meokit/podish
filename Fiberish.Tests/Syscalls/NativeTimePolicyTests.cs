#if FIBER_NATIVE_KERNEL
using Fiberish.Syscalls;
using Xunit;

namespace Fiberish.Tests.Syscalls;

public class NativeTimePolicyTests
{
    [Fact]
    public void UtimensAndFallocateRoutesCrossNativeAbi()
    {
        Assert.Equal(-14, NativeNameiPolicy.UtimensPreflight(0, -100, true));
        Assert.Equal(1, NativeNameiPolicy.UtimensPath(0x1000, -100, false, true, false, false));
        Assert.Equal(-9, NativeNameiPolicy.UtimensPath(0, 3, false, false, false, false));
        Assert.Equal(0, NativeNameiPolicy.UtimensPath(0, 3, false, false, true, false));
        Assert.Equal(-95, NativeNameiPolicy.FallocateArgs(4, -1, 0));
        Assert.Equal(-27, NativeNameiPolicy.Fallocate(0, long.MaxValue, 1, true, false, true, false, 0));
        Assert.Equal(1, NativeNameiPolicy.Fallocate(3, 0, 1, true, false, true, false, 0));
        Assert.Equal(2, NativeNameiPolicy.Fallocate(0, 0, 1, true, false, true, false, 0));
    }

    [Fact]
    public void SnapshotValidationCrossesNativeAbi()
    {
        Assert.True(NativeRestoreFiles.TableHeader(1, 65536, 0));
        Assert.False(NativeRestoreFiles.TableHeader(1, 65537, 0));
        Assert.False(NativeRestoreFiles.DescriptionFields(0, true, true, 0, 3));
        Assert.True(NativeRestoreFiles.GhostBudget(1, 1, 64 * 1024 * 1024 - 1));
        Assert.False(NativeRestoreFiles.GhostBudget(1, 1, 64 * 1024 * 1024));
    }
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
