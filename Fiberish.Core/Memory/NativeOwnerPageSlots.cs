#if FIBER_NATIVE_KERNEL
using System.Collections;
using System.Runtime.InteropServices;
using Fiberish.Core;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.Memory;

// Native directory stores page index to managed payload slot. Access follows
// OwnerPageSlots' existing external lock; slots retain all managed ownership.
internal sealed class NativeOwnerPageSlots : IEnumerable<KeyValuePair<uint, ResidentPageRecord>>
{
    private readonly NativeOwnerPageIndex _index = new();
    private readonly List<ResidentPageRecord> _slots = [];
    private readonly Stack<int> _free = [];
    internal NativeOwnerPageSlots(int capacity) { EnsureCapacity(capacity); }
    internal int Count => _index.Count;
    internal int PublishedCount => _index.PublishedCount;
    internal void PublishDelta(int delta) => _index.PublishDelta(delta);
    internal void EnsureCapacity(int capacity)
    {
        _index.Reserve(capacity);
        _slots.EnsureCapacity(capacity);
        _free.EnsureCapacity(capacity);
    }
    internal bool ContainsKey(uint key) => _index.Get(key, out _);
    internal bool TryGetValue(uint key, out ResidentPageRecord value)
    {
        if (_index.Get(key, out var slot)) { value = _slots[slot]; return true; }
        value = default; return false;
    }
    internal ResidentPageRecord this[uint key]
    {
        get => TryGetValue(key, out var value) ? value : throw new KeyNotFoundException();
        set
        {
            if (_index.Get(key, out var slot)) { _slots[slot] = value; return; }
            Add(key, value);
        }
    }
    internal void Add(uint key, ResidentPageRecord value)
    {
        if (ContainsKey(key)) throw new ArgumentException("Duplicate owner page.");
        if (_free.Count == 0) EnsureCapacity(checked(_slots.Count + 1));
        var slot = _free.Count != 0 ? _free.Peek() : _slots.Count;
        if (!_index.Put(key, slot)) throw new ArgumentException("Duplicate owner page.");
        if (_free.Count != 0) { _free.Pop(); _slots[slot] = value; } else _slots.Add(value);
    }
    internal bool Remove(uint key, out ResidentPageRecord value)
    {
        if (!_index.Remove(key, out var slot)) { value = default; return false; }
        value = _slots[slot]; _slots[slot] = default; _free.Push(slot); return true;
    }
    internal void Clear()
    {
        _index.Clear();
        _slots.Clear();
        _free.Clear();
    }
    internal bool CanEvict(uint page, ResidentPageRecord record) => _index.CanEvict(page, record.Dirty, record.MapCount, record.PinCount, record.HostPage.OwnerResidentCount);
    internal int CountRange(uint start, uint end) => _index.CountRange(start, end);
    internal int LeadingAbsent(uint start, uint end) => checked((int)_index.LeadingAbsent(start, end));
    internal uint[] Range(uint start, ulong end) => _index.Snapshot(start, end);
    internal IEnumerable<uint> Keys => Range(0, (ulong)uint.MaxValue + 1);
    internal IEnumerable<ResidentPageRecord> Values
    {
        get { foreach (var entry in this) yield return entry.Value; }
    }
    public IEnumerator<KeyValuePair<uint, ResidentPageRecord>> GetEnumerator()
    {
        foreach (var key in Keys)
            if (TryGetValue(key, out var page)) yield return new(key, page);
    }
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

internal sealed class NativeOwnerPageIndex : SafeHandleZeroOrMinusOneIsInvalid
{
    internal NativeOwnerPageIndex() : base(true) => SetHandle(fk_owner_pages_new());
    internal int Count => checked((int)fk_owner_pages_count(this));
    internal int PublishedCount => fk_owner_pages_published(this);
    internal void PublishDelta(int delta) => fk_owner_pages_publish_delta(this, delta);
    internal void Reserve(int count) => fk_owner_pages_reserve(this, (nuint)count);
    internal bool Put(uint page, int slot) => fk_owner_pages_put(this, page, (nuint)slot, 0) != 0;
    internal bool Get(uint page, out int slot) { var result = fk_owner_pages_get(this, page, out var raw) != 0; slot = checked((int)raw); return result; }
    internal bool Remove(uint page, out int slot) { var result = fk_owner_pages_remove(this, page, out var raw) != 0; slot = checked((int)raw); return result; }
    internal void Clear() => fk_owner_pages_clear(this);
    internal bool CanEvict(uint page, bool dirty, int mappings, int pins, int residents) => fk_owner_pages_can_evict(this, page, dirty ? 1 : 0, mappings, pins, residents) != 0;
    internal int CountRange(uint start, uint end) => checked((int)fk_owner_pages_count_range(this, start, end));
    internal ulong LeadingAbsent(uint start, uint end) => fk_owner_pages_leading_absent(this, start, end);
    internal unsafe uint[] Snapshot(uint start, ulong end)
    {
        var range = end > start ? end - start : 0;
        var result = new uint[checked((int)Math.Min((ulong)Count, range))];
        nuint count;
        fixed (uint* output = result) count = fk_owner_pages_snapshot(this, start, end, output, (nuint)result.Length);
        if ((int)count != result.Length) Array.Resize(ref result, checked((int)count));
        return result;
    }
    protected override bool ReleaseHandle() { fk_owner_pages_drop(handle); return true; }
    [DllImport(NativeKernel.Library)] private static extern int fk_owner_pages_can_evict(NativeOwnerPageIndex pages, uint page, int dirty, int mappings, int pins, int residents);
    [DllImport(NativeKernel.Library)] private static extern int fk_owner_pages_published(NativeOwnerPageIndex pages);
    [DllImport(NativeKernel.Library)] private static extern int fk_owner_pages_publish_delta(NativeOwnerPageIndex pages, int delta);
    [DllImport(NativeKernel.Library)] private static extern nint fk_owner_pages_new();
    [DllImport(NativeKernel.Library)] private static extern void fk_owner_pages_drop(nint pages);
    [DllImport(NativeKernel.Library)] private static extern void fk_owner_pages_reserve(NativeOwnerPageIndex pages, nuint total);
    [DllImport(NativeKernel.Library)] private static extern int fk_owner_pages_put(NativeOwnerPageIndex pages, uint page, nuint slot, int replace);
    [DllImport(NativeKernel.Library)] private static extern int fk_owner_pages_get(NativeOwnerPageIndex pages, uint page, out nuint slot);
    [DllImport(NativeKernel.Library)] private static extern int fk_owner_pages_remove(NativeOwnerPageIndex pages, uint page, out nuint slot);
    [DllImport(NativeKernel.Library)] private static extern void fk_owner_pages_clear(NativeOwnerPageIndex pages);
    [DllImport(NativeKernel.Library)] private static extern nuint fk_owner_pages_count(NativeOwnerPageIndex pages);
    [DllImport(NativeKernel.Library)] private static extern unsafe nuint fk_owner_pages_snapshot(NativeOwnerPageIndex pages, uint start, ulong end, uint* output, nuint capacity);
    [DllImport(NativeKernel.Library)] private static extern ulong fk_owner_pages_leading_absent(NativeOwnerPageIndex pages, uint start, uint end);
    [DllImport(NativeKernel.Library)] private static extern nuint fk_owner_pages_count_range(NativeOwnerPageIndex pages, uint start, uint end);
}
internal sealed class NativeOwnerReadLease : SafeHandleZeroOrMinusOneIsInvalid
{
    internal NativeOwnerReadLease() : base(true) => SetHandle(fk_owner_read_lease_new());
    internal bool Borrow(bool allowed) => fk_owner_read_lease_borrow(this, allowed ? 1 : 0) != 0;
    internal int Return() => fk_owner_read_lease_return(this);
    internal bool TryEvict() => fk_owner_read_lease_try_evict(this) != 0;
    internal int RetirePlan() => fk_owner_read_lease_retire_plan(this);
    internal void Retire(bool pinned) => fk_owner_read_lease_retire(this, pinned ? 1 : 0);
    internal uint Readers => fk_owner_read_lease_readers(this);
    protected override bool ReleaseHandle() { fk_owner_read_lease_drop(handle); return true; }
    [DllImport(NativeKernel.Library)] private static extern nint fk_owner_read_lease_new();
    [DllImport(NativeKernel.Library)] private static extern void fk_owner_read_lease_drop(nint lease);
    [DllImport(NativeKernel.Library)] private static extern int fk_owner_read_lease_borrow(NativeOwnerReadLease lease, int allowed);
    [DllImport(NativeKernel.Library)] private static extern int fk_owner_read_lease_return(NativeOwnerReadLease lease);
    [DllImport(NativeKernel.Library)] private static extern int fk_owner_read_lease_try_evict(NativeOwnerReadLease lease);
    [DllImport(NativeKernel.Library)] private static extern int fk_owner_read_lease_retire_plan(NativeOwnerReadLease lease);
    [DllImport(NativeKernel.Library)] private static extern uint fk_owner_read_lease_retire(NativeOwnerReadLease lease, int pinned);
    [DllImport(NativeKernel.Library)] private static extern uint fk_owner_read_lease_readers(NativeOwnerReadLease lease);
}
#endif
