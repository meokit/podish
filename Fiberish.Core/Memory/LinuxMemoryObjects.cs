using System.Buffers;
using Fiberish.Native;
using Fiberish.VFS;

namespace Fiberish.Memory;

public enum AddressSpaceKind
{
    File,
    Shmem,
    Zero
}

public sealed class AddressSpace
{
    private readonly OwnerRmapTracker _ownerRmap = new();
    private readonly HostPageKind _pageKind;
    private readonly List<RmapAttachment> _rmapAttachments = [];
#if FIBER_NATIVE_KERNEL
    private readonly NativeMemoryObject _rmapAttachmentIndexByVma = new();
#else
    private readonly Dictionary<VmArea, int> _rmapAttachmentIndexByVma = new(ReferenceEqualityComparer.Instance);
#endif
    private readonly Lock _rmapLock = new();
#if !FIBER_NATIVE_KERNEL
    private int _refCount = 1;
#endif
    private Action<int>? _trackedPageCountDelta;

    public AddressSpace(MemoryRuntimeContext memoryContext, AddressSpaceKind kind)
    {
        MemoryContext = memoryContext;
        Kind = kind;
        _pageKind = kind switch
        {
            AddressSpaceKind.Zero => HostPageKind.Zero,
            _ => HostPageKind.PageCache
        };
        Pages = new OwnerPageSlots(memoryContext, CreateOwnerBinding, OnPageBindingChanged, OnPageCountChanged);
    }

    public AddressSpaceKind Kind { get; }
    internal MemoryRuntimeContext MemoryContext { get; }

    internal OwnerPageSlots Pages { get; }
    public bool IsRecoverableWithoutSwap => Kind == AddressSpaceKind.File;
    internal bool IsZeroBacking => Kind == AddressSpaceKind.Zero;
    public int PageCount => Pages.PageCount;

    private void OnPageCountChanged(int delta)
    {
        _trackedPageCountDelta?.Invoke(delta);
    }

    internal void SetTrackedPageCountDeltaCallback(Action<int>? callback)
    {
        _trackedPageCountDelta = callback;
    }

    public void AddRef()
    {
#if FIBER_NATIVE_KERNEL
        _rmapAttachmentIndexByVma.AddRef();
#else
        Interlocked.Increment(ref _refCount);
#endif
    }

    public void Release()
    {
#if FIBER_NATIVE_KERNEL
        if (!_rmapAttachmentIndexByVma.ReleaseRef()) return;
#else
        if (Interlocked.Decrement(ref _refCount) > 0) return;
#endif
        Pages.ReleaseAll();
        ClearRmapAttachments();
    }

    public IntPtr GetPage(uint pageIndex)
    {
        return Pages.GetPage(pageIndex);
    }

    public IntPtr PeekPage(uint pageIndex)
    {
        return Pages.PeekPage(pageIndex);
    }

    internal int CountLeadingAbsentPages(uint startPageIndex, uint endPageIndexInclusive)
    {
        return Pages.CountLeadingAbsentPages(startPageIndex, endPageIndexInclusive);
    }

    internal ResidentPageRecord? PeekVmPage(uint pageIndex)
    {
        return Pages.PeekVmPage(pageIndex);
    }

    internal IntPtr InstallHostPageIfAbsent(uint pageIndex, IntPtr ptr, ref BackingPageHandle backingHandle,
        HostPageKind hostPageKind, MappingBackedInode releaseOwner, InodePageRecord releaseRecord, out bool inserted)
    {
        return Pages.InstallHostPageIfAbsent(pageIndex, ptr, ref backingHandle, hostPageKind, releaseOwner,
            releaseRecord, out inserted);
    }

    internal void InstallHostPageRecordsIfAbsentBatch(ReadOnlySpan<InodePageRecord?> records,
        HostPageKind hostPageKind, MappingBackedInode releaseOwner, Span<IntPtr> finalPointers, Span<bool> inserted)
    {
        Pages.InstallHostPageRecordsIfAbsentBatch(records, hostPageKind, releaseOwner, finalPointers, inserted);
    }

    public IntPtr GetOrCreatePage(uint pageIndex, Func<IntPtr, bool>? onFirstCreate, out bool isNew)
    {
        return Pages.GetOrCreatePage(pageIndex, onFirstCreate, out isNew, false, AllocationClass.PageCache,
            _pageKind);
    }

    public IntPtr GetOrCreatePage(uint pageIndex, Func<IntPtr, bool>? onFirstCreate, out bool isNew,
        bool strictQuota, AllocationClass allocationClass,
        AllocationSource allocationSource = AllocationSource.Unknown)
    {
        return Pages.GetOrCreatePage(pageIndex, onFirstCreate, out isNew, strictQuota, allocationClass,
            _pageKind, allocationSource);
    }

    public void MarkDirty(uint pageIndex)
    {
        Pages.MarkDirty(pageIndex);
    }

