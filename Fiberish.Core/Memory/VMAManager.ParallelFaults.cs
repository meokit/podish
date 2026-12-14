#if FIBER_AARCH64_SMP
using System.Collections.Concurrent;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.VFS;

namespace Fiberish.Memory;

public partial class VMAManager
{
    private ConcurrentDictionary<ulong, PreparedDemandZeroPage>? _preparedDemandZeroPages;
    private Lock? _parallelFaultGate;

    internal Lock ParallelFaultGate => LazyInitializer.EnsureInitialized(ref _parallelFaultGate);

    internal Action<ulong, IntPtr>? DemandZeroPageReserved { get; set; }
    internal Action<Engine, ulong, bool>? ParallelDemandZeroFault { get; set; }
    internal Action<ulong>? ParallelFileBackingRetained { get; set; }

    // VMA and rmap writers remain quiescent through the whole round. In a
    // shared MM the gate serializes managed binding publication and native
    // staging with other workers targeting the same page.
    internal bool TryInstallParallelResidentFilePage(ulong address, Engine engine, bool execute, bool shared)
    {
        if (!shared) return InstallParallelResidentFilePage(address, engine, execute, shared: false);
        lock (ParallelFaultGate)
            return engine.CanReuseParallelFaultPageForCallback(address) ||
                   InstallParallelResidentFilePage(address, engine, execute, shared: true);
    }

    private bool InstallParallelResidentFilePage(ulong address, Engine engine, bool execute, bool shared)
    {
        const MapFlags unsupported = MapFlags.Shared | MapFlags.Anonymous | MapFlags.GrowDown | MapFlags.Locked;
        const Protection rx = Protection.Read | Protection.Exec;
        var page = address & LinuxConstants.PageMask64;
        var vma = FindVmAreaWithoutCaching(page);
        if (vma is not { IsFileBacked: true, BackingInode: LayerInode layer, VmMapping: { } mapping } ||
            layer.GetType() != typeof(LayerInode) || layer.Type != InodeType.File ||
            !ReferenceEquals(layer.Mapping, mapping) || !HasStableLayerFileBacking(vma, layer) ||
            (vma.Flags & (unsupported | MapFlags.Private)) != MapFlags.Private || vma.LockOnFault ||
            vma.Perms is not (Protection.Read or rx) || (execute && vma.Perms != rx) ||
            _pendingMetadataOnlyNativeRemaps.Count != 0 || _tbWpPages.Contains(page) ||
            PageMapping.TryGetBinding(page, out _) || vma.TryGetSyntheticZeroPageSlice(page, out _, out _))
            return false;

        var index = GetVmaPageIndex(vma, page);
        var relative = vma.GetRelativeOffsetForPageIndex(index);
        if (vma.GetRemainingBackingBytes(relative) < LinuxConstants.PageSize ||
            vma.GetAbsoluteFileOffsetForPageIndex(index) != (long)index * LinuxConstants.PageSize ||
            vma.VmAnonVma?.PeekVmPage(index) != null ||
            !mapping.Pages.TryRetainImmutableFilePageForMapping(index, out var resident))
            return false;

        var added = false;
        var installed = false;
        try
        {
            ParallelFileBackingRetained?.Invoke(page);
            PageMapping.EnsureCapacityForFreshBinding(page);
            var binding = MappedPageBinding.FromAddressSpacePage(mapping, index, resident);
            added = PageMapping.TryAddBindingWithMappingReference(page, binding);
            if (!added) return false;

            installed = engine.InstallParallelResidentFileFaultPage(page, resident.Ptr, vma.Perms, shared);
        }
        finally
        {
            if (!installed)
            {
                if (added)
                    PageMapping.Release(page, preserveOwnerBinding: true);
                else
                {
                    resident.HostPage.ReleaseMappingReference();
                    MemoryContext.HostPages.TryRemoveIfUnused(resident.HostPage);
                }
            }
        }

        if (installed) MemoryContext.RecordParallelFileFault(execute, shared);
        return installed;
    }

    private static bool HasStableLayerFileBacking(VmArea vma, LayerInode layer)
    {
        if (ReferenceEquals(vma.LogicalInode, layer)) return true;

        return vma.LogicalInode is OverlayInode { UpperDentry: null } overlay &&
               overlay.GetType() == typeof(OverlayInode) && ReferenceEquals(overlay.LowerInode, layer) &&
               ReferenceEquals(overlay.ResolveMmapSource(vma.File), layer);
    }

