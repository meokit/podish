#if FIBER_NATIVE_KERNEL
using System.Runtime.InteropServices;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.VFS;

namespace Fiberish.Memory;

public partial class VMAManager
{
    [Flags]
    private enum FaultAccess : uint { Store = 1, Ptrace = 2, Stale = 4, File = 8, AutoLock = 16 }
    private enum FaultAction { Bus = 2, AlreadyMapped, MapBacking, WriteBacking, ReadPrivate, WritePrivate, CopyPrivate, CopyBacking, ZeroTail }

    // Layout shared with src/vma/fault.rs. The VM owner keeps object attachments
    // stable between admission and execution, including during backing refresh.
    [StructLayout(LayoutKind.Sequential)]
    private struct FaultPlan
    {
        public ulong Page;
        public long Relative, Absolute;
        public uint Index;
        public FaultAccess Access;
        public byte Private, SyncFile, Lock, WritableFile, Perms, MapPerms, Executable, Synthetic;
    }

    [DllImport(NativeKernel.Library)]
    private static extern FaultResult fk_area_begin_fault(NativeRangeHandle area, ulong addr,
        FaultAccess access, out FaultPlan plan);
    [DllImport(NativeKernel.Library)]
    private static extern FaultAction fk_area_resolve_fault(in FaultPlan plan, int resident, int zero, int owners, int mapped);
    [DllImport(NativeKernel.Library)]
    private static extern int fk_vm_expand_stack(NativeVmaIndex index, ulong addr, ulong min);
    [DllImport(NativeKernel.Library)]
    private static extern int fk_vm_extend_heap(NativeVmaIndex index, NativeRangeHandle heap, ulong start,
        ulong end, ulong min, ulong flags, int onFault);

    private FaultResult RunNativeFault(VmArea vma, ulong addr, bool write, Engine engine, bool autoLock, bool ptrace)
    {
        FaultAccess access = write ? FaultAccess.Store : 0;
        if (autoLock) access |= FaultAccess.AutoLock;
        if (ptrace) access |= FaultAccess.Ptrace;
        if (vma.IsFileBacked) access |= FaultAccess.File;
        if (vma.LogicalInode is StaleSnapshotInode || vma.File?.OpenedInode is StaleSnapshotInode)
            access |= FaultAccess.Stale;
        var accepted = fk_area_begin_fault(vma.Range, addr, access, out var plan);
        if (accepted != FaultResult.Handled) return accepted;
        if (plan.SyncFile != 0) SyncFileBackedVmaMapping(vma, engine);
        var anon = vma.VmAnonVma;
        ResidentPageRecord? resident = null;
        if (plan.Private != 0 && anon != null && anon.GetPage(plan.Index) != IntPtr.Zero)
            resident = anon.PeekVmPage(plan.Index);
        if ((access & FaultAccess.Stale) == 0)
            ApplyPendingMetadataOnlyNativeRemap(plan.Page, engine);
        var action = fk_area_resolve_fault(in plan, resident.HasValue ? 1 : 0,
            resident?.HostPage.Kind == HostPageKind.Zero ? 1 : 0,
            write ? resident?.HostPage.OwnerResidentCount ?? 0 : 0,
            ptrace && !write && PageMapping.TryGet(plan.Page, out _) ? 1 : 0);
        if (action == FaultAction.Bus) return FaultResult.BusError;
        if ((access & FaultAccess.Stale) != 0)
            ApplyPendingMetadataOnlyNativeRemap(plan.Page, engine);
        if (action == FaultAction.AlreadyMapped && PageMapping.TryGet(plan.Page, out _))
            return FaultResult.Handled;
        if (action == FaultAction.AlreadyMapped)
            action = fk_area_resolve_fault(in plan, resident.HasValue ? 1 : 0, 0, 0, 0);

        var result = ExecuteNativeFault(vma, engine, in plan, action, resident);
        if (result == FaultResult.Handled && plan.Lock != 0 && !EnsureGuestPageLocked(vma, plan.Page))
        {
            TearDownNativeMappings(engine, plan.Page, LinuxConstants.PageSize, false, false);
            return FaultResult.Oom;
        }
        return result;
    }