    public void MarkDirtyRange(uint startPageIndex, uint endPageIndexInclusive)
    {
        Pages.MarkDirtyRange(startPageIndex, endPageIndexInclusive);
    }

    public bool IsDirty(uint pageIndex)
    {
        return Pages.IsDirty(pageIndex);
    }

    public void ClearDirty(uint pageIndex)
    {
        Pages.ClearDirty(pageIndex);
    }

    public void TruncateToSize(long size)
    {
        Pages.TruncateToSize(size);
    }

    public IReadOnlyList<VmPageState> SnapshotPageStates()
    {
        return Pages.SnapshotPageStates();
    }

    internal List<uint> GetDirtyPageIndicesInRangeOrdered(long startPageIndexInclusive, long endPageIndexInclusive)
    {
        return Pages.GetDirtyPageIndicesInRangeOrdered(startPageIndexInclusive, endPageIndexInclusive);
    }

    internal void GetPageStats(out int totalPages, out int dirtyPages)
    {
        Pages.GetPageStats(out totalPages, out dirtyPages);
    }

    public bool TryEvictCleanPage(uint pageIndex)
    {
        return Pages.TryEvictCleanPage(pageIndex);
    }

    internal int RemovePagesInRange(uint startPageIndex, uint endPageIndex,
        Func<ResidentPageRecord, bool>? predicate = null)
    {
        return Pages.RemovePagesInRange(startPageIndex, endPageIndex, predicate);
    }

    internal void AddRmapAttachment(VMAManager mm, VmArea vma, uint startPageIndex, uint endPageIndexExclusive,
        TbCohWorkSet? tbCohWorkSet = null)
    {
#if FIBER_NATIVE_KERNEL
        if (!NativeMemoryObject.RmapPolicy(0, startPageIndex, endPageIndexExclusive)) return;
#else
        if (startPageIndex >= endPageIndexExclusive)
            return;
#endif

        var attachment = new RmapAttachment
        {
            Mm = mm,
            Vma = vma,
            StartPageIndex = startPageIndex,
            EndPageIndexExclusive = endPageIndexExclusive
        };

        lock (_rmapLock)
        {
#if FIBER_NATIVE_KERNEL
            if (_rmapAttachmentIndexByVma.Attach(vma, _rmapAttachments.Count, attachment.StartPageIndex, attachment.EndPageIndexExclusive, out var existingIndex))
#else
            if (_rmapAttachmentIndexByVma.TryGetValue(vma, out var existingIndex))
#endif
            {
                SyncResidentPagesForAttachmentLocked(_rmapAttachments[existingIndex], false, tbCohWorkSet);
                _rmapAttachments[existingIndex] = attachment;
#if FIBER_NATIVE_KERNEL
                _rmapAttachmentIndexByVma.UpdateRange(vma, attachment.StartPageIndex, attachment.EndPageIndexExclusive);
#endif
            }
            else
            {
#if !FIBER_NATIVE_KERNEL
                _rmapAttachmentIndexByVma[vma] = _rmapAttachments.Count;
#endif
                _rmapAttachments.Add(attachment);
            }
            SyncResidentPagesForAttachmentLocked(attachment, true, tbCohWorkSet);
        }
    }

    internal void RemoveRmapAttachments(VmArea vma, TbCohWorkSet? tbCohWorkSet = null)
    {
        lock (_rmapLock)
        {
#if FIBER_NATIVE_KERNEL
            if (_rmapAttachments.Count == 0 || !_rmapAttachmentIndexByVma.TryGetValue(vma, out var index))
                return;
#else
            if (!_rmapAttachmentIndexByVma.Remove(vma, out var index))
                return;
#endif

            var attachment = _rmapAttachments[index];
            SyncResidentPagesForAttachmentLocked(attachment, false, tbCohWorkSet);
            var lastIndex = _rmapAttachments.Count - 1;
#if FIBER_NATIVE_KERNEL
            if (!_rmapAttachmentIndexByVma.Detach(vma, _rmapAttachments[lastIndex].Vma, out var detachedIndex) || detachedIndex != index)
                throw new InvalidOperationException("Attachment index changed during detach.");
#endif
            if (index != lastIndex)
            {
                var swapped = _rmapAttachments[lastIndex];
                _rmapAttachments[index] = swapped;
#if FIBER_NATIVE_KERNEL
                _rmapAttachmentIndexByVma.Move(swapped.Vma, index);
#else
                _rmapAttachmentIndexByVma[swapped.Vma] = index;
#endif
            }
            _rmapAttachments.RemoveAt(lastIndex);
        }
    }

