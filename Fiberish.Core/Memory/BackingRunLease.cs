using Fiberish.Native;

namespace Fiberish.Memory;

// A run is constructed only from live generation-tagged, independently
// validated resident pages in one actual pool allocation. It retains the
// exact page slots, not the entire pool or Guest virtual address interval.
// Only the scheduler-owned, non-SMP external-read reservation uses this path.
internal sealed class BackingRunLease : IDisposable
{
    internal readonly record struct Page(HostPageRef Reference, nint Pointer);
    internal readonly record struct Extent(nint Pointer, int Length)
    {
        internal ulong Start => (nuint)Pointer;
        internal ulong End => checked(Start + (uint)Length);
    }

    private readonly HostPageTableState _owner;
    private readonly Extent[] _sorted;
    private readonly HostPageRef[] _sweepScratch = new HostPageRef[64];
#if FIBER_NATIVE_KERNEL
    private readonly NativeBackingRun _native;
#else
    private bool _needsSweep;
    private bool _released;
#endif
    internal IReadOnlyList<Extent> Extents { get; }

    private BackingRunLease(HostPageTableState owner, Extent[] extents, Extent[] sorted
#if FIBER_NATIVE_KERNEL
        , NativeBackingRun native
#endif
        )
    {
        _owner = owner;
        Extents = extents;
        _sorted = sorted;
#if FIBER_NATIVE_KERNEL
        _native = native;
#endif
    }

    // All backing identity tests and publication are in the same table gate.
    // The caller has already checked native translations and managed owner
    // bindings without leaving the scheduler-owned qualification boundary.
    internal static BackingRunLease? TryAcquire(ReadOnlySpan<Page> pages)
    {
#if FIBER_AARCH64_SMP || FIBER_I386_SMP
        return null;
#else
        if (pages.IsEmpty || pages[0].Reference.Owner is not { } owner) return null;
        lock (owner.Gate)
        {
            if (owner.ActiveBackingRun != null) return null;
#if FIBER_NATIVE_KERNEL
            var native = new NativeBackingRun();
            var published = false;
            try
            {
                BackingPageHandle previous = default;
                foreach (ref readonly var entry in pages)
                {
                    var reference = entry.Reference;
                    if (!ReferenceEquals(reference.Owner, owner) || (uint)reference.Slot >= (uint)owner.SlotCount)
                        return null;
                    ref var slot = ref owner.GetSlotRef(reference.Slot);
                    ref var page = ref slot.Page;
                    if (!native.Add(entry.Pointer, slot.InUse && slot.Generation == reference.Generation,
                            page.Kind == HostPageKind.Anon, page.BackingHandle.IsValid && page.BackingHandle.IsPooled,
                            page.MapCount, page.OwnerResidentCount,
                            page.Ptr == entry.Pointer && page.BackingHandle.Pointer == entry.Pointer,
                            previous.SharesPooledSegment(page.BackingHandle)))
                        return null;
                    previous = page.BackingHandle;
                }
                if (!native.Finish()) return null;
                var logical = native.Snapshot(sorted: false);
                var sorted = native.Snapshot(sorted: true);
                var lease = new BackingRunLease(owner, logical, sorted, native);
                owner.ActiveBackingRun = lease;
                published = true;
                return lease;
            }
            finally { if (!published) native.Dispose(); }
#else
            List<Extent> extents = [];
            BackingPageHandle previous = default;
            foreach (ref readonly var entry in pages)
            {
                var reference = entry.Reference;
                if (!ReferenceEquals(reference.Owner, owner) || (uint)reference.Slot >= (uint)owner.SlotCount)
                    return null;
                ref var slot = ref owner.GetSlotRef(reference.Slot);
                ref var page = ref slot.Page;
                if (!slot.InUse || slot.Generation != reference.Generation ||
                    page.Kind != HostPageKind.Anon || !page.BackingHandle.IsValid ||
                    !page.BackingHandle.IsPooled || page.MapCount != 1 || page.OwnerResidentCount != 1 ||
                    page.Ptr != entry.Pointer || page.BackingHandle.Pointer != entry.Pointer)
                    return null;
                if (extents.Count != 0 && extents[^1].End == (nuint)entry.Pointer &&
                    previous.SharesPooledSegment(page.BackingHandle))
                    extents[^1] = extents[^1] with { Length = checked(extents[^1].Length + LinuxConstants.PageSize) };
                else
                    extents.Add(new Extent(entry.Pointer, LinuxConstants.PageSize));
                previous = page.BackingHandle;
            }

            var logical = extents.ToArray();
            var sorted = (Extent[])logical.Clone();
            Array.Sort(sorted, static (a, b) => a.Start.CompareTo(b.Start));
            for (int i = 1; i < sorted.Length; ++i)
                if (sorted[i - 1].End > sorted[i].Start) return null;
            // All possible allocation failures occur before publishing the ref.
            var lease = new BackingRunLease(owner, logical, sorted);
            owner.ActiveBackingRun = lease;
            return lease;
#endif
        }
#endif
    }

