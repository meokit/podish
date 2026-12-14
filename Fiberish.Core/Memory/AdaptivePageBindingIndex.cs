#if !FIBER_NATIVE_KERNEL
using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using Fiberish.Native;

namespace Fiberish.Memory;

// External synchronization is identical to the old dictionary. Dense chunks
// are allocated only for aligned entries that have demonstrated locality.
// Sparse, isolated mappings never allocate a per-chunk object.
internal sealed class AdaptivePageBindingIndex
{
    internal const int PagesPerBlock = 64;
    private const int PromoteCount = 48;
    private const int DemoteCount = 16;
    private const ulong BlockMask = ~(PagesPerBlock * (ulong)LinuxConstants.PageSize - 1);

    // Only the exact 64-slot bucket is used. Retain at most 160 KiB of
    // reusable binding arrays for the entire runtime, not per address space
    // or CPU. Sparse-only runtimes never initialize this pool.
    private const int MaxCachedSlotArrays = 64;
    private static ArrayPool<MappedPageBinding>? s_slotPool;

    private static MappedPageBinding[] RentSlots()
    {
        var pool = Volatile.Read(ref s_slotPool);
        if (pool is null)
        {
            var created = ArrayPool<MappedPageBinding>.Create(PagesPerBlock, MaxCachedSlotArrays);
            pool = Interlocked.CompareExchange(ref s_slotPool, created, null) ?? created;
        }
        return pool.Rent(PagesPerBlock);
    }

    private sealed class DenseBlock(ulong blockBase)
    {
        internal readonly ulong Base = blockBase;
        internal MappedPageBinding[] Slots { get; private set; } = RentSlots();
        internal ulong Occupied;

        internal void RecycleSlots()
        {
            // Called only after unpublishing the block under the existing
            // exclusive writer gate. Detached block references never retain
            // or address a subsequently reused array.
            var slots = Slots;
            Slots = null!;
            Occupied = 0;
            Array.Clear(slots);
            try
            {
                Volatile.Read(ref s_slotPool)!.Return(slots);
            }
            catch (OutOfMemoryException)
            {
                // Recycling is optional; releasing the mapping must continue.
            }
        }
    }

    private readonly Dictionary<ulong, MappedPageBinding> _sparse = [];
    private Dictionary<ulong, DenseBlock>? _dense;
    private int _denseCount;
    private ulong _candidateBase;
    private int _candidateHits;
    private bool _cloneReservation;

    // A sequential lookup/fault/clone typically visits the same chunk 64
    // times. The cache is invalidated whenever its chunk is unpublished.
    private DenseBlock? _cachedBlock;

    internal int Count => _sparse.Count + _denseCount;
    internal (int SparseCount, int SparseCapacity, int DenseCount, int DenseBlocks, int DenseCapacity) StorageStats =>
        (_sparse.Count, _sparse.EnsureCapacity(0), _denseCount, _dense?.Count ?? 0, _dense?.EnsureCapacity(0) ?? 0);