    internal void ResetRmapAttachmentsForSplit(VMAManager mm, VmArea retainedVma, VmArea? extraVma0 = null,
        VmArea? extraVma1 = null)
    {
        lock (_rmapLock)
        {
            RemoveAttachmentLocked(retainedVma);
            RemoveAttachmentLocked(extraVma0);
            RemoveAttachmentLocked(extraVma1);
            AddAttachmentLocked(mm, retainedVma);
            AddAttachmentLocked(mm, extraVma0);
            AddAttachmentLocked(mm, extraVma1);
        }
    }

    private void RemoveAttachmentLocked(VmArea? vma)
    {
#if FIBER_NATIVE_KERNEL
        if (vma == null || _rmapAttachments.Count == 0 ||
            !_rmapAttachmentIndexByVma.Detach(vma, _rmapAttachments[^1].Vma, out var index))
            return;
#else
        if (vma == null || !_rmapAttachmentIndexByVma.Remove(vma, out var index))
            return;
#endif

        var lastIndex = _rmapAttachments.Count - 1;
        if (index != lastIndex)
        {
            var swapped = _rmapAttachments[lastIndex];
            _rmapAttachments[index] = swapped;
#if FIBER_NATIVE_KERNEL
            _rmapAttachmentIndexByVma.Move(swapped.Vma, index);
#else
            _rmapAttachmentIndexByVma[swapped.Vma] = index;
#endif
        }
        _rmapAttachments.RemoveAt(lastIndex);
    }

    private void AddAttachmentLocked(VMAManager mm, VmArea? vma)
    {
        if (vma == null || vma.Length == 0 || !ReferenceEquals(vma.VmMapping, this))
            return;

        var startPageIndex = vma.GetPageIndex(vma.Start);
        var attachment = new RmapAttachment
        {
            Mm = mm,
            Vma = vma,
            StartPageIndex = startPageIndex,
#if FIBER_NATIVE_KERNEL
            EndPageIndexExclusive = NativeMemoryObject.RangeEnd(startPageIndex, vma.Length)
#else
            EndPageIndexExclusive = checked(startPageIndex + (uint)(vma.Length / LinuxConstants.PageSize))
#endif
        };
#if FIBER_NATIVE_KERNEL
        if (_rmapAttachmentIndexByVma.Attach(vma, _rmapAttachments.Count, attachment.StartPageIndex, attachment.EndPageIndexExclusive, out var existingIndex))
#else
        if (_rmapAttachmentIndexByVma.TryGetValue(vma, out var existingIndex))
#endif
        {
            _rmapAttachments[existingIndex] = attachment;
#if FIBER_NATIVE_KERNEL
            _rmapAttachmentIndexByVma.UpdateRange(vma, attachment.StartPageIndex, attachment.EndPageIndexExclusive);
#endif
            return;
        }

#if !FIBER_NATIVE_KERNEL
        _rmapAttachmentIndexByVma[vma] = _rmapAttachments.Count;
#endif
        _rmapAttachments.Add(attachment);
    }

    internal void AddOrUpdateOwnerRmap(uint pageIndex, IntPtr hostPagePtr, HostPageRmapRef entry,
        out HostPageRmapRef previous, out bool existed)
    {
        lock (_rmapLock)
        {
            _ownerRmap.AddOrUpdate(pageIndex, hostPagePtr, entry, out previous, out existed);
        }
    }

    internal bool RemoveOwnerRmap(uint pageIndex, IntPtr hostPagePtr, HostPageRmapKey key, out HostPageRmapRef removed)
    {
        lock (_rmapLock)
        {
            return _ownerRmap.TryRemove(pageIndex, hostPagePtr, key, out removed);
        }
    }

    internal bool ContainsOwnerRmap(uint pageIndex, IntPtr hostPagePtr, HostPageRmapKey key)
    {
        lock (_rmapLock)
        {
            return _ownerRmap.Contains(pageIndex, hostPagePtr, key);
        }
    }

    internal bool RebindOwnerRmap(uint pageIndex, IntPtr hostPagePtr, HostPageRmapKey oldKey,
        HostPageRmapRef newEntry, out HostPageRmapRef previous)
    {
        lock (_rmapLock)
        {
            return _ownerRmap.TryRebind(pageIndex, hostPagePtr, oldKey, newEntry, out previous);
        }
    }

    internal void CollectOwnerRmapHits(uint pageIndex, IntPtr hostPagePtr, HostPageRef hostPageRef,
        List<RmapHit> output)
    {
        lock (_rmapLock)
        {
            _ownerRmap.CollectHits(pageIndex, hostPagePtr, hostPageRef, output);
        }
    }

    internal bool VisitOwnerRmapRefs<TState>(uint pageIndex, IntPtr hostPagePtr, HostPageRef hostPageRef,
        ref TState state,
        HostPageRmapVisitor<TState> visitor)
    {
        lock (_rmapLock)
        {
            return _ownerRmap.Visit(pageIndex, hostPagePtr, hostPageRef, ref state, visitor);
        }
    }

