#if FIBER_NATIVE_KERNEL
using System.Runtime.InteropServices;
using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;

namespace Fiberish.Syscalls;

public partial class SyscallManager
{
    [StructLayout(LayoutKind.Sequential)]
    private struct HeapPlan
    {
        internal ulong Start, End, Previous;
        internal MapFlags Flags;
        internal int LockMode;
    }
    private enum BreakAction { Unchanged, Grow, Shrink, Metadata }

    [DllImport(NativeKernel.Library)]
    private static extern ulong fk_vm_heap(NativeVmaIndex index, int op, ulong value, ulong minimum);
    [DllImport(NativeKernel.Library)]
    private static extern BreakAction fk_vm_heap_plan(NativeVmaIndex index, ulong value, ulong taskSize,
        ulong lockLimit, out HeapPlan plan);

    public ulong BrkAddr
    {
        get => fk_vm_heap(Mem.MappingIndex, 0, 0, 0);
        set => fk_vm_heap(Mem.MappingIndex, 2, value, 0);
    }
    public ulong BrkBase => fk_vm_heap(Mem.MappingIndex, 1, 0, 0);
    internal static void InitializeHeap(VMAManager mm, ulong current, ulong minimum) =>
        fk_vm_heap(mm.MappingIndex, 3, current, minimum);

    private static ulong MemoryLockLimit(Engine engine) =>
        engine.Owner is FiberTask { Process: { EUID: not 0 } process } &&
        process.TryGetResourceLimit(LinuxConstants.RLIMIT_MEMLOCK, out var limit) ? limit.Soft : ulong.MaxValue;

    private long Brk(Engine engine, ulong value)
    {
        using var scope = ProcessAddressSpaceSync.EnterAddressSpaceScope(engine);
        var action = fk_vm_heap_plan(Mem.MappingIndex, value, Mem.GetTaskSize(engine), MemoryLockLimit(engine), out var plan);
        var size = plan.End - plan.Start;
        switch (action)
        {
            case BreakAction.Unchanged:
                return (long)plan.Previous;
            case BreakAction.Shrink:
                if (ProcessAddressSpaceSync.Munmap(Mem, engine, plan.Start, size) < 0) return (long)plan.Previous;
                break;
            case BreakAction.Grow:
                try
                {
                    var extended = Mem.TryExtendHeapVma(plan.Start, plan.End, plan.Flags, plan.LockMode == 2);
                    if (!extended && ProcessAddressSpaceSync.Mmap(Mem, engine, plan.Start, size,
                            Protection.Read | Protection.Write, plan.Flags, null, 0, "HEAP") != plan.Start)
                        return (long)plan.Previous;
                    if (plan.LockMode == 2 && !extended && Mem.FindVmArea(plan.Start) is { } future)
                        future.LockOnFault = true;
                    if (plan.LockMode == 1 && Mem.LockRange(plan.Start, size, false, engine) < 0 &&
                        Mem.FindVmArea(plan.Start) is { } heap) heap.Flags &= ~MapFlags.Locked;
                }
                catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or OutOfMemoryException)
                {
                    return (long)plan.Previous;
                }
                break;
        }
        BrkAddr = value;
        return (long)value;
    }
}
#endif
