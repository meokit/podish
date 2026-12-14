using System.Collections;
using System.Reflection;
using Fiberish.Memory;
using Fiberish.Native;
using Xunit;

namespace Fiberish.Tests.Memory;

public class AdaptivePageBindingIndexTests
{
    private const ulong Page = LinuxConstants.PageSize;
    private const ulong Chunk = AdaptivePageBindingIndex.PagesPerBlock * Page;
#if FIBER_NATIVE_KERNEL
    [Fact]
    public void ParallelPromotionAndRemovalPublishCompleteSnapshots()
    {
        var index = new AdaptivePageBindingIndex();
        Parallel.For(1, 17, block =>
        {
            var start = (ulong)block * Chunk;
            for (ulong i = 0; i < 64; i++)
                Assert.True(index.TryAdd(start + i * Page, default));
            for (ulong i = 0; i < 64; i += 2)
            {
                Assert.True(index.Remove(start + i * Page, out _));
                Assert.True(index.TryGetValue(start + (i + 1) * Page, out _));
                if (i % 16 != 0) continue;
                var snapshot = index.Snapshot();
                Assert.DoesNotContain(0UL, snapshot);
                Assert.Equal(snapshot.Length, snapshot.Distinct().Count());
            }
        });
        var expected = from block in Enumerable.Range(1, 16)
                       from slot in Enumerable.Range(0, 32)
                       select (ulong)block * Chunk + (ulong)(slot * 2 + 1) * Page;
        Assert.Equal(512, index.Count);
        Assert.Equal(expected, index.Snapshot().Order());
    }
#endif


    [Fact]
    public void CountsSplitBlocksAndSparseBindingsAcrossHolesInAddressOrder()
    {
        var index = new AdaptivePageBindingIndex();
        foreach (var start in new[] { 3 * Chunk, Chunk })
            for (ulong i = 0; i < 64; i++)
                Assert.True(index.TryAdd(start + i * Page, default));
        Assert.Equal(2, index.StorageStats.DenseBlocks);
        foreach (var page in new[] { 6 * Chunk, 2 * Chunk, 0UL, 2 * Page })
            Assert.True(index.TryAdd(page, default));
        VmArea[] areas =
        [
            new() { Start = Page, End = Chunk + 3 * Page },
            new() { Start = Chunk + 3 * Page, End = Chunk + 63 * Page },
            new() { Start = Chunk + 63 * Page, End = 2 * Chunk + Page },
            new() { Start = 2 * Chunk + Page, End = 3 * Chunk },
            new() { Start = 3 * Chunk + 7 * Page, End = 3 * Chunk + 21 * Page },
            new() { Start = 3 * Chunk + 25 * Page, End = 4 * Chunk },
        ];
        Assert.Empty(index.CountByArea([]));
        Assert.Equal(new[] { 4, 60, 2, 0, 14, 39 }, index.CountByArea(areas));
        Assert.Equal(areas.Select(a => index.CountInRange(a.Start, a.End)), index.CountByArea(areas));
    }

    [Fact]
    public void DenseAndIsolatedPagesRetainAppropriateStorage()
    {
        var dense = new AdaptivePageBindingIndex();
        var sparse = new AdaptivePageBindingIndex();
        for (ulong i = 0; i < 16384; i++)
        {
            Assert.True(dense.TryAdd(i * Page, default));
            Assert.True(sparse.TryAdd(i * Chunk, default));
        }
        var stats = dense.StorageStats;
        Assert.Equal(16384, stats.DenseCount);
        Assert.Equal(256, stats.DenseBlocks);
        Assert.Equal(0, stats.SparseCount);
        Assert.True(stats.SparseCapacity < 128, $"Sparse capacity: {stats.SparseCapacity}");
        Assert.Equal(16384, sparse.StorageStats.SparseCount);
        Assert.Equal(0, sparse.StorageStats.DenseBlocks);

        var cloned = new AdaptivePageBindingIndex();
        cloned.EnsureCapacityFrom(dense);
        foreach (var address in dense.Snapshot())
        {
            Assert.True(dense.TryGetValue(address, out var value));
            Assert.True(cloned.TryAdd(address, value));
        }
        cloned.CompleteCloneReservation();
        Assert.Equal(stats.DenseCount, cloned.StorageStats.DenseCount);
        Assert.Equal(stats.DenseBlocks, cloned.StorageStats.DenseBlocks);
        Assert.Equal(stats.SparseCount, cloned.StorageStats.SparseCount);
        Assert.Equal(0, cloned.StorageStats.SparseCapacity);
        Assert.Equal(dense.Snapshot().Order(), cloned.Snapshot().Order());
    }