    private HostPageOwnerBinding CreateOwnerBinding(uint pageIndex)
    {
        return new HostPageOwnerBinding
        {
            OwnerKind = HostPageOwnerKind.AddressSpace,
            Mapping = this,
            PageIndex = pageIndex
        };
    }

    private void OnPageBindingChanged(uint pageIndex, IntPtr oldHostPagePtr, IntPtr newHostPagePtr)
    {
        lock (_rmapLock)
        {
#if FIBER_NATIVE_KERNEL
            var capacity = _rmapAttachments.Count;
            var rented = capacity > 64 ? ArrayPool<nuint>.Shared.Rent(capacity) : null;
            try
            {
                Span<nuint> slots = rented != null ? rented.AsSpan(0, capacity) : stackalloc nuint[capacity];
                var count = _rmapAttachmentIndexByVma.Select(pageIndex, slots);
                for (var i = 0; i < count; i++)
                {
                    var attachment = _rmapAttachments[checked((int)slots[i])];
#else
            foreach (var attachment in _rmapAttachments)
            {
                if (pageIndex < attachment.StartPageIndex || pageIndex >= attachment.EndPageIndexExclusive)
                    continue;
#endif

                if (oldHostPagePtr != IntPtr.Zero)
                    RemoveDirectRefLocked(attachment, pageIndex, oldHostPagePtr);
                if (newHostPagePtr != IntPtr.Zero)
                    AddDirectRefLocked(attachment, pageIndex, newHostPagePtr);
            }
#if FIBER_NATIVE_KERNEL
            }
            finally
            {
                if (rented != null) ArrayPool<nuint>.Shared.Return(rented);
            }
#endif
        }
    }

    private void SyncResidentPagesForAttachmentLocked(RmapAttachment attachment, bool add, TbCohWorkSet? tbCohWorkSet)
    {
        Pages.VisitResidentPagesInRange(attachment.StartPageIndex, attachment.EndPageIndexExclusive,
            (pageIndex, page) =>
            {
                if (add)
                    AddDirectRefLocked(attachment, pageIndex, page.Ptr, tbCohWorkSet);
                else
                    RemoveDirectRefLocked(attachment, pageIndex, page.Ptr, tbCohWorkSet);
            });
    }

    private void AddDirectRefLocked(RmapAttachment attachment, uint pageIndex, IntPtr hostPagePtr,
        TbCohWorkSet? tbCohWorkSet = null)
    {
#if FIBER_NATIVE_KERNEL
        var sameOwner = ReferenceEquals(attachment.Vma.VmMapping, this);
        var privateMap = (attachment.Vma.Flags & MapFlags.Private) != 0;
        var shadowed = sameOwner && privateMap && (attachment.Vma.VmAnonVma?.PeekPage(pageIndex) ?? IntPtr.Zero) != IntPtr.Zero;
        if (!NativeMemoryObject.RmapPolicy(2, sameOwner: sameOwner, privateMap: privateMap, shadowed: shadowed)) return;
#else
        if (!ReferenceEquals(attachment.Vma.VmMapping, this))
            return;
        if ((attachment.Vma.Flags & MapFlags.Private) != 0 &&
            (attachment.Vma.VmAnonVma?.PeekPage(pageIndex) ?? IntPtr.Zero) != IntPtr.Zero)
            return;
#endif

        var changed = MemoryContext.HostPages.AddOrUpdateRmapRef(hostPagePtr, _pageKind, attachment.Mm, attachment.Vma,
            HostPageOwnerKind.AddressSpace, pageIndex, attachment.Vma.GetGuestPageStart(pageIndex));
        tbCohWorkSet?.AddIfChanged(hostPagePtr, changed);
    }

    private void RemoveDirectRefLocked(RmapAttachment attachment, uint pageIndex, IntPtr hostPagePtr,
        TbCohWorkSet? tbCohWorkSet = null)
    {
        var changed = MemoryContext.HostPages.RemoveRmapRef(hostPagePtr, attachment.Mm, attachment.Vma,
            HostPageOwnerKind.AddressSpace, pageIndex);
        tbCohWorkSet?.AddIfChanged(hostPagePtr, changed);
    }

    private void ClearRmapAttachments()
    {
        lock (_rmapLock)
        {
            _rmapAttachments.Clear();
            _rmapAttachmentIndexByVma.Clear();
        }
    }
}

public sealed class AnonVma
{
    private readonly MemoryRuntimeContext _memoryContext;
    private readonly OwnerRmapTracker _ownerRmap = new();
    private readonly List<RmapAttachment> _rmapAttachments = [];
#if FIBER_NATIVE_KERNEL
    private readonly NativeMemoryObject _rmapAttachmentIndexByVma;
#else
    private readonly Dictionary<VmArea, int> _rmapAttachmentIndexByVma = new(ReferenceEqualityComparer.Instance);
#endif
    private readonly Lock _rmapLock = new();
#if !FIBER_NATIVE_KERNEL
    private int _refCount = 1;
#endif