    private static bool IsAligned(ulong page) => (page & LinuxConstants.PageOffsetMask) == 0;
    private static int Slot(ulong page) => (int)((page & ~BlockMask) / LinuxConstants.PageSize);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryFindBlock(ulong blockBase, out DenseBlock block)
    {
        // Concurrent read-only callers can update this cache; the key and
        // slots are paired by the immutable Base on a single object reference.
        var cached = _cachedBlock;
        if (cached is not null && cached.Base == blockBase)
        {
            block = cached;
            return true;
        }
        if (_dense is not null && _dense.TryGetValue(blockBase, out block!))
        {
            _cachedBlock = block;
            return true;
        }
        block = null!;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryGetValue(ulong page, out MappedPageBinding value) =>
        _dense is null || !IsAligned(page)
            ? _sparse.TryGetValue(page, out value)
            : TryGetAdaptive(page, out value);

    private bool TryGetAdaptive(ulong page, out MappedPageBinding value)
    {
        var blockBase = page & BlockMask;
        var block = _cachedBlock;
        if (block is null || block.Base != blockBase)
        {
            // On the mixed workload, don't pay for the dense-directory lookup
            // when a sparse binding is present.
            if (_sparse.TryGetValue(page, out value)) return true;
            if (!TryFindBlock(blockBase, out block)) return false;
        }
        var slot = Slot(page);
        if ((block.Occupied & (1UL << slot)) != 0)
        {
            value = block.Slots[slot];
            return true;
        }
        value = default;
        return false;
    }

    // Called before publishing new resident/mapping references in SMP. A block
    // promotion may happen here, but TryAdd(allowPromotion:false) won't allocate
    // after a successful preparation.
    internal void PrepareAdd(ulong page)
    {
        var blockBase = page & BlockMask;
        if (IsAligned(page))
        {
            if (TryFindBlock(blockBase, out _)) return;
            if (_candidateBase == blockBase && _candidateHits >= PromoteCount)
            {
                TryPromote(blockBase);
                if (TryFindBlock(blockBase, out _)) return;
            }
        }
        _sparse.EnsureCapacity(checked(_sparse.Count + 1));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryAdd(ulong page, MappedPageBinding value, bool allowPromotion = true)
    {
        var blockBase = page & BlockMask;
        if (_dense is not null && IsAligned(page) && TryFindBlock(blockBase, out var block))
            return TryAddDense(block, page, value);

        if (!_sparse.TryAdd(page, value)) return false;
        if (!IsAligned(page)) return true;
        if (_candidateBase != blockBase)
        {
            _candidateBase = blockBase;
            _candidateHits = 1;
        }
        else if (_candidateHits < PagesPerBlock)
            _candidateHits++;
        if (allowPromotion && _candidateHits >= PromoteCount)
            TryPromote(blockBase);
        return true;
    }

    private bool TryAddDense(DenseBlock block, ulong page, MappedPageBinding value)
    {
        var slot = Slot(page);
        var bit = 1UL << slot;
        if ((block.Occupied & bit) != 0) return false;
        block.Slots[slot] = value;
        block.Occupied |= bit;
        _denseCount++;
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void TryPromote(ulong blockBase)
    {
        // Candidate hits are a lower bound on occupancy (successful aligned
        // inserts since entering this block, minus aligned removals). No
        // preliminary lookup scan is needed.
        // Allocate/publish before mutating the sparse dictionary. OOM in an
        // optional representation change must not fail an already added binding.
        DenseBlock? block = null;
        try
        {
            block = new DenseBlock(blockBase);
            (_dense ??= []).Add(blockBase, block);
        }
        catch (OutOfMemoryException)
        {
            block?.RecycleSlots();
            _candidateHits = 0;
            return;
        }

        for (int i = 0; i < PagesPerBlock; i++)
        {
            if (!_sparse.Remove(blockBase + (ulong)i * LinuxConstants.PageSize, out var value)) continue;
            block.Slots[i] = value;
            block.Occupied |= 1UL << i;
            _denseCount++;
        }
        _candidateHits = 0;
        _cachedBlock = block;
        TrimSparseAfterPromotion();
    }

    private void TrimSparseAfterPromotion()
    {
        // Dictionary.Remove does not shrink its backing arrays. If a process
        // moves from a large sparse high-water mark to dense allocations,
        // retaining the entire old table as well would defeat compaction.
        // Never shrink a fresh clone's explicitly reserved sparse capacity.
        if (_cloneReservation) return;
        int capacity = _sparse.EnsureCapacity(0);
        if (capacity < 1024 || _sparse.Count > capacity / 4) return;
        try
        {
            _sparse.TrimExcess(Math.Max(64, _sparse.Count * 2));
        }
        catch (OutOfMemoryException)
        {
            // Optional compaction; the index is already consistent.
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool Remove(ulong page, out MappedPageBinding value, bool allowDemotion = true)
    {
        var blockBase = page & BlockMask;
        if (_dense is not null && IsAligned(page) && TryFindBlock(blockBase, out var block))
            return RemoveDense(block, page, out value, allowDemotion);

        if (!_sparse.Remove(page, out value)) return false;
        if (_candidateBase == blockBase && _candidateHits > 0 && IsAligned(page)) _candidateHits--;
        return true;
    }

    private bool RemoveDense(DenseBlock block, ulong page, out MappedPageBinding value, bool allowDemotion)
    {
        var slot = Slot(page);
        var bit = 1UL << slot;
        if ((block.Occupied & bit) == 0)
        {
            value = default;
            return false;
        }
        value = block.Slots[slot];
        block.Slots[slot] = default;
        block.Occupied &= ~bit;
        _denseCount--;
        if (block.Occupied == 0)
            RemoveBlock(block.Base);
        else if (allowDemotion && BitOperations.PopCount(block.Occupied) <= DemoteCount)
            TryDemote(block.Base, block);
        return true;
    }

    private void RemoveBlock(ulong blockBase)
    {
        if (!_dense!.Remove(blockBase, out var removed)) return;
        if (_cachedBlock?.Base == blockBase) _cachedBlock = null;
        if (_dense.Count == 0) _dense = null;
        removed.RecycleSlots();
    }

    private void TryDemote(ulong blockBase, DenseBlock block)
    {
        try
        {
            _sparse.EnsureCapacity(checked(_sparse.Count + BitOperations.PopCount(block.Occupied)));
        }
        catch (OutOfMemoryException)
        {
            return;
        }

        var bits = block.Occupied;
        while (bits != 0)
        {
            var slot = BitOperations.TrailingZeroCount(bits);
            _sparse.Add(blockBase + (ulong)slot * LinuxConstants.PageSize, block.Slots[slot]);
            _denseCount--;
            bits &= bits - 1;
        }
        RemoveBlock(blockBase);
    }

    internal void DemoteRangeBoundary(ulong page)
    {
        var blockBase = page & BlockMask;
        if (_dense is not null && TryFindBlock(blockBase, out var block) && BitOperations.PopCount(block.Occupied) <= DemoteCount)
            TryDemote(blockBase, block);
    }

    internal void EnsureCapacityFrom(AdaptivePageBindingIndex source)
    {
        // Only used by clones with no omitted ranges. Preallocate the source
        // shape, not the source bindings, so a child inserts each reference
        // exactly once instead of hashing and promoting all its dense pages.
        _sparse.EnsureCapacity(source._sparse.Count);
        _cloneReservation = true;
        if (source._dense is null) return;
        _dense = new(source._dense.Count);
        foreach (var blockBase in source._dense.Keys)
        {
            var block = new DenseBlock(blockBase);
            try
            {
                _dense.Add(blockBase, block);
            }
            catch
            {
                block.RecycleSlots();
                throw;
            }
        }
    }

    internal void CompleteCloneReservation()
    {
        if (!_cloneReservation) return;
        _cloneReservation = false;
        if (_dense is null) return;
        foreach (var (blockBase, block) in _dense)
            if (block.Occupied == 0)
                RemoveBlock(blockBase);
    }

    internal IEnumerable<(ulong Page, MappedPageBinding Binding)> Entries()
    {
        foreach (var (page, binding) in _sparse) yield return (page, binding);
        if (_dense is null) yield break;
        foreach (var (blockBase, block) in _dense)
        {
            var bits = block.Occupied;
            while (bits != 0)
            {
                var slot = BitOperations.TrailingZeroCount(bits);
                yield return (blockBase + (ulong)slot * LinuxConstants.PageSize, block.Slots[slot]);
                bits &= bits - 1;
            }
        }
    }

    internal int CountInRange(ulong start, ulong end)
    {
        if (start >= end) return 0;
        var count = 0;
        foreach (var page in _sparse.Keys)
            if (page >= start && page < end) count++;
        if (_dense is null) return count;
        foreach (var (blockBase, block) in _dense)
        {
            // The end is exclusive. Use differences instead of adding a
            // block length to the final possible ulong block base.
            if (blockBase >= end || (start > blockBase && start - blockBase >= PagesPerBlock * (ulong)LinuxConstants.PageSize))
                continue;
            var bits = block.Occupied;
            if (blockBase >= start && end - blockBase >= PagesPerBlock * (ulong)LinuxConstants.PageSize)
            {
                count += BitOperations.PopCount(bits);
                continue;
            }
            while (bits != 0)
            {
                var slot = BitOperations.TrailingZeroCount(bits);
                var page = blockBase + (ulong)slot * LinuxConstants.PageSize;
                if (page >= start && page < end) count++;
                bits &= bits - 1;
            }
        }
        return count;
    }

    // Count each binding once, without expanding dense blocks into a page array.
    // VMAs are disjoint, page-aligned and sorted. Dictionary traversal need not be.
    internal int[] CountByArea(IReadOnlyList<VmArea> areas)
    {
        var counts = new int[areas.Count];
        if (areas.Count == 0 || Count == 0) return counts;
        var index = 0;
        var area = areas[index];

        bool Locate(ulong page)
        {
            if (area.Start <= page && page < area.End) return true;
            var next = VMAManager.FirstAreaEndingAfter(areas, page);
            if (next == areas.Count) return false;
            index = next;
            area = areas[index];
            return area.Start <= page;
        }

        foreach (var page in _sparse.Keys)
            if (Locate(page)) counts[index]++;
        if (_dense == null) return counts;
        foreach (var (blockBase, block) in _dense)
        {
            var bits = block.Occupied;
            while (bits != 0)
            {
                var slot = BitOperations.TrailingZeroCount(bits);
                if (!Locate(blockBase + (ulong)slot * LinuxConstants.PageSize))
                {
                    bits &= bits - 1;
                    continue;
                }

                // A split or a hole may cut through a block. Consume only the
                // occupied bits below this VMA's exclusive end.
                var limit = 1 + (area.End - blockBase - 1) / LinuxConstants.PageSize;
                var inside = limit >= PagesPerBlock ? bits : bits & ((1UL << (int)limit) - 1);
                counts[index] += BitOperations.PopCount(inside);
                bits &= ~inside;
            }
        }
        return counts;
    }

    internal ulong[] Snapshot()
    {
        if (Count == 0) return Array.Empty<ulong>();
        var pages = new ulong[Count];
        var offset = 0;
        foreach (var page in _sparse.Keys) pages[offset++] = page;
        if (_dense is null) return pages;
        foreach (var (blockBase, block) in _dense)
        {
            var bits = block.Occupied;
            while (bits != 0)
            {
                var slot = BitOperations.TrailingZeroCount(bits);
                pages[offset++] = blockBase + (ulong)slot * LinuxConstants.PageSize;
                bits &= bits - 1;
            }
        }
        return pages;
    }
}

#endif