    // A single run-family reference protects every exact constituent slot.
    // Membership is checked by immutable physical ranges, whose backing
    // cannot be returned to the pool while this reference is published.
    internal bool Contains(nint ptr)
    {
#if FIBER_NATIVE_KERNEL
        return _native.Contains(ptr);
#else
        ulong address = (nuint)ptr;
        int lo = 0, hi = _sorted.Length - 1;
        while (lo <= hi)
        {
            int mid = lo + (hi - lo) / 2;
            var run = _sorted[mid];
            if (address < run.Start) hi = mid - 1;
            else if (address >= run.End) lo = mid + 1;
            else return true;
        }
        return false;
#endif
    }

    // Called only under the owner gate when the other references are gone.
#if FIBER_NATIVE_KERNEL
    internal void MarkNeedsSweep() => _native.MarkSweep();
#else
    internal void MarkNeedsSweep() => _needsSweep = true;
#endif

    public void Dispose()
    {
        bool sweep;
        lock (_owner.Gate)
        {
#if FIBER_NATIVE_KERNEL
            if (_native.Released) return;
#else
            if (_released) return;
#endif
            if (!ReferenceEquals(_owner.ActiveBackingRun, this))
                throw new InvalidOperationException("Backing run is not owned by its page table.");
            _owner.ActiveBackingRun = null;
#if FIBER_NATIVE_KERNEL
            sweep = _native.Release() == 2;
#else
            _released = true;
            sweep = _needsSweep;
#endif
        }
        if (!sweep) return;

        // Normal settlement drops only the group reference. If teardown
        // attempted to remove a page while held, revisit the exact extents
        // in bounded batches. Never release backing while holding the gate.
        foreach (var run in _sorted)
        {
            for (int offset = 0; offset < run.Length;)
            {
                int count = 0;
                lock (_owner.Gate)
                {
                    for (int i = 0; i < _sweepScratch.Length && offset < run.Length;
                         ++i, offset += LinuxConstants.PageSize)
                    {
                        nint ptr = run.Pointer + offset;
                        if (!_owner.SlotByPtr.TryGetValue(ptr, out int slot)) continue;
                        ref var entry = ref _owner.GetSlotRef(slot);
                        if (!entry.InUse || entry.Page.Ptr != ptr ||
                            entry.Page.OwnerResidentCount != 0 || entry.Page.MapCount != 0 ||
                            entry.Page.PinCount != 0 || entry.Page.HasOwnerRoot) continue;
                        _sweepScratch[count++] = new HostPageRef(_owner, slot, entry.Generation);
                    }
                }
                for (int i = 0; i < count; ++i)
                {
                    _sweepScratch[i].TryRemoveIfUnused();
                    _sweepScratch[i] = default;
                }
            }
        }
    }
}