    public AnonVma(MemoryRuntimeContext memoryContext, AnonVma? parent = null, int initialPageCapacity = 0)
    {
        _memoryContext = memoryContext;
#if FIBER_NATIVE_KERNEL
        _rmapAttachmentIndexByVma = new NativeMemoryObject(parent?._rmapAttachmentIndexByVma);
#endif
        Parent = parent;
        Root = parent?.Root ?? this;
        ForkOrigin = this;
        Pages = new OwnerPageSlots(memoryContext, CreateOwnerBinding, OnPageBindingChanged,
            initialCapacity: initialPageCapacity);
    }

    internal AnonVma? Parent { get; }
    internal AnonVma Root { get; }
    internal AnonVma ForkOrigin { get; private init; }
    internal OwnerPageSlots Pages { get; }
    public int PageCount => Pages.PageCount;

    public void AddRef()
    {
#if FIBER_NATIVE_KERNEL
        _rmapAttachmentIndexByVma.AddRef();
#else
        Interlocked.Increment(ref _refCount);
#endif
    }

    public void Release()
    {
#if FIBER_NATIVE_KERNEL
        if (!_rmapAttachmentIndexByVma.ReleaseRef()) return;
#else
        if (Interlocked.Decrement(ref _refCount) > 0) return;
#endif
        Pages.ReleaseAll();
        ClearRmapAttachments();
    }

    public AnonVma CloneForFork()
    {
        // Split ranges keep the same remap origin while cloning their page ownership independently.
        var clone = new AnonVma(_memoryContext, this, Pages.PageCount) { ForkOrigin = this.ForkOrigin };
#if FIBER_NATIVE_KERNEL
        clone._rmapAttachmentIndexByVma.InheritForkOrigin(_rmapAttachmentIndexByVma);
#endif
        Pages.CloneInto(clone.Pages, HostPageKind.Anon);
        return clone;
    }

    public IntPtr GetPage(uint pageIndex)
    {
        return Pages.GetPage(pageIndex);
    }

    public IntPtr PeekPage(uint pageIndex)
    {
        return Pages.PeekPage(pageIndex);
    }

    internal int CountLeadingAbsentPages(uint startPageIndex, uint endPageIndexInclusive)
    {
        return Pages.CountLeadingAbsentPages(startPageIndex, endPageIndexInclusive);
    }

    internal ResidentPageRecord? PeekVmPage(uint pageIndex)
    {
        return Pages.PeekVmPage(pageIndex);
    }

#if FIBER_AARCH64_SMP
    internal bool HasExclusiveFaultAttachment(VMAManager mm, VmArea vma)
    {
        lock (_rmapLock)
#if FIBER_NATIVE_KERNEL
            return _rmapAttachmentIndexByVma.Exclusive(vma) && ReferenceEquals(_rmapAttachments[0].Mm, mm);
#else
            return _rmapAttachments.Count == 1 && ReferenceEquals(_rmapAttachments[0].Mm, mm) &&
                   ReferenceEquals(_rmapAttachments[0].Vma, vma);
#endif
    }
#endif

    public void SetPage(uint pageIndex, IntPtr ptr)
    {
        Pages.ReplacePage(pageIndex, ptr, HostPageKind.Anon);
    }

    public void SetPage(uint pageIndex, ref BackingPageHandle backingHandle)
    {
        Pages.ReplacePage(pageIndex, ref backingHandle, HostPageKind.Anon);
    }

    public void MarkDirty(uint pageIndex)
    {
        Pages.MarkDirty(pageIndex);
    }

    public void MarkDirtyRange(uint startPageIndex, uint endPageIndexInclusive)
    {
        Pages.MarkDirtyRange(startPageIndex, endPageIndexInclusive);
    }

    public IReadOnlyList<VmPageState> SnapshotPageStates()
    {
        return Pages.SnapshotPageStates();
    }

    public long CountPagesInRange(uint startPageIndex, uint endPageIndex)
    {
        return Pages.CountPagesInRange(startPageIndex, endPageIndex);
    }

    internal int RemovePagesInRange(uint startPageIndex, uint endPageIndex,
        Func<ResidentPageRecord, bool>? predicate = null)
    {
        return Pages.RemovePagesInRange(startPageIndex, endPageIndex, predicate);
    }

    internal bool RemovePageIfMatches(uint pageIndex, HostPageRef expectedBacking)
    {
        return Pages.RemovePageIfMatches(pageIndex, expectedBacking);
    }

    public bool TryMovePage(uint sourcePageIndex, AnonVma targetAnonVma, uint targetPageIndex)
    {
        return Pages.TryMovePage(sourcePageIndex, targetAnonVma.Pages, targetPageIndex, HostPageKind.Anon);
    }

