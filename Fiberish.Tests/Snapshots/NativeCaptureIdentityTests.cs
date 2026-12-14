#if FIBER_NATIVE_KERNEL
using Fiberish.Syscalls;
using Xunit;

namespace Fiberish.Tests.Snapshots;

public class NativeCaptureIdentityTests
{
    [Fact]
    public void CaptureIdentityUsesObjectIdentityAndKeepsInsertionOrder()
    {
        using var ids = new NativeCaptureIds<object>();
        var first = new object();
        var second = new object();
        Assert.False(ids.TryGetValue(first, out _));
        ids.Add(first, 0);
        ids.Add(second, 1);
        Assert.Equal(2, ids.Count);
        Assert.True(ids.TryGetValue(first, out var found));
        Assert.Equal(0, found);
        Assert.Equal(new[] { first, second }, ids.Select(pair => pair.Key));
        Assert.Throws<ArgumentException>(() => ids.Add(first, 2));
    }
}
#endif
