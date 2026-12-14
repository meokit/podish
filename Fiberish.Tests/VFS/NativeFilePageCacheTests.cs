#if FIBER_NATIVE_KERNEL
using Fiberish.VFS;
using Xunit;

namespace Fiberish.Tests.VFS;

public class NativeFilePageCacheTests
{
    private static InodePageRecord Record(uint index) => new()
    {
        PageIndex = index,
        Ptr = IntPtr.Zero,
        BackingKind = FilePageBackingKind.AllocatedPageCache
    };

    [Fact]
    public void IndexRangeRemovalAndSlotReuseRemainCoherent()
    {
        using var cache = new NativeFilePageCache();
        var first = Record(4);
        var second = Record(7);
        Assert.True(cache.TryAdd(4, first));
        Assert.False(cache.TryAdd(4, Record(4)));
        Assert.True(cache.TryAdd(7, second));
        Assert.Equal(3, cache.Leading(1, 9));
        Assert.Equal(new[] { first, second }, cache.Range(0, 8));
        Assert.True(cache.Remove(4, out var removed));
        Assert.Same(first, removed);
        var replacement = Record(9);
        Assert.True(cache.TryAdd(9, replacement));
        Assert.True(cache.TryGetValue(9, out var found));
        Assert.Same(replacement, found);
        Assert.False(cache.TryGetValue(4, out _));
    }

    [Fact]
    public void InvalidationAndWritebackPoliciesUseNativeState()
    {
        using var cache = new NativeFilePageCache();
        var version = cache.ReadVersion;
        cache.InvalidateReads();
        Assert.Equal(version + 1, cache.ReadVersion);
        Assert.Equal(-22, NativeFilePageCache.SyncAction(-1, false, false));
        Assert.Equal(1, NativeFilePageCache.SyncAction(0, true, true));
        Assert.False(NativeFilePageCache.Reclaim(true));
        Assert.True(NativeFilePageCache.ShrinkTail(4097, out var page));
        Assert.Equal(1u, page);
    }
}
#endif