    public void TruncateToSize(long size)
    {
        Pages.TruncateToSize(size);
    }

    internal void TruncateFilePrivatePagesToSize(long size)
    {
        Pages.TruncateToSize(size);
    }

    internal void AddRmapAttachment(VMAManager mm, VmArea vma, uint startPageIndex, uint endPageIndexExclusive,
        TbCohWorkSet? tbCohWorkSet = null)
    {
#if FIBER_NATIVE_KERNEL
        if (!NativeMemoryObject.RmapPolicy(0, startPageIndex, endPageIndexExclusive)) return;
#else
        if (startPageIndex >= endPageIndexExclusive)
            return;
#endif

        var attachment = new RmapAttachment
        {
            Mm = mm,
            Vma = vma,
            StartPageIndex = startPageIndex,
            EndPageIndexExclusive = endPageIndexExclusive
        };

        lock (_rmapLock)
        {
#if FIBER_NATIVE_KERNEL
            if (_rmapAttachmentIndexByVma.Attach(vma, _rmapAttachments.Count, attachment.StartPageIndex, attachment.EndPageIndexExclusive, out var existingIndex))
#else
            if (_rmapAttachmentIndexByVma.TryGetValue(vma, out var existingIndex))
#endif
            {
                SyncResidentPagesForAttachmentLocked(_rmapAttachments[existingIndex], false, tbCohWorkSet);
                _rmapAttachments[existingIndex] = attachment;
#if FIBER_NATIVE_KERNEL
                _rmapAttachmentIndexByVma.UpdateRange(vma, attachment.StartPageIndex, attachment.EndPageIndexExclusive);
#endif
            }
            else
            {
#if !FIBER_NATIVE_KERNEL
                _rmapAttachmentIndexByVma[vma] = _rmapAttachments.Count;
#endif
                _rmapAttachments.Add(attachment);
            }
            SyncResidentPagesForAttachmentLocked(attachment, true, tbCohWorkSet);
        }
    }

    internal void RemoveRmapAttachments(VmArea vma, TbCohWorkSet? tbCohWorkSet = null)
    {
        lock (_rmapLock)
        {
#if FIBER_NATIVE_KERNEL
            if (_rmapAttachments.Count == 0 || !_rmapAttachmentIndexByVma.TryGetValue(vma, out var index))
                return;
#else
            if (!_rmapAttachmentIndexByVma.Remove(vma, out var index))
                return;
#endif

            var attachment = _rmapAttachments[index];
            SyncResidentPagesForAttachmentLocked(attachment, false, tbCohWorkSet);
            var lastIndex = _rmapAttachments.Count - 1;
#if FIBER_NATIVE_KERNEL
            if (!_rmapAttachmentIndexByVma.Detach(vma, _rmapAttachments[lastIndex].Vma, out var detachedIndex) || detachedIndex != index)
                throw new InvalidOperationException("Attachment index changed during detach.");
#endif
            if (index != lastIndex)
            {
                var swapped = _rmapAttachments[lastIndex];
                _rmapAttachments[index] = swapped;
#if FIBER_NATIVE_KERNEL
                _rmapAttachmentIndexByVma.Move(swapped.Vma, index);
#else
                _rmapAttachmentIndexByVma[swapped.Vma] = index;
#endif
            }
            _rmapAttachments.RemoveAt(lastIndex);
        }
    }

    internal void ResetRmapAttachmentsForSplit(VMAManager mm, VmArea retainedVma, VmArea? extraVma0 = null,
        VmArea? extraVma1 = null)
    {
        lock (_rmapLock)
        {
            RemoveAttachmentLocked(retainedVma);
            RemoveAttachmentLocked(extraVma0);
            RemoveAttachmentLocked(extraVma1);
            AddAttachmentLocked(mm, retainedVma);
            AddAttachmentLocked(mm, extraVma0);
            AddAttachmentLocked(mm, extraVma1);
        }
    }

    private void RemoveAttachmentLocked(VmArea? vma)
    {
#if FIBER_NATIVE_KERNEL
        if (vma == null || _rmapAttachments.Count == 0 ||
            !_rmapAttachmentIndexByVma.Detach(vma, _rmapAttachments[^1].Vma, out var index))
            return;
#else
        if (vma == null || !_rmapAttachmentIndexByVma.Remove(vma, out var index))
            return;
#endif

        var lastIndex = _rmapAttachments.Count - 1;
        if (index != lastIndex)
        {
            var swapped = _rmapAttachments[lastIndex];
            _rmapAttachments[index] = swapped;
#if FIBER_NATIVE_KERNEL
            _rmapAttachmentIndexByVma.Move(swapped.Vma, index);
#else
            _rmapAttachmentIndexByVma[swapped.Vma] = index;
#endif
        }
        _rmapAttachments.RemoveAt(lastIndex);
    }