    private FaultResult ExecuteNativeFault(VmArea vma, Engine engine, in FaultPlan plan, FaultAction action,
        ResidentPageRecord? resident)
    {
        var page = plan.Page;
        var index = plan.Index;
        var perms = plan.MapPerms;
        switch (action)
        {
            case FaultAction.ReadPrivate:
            case FaultAction.WritePrivate:
            {
                var anon = vma.VmAnonVma!;
                var record = resident!.Value;
                if (action == FaultAction.WritePrivate)
                {
                    anon.MarkDirty(index);
                    TbCoh.OnWriteFault(this, page, record.Ptr);
                }
                var result = EnsureNativeMapping(page, MappedPageBinding.FromAnonVmaPage(anon, index, record), perms, engine);
                if (result == FaultResult.Handled && plan.Executable != 0 && action == FaultAction.ReadPrivate)
                    TbCoh.ApplyWx(MemoryContext, record.Ptr);
                return result;
            }
            case FaultAction.CopyPrivate:
            {
                if (!TryAllocatePrivateCopyFromSource(engine, page, resident!.Value.HostPage, "CowReplacePrivate",
                        out var replacement, AllocationSource.CowReplacePrivate))
                    return FaultResult.Oom;
                Interlocked.Increment(ref _cowAllocReplaceCount);
                return InstallPrivatePageAndMap(vma.VmAnonVma!, page, index, ref replacement, perms, engine, true);
            }
            case FaultAction.CopyBacking:
#if FIBER_AARCH64_SMP
                if ((plan.Access & FaultAccess.Ptrace) == 0 && engine.IsAArch64 &&
                    TryTakePreparedDemandZeroPage(vma, page, index, out var prepared))
                    return InstallDemandZeroPage(vma, page, index, ref prepared, engine);
#endif
                break;
            case FaultAction.ZeroTail:
            case FaultAction.WriteBacking:
            case FaultAction.MapBacking:
                break;
            default:
                throw new InvalidOperationException("Unknown native fault transition.");
        }

        var source = ResolveSharedBackingPage(vma, index, plan.Relative, plan.Absolute, plan.WritableFile != 0,
            engine, out var pointer);
        if (source != FaultResult.Handled) return source;
        if (action is FaultAction.MapBacking or FaultAction.WriteBacking)
        {
            if (action == FaultAction.WriteBacking)
                TbCoh.OnWriteFault(this, page, CreateResolvedPageBinding(vma, index, pointer).Ptr);
            var mapped = MapResolvedBackingPage(vma, page, index, pointer, perms, engine);
            if (mapped == FaultResult.Handled && plan.Private == 0 && perms != plan.Perms)
                engine.MemProtect(page, LinuxConstants.PageSize, plan.Perms);
            return mapped;
        }
        var dirty = action == FaultAction.CopyBacking;
        var host = CreateResolvedPageBinding(vma, index, pointer).HostPage;
        if (!TryAllocatePrivateCopyFromSource(engine, page, host,
                dirty ? "CowFirstPrivate" : "ElfSyntheticZeroPrivateRead", out var copy))
            return FaultResult.Oom;
        if (dirty) Interlocked.Increment(ref _cowAllocFirstCount);
        if (plan.Synthetic != 0) ApplySyntheticZeroFill(vma, page, copy.Pointer);
        var owner = EnsurePrivateObject(vma);
        var installed = InstallPrivatePageAndMap(owner, page, index, ref copy, perms, engine, dirty);
        if (!dirty && installed == FaultResult.Handled && plan.Executable != 0 && owner.PeekVmPage(index) is { } recordAfter)
            TbCoh.ApplyWx(MemoryContext, recordAfter.Ptr);
        return installed;
    }
}
#endif
