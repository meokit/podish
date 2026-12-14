using System.Reflection;
using System.Runtime.CompilerServices;
using Fiberish.Memory;
using Xunit;

namespace Fiberish.Tests.Memory;

public sealed class OwnerRmapTrackerTests
{
    private const uint Page = 17;
    private static readonly IntPtr Pointer = new(0x123000);
#if FIBER_NATIVE_KERNEL
    [Fact]
    public void ReentrantVisitRetainsOriginalBindingsAcrossSlotReuse()
    {
        var runtime = new TestRuntimeFactory();
        var mm = runtime.CreateAddressSpace();
        var tracker = new OwnerRmapTracker();
        var refs = Enumerable.Range(1, 12).Select(i => MakeEntry(mm, new VmArea(), (ulong)i * 4096)).ToArray();
        foreach (var entry in refs) tracker.AddOrUpdate(Page, Pointer, entry, out _, out _);
        Assert.False(tracker.TryRebind(Page, Pointer, refs[0].GetKey(), refs[1], out _));
        var seen = new HashSet<HostPageRmapKey>();
        Assert.True(tracker.Visit(Page, Pointer, default, ref seen,
            (HostPageRef _, in HostPageRmapRef hit, ref HashSet<HostPageRmapKey> snapshot) =>
            {
                Assert.True(snapshot.Add(hit.GetKey()));
                if (snapshot.Count != 1) return;
                foreach (var entry in refs)
                {
                    Assert.True(tracker.TryRemove(Page, Pointer, entry.GetKey(), out var removed));
                    Assert.Equal(entry.GuestPageStart, removed.GuestPageStart);
                    tracker.AddOrUpdate(Page, Pointer, MakeEntry(mm, new VmArea(), 0), out var previous, out var existed);
                    Assert.False(existed);
                }
            }));
        Assert.True(seen.SetEquals(refs.Select(r => r.GetKey())));
    }
#endif

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(8)]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(64)]
    public void AddUpdateRebindRemoveAndRecreateMatchReferenceDictionary(int count)
    {
        var runtime = new TestRuntimeFactory();
        var mm = runtime.CreateAddressSpace();
        var tracker = new OwnerRmapTracker();
        var expected = new Dictionary<HostPageRmapKey, HostPageRmapRef>();
        var random = new Random(1729 + count);
        for (var round = 0; round < 3; ++round)
        {
            for (var i = 0; i < count; ++i)
            {
                var entry = MakeEntry(mm, new VmArea(), (ulong)(i + 1) * 4096);
                Add(tracker, expected, entry);
            }
            AssertMatches(tracker, expected);
            foreach (var original in expected.Values.ToArray())
            {
                var updated = MakeEntry(mm, original.Vma, original.GuestPageStart + 4096);
                Add(tracker, expected, updated);
            }
            foreach (var original in expected.Values.ToArray())
            {
                var rebound = MakeEntry(mm, new VmArea(), original.GuestPageStart + 8192);
                Rebind(tracker, expected, original.GetKey(), rebound);
            }
            AssertMatches(tracker, expected);
            // Remove from arbitrary positions, including slots whose replacement
            // is in a different probe cluster, through both demotion thresholds.
            foreach (var entry in expected.Values.OrderBy(_ => random.Next()).ToArray())
            {
                Remove(tracker, expected, entry.GetKey());
                AssertMatches(tracker, expected);
            }
        }
    }

    [Fact]
    public void IndexedBucketsHandleCollidingKeysAndRepeatedPromotionDemotion()
    {
        var runtime = new TestRuntimeFactory();
        var mm = runtime.CreateAddressSpace();
        var tracker = new OwnerRmapTracker();
        var expected = new Dictionary<HostPageRmapKey, HostPageRmapRef>();
        var random = new Random(1729);
        // Force many reference identities into one Dictionary bucket at its
        // 197-entry prime capacity. The hash seed is process-local.
        var candidates = new List<VmArea>();
        while (candidates.Count < 96)
        {
            var vma = new VmArea();
            var hash = HashCode.Combine(RuntimeHelpers.GetHashCode(mm), RuntimeHelpers.GetHashCode(vma));
            if ((uint)hash % 197 == 196)
                candidates.Add(vma);
        }

        for (var round = 0; round < 5; ++round)
        {
            foreach (var vma in candidates)
                Add(tracker, expected, MakeEntry(mm, vma, 0x1000));
            AssertMatches(tracker, expected);
            // Random delete and insert repeatedly at high fanout, then delete
            // enough to shed the index. Compare against Dictionary semantics.
            for (var i = 0; i < 300; ++i)
            {
                var vma = candidates[random.Next(candidates.Count)];
                var entry = MakeEntry(mm, vma, (ulong)(i + 1) * 4096);
                if (expected.ContainsKey(entry.GetKey()) && random.Next(2) == 0)
                    Remove(tracker, expected, entry.GetKey());
                else
                    Add(tracker, expected, entry);
                if (i % 7 == 0 && expected.Count != 0)
                {
                    var old = expected.Values.ElementAt(random.Next(expected.Count));
                    Rebind(tracker, expected, old.GetKey(), MakeEntry(mm, new VmArea(), 0x2000));
                }
                AssertMatches(tracker, expected);
            }
            foreach (var key in expected.Keys.ToArray())
                Remove(tracker, expected, key);
            AssertMatches(tracker, expected);
        }
    }

    [Fact]
    public void SameVmaObjectInDifferentAddressSpacesRemainsDistinctAndAddressIsASnapshot()
    {
        var runtime = new TestRuntimeFactory();
        var mm1 = runtime.CreateAddressSpace();
        var mm2 = runtime.CreateAddressSpace();
        var tracker = new OwnerRmapTracker();
        var expected = new Dictionary<HostPageRmapKey, HostPageRmapRef>();
        var vma = new VmArea { Start = 0x1000, End = 0x2000 };
        var a = MakeEntry(mm1, vma, 0x1000);
        var b = MakeEntry(mm2, vma, 0x2000);
        Add(tracker, expected, a);
        Add(tracker, expected, b);
        // Promote to an indexed bucket so the compact key, not linear scan,
        // distinguishes these two aliases.
        for (int i = 0; i < 6; i++) Add(tracker, expected, MakeEntry(mm1, new VmArea(), (ulong)i * 4096));
        vma.Start = 0x3000;
        AssertMatches(tracker, expected);
        Assert.False(tracker.Contains(Page, Pointer, a.GetKey() with { PageIndex = Page + 1 }));
        Assert.False(tracker.Contains(Page, Pointer, a.GetKey() with { OwnerKind = HostPageOwnerKind.AnonVma }));
        Remove(tracker, expected, b.GetKey());
        Remove(tracker, expected, a.GetKey());
        AssertMatches(tracker, expected);
    }

    [Fact]
    public void IndexKeyOmitsCommonOwnerAndPageFields()
    {
        var sizeOf = typeof(Unsafe).GetMethod(nameof(Unsafe.SizeOf), BindingFlags.Public | BindingFlags.Static)!;
        var compact = typeof(OwnerRmapTracker).GetNestedType("AliasIndexKey", BindingFlags.NonPublic)!;
        var actualSize = (int)sizeOf.MakeGenericMethod(compact).Invoke(null, null)!;
        Assert.Equal(IntPtr.Size * 2, actualSize);
        Assert.True(actualSize < Unsafe.SizeOf<HostPageRmapKey>());
    }

    private static HostPageRmapRef MakeEntry(VMAManager mm, VmArea vma, ulong address) => new()
    {
        Mm = mm,
        Vma = vma,
        OwnerKind = HostPageOwnerKind.AddressSpace,
        PageIndex = Page,
        GuestPageStart = address
    };

    private static void Add(OwnerRmapTracker tracker, Dictionary<HostPageRmapKey, HostPageRmapRef> expected,
        HostPageRmapRef entry)
    {
        var key = entry.GetKey();
        var exists = expected.TryGetValue(key, out var previous);
        tracker.AddOrUpdate(Page, Pointer, entry, out var actual, out var existed);
        Assert.Equal(exists, existed);
        Assert.Equal(previous, actual);
        expected[key] = entry;
    }

    private static void Remove(OwnerRmapTracker tracker, Dictionary<HostPageRmapKey, HostPageRmapRef> expected,
        HostPageRmapKey key)
    {
        var exists = expected.Remove(key, out var previous);
        Assert.Equal(exists, tracker.TryRemove(Page, Pointer, key, out var removed));
        Assert.Equal(previous, removed);
        Assert.False(tracker.Contains(Page, Pointer, key));
    }

    private static void Rebind(OwnerRmapTracker tracker, Dictionary<HostPageRmapKey, HostPageRmapRef> expected,
        HostPageRmapKey oldKey, HostPageRmapRef entry)
    {
        Assert.True(expected.Remove(oldKey, out var previous));
        Assert.True(tracker.TryRebind(Page, Pointer, oldKey, entry, out var actual));
        Assert.Equal(previous, actual);
        expected.Add(entry.GetKey(), entry);
        Assert.False(tracker.Contains(Page, Pointer, oldKey));
    }

    private static void AssertMatches(OwnerRmapTracker tracker, Dictionary<HostPageRmapKey, HostPageRmapRef> expected)
    {
        var hits = new List<RmapHit>();
        tracker.CollectHits(Page, Pointer, default, hits);
        Assert.Equal(expected.Count, hits.Count);
        foreach (var hit in hits)
        {
            var key = new HostPageRmapKey(hit.Mm, hit.Vma, hit.OwnerKind, hit.PageIndex);
            Assert.True(expected.TryGetValue(key, out var entry));
            Assert.Equal(entry.GuestPageStart, hit.GuestPageStart);
        }
        foreach (var key in expected.Keys) Assert.True(tracker.Contains(Page, Pointer, key));
    }
}