    private void AddAttachmentLocked(VMAManager mm, VmArea? vma)
    {
        if (vma == null || vma.Length == 0 || !ReferenceEquals(vma.VmAnonVma, this))
            return;

        var startPageIndex = vma.GetPageIndex(vma.Start);
        var attachment = new RmapAttachment
        {
            Mm = mm,
            Vma = vma,
            StartPageIndex = startPageIndex,
#if FIBER_NATIVE_KERNEL
            EndPageIndexExclusive = NativeMemoryObject.RangeEnd(startPageIndex, vma.Length)
#else
            EndPageIndexExclusive = checked(startPageIndex + (uint)(vma.Length / LinuxConstants.PageSize))
#endif
        };
#if FIBER_NATIVE_KERNEL
        if (_rmapAttachmentIndexByVma.Attach(vma, _rmapAttachments.Count, attachment.StartPageIndex, attachment.EndPageIndexExclusive, out var existingIndex))
#else
        if (_rmapAttachmentIndexByVma.TryGetValue(vma, out var existingIndex))
#endif
        {
            _rmapAttachments[existingIndex] = attachment;
#if FIBER_NATIVE_KERNEL
            _rmapAttachmentIndexByVma.UpdateRange(vma, attachment.StartPageIndex, attachment.EndPageIndexExclusive);
#endif
            return;
        }

#if !FIBER_NATIVE_KERNEL
        _rmapAttachmentIndexByVma[vma] = _rmapAttachments.Count;
#endif
        _rmapAttachments.Add(attachment);
    }

    internal void AddOrUpdateOwnerRmap(uint pageIndex, IntPtr hostPagePtr, HostPageRmapRef entry,
        out HostPageRmapRef previous, out bool existed)
    {
        lock (Root._rmapLock)
        {
            Root._ownerRmap.AddOrUpdate(pageIndex, hostPagePtr, entry, out previous, out existed);
        }
    }

    internal bool RemoveOwnerRmap(uint pageIndex, IntPtr hostPagePtr, HostPageRmapKey key, out HostPageRmapRef removed)
    {
        lock (Root._rmapLock)
        {
            return Root._ownerRmap.TryRemove(pageIndex, hostPagePtr, key, out removed);
        }
    }

    internal bool ContainsOwnerRmap(uint pageIndex, IntPtr hostPagePtr, HostPageRmapKey key)
    {
        lock (Root._rmapLock)
        {
            return Root._ownerRmap.Contains(pageIndex, hostPagePtr, key);
        }
    }

    internal bool RebindOwnerRmap(uint pageIndex, IntPtr hostPagePtr, HostPageRmapKey oldKey,
        HostPageRmapRef newEntry, out HostPageRmapRef previous)
    {
        lock (Root._rmapLock)
        {
            return Root._ownerRmap.TryRebind(pageIndex, hostPagePtr, oldKey, newEntry, out previous);
        }
    }

    internal void CollectOwnerRmapHits(uint pageIndex, IntPtr hostPagePtr, HostPageRef hostPageRef,
        List<RmapHit> output)
    {
        lock (Root._rmapLock)
        {
            Root._ownerRmap.CollectHits(pageIndex, hostPagePtr, hostPageRef, output);
        }
    }

    internal bool VisitOwnerRmapRefs<TState>(uint pageIndex, IntPtr hostPagePtr, HostPageRef hostPageRef,
        ref TState state,
        HostPageRmapVisitor<TState> visitor)
    {
        lock (Root._rmapLock)
        {
            return Root._ownerRmap.Visit(pageIndex, hostPagePtr, hostPageRef, ref state, visitor);
        }
    }

    private HostPageOwnerBinding CreateOwnerBinding(uint pageIndex)
    {
        return new HostPageOwnerBinding
        {
            OwnerKind = HostPageOwnerKind.AnonVma,
            AnonVmaRoot = Root,
            PageIndex = pageIndex
        };
    }

