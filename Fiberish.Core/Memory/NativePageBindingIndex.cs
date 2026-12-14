#if FIBER_NATIVE_KERNEL
using System.Runtime.InteropServices;
using Fiberish.Core;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.Memory;

// Rust owns address lookup, dense promotion/demotion, and clone shape. The
// managed slots retain references needed by the rest of the VM.
internal sealed class AdaptivePageBindingIndex
{
    internal const int PagesPerBlock = 64;
    private readonly NativePageIndex _index = new();
    private readonly List<MappedPageBinding> _bindings = [];
    // A single per-directory gate protects every Rust borrow and its matching
    // CLR root access. Never retain a borrow across a visitor or driver call.
    private readonly Lock _gate = new();
    internal NativePageIndex.Install Check(ulong page, MappedPageBinding binding, bool replace)
    {
        var live = binding.HostPage.Ptr;
        using var guard = _gate.EnterScope();
        var sameRuntime = !_index.Get(page, out var slot) ||
            ReferenceEquals(_bindings[slot].HostPage.Owner, binding.HostPage.Owner);
        return _index.Check(page, binding, live, sameRuntime, replace);
    }
    internal NativePageIndex.Visit Plan(ulong start, ulong value, bool release, out NativePageIndex.Scan scan)
    {
        using var guard = _gate.EnterScope();
        return _index.Plan(start, value, release, out scan);
    }
    internal ulong[] Collect(NativePageIndex.Scan scan)
    {
        using var guard = _gate.EnterScope();
        return _index.Collect(scan);
    }
    internal int Count { get { lock (_gate) return _index.Stat(0); } }
    internal (int SparseCount, int SparseCapacity, int DenseCount, int DenseBlocks, int DenseCapacity) StorageStats
    {
        get { lock (_gate) return (_index.Stat(1), _index.Stat(2), _index.Stat(3), _index.Stat(4), _index.Stat(5)); }
    }

    private void PrepareSlot()
    {
        if (_index.Slot < _bindings.Count) return;
        var capacity = checked(_bindings.Count + 1);
        _bindings.EnsureCapacity(capacity);
    }
    internal void PrepareAdd(ulong page) { lock (_gate) { PrepareSlot(); _index.Prepare(page); } }
    internal bool TryGetValue(ulong page, out MappedPageBinding value)
    {
        using var guard = _gate.EnterScope();
        if (_index.Get(page, out var slot)) { value = _bindings[slot]; return true; }
        value = default; return false;
    }
    internal bool TryAdd(ulong page, MappedPageBinding value, bool allowPromotion = true)
    {
        using var guard = _gate.EnterScope();
        var slot = _index.Slot;
        if (slot == _bindings.Count) _bindings.EnsureCapacity(checked(slot + 1));
        if (!_index.Add(page, value, allowPromotion)) return false;
        if (slot < _bindings.Count) _bindings[slot] = value;
        else _bindings.Add(value);
        return true;
    }
    internal bool Remove(ulong page, out MappedPageBinding value, bool allowDemotion = true)
    {
        using var guard = _gate.EnterScope();
        if (!_index.Remove(page, allowDemotion, out var slot)) { value = default; return false; }
        value = _bindings[slot]; _bindings[slot] = default; return true;
    }
    internal void DemoteRangeBoundary(ulong page) { lock (_gate) _index.Boundary(page); }
    internal void EnsureCapacityFrom(AdaptivePageBindingIndex source)
    {
        if (ReferenceEquals(source, this)) throw new ArgumentException("Cannot clone a page index into itself.");
        var first = (nuint)_index.DangerousGetHandle() < (nuint)source._index.DangerousGetHandle();
        using var lower = (first ? _gate : source._gate).EnterScope();
        using var upper = (first ? source._gate : _gate).EnterScope();
        _index.CloneReserve(source._index);
        _bindings.EnsureCapacity(source._index.Stat(0));
    }
    internal void CompleteCloneReservation() { lock (_gate) _index.CloneDone(); }
    internal IEnumerable<(ulong Page, MappedPageBinding Binding)> Entries()
    {
        foreach (var page in Snapshot())
            if (TryGetValue(page, out var binding)) yield return (page, binding);
    }
    internal ulong[] Snapshot() { lock (_gate) return _index.Snapshot(); }
    internal int CountInRange(ulong start, ulong end) { lock (_gate) return _index.CountRange(start, end); }
    internal int[] CountByArea(IReadOnlyList<VmArea> areas) { lock (_gate) return _index.CountAreas(areas); }

}

