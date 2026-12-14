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
    private readonly Stack<int> _free = [];
    internal int Count => _index.Stat(0);
    internal (int SparseCount, int SparseCapacity, int DenseCount, int DenseBlocks, int DenseCapacity) StorageStats =>
        (_index.Stat(1), _index.Stat(2), _index.Stat(3), _index.Stat(4), _index.Stat(5));

    private void PrepareSlot()
    {
        if (_free.Count != 0) return;
        var capacity = checked(_bindings.Count + 1);
        _bindings.EnsureCapacity(capacity);
        _free.EnsureCapacity(capacity);
    }
    internal void PrepareAdd(ulong page) { PrepareSlot(); _index.Prepare(page); }
    internal bool TryGetValue(ulong page, out MappedPageBinding value)
    {
        if (_index.Get(page, out var slot)) { value = _bindings[slot]; return true; }
        value = default; return false;
    }
    internal bool TryAdd(ulong page, MappedPageBinding value, bool allowPromotion = true)
    {
        if (_index.Get(page, out _)) return false;
        PrepareSlot();
        var slot = _free.Count != 0 ? _free.Peek() : _bindings.Count;
        if (!_index.Add(page, slot, allowPromotion)) return false;
        if (_free.Count != 0) { _free.Pop(); _bindings[slot] = value; }
        else _bindings.Add(value);
        return true;
    }
    internal bool Remove(ulong page, out MappedPageBinding value, bool allowDemotion = true)
    {
        if (!_index.Remove(page, allowDemotion, out var slot)) { value = default; return false; }
        value = _bindings[slot]; _bindings[slot] = default; _free.Push(slot); return true;
    }
    internal void DemoteRangeBoundary(ulong page) => _index.Boundary(page);
    internal void EnsureCapacityFrom(AdaptivePageBindingIndex source)
    {
        _index.CloneReserve(source._index);
        _bindings.EnsureCapacity(source.Count);
        _free.EnsureCapacity(source.Count);
    }
    internal void CompleteCloneReservation() => _index.CloneDone();
    internal IEnumerable<(ulong Page, MappedPageBinding Binding)> Entries()
    {
        foreach (var page in Snapshot())
            if (TryGetValue(page, out var binding)) yield return (page, binding);
    }
    internal ulong[] Snapshot() => _index.Snapshot();
    internal int CountInRange(ulong start, ulong end) => _index.CountRange(start, end);
    internal int[] CountByArea(IReadOnlyList<VmArea> areas) => _index.CountAreas(areas);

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
    internal bool Add(ulong page, int slot, bool promote) => fk_page_index_add(this, page, (nuint)slot, promote ? 1 : 0) != 0;
    internal bool Get(ulong page, out int slot) { var found = fk_page_index_get(this, page, out var result) != 0; slot = checked((int)result); return found; }
    internal bool Remove(ulong page, bool demote, out int slot) { var found = fk_page_index_remove(this, page, demote ? 1 : 0, out var result) != 0; slot = checked((int)result); return found; }
    internal void Boundary(ulong page) => fk_page_index_boundary(this, page);
    internal void CloneReserve(NativePageIndex source) => fk_page_index_clone_reserve(this, source);
    internal void CloneDone() => fk_page_index_clone_done(this);
    internal unsafe ulong[] Snapshot()
    {
        var result = new ulong[Stat(0)];
        fixed (ulong* data = result) fk_page_index_snapshot(this, data, (nuint)result.Length);
        return result;
    }
    protected override bool ReleaseHandle() { fk_page_index_drop(handle); return true; }
    [DllImport(NativeKernel.Library)] private static extern nuint fk_page_index_count_range(NativePageIndex index, ulong start, ulong end);
    [DllImport(NativeKernel.Library)] private static extern unsafe void fk_page_index_count_areas(NativePageIndex index, PageArea* areas, int* counts, nuint count);
    [DllImport(NativeKernel.Library)] private static extern nint fk_page_index_new();
    [DllImport(NativeKernel.Library)] private static extern void fk_page_index_drop(nint index);
    [DllImport(NativeKernel.Library)] private static extern void fk_page_index_prepare(NativePageIndex index, ulong page);
    [DllImport(NativeKernel.Library)] private static extern int fk_page_index_add(NativePageIndex index, ulong page, nuint slot, int promote);
    [DllImport(NativeKernel.Library)] private static extern int fk_page_index_get(NativePageIndex index, ulong page, out nuint slot);
    [DllImport(NativeKernel.Library)] private static extern int fk_page_index_remove(NativePageIndex index, ulong page, int demote, out nuint slot);
    [DllImport(NativeKernel.Library)] private static extern void fk_page_index_boundary(NativePageIndex index, ulong page);
    [DllImport(NativeKernel.Library)] private static extern void fk_page_index_clone_reserve(NativePageIndex index, NativePageIndex source);
    [DllImport(NativeKernel.Library)] private static extern void fk_page_index_clone_done(NativePageIndex index);
    [DllImport(NativeKernel.Library)] private static extern nuint fk_page_index_stat(NativePageIndex index, uint field);
    [DllImport(NativeKernel.Library)] private static extern unsafe nuint fk_page_index_snapshot(NativePageIndex index, ulong* output, nuint capacity);
}
#endif
