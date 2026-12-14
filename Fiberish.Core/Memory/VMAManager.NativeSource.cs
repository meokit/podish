#if FIBER_NATIVE_KERNEL
using System.Runtime.InteropServices;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.VFS;

namespace Fiberish.Memory;

public partial class VMAManager
{
    private enum SourceAction
    {
        Done, Segv, Bus, Oom, Zero, Allocate, Reclaim, CopyUp, Lookup, Buffered, File, Retry, Cow, ContextConflict
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SourceState
    {
        public long Relative, Absolute, Available;
        public uint Index;
        public int Write, File, Overlay, Zero, ValidZero, Mapping, Cold, HostSmp, Executable, Length;
    }

    [DllImport(NativeKernel.Library)]
    private static extern SourceAction fk_area_source(NativeRangeHandle area, ref SourceState state,
        SourceAction action, int ok);

    [DllImport(NativeKernel.Library)]
    private static extern void fk_area_copy_page(NativeRangeHandle area, ulong page, nint source, nint dest, int synthetic);

    internal bool CopyPinnedPage(VmArea area, ulong page, HostPageRef source, Engine engine,
        string pressureSource, AllocationSource allocation, bool synthetic, out BackingPageHandle copy)
    {
        copy = default;
        if (!source.TryPin()) return false;
        try
        {
            var state = default(SourceState);
            var action = SourceAction.Cow;
            while (action is SourceAction.Cow or SourceAction.Retry or SourceAction.Reclaim)
            {
                var ok = action == SourceAction.Reclaim
                    ? TryRelieveFaultMemoryPressure(engine, page, pressureSource)
                    : MemoryContext.BackingPagePool.TryAllocAnonPageMayFail(out copy, AllocationClass.Cow, allocation);
                action = fk_area_source(area.Range, ref state, action, ok ? 1 : 0);
            }
            if (action != SourceAction.Done) return false;
            fk_area_copy_page(area.Range, page, source.Ptr, copy.Pointer, synthetic ? 1 : 0);
            return true;
        }
        finally { source.Unpin(); }
    }

    private FaultResult RunSource(VmArea vma, in FaultPlan plan, Engine engine, out nint pointer)
    {
        pointer = 0;
        var overlay = vma.LogicalInode as OverlayInode;
        var zero = vma.VmMapping is { IsZeroBacking: true };
        var state = new SourceState
        {
            Relative = plan.Relative, Absolute = plan.Absolute, Index = plan.Index,
            Available = vma.IsFileBacked ? vma.GetFileBackingLength() : 0,
            File = vma.IsFileBacked ? 1 : 0, Overlay = overlay != null ? 1 : 0, Write = plan.WritableFile,
            Mapping = vma.VmMapping != null ? 1 : 0, Zero = zero ? 1 : 0,
            ValidZero = !ReferenceEquals(engine.MemoryContext, MemoryContext) ? -1 :
                zero && MemoryContext.IsZeroAddressSpace(vma.VmMapping!) ? 1 : 0
        };
        MappingBackedInode? inode = null;
        var action = fk_area_source(vma.Range, ref state, SourceAction.Done, 0);
        while (true)
        {
            bool success;
            switch (action)
            {
                case SourceAction.Done:
                case SourceAction.Segv:
                case SourceAction.Bus:
                case SourceAction.Oom:
                    return (FaultResult)action;
                case SourceAction.Zero:
                    pointer = MemoryContext.AcquireZeroMappingPage(plan.Index);
                    success = pointer != 0;
                    break;
                case SourceAction.Allocate:
                case SourceAction.Retry:
                    pointer = vma.VmMapping!.GetOrCreatePage(plan.Index, static ptr => TryPopulateAnonymousAddressSpacePage(ptr),
                        out _, true, AllocationClass.Anonymous, AllocationSource.AnonFault);
                    success = pointer != 0;
                    break;
                case SourceAction.Reclaim:
                    success = TryRelieveFaultMemoryPressure(engine, plan.Page, "SharedBackingFault");
                    break;
                case SourceAction.CopyUp:
                    success = overlay!.CopyUp(null) >= 0;
                    break;
                case SourceAction.Lookup:
                    inode = ResolveCurrentFileMappingBacking(vma.FileMapping);
                    success = inode != null;
                    state.Mapping = vma.VmMapping != null ? 1 : 0;
                    state.Cold = inode is { RequiresAsyncMappingRead: true } && !inode.HasResidentMappingPage(plan.Index) ? 1 : 0;
#if FIBER_I386_SMP
                    if (inode is HostInode host && !engine.IsAArch64 &&
                        (CheckpointI386SmpPrefault || engine.Owner is FiberTask { CommonKernel.I386VirtualCpuCount: > 1 }))
                    {
                        state.HostSmp = 1;
                        state.Executable = plan.Executable != 0 || HasExecutableVmaForBacking(host) ? 1 : 0;
                    }
#endif
                    break;
                case SourceAction.Buffered:
                case SourceAction.File:
                    pointer = inode!.AcquireMappingPage(vma.File, plan.Index, plan.Absolute,
                        plan.WritableFile != 0 ? PageCacheAccessMode.Write : PageCacheAccessMode.Read,
                        state.Length, allowHostMapped: action == SourceAction.File);
                    success = pointer != 0;
                    break;
                default:
                    throw new InvalidOperationException("Engine memory context does not match VMAManager memory context.");
            }
            action = fk_area_source(vma.Range, ref state, action, success ? 1 : 0);
        }
    }
}
#endif