    // No prior translation exists. Shared-MM workers can provision separate
    // pages concurrently, then serialize managed publication in this MM.
    internal bool TryInstallParallelDemandZeroPage(ulong address, Engine engine, bool shared)
    {
        var page = address & LinuxConstants.PageMask64;
        var vma = FindVmAreaWithoutCaching(page);
        if (vma == null) return false;
        if (shared)
        {
            lock (ParallelFaultGate)
                if (!CanInstallLivePage(vma, page, engine, shared, out _))
                    return engine.CanReuseParallelFaultPage(page, write: true);
        }
        else if (!CanInstallLivePage(vma, page, engine, shared, out _)) return false;

        var pool = MemoryContext.BackingPagePool;
        if (!pool.TryReserveDemandZeroPage(out var handle))
            return shared && engine.CanReuseParallelFaultPage(page, write: true);

        bool installed;
        try
        {
            ParallelDemandZeroFault?.Invoke(engine, page, false);
            TryPopulateAnonymousAddressSpacePage(handle.Pointer);
            if (shared)
            {
                lock (ParallelFaultGate)
                {
                    if (engine.CanReuseParallelFaultPage(page, write: true)) return true;
                    if (!CanInstallLivePage(vma, page, engine, shared, out var index)) return false;
                    installed = PublishLivePage(vma, page, index, engine, shared, ref handle);
                }
            }
            else
            {
                installed = PublishLivePage(vma, page, GetVmaPageIndex(vma, page), engine, shared, ref handle);
            }
        }
        finally
        {
            BackingPageHandle.Release(ref handle);
        }

        if (!installed) return false;
        Interlocked.Increment(ref _cowAllocFirstCount);
        pool.RecordParallelDemandZeroFault(shared);
        ParallelDemandZeroFault?.Invoke(engine, page, true);
        return true;
    }

    private bool CanInstallLivePage(VmArea vma, ulong page, Engine engine, bool shared, out uint index) =>
        CanPrepareDemandZeroPage(vma, page, out index, allowZeroBinding: false) &&
        vma.Perms == (Protection.Read | Protection.Write) &&
        _pendingMetadataOnlyNativeRemaps.Count == 0 && !_tbWpPages.Contains(page) &&
        (vma.VmAnonVma is not { } anon || anon.HasExclusiveFaultAttachment(this, vma)) &&
        engine.CanInstallParallelFaultPage(page, shared);

    private bool PublishLivePage(VmArea vma, ulong page, uint index, Engine engine, bool shared,
        ref BackingPageHandle handle)
    {
        var backing = handle.Pointer;
        var anon = vma.VmAnonVma;
        var createdAnon = false;
        var installed = false;
        try
        {
            // Publish the managed resident and mapping references before the
            // native translation. Reserve dictionary capacity before handing
            // the backing to its owner so an allocation failure can unwind.
            PageMapping.EnsureCapacityForFreshBinding(page);
            if (anon == null)
            {
                anon = new AnonVma(MemoryContext);
                var (first, end) = GetVmAreaPageRange(vma);
                anon.AddRmapAttachment(this, vma, first, end);
                vma.VmAnonVma = anon;
                createdAnon = true;
            }
            anon.Pages.EnsureCapacityForFreshPage();
            anon.SetPage(index, ref handle);
            anon.MarkDirty(index);
            var record = anon.PeekVmPage(index) ?? throw new InvalidOperationException("Anonymous page install failed.");
            var binding = MappedPageBinding.FromAnonVmaPage(anon, index, record);
            if (!PageMapping.AddBinding(page, binding, out var added, allowPromotion: false) || !added) return false;
            installed = engine.InstallParallelFaultPage(page, backing, (byte)vma.Perms, shared);
            return installed;
        }
        finally
        {
            if (!installed)
            {
                if (PageMapping.TryGet(page, out var pointer) && pointer == backing)
                    PageMapping.Release(page, preserveOwnerBinding: true);
                if (anon?.PeekVmPage(index) is { } record && record.Ptr == backing)
                    anon.RemovePageIfMatches(index, record.HostPage);
                if (createdAnon)
                {
                    vma.VmAnonVma = null;
                    anon!.Release();
                }
            }
        }
    }

    // The fallback reserves unpublished backing while the owner is still busy.
    internal PreparedDemandZeroPage? TryPrepareDemandZeroPage(ulong address)
    {
        var page = address & LinuxConstants.PageMask64;
        var pool = MemoryContext.BackingPagePool;
        PreparedDemandZeroPage reservation;
        lock (ParallelFaultGate)
        {
            var vma = FindVmAreaWithoutCaching(page);
            if (vma == null || !CanPrepareDemandZeroPage(vma, page, out var index)) return null;
            var pending = LazyInitializer.EnsureInitialized(ref _preparedDemandZeroPages);
            reservation = new PreparedDemandZeroPage(pending, pool, vma, vma.VmAnonVma, page, index);
#if FIBER_NATIVE_KERNEL
            reservation.Generation = MappingGeneration;
#endif
            if (!pending.TryAdd(page, reservation)) return null;
        }
        BackingPageHandle handle = default;
        try
        {
            if (!pool.TryReserveDemandZeroPage(out handle))
            {
                reservation.Discard();
                return null;
            }

            DemandZeroPageReserved?.Invoke(page, handle.Pointer);
            TryPopulateAnonymousAddressSpacePage(handle.Pointer);
            reservation.Publish(ref handle);
            return reservation;
        }
        catch
        {
            reservation.Discard();
            throw;
        }
        finally
        {
            BackingPageHandle.Release(ref handle);
        }
    }