internal sealed class NativePageIndex : SafeHandleZeroOrMinusOneIsInvalid
{
    internal NativePageIndex() : base(true) => SetHandle(fk_page_index_new());
    [StructLayout(LayoutKind.Sequential)]
    private struct PageArea { internal ulong Start, End; }
    internal int CountRange(ulong start, ulong end) => checked((int)fk_page_index_count_range(this, start, end));
    internal unsafe int[] CountAreas(IReadOnlyList<VmArea> areas)
    {
        var ranges = new PageArea[areas.Count];
        var counts = new int[areas.Count];
        for (var i = 0; i < ranges.Length; i++) ranges[i] = new PageArea { Start = areas[i].Start, End = areas[i].End };
        fixed (PageArea* rangesPtr = ranges)
        fixed (int* countsPtr = counts)
            fk_page_index_count_areas(this, rangesPtr, countsPtr, (nuint)ranges.Length);
        return counts;
    }
    internal int Stat(uint field) => checked((int)fk_page_index_stat(this, field));
    internal void Prepare(ulong page) => fk_page_index_prepare(this, page);
    [StructLayout(LayoutKind.Sequential)]
    private readonly struct Identity(MappedPageBinding binding)
    {
        private readonly nint _ptr = binding.Ptr;
        private readonly int _slot = binding.HostPage.Slot;
        private readonly uint _generation = binding.HostPage.Generation;
        private readonly uint _pageIndex = binding.PageIndex;
        private readonly MappedPageOwnerKind _owner = binding.OwnerKind;
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct Scan { public ulong Start, End; }
    internal enum Install { Invalid, Insert, Protect, Replace }
    internal enum Visit { Empty, Linear, Sparse }
    internal int Slot => checked((int)fk_page_index_slot(this));
    internal bool Add(ulong page, MappedPageBinding binding, bool promote) =>
        fk_page_index_bind(this, page, new Identity(binding), promote ? 1 : 0) != 0;
    internal Install Check(ulong page, MappedPageBinding binding, nint live, bool sameRuntime, bool replace) =>
        fk_page_index_install(this, page, new Identity(binding), live, sameRuntime ? 1 : 0, replace ? 1 : 0);
    internal Visit Plan(ulong start, ulong value, bool release, out Scan scan) =>
        fk_page_index_scan(this, start, value, release ? 1 : 0, out scan);
    internal unsafe ulong[] Collect(Scan scan)
    {
        var count = fk_page_index_collect(this, in scan, null, 0);
        if (count == 0) return [];
        var result = new ulong[checked((int)count)];
        fixed (ulong* ptr = result)
            if (fk_page_index_collect(this, in scan, ptr, count) != count)
                throw new InvalidOperationException("Page index changed while walking installed bindings.");
        return result;
    }
    internal bool Get(ulong page, out int slot) { var found = fk_page_index_get(this, page, out var result) != 0; slot = checked((int)result); return found; }
    internal bool Remove(ulong page, bool demote, out int slot) { var found = fk_page_index_remove(this, page, demote ? 1 : 0, out var result) != 0; slot = checked((int)result); return found; }
    internal void Boundary(ulong page) => fk_page_index_boundary(this, page);
    internal void CloneReserve(NativePageIndex source) => fk_page_index_clone_reserve(this, source);
    internal void CloneDone() => fk_page_index_clone_done(this);
    internal unsafe ulong[] Snapshot()
    {
        var result = new ulong[Stat(0)];
        fixed (ulong* data = result)
            if (fk_page_index_snapshot(this, data, (nuint)result.Length) != (nuint)result.Length)
                throw new InvalidOperationException("Page index changed during snapshot.");
        return result;
    }
    protected override bool ReleaseHandle() { fk_page_index_drop(handle); return true; }
    [DllImport(NativeKernel.Library)] private static extern nuint fk_page_index_count_range(NativePageIndex index, ulong start, ulong end);
    [DllImport(NativeKernel.Library)] private static extern unsafe void fk_page_index_count_areas(NativePageIndex index, PageArea* areas, int* counts, nuint count);
    [DllImport(NativeKernel.Library)] private static extern nint fk_page_index_new();
    [DllImport(NativeKernel.Library)] private static extern void fk_page_index_drop(nint index);
    [DllImport(NativeKernel.Library)] private static extern void fk_page_index_prepare(NativePageIndex index, ulong page);
    [DllImport(NativeKernel.Library)] private static extern nuint fk_page_index_slot(NativePageIndex index);
    [DllImport(NativeKernel.Library)] private static extern int fk_page_index_bind(NativePageIndex index, ulong page, in Identity binding, int promote);
    [DllImport(NativeKernel.Library)] private static extern Install fk_page_index_install(NativePageIndex index, ulong page, in Identity binding, nint live, int sameRuntime, int replace);
    [DllImport(NativeKernel.Library)] private static extern Visit fk_page_index_scan(NativePageIndex index, ulong start, ulong value, int release, out Scan scan);
    [DllImport(NativeKernel.Library)] private static extern unsafe nuint fk_page_index_collect(NativePageIndex index, in Scan scan, ulong* output, nuint capacity);
    [DllImport(NativeKernel.Library)] internal static extern int fk_page_index_retire(int preserve, MappedPageOwnerKind owner, int maps, int pins, int residents);
    [DllImport(NativeKernel.Library)] internal static extern int fk_page_rebuild(nint ptr, nint privatePtr, nint sharedPtr);
    [DllImport(NativeKernel.Library)] private static extern int fk_page_index_get(NativePageIndex index, ulong page, out nuint slot);
    [DllImport(NativeKernel.Library)] private static extern int fk_page_index_remove(NativePageIndex index, ulong page, int demote, out nuint slot);
    [DllImport(NativeKernel.Library)] private static extern void fk_page_index_boundary(NativePageIndex index, ulong page);
    [DllImport(NativeKernel.Library)] private static extern void fk_page_index_clone_reserve(NativePageIndex index, NativePageIndex source);
    [DllImport(NativeKernel.Library)] private static extern void fk_page_index_clone_done(NativePageIndex index);
    [DllImport(NativeKernel.Library)] private static extern nuint fk_page_index_stat(NativePageIndex index, uint field);
    [DllImport(NativeKernel.Library)] private static extern unsafe nuint fk_page_index_snapshot(NativePageIndex index, ulong* output, nuint capacity);
}
#endif
