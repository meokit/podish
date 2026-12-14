#if FIBER_NATIVE_KERNEL
using System.Collections;
using System.Runtime.InteropServices;
using Fiberish.Core;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.Memory;

internal sealed class NativeWindowDirectory : SafeHandleZeroOrMinusOneIsInvalid
{
    [StructLayout(LayoutKind.Sequential)] internal struct Pair { internal long First, Second; }
    [StructLayout(LayoutKind.Sequential)] internal struct LockedPage { internal long Window; internal nuint Pointer; internal int Refs; }
    internal NativeWindowDirectory() : base(true) => SetHandle(fk_windows_new());
    internal static int RunCount(long pageStart, long offset, int maximum, long fileSize, long granularity, bool directTail) =>
        fk_windows_run_count(pageStart, offset, maximum, fileSize, granularity, directTail ? 1 : 0);
    internal int ActiveCount => checked((int)fk_windows_active_count(this));
    internal long Create(long length, bool writable, nint pointer) => fk_windows_create(this, length, writable ? 1 : 0, (nuint)pointer);
    internal void Remove(long id) => fk_windows_remove(this, id);
    internal int Get(long id, int field) => checked((int)fk_windows_field(this, id, field, 0, 0));
    internal void Set(long id, int field, int value) => fk_windows_field(this, id, field, 1, value);
    internal bool Eligible(long id, bool writable, long coverage) => fk_windows_eligible(this, id, writable ? 1 : 0, coverage) != 0;
    internal long Active(long start, long id, int op) => fk_windows_active(this, start, id, op);
    internal bool ReserveLeases(int count) => fk_windows_reserve_leases(this, (nuint)count) != 0;
    internal long AddLease(long page, long window) => fk_windows_lease_add(this, page, window);
    internal bool RemoveLease(long token, out long page, out long window) => fk_windows_lease_remove(this, token, out page, out window) != 0;
    internal int PageCount => checked((int)fk_windows_page_count(this));
    internal bool Retire(long id) => fk_windows_retire(this, id) != 0;
    internal bool Release(long id) => fk_windows_release(this, id) != 0;
    internal int ProbeLock(long page, long active, out LockedPage entry) => fk_windows_lock_probe(this, page, active, out entry);
    internal int LockRun(long start, int max) => fk_windows_lock_run(this, start, max);
    internal bool CommitLocks(long start, int count, long window, nint pointer) => fk_windows_lock_commit(this, start, count, window, (nuint)pointer) != 0;
    internal int ReleaseLock(long page, out LockedPage entry) => fk_windows_lock_release(this, page, out entry);
    internal bool ForceLockRemoval(long page, out LockedPage entry) => fk_windows_lock_force(this, page, out entry) != 0;
    internal void ClearLocks() => fk_windows_lock_clear(this);
    internal unsafe long[] LockedPages(long window)
    {
        var count = checked((int)fk_windows_lock_snapshot(this, window, null, 0));
        if (count == 0) return Array.Empty<long>();
        var pages = new long[count];
        fixed (long* p = pages) fk_windows_lock_snapshot(this, window, p, (nuint)count);
        return pages;
    }
    internal unsafe Pair[] ActiveSnapshot(int trim = 0)
    {
        var count = checked((int)fk_windows_active_snapshot(this, trim, null, 0));
        if (count == 0) return Array.Empty<Pair>();
        var entries = new Pair[count];
        fixed (Pair* p = entries) fk_windows_active_snapshot(this, trim, p, (nuint)count);
        return entries;
    }
    internal unsafe Pair[] LeaseSnapshot()
    {
        var count = checked((int)fk_windows_lease_snapshot(this, null, 0));
        if (count == 0) return Array.Empty<Pair>();
        var entries = new Pair[count];
        fixed (Pair* p = entries) fk_windows_lease_snapshot(this, p, (nuint)count);
        return entries;
    }
    protected override bool ReleaseHandle() { fk_windows_drop(handle); return true; }
    [DllImport(NativeKernel.Library)] private static extern int fk_windows_run_count(long pageStart, long offset, int maximum, long fileSize, long granularity, int directTail);
    [DllImport(NativeKernel.Library)] private static extern nint fk_windows_new();
    [DllImport(NativeKernel.Library)] private static extern void fk_windows_drop(nint state);
    [DllImport(NativeKernel.Library)] private static extern long fk_windows_create(NativeWindowDirectory state, long length, int writable, nuint pointer);
    [DllImport(NativeKernel.Library)] private static extern int fk_windows_lock_probe(NativeWindowDirectory state, long page, long active, out LockedPage entry);
    [DllImport(NativeKernel.Library)] private static extern int fk_windows_lock_run(NativeWindowDirectory state, long start, int max);
    [DllImport(NativeKernel.Library)] private static extern int fk_windows_lock_commit(NativeWindowDirectory state, long start, int count, long window, nuint pointer);
    [DllImport(NativeKernel.Library)] private static extern int fk_windows_lock_release(NativeWindowDirectory state, long page, out LockedPage entry);
    [DllImport(NativeKernel.Library)] private static extern unsafe nuint fk_windows_lock_snapshot(NativeWindowDirectory state, long window, long* output, nuint capacity);
    [DllImport(NativeKernel.Library)] private static extern int fk_windows_lock_force(NativeWindowDirectory state, long page, out LockedPage entry);
    [DllImport(NativeKernel.Library)] private static extern void fk_windows_lock_clear(NativeWindowDirectory state);
    [DllImport(NativeKernel.Library)] private static extern void fk_windows_remove(NativeWindowDirectory state, long id);
    [DllImport(NativeKernel.Library)] private static extern long fk_windows_field(NativeWindowDirectory state, long id, int field, int set, long value);
    [DllImport(NativeKernel.Library)] private static extern int fk_windows_eligible(NativeWindowDirectory state, long id, int writable, long coverage);
    [DllImport(NativeKernel.Library)] private static extern nuint fk_windows_active_count(NativeWindowDirectory state);
    [DllImport(NativeKernel.Library)] private static extern long fk_windows_active(NativeWindowDirectory state, long start, long id, int op);
    [DllImport(NativeKernel.Library)] private static extern unsafe nuint fk_windows_active_snapshot(NativeWindowDirectory state, int trim, Pair* output, nuint capacity);
    [DllImport(NativeKernel.Library)] private static extern int fk_windows_reserve_leases(NativeWindowDirectory state, nuint count);
    [DllImport(NativeKernel.Library)] private static extern long fk_windows_lease_add(NativeWindowDirectory state, long page, long window);
    [DllImport(NativeKernel.Library)] private static extern int fk_windows_lease_remove(NativeWindowDirectory state, long token, out long page, out long window);
    [DllImport(NativeKernel.Library)] private static extern unsafe nuint fk_windows_lease_snapshot(NativeWindowDirectory state, Pair* output, nuint capacity);
    [DllImport(NativeKernel.Library)] private static extern nuint fk_windows_page_count(NativeWindowDirectory state);
    [DllImport(NativeKernel.Library)] private static extern int fk_windows_retire(NativeWindowDirectory state, long id);
    [DllImport(NativeKernel.Library)] private static extern int fk_windows_release(NativeWindowDirectory state, long id);
}

internal sealed class NativeActiveWindows(NativeWindowDirectory state) : IEnumerable<KeyValuePair<long, long>>
{
    internal int Count => state.ActiveCount;
    internal long this[long start] { set => state.Active(start, value, 1); }
    internal bool TryGetValue(long start, out long id) { id = state.Active(start, 0, 0); return id != 0; }
    internal bool Remove(long start) => state.Active(start, 0, 2) != 0;
    internal void Clear() => state.Active(0, 0, 3);
    internal IEnumerable<long> Values { get { foreach (var pair in state.ActiveSnapshot()) yield return pair.Second; } }
    public IEnumerator<KeyValuePair<long, long>> GetEnumerator()
    {
        foreach (var pair in state.ActiveSnapshot()) yield return new(pair.First, pair.Second);
    }
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
#endif