    [Fact]
    public void PromotionReleasesLargeEmptySparseBackingButRespectsCloneReservation()
    {
        var index = new AdaptivePageBindingIndex();
        for (ulong i = 0; i < 16384; i++) Assert.True(index.TryAdd(i * Chunk, default));
        var highWater = index.StorageStats.SparseCapacity;
        Assert.True(highWater >= 16384);

        var clone = new AdaptivePageBindingIndex();
        clone.EnsureCapacityFrom(index);
        for (ulong i = 0; i < 64; i++) Assert.True(clone.TryAdd(i * Page, default));
        Assert.True(clone.StorageStats.SparseCapacity >= 16384);
        clone.CompleteCloneReservation();
        for (ulong i = 64; i < 128; i++) Assert.True(clone.TryAdd(i * Page, default));
        Assert.True(clone.StorageStats.SparseCapacity < 128);

        for (ulong i = 0; i < 16384; i++) Assert.True(index.Remove(i * Chunk, out _));
        Assert.Equal(highWater, index.StorageStats.SparseCapacity);
        for (ulong i = 0; i < 64; i++) Assert.True(index.TryAdd(i * Page, default));
        Assert.Equal(64, index.StorageStats.DenseCount);
        Assert.True(index.StorageStats.SparseCapacity < 128);
    }

    [Fact]
    public void FreshCapacityCoversSmpInsertAfterPromotion()
    {
        var index = new AdaptivePageBindingIndex();
        for (ulong i = 0; i < 64; i++)
        {
            index.PrepareAdd(i * Page);
            var before = index.StorageStats;
            var allocated = GC.GetAllocatedBytesForCurrentThread();
            bool added = index.TryAdd(i * Page, default, allowPromotion: false);
            var delta = GC.GetAllocatedBytesForCurrentThread() - allocated;
            Assert.True(added);
            Assert.Equal(0, delta);
            Assert.Equal(before.SparseCapacity, index.StorageStats.SparseCapacity);
            Assert.Equal(before.DenseCapacity, index.StorageStats.DenseCapacity);
            Assert.Equal(before.DenseBlocks, index.StorageStats.DenseBlocks);
        }
        Assert.Equal(64, index.StorageStats.DenseCount);
    }

    [Fact]
    public void DenseBlockDemotesAndCanPromoteAgainWithoutRetainingBindings()
    {
        var index = new AdaptivePageBindingIndex();
        for (ulong i = 0; i < 64; i++) Assert.True(index.TryAdd(i * Page, default));
        for (ulong i = 0; i < 48; i++) Assert.True(index.Remove(i * Page, out _));
        Assert.Equal(16, index.StorageStats.SparseCount);
        Assert.Equal(0, index.StorageStats.DenseBlocks);
        for (ulong i = 0; i < 48; i++) Assert.True(index.TryAdd(i * Page, default));
        Assert.Equal(64, index.StorageStats.DenseCount);
        for (ulong i = 0; i < 64; i++) Assert.True(index.Remove(i * Page, out _, allowDemotion: false));
        Assert.Equal(0, index.Count);
        Assert.Equal(0, index.StorageStats.DenseBlocks);
        Assert.Empty(index.Snapshot());
    }

    [Fact]
    public void DenseAliasRangeReleasePreservesExactlyOneReferencePerBinding()
    {
        using var context = new MemoryRuntimeContext();
        var anon = new AnonVma(context);
        var manager = new ProcessPageManager(context);
        var handle = context.BackingPagePool.AllocAnonPage(AllocationClass.Anonymous);
        try
        {
            anon.SetPage(0, ref handle);
            var record = anon.PeekVmPage(0)!.Value;
            var binding = MappedPageBinding.FromAnonVmaPage(anon, 0, record);
            for (ulong i = 0; i < 64; i++)
            {
                Assert.True(manager.AddBinding(i * Page, binding, out var added));
                Assert.True(added);
            }
            Assert.Equal(64, record.HostPage.MapCount);
            Assert.Equal(64, manager.CountInRange(0, Chunk));
            manager.ReleaseRange(0, 48 * Page, preserveOwnerBinding: true);
            Assert.Equal(16, record.HostPage.MapCount);
            Assert.Equal(16, manager.Count);
            Assert.Equal(16, manager.CountInRange(0, Chunk));
            for (ulong i = 48; i < 64; i++)
            {
                Assert.True(manager.TryGet(i * Page, out var pointer));
                Assert.Equal(record.Ptr, pointer);
            }
            manager.ReleaseRange(0, Chunk, preserveOwnerBinding: true);
            Assert.Equal(0, record.HostPage.MapCount);
            Assert.Equal(1, record.HostPage.OwnerResidentCount);
            Assert.Empty(manager.SnapshotMappedPages());
        }
        finally
        {
            manager.ReleaseRange(0, Chunk, preserveOwnerBinding: true);
            anon.Release();
            BackingPageHandle.Release(ref handle);
        }
    }

