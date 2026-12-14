#if FIBER_NATIVE_KERNEL
using Fiberish.VFS;
using Xunit;

namespace Fiberish.Tests.VFS;

public class NativeMountPathTests
{
    [Fact]
    public void ComponentsAndCrossingPreserveDisplayStrings()
    {
        using var path = new NativeMountPath();
        path.Push("leaf");
        path.Push("目录");
        Assert.Equal("/目录/leaf", path.Finish());
        Assert.Equal(2, NativeMountPath.Step(true, true, false, true, true, true, false));
        Assert.Equal(-1, NativeMountPath.Step(true, true, false, false, false, false, false));
    }

    [Fact]
    public void RemountAndBindRespectFuseAndReadOnlyPolicies()
    {
        Assert.Equal(-1, NativeMountPath.Remount(0, 0, true, false, false, out _));
        Assert.Equal(-30, NativeMountPath.Remount(0, 1, false, true, true, out _));
        Assert.Equal(0, NativeMountPath.Remount(1, 0x100, true, false, true, out var flags));
        Assert.Equal(0x107u, flags);
        Assert.Equal(0, NativeMountPath.Bind(1, 4, true, false, true, out flags));
        Assert.Equal(5u, flags);
    }
}
#endif
