#if FIBER_NATIVE_KERNEL
using System.Runtime.InteropServices;
using Fiberish.Core;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.Memory;

internal sealed class NativeHostLocks : SafeHandleZeroOrMinusOneIsInvalid
{
    internal NativeHostLocks() : base(true) => SetHandle(fk_locks_new());
    internal static bool Range(nint ptr, long length, nint size, out nint start, out nint end) =>
        fk_locks_range(ptr, length, size, out start, out end) != 0;
    internal int Acquire(nint page) => fk_locks_acquire(this, page);
    internal void Commit(nint page) => fk_locks_commit(this, page);
    internal bool Release(nint page) => fk_locks_release(this, page) != 0;
    internal nint[] Drain()
    {
        var count = checked((int)fk_locks_dispose(this, null, 0));
        if (count == 0) return [];
        var pages = new nint[count];
        _ = fk_locks_dispose(this, pages, (nuint)count);
        return pages;
    }
    protected override bool ReleaseHandle() { fk_locks_drop(handle); return true; }
    private const string Lib = NativeKernel.Library;
    [DllImport(Lib)] private static extern int fk_locks_range(nint ptr, long length, nint size, out nint start, out nint end);
    [DllImport(Lib)] private static extern nint fk_locks_new();
    [DllImport(Lib)] private static extern void fk_locks_drop(nint locks);
    [DllImport(Lib)] private static extern int fk_locks_acquire(NativeHostLocks locks, nint page);
    [DllImport(Lib)] private static extern void fk_locks_commit(NativeHostLocks locks, nint page);
    [DllImport(Lib)] private static extern int fk_locks_release(NativeHostLocks locks, nint page);
    [DllImport(Lib)] private static extern nuint fk_locks_dispose(NativeHostLocks locks, [Out] nint[]? pages, nuint capacity);
}
internal sealed class NativePressureAccounting : SafeHandleZeroOrMinusOneIsInvalid
{
    internal NativePressureAccounting() : base(true) => SetHandle(fk_pressure_new());
    internal long GetConfig(int field) => fk_pressure_config(this, field, 0, 0);
    internal void SetConfig(int field, long value) => fk_pressure_config(this, field, 1, value);
    internal void Track(ulong id, int kind, long pages) => fk_pressure_track(this, id, kind, pages);
    internal void Untrack(ulong id, bool forget = false) => fk_pressure_untrack(this, id, forget ? 1 : 0);
    internal void Delta(ulong id, int delta) => fk_pressure_delta(this, id, delta);
    internal (long Total, long Shmem, long Writeback) Counts()
    {
        fk_pressure_counts(this, out var total, out var shmem, out var writeback);
        return (total, shmem, writeback);
    }
    internal void Writeback(int pages, bool begin) => fk_pressure_writeback(this, pages, begin ? 1 : 0);
    internal bool Claim(long now, long interval) => fk_pressure_claim(this, now, interval) != 0;
    internal void Reset() => fk_pressure_reset(this);
    protected override bool ReleaseHandle() { fk_pressure_drop(handle); return true; }
    private const string Lib = NativeKernel.Library;
    [DllImport(Lib)] private static extern nint fk_pressure_new();
    [DllImport(Lib)] private static extern void fk_pressure_drop(nint state);
    [DllImport(Lib)] private static extern long fk_pressure_config(NativePressureAccounting state, int field, int set, long value);
    [DllImport(Lib)] private static extern void fk_pressure_track(NativePressureAccounting state, ulong id, int kind, long pages);
    [DllImport(Lib)] private static extern void fk_pressure_untrack(NativePressureAccounting state, ulong id, int forget);
    [DllImport(Lib)] private static extern void fk_pressure_delta(NativePressureAccounting state, ulong id, int delta);
    [DllImport(Lib)] private static extern void fk_pressure_counts(NativePressureAccounting state, out long total, out long shmem, out long writeback);
    [DllImport(Lib)] private static extern void fk_pressure_writeback(NativePressureAccounting state, int pages, int begin);
    [DllImport(Lib)] private static extern int fk_pressure_claim(NativePressureAccounting state, long now, long interval);
    [DllImport(Lib)] private static extern void fk_pressure_reset(NativePressureAccounting state);
}
internal sealed class NativeRuntimeReservation : SafeHandleZeroOrMinusOneIsInvalid
{
    internal NativeRuntimeReservation() : base(true) => SetHandle(fk_reservation_new());
    internal int Action(int action) => fk_reservation_action(this, action);
    internal long NextSequence(uint kind) => fk_runtime_next_sequence(this, kind);
    protected override bool ReleaseHandle() { fk_reservation_drop(handle); return true; }
    private const string Lib = NativeKernel.Library;
    [DllImport(Lib)] private static extern long fk_runtime_next_sequence(NativeRuntimeReservation state, uint kind);
    [DllImport(Lib)] private static extern nint fk_reservation_new();
    [DllImport(Lib)] private static extern void fk_reservation_drop(nint state);
    [DllImport(Lib)] private static extern int fk_reservation_action(NativeRuntimeReservation state, int action);
}
internal static class NativePressure
{
    private const string Lib = NativeKernel.Library;
    [DllImport(Lib)] internal static extern void fk_pressure_order(long[] timestamps, nuint count, [Out] nuint[] order);
    [DllImport(Lib)] internal static extern int fk_pressure_allocation(long target, int allocationClass);
    [DllImport(Lib)] internal static extern int fk_pressure_fault(long target, int pages);
    [DllImport(Lib)] internal static extern long fk_pressure_target(long pages, long high, long low);
    [DllImport(Lib)] internal static extern int fk_pressure_candidate(int cacheClass, int dirty);
    [DllImport(Lib)] internal static extern long fk_pressure_cached_bytes(long pages, long allocated);
}
#endif