    private bool CanPrepareDemandZeroPage(VmArea vma, ulong page, out uint index, bool allowZeroBinding = true)
    {
        index = 0;
        const MapFlags backingFlags = MapFlags.Private | MapFlags.Shared | MapFlags.Anonymous;
        if ((vma.Flags & backingFlags) != (MapFlags.Private | MapFlags.Anonymous) ||
            (vma.Flags & (MapFlags.GrowDown | MapFlags.Locked)) != 0 || vma.LockOnFault ||
            (vma.Perms & (Protection.Write | Protection.Exec)) != Protection.Write || vma.IsFileBacked ||
            vma.HasSyntheticZeroRange || !MemoryContext.IsPublishedZeroAddressSpace(vma.VmMapping) ||
            page < vma.Start || page >= vma.End || vma.VmAnonVma?.Parent != null)
            return false;

        index = GetVmaPageIndex(vma, page);
        if (vma.VmAnonVma?.PeekVmPage(index) != null) return false;
        return !PageMapping.TryGetBinding(page, out var binding) ||
               allowZeroBinding && binding?.HostPage.Kind == HostPageKind.Zero;
    }

    private bool TryTakePreparedDemandZeroPage(VmArea vma, ulong page, uint index, out BackingPageHandle handle)
    {
        handle = default;
        var pending = _preparedDemandZeroPages;
        if (pending == null || !pending.TryGetValue(page, out var reservation)) return false;

        // A protection edit can restore the original flags on the very
        // same VmArea. Never publish a reservation from before that edit.
        if (
#if FIBER_NATIVE_KERNEL
            reservation.Generation == MappingGeneration &&
#endif
            ReferenceEquals(reservation.Area, vma) &&
            (reservation.Anon == null || ReferenceEquals(reservation.Anon, vma.VmAnonVma)) &&
            reservation.Index == index && CanPrepareDemandZeroPage(vma, page, out _) &&
            reservation.TryTake(out handle))
            return true;

        reservation.Discard();
        return false;
    }

    private FaultResult InstallDemandZeroPage(VmArea vma, ulong page, uint index, ref BackingPageHandle handle,
        Engine engine)
    {
        var committed = false;
        try
        {
            Interlocked.Increment(ref _cowAllocFirstCount);
            var anon = EnsurePrivateObject(vma);
            var result = InstallPrivatePageAndMap(anon, page, index, ref handle, (byte)vma.Perms, engine, true);
            committed = result == FaultResult.Handled;
            return result;
        }
        finally
        {
            MemoryContext.BackingPagePool.RecordDemandZeroCommit(committed);
            BackingPageHandle.Release(ref handle);
        }
    }

    internal sealed class PreparedDemandZeroPage(ConcurrentDictionary<ulong, PreparedDemandZeroPage> pending,
        BackingPagePool pool, VmArea area, AnonVma? anon, ulong page, uint index)
    {
        private readonly Lock _gate = new();
        private BackingPageHandle _handle;
#if FIBER_NATIVE_KERNEL
        internal ulong Generation { get; set; }
#endif
        internal VmArea Area { get; } = area;
        internal AnonVma? Anon { get; } = anon;
        internal uint Index { get; } = index;

        internal void Publish(ref BackingPageHandle handle)
        {
            lock (_gate)
            {
                pool.TrackReadyDemandZeroPage(this);
                _handle = handle;
                handle = default;
            }
        }

        internal bool TryTake(out BackingPageHandle handle)
        {
            lock (_gate)
            {
                handle = default;
                if (!_handle.IsValid || !Remove()) return false;
                handle = _handle;
                _handle = default;
                return true;
            }
        }

        internal void Discard()
        {
            BackingPageHandle handle;
            lock (_gate)
            {
                if (!Remove()) return;
                handle = _handle;
                _handle = default;
            }
            if (handle.IsValid) pool.RecordDemandZeroCommit(false);
            BackingPageHandle.Release(ref handle);
        }

        private bool Remove()
        {
            if (!pending.TryRemove(new KeyValuePair<ulong, PreparedDemandZeroPage>(page, this))) return false;
            pool.UntrackReadyDemandZeroPage(this);
            return true;
        }
    }
}
#endif
