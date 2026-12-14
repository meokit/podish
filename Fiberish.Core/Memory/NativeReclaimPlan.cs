#if FIBER_NATIVE_KERNEL
using System.Runtime.InteropServices;
using Fiberish.Core;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.Memory;

internal sealed class NativeReclaimPlan : SafeHandleZeroOrMinusOneIsInvalid
{
    internal NativeReclaimPlan(long target) : base(true) => SetHandle(fk_reclaim_plan_new(target));
    internal void Add(int cache, uint page, AddressSpacePolicy.AddressSpaceCacheClass cls, bool dirty, long time) =>
        fk_reclaim_plan_add(this, (uint)cache, page, (int)cls, dirty ? 1 : 0, time);
    internal void Sort() => fk_reclaim_plan_sort(this);
    internal bool Next(out int cache, out uint page) { var result = fk_reclaim_plan_next(this, out var index, out page) != 0; cache = checked((int)index); return result; }
    internal void Succeeded() => fk_reclaim_plan_succeeded(this);
    internal long Freed => fk_reclaim_plan_freed(this);
    protected override bool ReleaseHandle() { fk_reclaim_plan_drop(handle); return true; }
    [DllImport(NativeKernel.Library)] private static extern nint fk_reclaim_plan_new(long target);
    [DllImport(NativeKernel.Library)] private static extern void fk_reclaim_plan_drop(nint plan);
    [DllImport(NativeKernel.Library)] private static extern void fk_reclaim_plan_add(NativeReclaimPlan plan, uint cache, uint page, int cls, int dirty, long time);
    [DllImport(NativeKernel.Library)] private static extern void fk_reclaim_plan_sort(NativeReclaimPlan plan);
    [DllImport(NativeKernel.Library)] private static extern int fk_reclaim_plan_next(NativeReclaimPlan plan, out uint cache, out uint page);
    [DllImport(NativeKernel.Library)] private static extern void fk_reclaim_plan_succeeded(NativeReclaimPlan plan);
    [DllImport(NativeKernel.Library)] private static extern long fk_reclaim_plan_freed(NativeReclaimPlan plan);
}
#endif