    private void OnPageBindingChanged(uint pageIndex, IntPtr oldHostPagePtr, IntPtr newHostPagePtr)
    {
        lock (_rmapLock)
        {
#if FIBER_NATIVE_KERNEL
            var capacity = _rmapAttachments.Count;
            var rented = capacity > 64 ? ArrayPool<nuint>.Shared.Rent(capacity) : null;
            try
            {
                Span<nuint> slots = rented != null ? rented.AsSpan(0, capacity) : stackalloc nuint[capacity];
                var count = _rmapAttachmentIndexByVma.Select(pageIndex, slots);
                for (var i = 0; i < count; i++)
                {
                    var attachment = _rmapAttachments[checked((int)slots[i])];
#else
            foreach (var attachment in _rmapAttachments)
            {
                if (pageIndex < attachment.StartPageIndex || pageIndex >= attachment.EndPageIndexExclusive)
                    continue;
#endif

                if (oldHostPagePtr != IntPtr.Zero)
                    RemoveDirectRefLocked(attachment, pageIndex, oldHostPagePtr);

                if (newHostPagePtr != IntPtr.Zero)
                {
                    RemoveSharedMappingRefLocked(attachment, pageIndex);
                    AddDirectRefLocked(attachment, pageIndex, newHostPagePtr);
                }
                else
                {
                    RestoreSharedMappingRefLocked(attachment, pageIndex);
                }
            }
#if FIBER_NATIVE_KERNEL
            }
            finally
            {
                if (rented != null) ArrayPool<nuint>.Shared.Return(rented);
            }
#endif
        }
    }

    private void SyncResidentPagesForAttachmentLocked(RmapAttachment attachment, bool add, TbCohWorkSet? tbCohWorkSet)
    {
        Pages.VisitResidentPagesInRange(attachment.StartPageIndex, attachment.EndPageIndexExclusive,
            (pageIndex, page) =>
            {
                if (add)
                    AddDirectRefLocked(attachment, pageIndex, page.Ptr, tbCohWorkSet);
                else
                    RemoveDirectRefLocked(attachment, pageIndex, page.Ptr, tbCohWorkSet);
            });
    }

    private void AddDirectRefLocked(RmapAttachment attachment, uint pageIndex, IntPtr hostPagePtr,
        TbCohWorkSet? tbCohWorkSet = null)
    {
#if FIBER_NATIVE_KERNEL
        var sameOwner = ReferenceEquals(attachment.Vma.VmAnonVma, this);
        var zero = sameOwner && _memoryContext.HostPages.TryLookup(hostPagePtr, out var hostPage) && hostPage.Kind == HostPageKind.Zero;
        if (!NativeMemoryObject.RmapPolicy(3, sameOwner: sameOwner, zero: zero)) return;
#else
        if (!ReferenceEquals(attachment.Vma.VmAnonVma, this))
            return;
        // The shared zero page has no owner root or owner reverse map.
        if (_memoryContext.HostPages.TryLookup(hostPagePtr, out var hostPage) && hostPage.Kind == HostPageKind.Zero)
            return;
#endif

        var changed = _memoryContext.HostPages.AddOrUpdateRmapRef(hostPagePtr, HostPageKind.Anon, attachment.Mm,
            attachment.Vma, HostPageOwnerKind.AnonVma, pageIndex, attachment.Vma.GetGuestPageStart(pageIndex));
        tbCohWorkSet?.AddIfChanged(hostPagePtr, changed);
    }

    private void RemoveDirectRefLocked(RmapAttachment attachment, uint pageIndex, IntPtr hostPagePtr,
        TbCohWorkSet? tbCohWorkSet = null)
    {
        var changed = _memoryContext.HostPages.RemoveRmapRef(hostPagePtr, attachment.Mm, attachment.Vma,
            HostPageOwnerKind.AnonVma, pageIndex);
        tbCohWorkSet?.AddIfChanged(hostPagePtr, changed);
    }

    private void RemoveSharedMappingRefLocked(RmapAttachment attachment, uint pageIndex,
        TbCohWorkSet? tbCohWorkSet = null)
    {
        var sharedHostPagePtr = attachment.Vma.VmMapping?.PeekPage(pageIndex) ?? IntPtr.Zero;
        if (sharedHostPagePtr == IntPtr.Zero)
            return;

        var changed = _memoryContext.HostPages.RemoveRmapRef(sharedHostPagePtr, attachment.Mm, attachment.Vma,
            HostPageOwnerKind.AddressSpace, pageIndex);
        tbCohWorkSet?.AddIfChanged(sharedHostPagePtr, changed);
    }

    private void RestoreSharedMappingRefLocked(RmapAttachment attachment, uint pageIndex,
        TbCohWorkSet? tbCohWorkSet = null)
    {
        if ((attachment.Vma.VmAnonVma?.PeekPage(pageIndex) ?? IntPtr.Zero) != IntPtr.Zero)
            return;

        var sharedHostPagePtr = attachment.Vma.VmMapping?.PeekPage(pageIndex) ?? IntPtr.Zero;
        if (sharedHostPagePtr == IntPtr.Zero)
            return;

        var preferredKind = attachment.Vma.VmMapping?.IsZeroBacking == true
            ? HostPageKind.Zero
            : HostPageKind.PageCache;
        var changed = _memoryContext.HostPages.AddOrUpdateRmapRef(sharedHostPagePtr, preferredKind, attachment.Mm,
            attachment.Vma, HostPageOwnerKind.AddressSpace, pageIndex, attachment.Vma.GetGuestPageStart(pageIndex));
        tbCohWorkSet?.AddIfChanged(sharedHostPagePtr, changed);
    }

    private void ClearRmapAttachments()
    {
        lock (_rmapLock)
        {
            _rmapAttachments.Clear();
            _rmapAttachmentIndexByVma.Clear();
        }
    }
}
