using System.Runtime.InteropServices;
using Fiberish.Core;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.VFS;

// Rust owns the page-index membership. This list only roots managed payloads.
internal sealed class NativeFilePageCache : SafeHandleZeroOrMinusOneIsInvalid
{
    private readonly List<InodePageRecord?> _payloads = [];
    internal NativeFilePageCache() : base(true) { SetHandle(fk_cache_new()); }
    internal int Count => checked((int)fk_cache_count(this));
    internal long ReadVersion => fk_cache_version(this, 0);
    internal void InvalidateReads() => fk_cache_version(this, 1);
    internal bool TryAdd(uint page, InodePageRecord record)
    {
        var slot = checked((int)fk_cache_candidate(this));
        var appended = slot == _payloads.Count;
        if (appended) _payloads.Add(record); else _payloads[slot] = record;
        try
        {
            if (fk_cache_insert(this, page, (nuint)slot) != 0) return true;
        }
        catch
        {
            if (appended) _payloads.RemoveAt(slot); else _payloads[slot] = null;
            throw;
        }
        if (appended) _payloads.RemoveAt(slot); else _payloads[slot] = null;
        return false;
    }
    internal bool TryGetValue(uint page, out InodePageRecord record)
    {
        if (fk_cache_find(this, page, out var slot) != 0) { record = _payloads[checked((int)slot)]!; return true; }
        record = null!; return false;
    }
    internal bool Remove(uint page) => Remove(page, out _);
    internal bool Remove(uint page, out InodePageRecord record)
    {
        if (fk_cache_remove(this, page, out var nativeSlot) == 0) { record = null!; return false; }
        var slot = checked((int)nativeSlot); record = _payloads[slot]!; _payloads[slot] = null; return true;
    }
    internal int Leading(uint start, uint end) => checked((int)fk_cache_leading(this, start, end));
    internal unsafe InodePageRecord[] Range(uint start, ulong end)
    {
        if (end <= start) return [];
        var capacity = (int)Math.Min((ulong)Count, end - start);
        if (capacity == 0) return [];
        Span<nuint> slots = capacity <= 128 ? stackalloc nuint[capacity] : new nuint[capacity];
        int count;
        fixed (nuint* ptr = slots)
            count = checked((int)fk_cache_range(this, start, end, ptr, (nuint)capacity));
        var records = new InodePageRecord[count];
        for (var i = 0; i < count; ++i) records[i] = _payloads[checked((int)slots[i])]!;
        return records;
    }
    internal IEnumerable<InodePageRecord> Values => Range(0, (ulong)uint.MaxValue + 1);
    internal void EnsureCapacity(int capacity) => _payloads.EnsureCapacity(capacity);
    [StructLayout(LayoutKind.Sequential)]
    internal struct IoChunk { internal uint Index; internal int Offset; internal int Length; }
    internal static bool Chunk(long cursor, int remaining, long size, bool read, out IoChunk chunk) =>
        fk_cache_chunk(cursor, remaining, size, read ? 1 : 0, out chunk) != 0;
    internal static int Prefill(uint page, long size, bool fullWrite = false) => fk_cache_prefill(page, size, fullWrite ? 1 : 0);
    internal static bool HostMapped(bool found, FilePageBackingKind kind) => fk_cache_host_mapped(found ? 1 : 0, (int)kind) != 0;
    internal static int WritePrefill(int offset, int length, uint page, long size) => fk_cache_write_prefill(offset, length, page, size);
    internal static int Partial(int completed, int error) => fk_cache_partial(completed, error);
    internal static int SyncAction(int length, bool dirty, bool resident) => fk_cache_sync_action(length, dirty ? 1 : 0, resident ? 1 : 0);
    internal static bool Reclaim(bool dirty) => fk_cache_reclaim(dirty ? 1 : 0) != 0;
    internal static bool SizeChange(long previous, long requested, out long normalized) =>
        fk_cache_size_change(previous, requested, out normalized) != 0;
    internal static int ShrinkStep(int step) => fk_cache_shrink_step(step);
    [StructLayout(LayoutKind.Sequential)]
    internal struct HolePlan
    {
        internal long Length;
        internal uint HeadPage;
        internal int HeadOffset, HeadLength;
        internal uint TailPage;
        internal int TailLength;
        internal uint StartPage, EndPage;
    }
    internal static int Hole(long offset, long length, long size, out HolePlan plan) =>
        fk_cache_hole(offset, length, size, out plan);
    internal static bool ShrinkTail(long size, out uint page) => fk_cache_shrink_tail(size, out page) != 0;
    internal static bool Durable(PageWritebackMode mode) => fk_cache_durable((int)mode) != 0;
    protected override bool ReleaseHandle() { fk_cache_drop(handle); return true; }
    private const string Lib = NativeKernel.Library;
    [DllImport(Lib)] private static extern int fk_cache_chunk(long cursor, int remaining, long size, int read, out IoChunk chunk);
    [DllImport(Lib)] private static extern int fk_cache_prefill(uint page, long size, int fullWrite);
    [DllImport(Lib)] private static extern int fk_cache_host_mapped(int found, int kind);
    [DllImport(Lib)] private static extern int fk_cache_write_prefill(int offset, int length, uint page, long size);
    [DllImport(Lib)] private static extern int fk_cache_partial(int completed, int error);
    [DllImport(Lib)] private static extern int fk_cache_sync_action(int length, int dirty, int resident);
    [DllImport(Lib)] private static extern int fk_cache_reclaim(int dirty);
    [DllImport(Lib)] private static extern int fk_cache_size_change(long previous, long requested, out long normalized);
    [DllImport(Lib)] private static extern int fk_cache_shrink_step(int step);
    [DllImport(Lib)] private static extern int fk_cache_hole(long offset, long length, long size, out HolePlan plan);
    [DllImport(Lib)] private static extern int fk_cache_shrink_tail(long size, out uint page);
    [DllImport(Lib)] private static extern int fk_cache_durable(int mode);
    [DllImport(Lib)] private static extern nint fk_cache_new();
    [DllImport(Lib)] private static extern void fk_cache_drop(nint cache);
    [DllImport(Lib)] private static extern long fk_cache_version(NativeFilePageCache cache, int invalidate);
    [DllImport(Lib)] private static extern nuint fk_cache_count(NativeFilePageCache cache);
    [DllImport(Lib)] private static extern nuint fk_cache_candidate(NativeFilePageCache cache);
    [DllImport(Lib)] private static extern int fk_cache_insert(NativeFilePageCache cache, uint page, nuint slot);
    [DllImport(Lib)] private static extern int fk_cache_find(NativeFilePageCache cache, uint page, out nuint slot);
    [DllImport(Lib)] private static extern int fk_cache_remove(NativeFilePageCache cache, uint page, out nuint slot);
    [DllImport(Lib)] private static extern ulong fk_cache_leading(NativeFilePageCache cache, uint start, uint end);
    [DllImport(Lib)] private static extern unsafe nuint fk_cache_range(NativeFilePageCache cache, uint start, ulong end, nuint* slots, nuint capacity);
}
