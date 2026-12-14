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
    public void ReusedSlotsPreserveWideAndNarrowRangeOrdering()
    {
        using var cache = new NativeFilePageCache();
        var first = Record(4);
        var second = Record(7);
        Assert.True(cache.TryAdd(4, first));
        Assert.True(cache.TryAdd(7, second));
        Assert.True(cache.Remove(4));
        var replacement = Record(8);
        Assert.True(cache.TryAdd(8, replacement));
        Assert.False(cache.TryAdd(8, Record(8)));
        Assert.Equal(2, cache.Count);
        Assert.Equal(new[] { replacement, second }, cache.Range(0, 20));
        Assert.Equal(new[] { second, replacement }, cache.Range(7, 9));
        Assert.Equal(new[] { replacement, second }, cache.Values);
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

    [Fact]
    public void WritebackSequencingStopsOnFailureAndHandlesTailPages()
    {
        using var plan = new NativeWritebackPlan(16, true);
        Assert.Equal(1, plan.Next(0)); // dirty query
        Assert.Equal(2, plan.Next(1)); // page lookup
        Assert.Equal(3, plan.Next(1)); // backing lookup
        Assert.Equal(5, plan.Next(0)); // buffered write
        Assert.Equal(-5, plan.Next(-5));

        using var batch = new NativeWritebackBatch(true, true);
        Assert.Equal(1, batch.Next(0, out _));
        batch.SetPages([7, 9]);
        Assert.Equal(2, batch.Next(0, out var page));
        Assert.Equal(7u, page);
        Assert.Equal(2, batch.Next(0, out page));
        Assert.Equal(9u, page);
        Assert.Equal(3, batch.Next(0, out _));
        Assert.Equal(0, batch.Next(0, out _));

        Assert.Equal(1, NativeFilePageCache.Hole(100, 9000, 10000, out var hole));
        Assert.Equal(3996, hole.HeadLength);
        Assert.Equal(908, hole.TailLength);
        Assert.Equal(1u, hole.StartPage);
        Assert.Equal(2u, hole.EndPage);
    }
}
#endif
