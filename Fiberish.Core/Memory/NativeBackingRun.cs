#if FIBER_NATIVE_KERNEL
using System.Runtime.InteropServices;
using Fiberish.Core;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.Memory;

internal sealed class NativeBackingRun : SafeHandleZeroOrMinusOneIsInvalid
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Extent { internal nuint Start; internal int Length; }
    internal NativeBackingRun() : base(true) => SetHandle(fk_backing_run_new());
    internal bool Add(nint pointer, bool live, bool anonymous, bool pooled, int maps, int owners, bool matching, bool sameSegment) =>
        fk_backing_run_add(this, (nuint)pointer, live ? 1 : 0, anonymous ? 1 : 0, pooled ? 1 : 0, maps, owners, matching ? 1 : 0, sameSegment ? 1 : 0) != 0;
    internal bool Finish() => fk_backing_run_finish(this) != 0;
    internal unsafe BackingRunLease.Extent[] Snapshot(bool sorted)
    {
        var count = checked((int)fk_backing_run_snapshot(this, sorted ? 1 : 0, null, 0));
        var native = new Extent[count];
        fixed (Extent* p = native) fk_backing_run_snapshot(this, sorted ? 1 : 0, p, (nuint)count);
        var result = new BackingRunLease.Extent[count];
        for (var i = 0; i < count; i++) result[i] = new((nint)native[i].Start, native[i].Length);
        return result;
    }
    internal bool Contains(nint pointer) => fk_backing_run_contains(this, (nuint)pointer) != 0;
    internal void MarkSweep() => fk_backing_run_sweep(this);
    internal bool Released => fk_backing_run_released(this) != 0;
    internal int Release() => fk_backing_run_release(this);
    protected override bool ReleaseHandle() { fk_backing_run_drop(handle); return true; }
    [DllImport(NativeKernel.Library)] private static extern nint fk_backing_run_new();
    [DllImport(NativeKernel.Library)] private static extern void fk_backing_run_drop(nint run);
    [DllImport(NativeKernel.Library)] private static extern int fk_backing_run_add(NativeBackingRun run, nuint pointer, int live, int anonymous, int pooled, int maps, int owners, int matching, int sameSegment);
    [DllImport(NativeKernel.Library)] private static extern int fk_backing_run_finish(NativeBackingRun run);
    [DllImport(NativeKernel.Library)] private static extern unsafe nuint fk_backing_run_snapshot(NativeBackingRun run, int sorted, Extent* output, nuint capacity);
    [DllImport(NativeKernel.Library)] private static extern int fk_backing_run_contains(NativeBackingRun run, nuint pointer);
    [DllImport(NativeKernel.Library)] private static extern void fk_backing_run_sweep(NativeBackingRun run);
    [DllImport(NativeKernel.Library)] private static extern int fk_backing_run_released(NativeBackingRun run);
    [DllImport(NativeKernel.Library)] private static extern int fk_backing_run_release(NativeBackingRun run);
}
#endif
