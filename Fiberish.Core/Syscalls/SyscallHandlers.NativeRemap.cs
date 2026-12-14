#if FIBER_NATIVE_KERNEL
using System.Runtime.InteropServices;
using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.VFS;

namespace Fiberish.Syscalls;

public partial class SyscallManager
{
    private enum RemapAction : uint { Shrink = 1, Unchanged, Extend, Append, Move, Fixed }

    [StructLayout(LayoutKind.Sequential)]
    private struct RemapRequest
    {
        public ulong Address, Old, New, Target, Limit, Minimum, LockLimit;
        public int Flags, MaxMaps;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RemapPlan
    {
        public ulong Address, Old, New, Grow, Copy, Target, Generation;
        public int First, After;
        public RemapAction Action;
        public int LockTail, Fallback;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RemapPiece { public ulong Source, Target, Length; }

    [DllImport(NativeKernel.Library)]
    private static extern int fk_vm_remap_begin(NativeVmaIndex index, in RemapRequest request, out RemapPlan plan);
    [DllImport(NativeKernel.Library)]
    private static extern int fk_vm_remap_identity(int file, int sameMapping, int sameAnon, int sameName);
    [DllImport(NativeKernel.Library)]
    private static extern int fk_vm_remap_extend(NativeVmaIndex index, in RemapPlan plan, NativeRangeHandle tail);
    [DllImport(NativeKernel.Library)]
    private static extern int fk_vm_remap_retry(in RemapPlan plan, int rc);
    [DllImport(NativeKernel.Library)]
    private static extern int fk_vm_remap_piece(in RemapPlan plan, NativeRangeHandle source, ulong target, out RemapPiece piece);
    [DllImport(NativeKernel.Library)]
    private static extern void fk_area_remap_inherit(NativeRangeHandle src, NativeRangeHandle dst, ulong start, int file);
    [DllImport(NativeKernel.Library)]
    private static extern int fk_vm_remap_file(NativeVmaIndex index, ulong start, ulong size, uint prot,
        uint flags, ulong limit, ulong offset, out NativeMmSyscall.Window window);

    private long Mremap(Engine engine, ulong oldAddr, ulong oldLen, ulong newLen, int flags, ulong newAddr)
    {
        using var scope = ProcessAddressSpaceSync.EnterAddressSpaceScope(engine);
        var request = new RemapRequest
        {
            Address = oldAddr, Old = oldLen, New = newLen, Target = newAddr, Flags = flags,
            Limit = Mem.GetTaskSize(engine), Minimum = LinuxConstants.MinMmapAddr,
            MaxMaps = Mem.MemoryContext.MaxMapCount, LockLimit = ulong.MaxValue
        };
        if (engine.Owner is FiberTask { Process: { EUID: not 0 } process } &&
            process.TryGetResourceLimit(LinuxConstants.RLIMIT_MEMLOCK, out var limit))
            request.LockLimit = limit.Soft;
        var error = fk_vm_remap_begin(Mem.MappingIndex, in request, out var plan);
        if (error != 0) return error;

        // Retain the original attachments before a fixed mapping can change index slots.
        var head = Mem.VMAs[plan.First];
        var tail = head;
        VmArea[]? sources = null;
        if (plan.After - plan.First > 1)
        {
            sources = new VmArea[plan.After - plan.First];
            sources[0] = head;
            for (var i = 1; i < sources.Length; ++i)
            {
                var area = Mem.VMAs[plan.First + i];
                error = fk_vm_remap_identity(tail.FileMapping != null || area.FileMapping != null ? 1 : 0,
                    ReferenceEquals(tail.VmMapping, area.VmMapping) ? 1 : 0,
                    ReferenceEquals(tail.VmAnonVma?.ForkOrigin, area.VmAnonVma?.ForkOrigin) ? 1 : 0,
                    tail.Name == area.Name ? 1 : 0);
                if (error != 0) return error;
                sources[i] = tail = area;
            }
        }

        switch (plan.Action)
        {
            case RemapAction.Shrink:
                error = ProcessAddressSpaceSync.Munmap(Mem, engine, oldAddr + plan.New, plan.Old - plan.New);
                return error < 0 ? error : (long)oldAddr;
            case RemapAction.Unchanged:
                return (long)oldAddr;
            case RemapAction.Extend:
                error = fk_vm_remap_extend(Mem.MappingIndex, in plan, tail.Range);
                if (error != 0) return error;
                Mem.ResetVmAreaAttachmentsAfterResize(tail);
                ApplyTailLock(tail, oldAddr, plan, engine);
                return (long)oldAddr;
            case RemapAction.Append:
                var grow = oldAddr + plan.Old;
                error = fk_vm_remap_retry(in plan, TryMapRemapSlice(this, engine, tail, grow, plan.Grow, grow));
                if (error <= 0) return error == 0 ? (long)oldAddr : error;
                break;
        }

        var target = plan.Target;
        var offset = ComputeSliceOffset(head, oldAddr);
        if (plan.Action == RemapAction.Fixed)
        {
            error = ProcessAddressSpaceSync.Munmap(Mem, engine, target, plan.New);
            if (error < 0) return error;
        }
        else
        {
            target = Mem.FindFreeRegion(plan.New);
            if (target == 0) return -(int)Errno.ENOMEM;
        }
        error = TryMapRemapSlice(this, engine, head, target, plan.New, oldAddr, offset);
        if (error != 0) return error;
        var destination = Mem.FindVmArea(target)!;
        for (var i = 0; i < plan.After - plan.First; ++i)
        {
            var src = sources == null ? head : sources[i];
            if (fk_vm_remap_piece(in plan, src.Range, target, out var piece) != 0)
                Mem.MigrateVmaPages(src, piece.Source, destination, piece.Target, piece.Length, engine);
        }
        ApplyTailLock(destination, target, plan, engine);
        if (plan.Old != 0) ProcessAddressSpaceSync.Munmap(Mem, engine, oldAddr, plan.Old);
        return (long)target;
    }

    private void ApplyTailLock(VmArea vma, ulong address, in RemapPlan plan, Engine engine)
    {
        if (plan.LockTail != 0 && Mem.LockRange(address + plan.Copy, plan.Grow, false, engine) < 0)
            vma.Flags &= ~MapFlags.Locked;
    }
}
#endif