    [Fact]
    public void ConcurrentReadOnlyLookupsCannotMixCachedChunkAndKey()
    {
        using var context = new MemoryRuntimeContext();
        var anon = new AnonVma(context);
        try
        {
            var index = new AdaptivePageBindingIndex();
            for (uint i = 0; i < 4096; i++)
                Assert.True(index.TryAdd(i * Page, MappedPageBinding.FromAnonVmaPage(anon, i, default)));
            Parallel.For(0, 4, worker =>
            {
                var rng = new Random(worker);
                for (int i = 0; i < 20000; i++)
                {
                    uint page = (uint)rng.Next(4096);
                    if (!index.TryGetValue(page * Page, out var value) || value.PageIndex != page)
                        throw new InvalidOperationException($"Chunk cache returned wrong page for {page}");
                }
            });
        }
        finally
        {
            anon.Release();
        }
    }

#if FIBER_NATIVE_KERNEL
    [Fact]
    public void RemovedDenseBindingsClearSlotsAndCloneReservationsStartEmpty()
    {
        using var context = new MemoryRuntimeContext();
        var oldOwner = new AnonVma(context);
        var newOwner = new AnonVma(context);
        try
        {
            static List<MappedPageBinding> Slots(AdaptivePageBindingIndex index) =>
                (List<MappedPageBinding>)typeof(AdaptivePageBindingIndex)
                    .GetField("_bindings", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(index)!;
            var source = new AdaptivePageBindingIndex();
            for (uint page = 0; page < 64; page++)
                Assert.True(source.TryAdd(page * Page, MappedPageBinding.FromAnonVmaPage(oldOwner, page, default)));
            for (uint page = 0; page < 48; page++) Assert.True(source.Remove(page * Page, out _));
            Assert.Equal(48, Slots(source).Count(binding => binding.AnonVma == null));
            for (uint page = 48; page < 64; page++)
            {
                Assert.True(source.TryGetValue(page * Page, out var binding));
                Assert.Same(oldOwner, binding.AnonVma);
                Assert.True(source.Remove(page * Page, out _));
            }
            Assert.All(Slots(source), binding => Assert.Null(binding.AnonVma));
            var dense = new AdaptivePageBindingIndex();
            for (uint page = 0; page < 64; page++)
                Assert.True(dense.TryAdd(Chunk + page * Page, MappedPageBinding.FromAnonVmaPage(newOwner, page, default)));
            var clone = new AdaptivePageBindingIndex();
            clone.EnsureCapacityFrom(dense);
            Assert.Empty(Slots(clone));
            clone.CompleteCloneReservation();
            Assert.Equal(0, clone.Count);
            Assert.Empty(clone.Snapshot());
            for (uint page = 0; page < 64; page++)
                Assert.True(dense.Remove(Chunk + page * Page, out _, allowDemotion: false));
            Assert.All(Slots(dense), binding => Assert.Null(binding.AnonVma));
        }
        finally
        {
            oldOwner.Release();
            newOwner.Release();
        }
    }
#else
    [Fact]
    public void RecycledDenseStorageDetachesOldBlockAndClearsNewReservation()
    {
        using var context = new MemoryRuntimeContext();
        var oldOwner = new AnonVma(context);
        var newOwner = new AnonVma(context);
        try
        {
            static object BlockAt(AdaptivePageBindingIndex index, ulong blockBase)
            {
                var directory = typeof(AdaptivePageBindingIndex)
                    .GetField("_dense", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(index);
                return ((IDictionary)directory!)[blockBase]!;
            }
            static MappedPageBinding[] Slots(object block) =>
                (MappedPageBinding[])block.GetType()
                    .GetProperty("Slots", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(block)!;

            var source = new AdaptivePageBindingIndex();
            for (uint page = 0; page < 64; page++)
                Assert.True(source.TryAdd(page * Page, MappedPageBinding.FromAnonVmaPage(oldOwner, page, default)));
            var oldBlock = BlockAt(source, 0);
            Assert.Equal(64, Slots(oldBlock).Length);

            // Demotion recycles a block with live values in its old slots.
            // Those values remain in the dictionary and only that dictionary
            // can retain them now; the detached object cannot access the array.
            for (uint page = 0; page < 48; page++) Assert.True(source.Remove(page * Page, out _));
            Assert.Null(Slots(oldBlock));
            for (uint page = 48; page < 64; page++)
            {
                Assert.True(source.TryGetValue(page * Page, out var binding));
                Assert.Same(oldOwner, binding.AnonVma);
                Assert.True(source.Remove(page * Page, out _));
            }

            var dense = new AdaptivePageBindingIndex();
            for (uint page = 0; page < 64; page++)
                Assert.True(dense.TryAdd(Chunk + page * Page, MappedPageBinding.FromAnonVmaPage(newOwner, page, default)));
            var clone = new AdaptivePageBindingIndex();
            clone.EnsureCapacityFrom(dense);
            var cloneBlock = BlockAt(clone, Chunk);
            var slots = Slots(cloneBlock);
            Assert.Equal(64, slots.Length);
            Assert.All(slots, binding =>
            {
                Assert.Null(binding.AnonVma);
                Assert.Null(binding.Mapping);
                Assert.Equal(IntPtr.Zero, binding.Ptr);
            });
            // Empty reservations are removed and recycled without exposing
            // stale bindings or retaining a pooled array on the old block.
            clone.CompleteCloneReservation();
            Assert.Null(Slots(cloneBlock));
            Assert.Equal(0, clone.Count);
            Assert.Empty(clone.Snapshot());
            for (uint page = 0; page < 64; page++)
                Assert.True(dense.Remove(Chunk + page * Page, out _, allowDemotion: false));
        }
        finally
        {
            oldOwner.Release();
            newOwner.Release();
        }
    }

#endif

    [Fact]
    public void RandomOperationsMatchDictionaryOracle()
    {
        using var context = new MemoryRuntimeContext();
        var anon = new AnonVma(context);
        try
        {
            var rng = new Random(24177);
            var index = new AdaptivePageBindingIndex();
            var expected = new Dictionary<ulong, MappedPageBinding>();
            uint serial = 0;
            void Add(ulong address, bool prepared)
            {
                var value = MappedPageBinding.FromAnonVmaPage(anon, serial++, default);
                if (prepared) index.PrepareAdd(address);
                Assert.Equal(expected.TryAdd(address, value), index.TryAdd(address, value, allowPromotion: !prepared));
            }
            void Remove(ulong address, bool demote)
            {
                bool removed = expected.Remove(address, out var want);
                Assert.Equal(removed, index.Remove(address, out var got, allowDemotion: demote));
                if (removed) Assert.Equal(want.PageIndex, got.PageIndex);
            }
            void Verify()
            {
                Assert.Equal(expected.Count, index.Count);
                Assert.Equal(expected.Keys.Order(), index.Snapshot().Order());
                Assert.Equal(expected.Keys.Order(), index.Entries().Select(x => x.Page).Order());
                for (int i = 0; i < 8; i++)
                {
                    ulong start = (ulong)rng.Next(4096) * Page + (ulong)rng.Next(2);
                    ulong end = start + (ulong)rng.Next(4096) * Page;
                    Assert.Equal(expected.Keys.Count(k => k >= start && k < end), index.CountInRange(start, end));
                }
                foreach (var (address, want) in expected)
                {
                    Assert.True(index.TryGetValue(address, out var got));
                    Assert.Equal(want.PageIndex, got.PageIndex);
                    Assert.Same(anon, got.AnonVma);
                }
            }
            for (int i = 0; i < 2048; i++) Add((ulong)i * Page, i % 3 == 0);
            Verify();
            for (int op = 0; op < 12000; op++)
            {
                var address = (ulong)rng.Next(4096) * Page;
                // Preserve dictionary semantics for accidental non-page-aligned keys.
                if (op % 17 == 0) address++;
                switch (rng.Next(5))
                {
                    case 0:
                    case 1: Add(address, op % 3 == 0); break;
                    case 2: Remove(address, true); break;
                    case 3:
                        var end = address + (ulong)rng.Next(1, 129) * Page;
                        foreach (var page in expected.Keys.Where(k => address <= k && k < end).ToArray())
                            Remove(page, false);
                        index.DemoteRangeBoundary(address);
                        index.DemoteRangeBoundary(end - Page);
                        break;
                    case 4:
                        bool found = expected.TryGetValue(address, out var want);
                        Assert.Equal(found, index.TryGetValue(address, out var got));
                        if (found) Assert.Equal(want.PageIndex, got.PageIndex);
                        break;
                }
                if (op % 257 == 0) Verify();
            }
            Verify();
        }
        finally
        {
            anon.Release();
        }
    }
}
