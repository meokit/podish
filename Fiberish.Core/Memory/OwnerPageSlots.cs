using Fiberish.Native;
using Fiberish.VFS;
#if FIBER_AARCH64_SMP
using System.Collections.Concurrent;
#endif

namespace Fiberish.Memory;

internal sealed class OwnerPageSlots
{
    [ThreadStatic] private static InstallBatchScratch? _threadInstallBatchScratch;

    private sealed class InstallBatchScratch
    {
        public BackingPageHandle[] Handles = [];
        public HostPageOwnerBinding[] Bindings = [];
        public HostPageRef[] HostPages = [];
        public InodePageRecord?[] PendingRecords = [];
        public int[] PendingInputIndices = [];

        public void EnsureCapacity(int count)
        {
            if (Handles.Length < count)
                Array.Resize(ref Handles, count);
            if (Bindings.Length < count)
                Array.Resize(ref Bindings, count);
            if (HostPages.Length < count)
                Array.Resize(ref HostPages, count);
            if (PendingRecords.Length < count)
                Array.Resize(ref PendingRecords, count);
            if (PendingInputIndices.Length < count)
                Array.Resize(ref PendingInputIndices, count);
        }

        public void ClearPendingRecords(int count)
        {
            Array.Clear(PendingRecords, 0, count);
        }
    }

    private readonly Lock _lock = new();
    private readonly MemoryRuntimeContext _memoryContext;
    private readonly Func<uint, HostPageOwnerBinding> _ownerBindingFactory;
    private readonly Action<uint, IntPtr, IntPtr>? _pageBindingChanged;
    private readonly Action<int>? _pageCountChanged;
#if FIBER_NATIVE_KERNEL
    private readonly NativeOwnerPageSlots _pages;
#else
    private readonly Dictionary<uint, ResidentPageRecord> _pages;
#endif
#if !FIBER_NATIVE_KERNEL
    private int _pageCount;
#endif
#if FIBER_AARCH64_SMP
    private ConcurrentDictionary<uint, ImmutableResidentPage>? _immutableReadPages;
    internal Action<uint>? ImmutableResidentPagePinned { get; set; }
#endif

    internal OwnerPageSlots(MemoryRuntimeContext memoryContext, Func<uint, HostPageOwnerBinding> ownerBindingFactory,
        Action<uint, IntPtr, IntPtr>? pageBindingChanged = null,
        Action<int>? pageCountChanged = null,
        int initialCapacity = 0)
    {
        _memoryContext = memoryContext;
        _ownerBindingFactory = ownerBindingFactory;
        _pageBindingChanged = pageBindingChanged;
        _pageCountChanged = pageCountChanged;
#if FIBER_NATIVE_KERNEL
        _pages = new NativeOwnerPageSlots(initialCapacity);
#else
        _pages = initialCapacity > 0 ? new Dictionary<uint, ResidentPageRecord>(initialCapacity) : [];
#endif
    }

#if FIBER_NATIVE_KERNEL
    public int PageCount => _pages.PublishedCount;
#else
    public int PageCount => Volatile.Read(ref _pageCount);
#endif

#if FIBER_AARCH64_SMP
    internal void EnsureCapacityForFreshPage()
    {
        lock (_lock) _pages.EnsureCapacity(checked(_pages.Count + 1));
    }
#endif

    private static InstallBatchScratch GetInstallBatchScratch(int count)
    {
        var scratch = _threadInstallBatchScratch ??= new InstallBatchScratch();
        scratch.EnsureCapacity(count);
        return scratch;
    }

    private static int GetBatchInsertCapacity(int currentCount, int additionalEntries)
    {
        if (additionalEntries <= 0)
            return currentCount;

        var minRequired = checked(currentCount + additionalEntries);
        var growth = Math.Max(additionalEntries, Math.Max(256, currentCount / 2));
        return Math.Max(minRequired, checked(currentCount + growth));
    }

    private void ApplyPageCountDelta(int delta)
    {
        if (delta == 0)
            return;

#if FIBER_NATIVE_KERNEL
        _pages.PublishDelta(delta);
#else
        Interlocked.Add(ref _pageCount, delta);
#endif
        _pageCountChanged?.Invoke(delta);
    }

#if FIBER_NATIVE_KERNEL
    internal static void VisitVisible(OwnerPageSlots? overlay, OwnerPageSlots? backing, uint start, uint end,
        Action<uint, IntPtr, HostPageOwnerKind> visitor)
    {
        if (start >= end || (overlay ?? backing) is not { } first) return;
        var second = backing ?? first;
        var ordered = first._pages.Order < second._pages.Order;
        NativeOwnerPageSlots.Visible[]? rented = null;
        Span<NativeOwnerPageSlots.Visible> buffer = stackalloc NativeOwnerPageSlots.Visible[32];
        try
        {
            int count;
            lock (ordered ? first._lock : second._lock)
            lock (ordered ? second._lock : first._lock)
            {
                count = first._pages.VisiblePages(second._pages, overlay != null, start, end, buffer);
                if (count > buffer.Length)
                {
                    rented = System.Buffers.ArrayPool<NativeOwnerPageSlots.Visible>.Shared.Rent(count);
                    buffer = rented;
                    if (first._pages.VisiblePages(second._pages, overlay != null, start, end, buffer) != count)
                        throw new InvalidOperationException("Backing selection changed under the owner gates.");
                }
            }
            foreach (ref readonly var entry in buffer[..count])
                visitor(entry.Page, entry.Pointer, entry.Kind);
        }
        finally
        {
            if (rented != null) System.Buffers.ArrayPool<NativeOwnerPageSlots.Visible>.Shared.Return(rented);
        }
    }
#endif

    public IntPtr GetPage(uint pageIndex)
    {
        lock (_lock)
        {
            if (_pages.TryGetValue(pageIndex, out var entry))
            {
                Touch(entry);
                return entry.Ptr;
            }

            return IntPtr.Zero;
        }
    }

    public IntPtr PeekPage(uint pageIndex)
    {
        lock (_lock)
        {
            return _pages.TryGetValue(pageIndex, out var entry) ? entry.Ptr : IntPtr.Zero;
        }
    }

    internal ResidentPageRecord? PeekVmPage(uint pageIndex)
    {
        lock (_lock)
        {
            return _pages.TryGetValue(pageIndex, out var entry) ? entry : null;
        }
    }

#if FIBER_AARCH64_SMP
    // The slot lock excludes eviction and replacement until the mapping
    // reference holds the backing. The caller transfers that reference to the
    // process mapping on success and releases it on failure.
    internal bool TryRetainImmutableFilePageForMapping(uint pageIndex, out ResidentPageRecord page)
    {
        lock (_lock)
        {
            if (_pages.TryGetValue(pageIndex, out page) && page.HostPage.Kind == HostPageKind.PageCache &&
                page.HostPage.IsPooledWithoutWriterAliasesWhileResident() &&
                page.HostPage.TryAddMappingReference(backingRetained: true))
                return true;

            page = default;
            return false;
        }
    }

    // Only immutable file-layer content may use this reader. Page-table and
    // reverse-map writers are still quiescent while layer reads use the lease.
    internal unsafe bool TryCopyImmutableResidentPage(uint pageIndex, int offset, Span<byte> destination)
    {
        if ((uint)offset > LinuxConstants.PageSize || destination.Length > LinuxConstants.PageSize - offset)
            return false;
        var published = Volatile.Read(ref _immutableReadPages) ?? PublishImmutableReadPages();
        if (!published.TryGetValue(pageIndex, out var entry) || !entry.TryBorrow()) return false;
        try
        {
            ImmutableResidentPagePinned?.Invoke(pageIndex);
            new ReadOnlySpan<byte>((byte*)entry.Ptr + offset, destination.Length).CopyTo(destination);
            return true;
        }
        finally
        {
            entry.Return();
        }
    }

    private ConcurrentDictionary<uint, ImmutableResidentPage> PublishImmutableReadPages()
    {
        lock (_lock)
        {
            if (_immutableReadPages is { } published) return published;
            published = new ConcurrentDictionary<uint, ImmutableResidentPage>();
            foreach (var (index, page) in _pages)
                published[index] = new ImmutableResidentPage(page);
            Volatile.Write(ref _immutableReadPages, published);
            return published;
        }
    }

    private void PublishImmutablePageLocked(uint index, ResidentPageRecord page)
    {
        if (_immutableReadPages is not { } published) return;
        RetireImmutablePageLocked(index);
        published[index] = new ImmutableResidentPage(page);
    }

    private void RetireImmutablePageLocked(uint index)
    {
        if (_immutableReadPages is not { } published || !published.TryGetValue(index, out var entry)) return;
        entry.Retire();
        published.TryRemove(index, out _);
    }

    private void DrainImmutablePageLocked(uint index)
    {
        if (_immutableReadPages?.TryGetValue(index, out var entry) == true)
            entry.RetireAndDrain();
    }

    private sealed class ImmutableResidentPage(ResidentPageRecord record)
    {
        private readonly object _gate = new();
#if FIBER_NATIVE_KERNEL
        private readonly NativeOwnerReadLease _lease = new();
#else
        private int _readers;
        private bool _retired;
        private bool _hasRetirementPin;
#endif

        internal IntPtr Ptr => record.Ptr;

        internal bool TryBorrow()
        {
            lock (_gate)
            {
#if FIBER_NATIVE_KERNEL
                return _lease.Borrow(record.HostPage.IsPooledWithoutWriterAliasesWhileResident());
#else
                if (_retired || !record.HostPage.IsPooledWithoutWriterAliasesWhileResident()) return false;
                ++_readers;
                return true;
#endif
            }
        }

        internal void Return()
        {
            var unpin = false;
            lock (_gate)
            {
#if FIBER_NATIVE_KERNEL
                var result = _lease.Return();
                if (result < 0) throw new InvalidOperationException("Unbalanced resident page borrower.");
                unpin = (result & 2) != 0;
                if ((result & 1) != 0) Monitor.PulseAll(_gate);
#else
                if (--_readers == 0 && _retired)
                {
                    unpin = _hasRetirementPin;
                    _hasRetirementPin = false;
                    Monitor.PulseAll(_gate);
                }
#endif
            }
            if (unpin) record.HostPage.Unpin();
        }

        internal bool TryRetireForEviction()
        {
            lock (_gate)
            {
#if FIBER_NATIVE_KERNEL
                return _lease.TryEvict();
#else
                if (_readers != 0) return false;
                _retired = true;
                return true;
#endif
            }
        }

        internal void Retire()
        {
            lock (_gate)
            {
#if FIBER_NATIVE_KERNEL
                var pin = _lease.RetirePlan();
                if (pin < 0) return;
                if (pin != 0 && !record.HostPage.TryPin())
                    throw new InvalidOperationException("Borrowed resident page lost its backing.");
                _lease.Retire(pin != 0);
#else
                if (_retired) return;
                // The directory writer still owns the resident page here.
                // Transfer one backing pin to the final borrower, if needed.
                if (_readers > 0)
                {
                    if (!record.HostPage.TryPin())
                        throw new InvalidOperationException("Borrowed resident page lost its backing.");
                    _hasRetirementPin = true;
                }
                _retired = true;
#endif
            }
        }

        internal void RetireAndDrain()
        {
            lock (_gate)
            {
#if FIBER_NATIVE_KERNEL
                _lease.Retire(false);
                while (_lease.Readers != 0) Monitor.Wait(_gate);
#else
                _retired = true;
                while (_readers != 0) Monitor.Wait(_gate);
#endif
            }
        }
    }
#endif

    private void SetPageLocked(uint index, ResidentPageRecord page)
    {
        _pages[index] = page;
#if FIBER_AARCH64_SMP
        PublishImmutablePageLocked(index, page);
#endif
    }

    private bool RemovePageLocked(uint index, out ResidentPageRecord page)
    {
        if (!_pages.Remove(index, out page)) return false;
#if FIBER_AARCH64_SMP
        RetireImmutablePageLocked(index);
#endif
        return true;
    }

    internal void CloneInto(OwnerPageSlots target, HostPageKind hostPageKind)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (ReferenceEquals(this, target))
            throw new ArgumentException("Cannot clone page slots into the same instance.", nameof(target));

        var clonedCount = 0;
#if FIBER_NATIVE_KERNEL
        var first = _pages.Order < target._pages.Order;
        lock (first ? _lock : target._lock)
#else
        lock (_lock)
#endif
        {
            if (_pages.Count == 0)
                return;

#if FIBER_NATIVE_KERNEL
            lock (first ? target._lock : _lock)
#else
            lock (target._lock)
#endif
            {
                target._pages.EnsureCapacity(target._pages.Count + _pages.Count);
                foreach (var (pageIndex, page) in _pages)
                {
                    var hostPage = target._memoryContext.HostPages.GetOrCreate(page.Ptr,
                        page.HostPage.Kind == HostPageKind.Zero ? HostPageKind.Zero : hostPageKind);
                    hostPage.BindOwnerRoot(target._ownerBindingFactory(pageIndex));
                    var clonedPage = CreateVmPage(hostPage, null, null);
                    target._pages.Add(pageIndex, clonedPage);
#if FIBER_AARCH64_SMP
                    target.PublishImmutablePageLocked(pageIndex, clonedPage);
#endif
                    Touch(target._pages[pageIndex]);
                    clonedCount++;
                }
            }
        }

        target.ApplyPageCountDelta(clonedCount);
    }

    internal void InstallExistingHostPage(uint pageIndex, IntPtr ptr, HostPageKind hostPageKind)
    {
        ResidentPageRecord? oldPage = null;
        var pageCountDelta = 0;
        var hostPage = _memoryContext.HostPages.GetOrCreate(ptr, hostPageKind);
        lock (_lock)
        {
            if (_pages.TryGetValue(pageIndex, out var existing))
            {
                if (existing.Ptr == ptr)
                {
                    Touch(existing);
                    return;
                }

                oldPage = existing;
            }

            var ownerBinding = _ownerBindingFactory(pageIndex);
            hostPage.BindOwnerRoot(ownerBinding);
            SetPageLocked(pageIndex, CreateVmPage(hostPage, null, null));
            Touch(_pages[pageIndex]);
            if (oldPage == null)
                pageCountDelta = 1;
        }

        ApplyPageCountDelta(pageCountDelta);
        if (oldPage != null)
            ReleasePageOwnership(pageIndex, oldPage.Value, false);
        _pageBindingChanged?.Invoke(pageIndex, oldPage?.Ptr ?? IntPtr.Zero, hostPage.Ptr);
    }

    internal void ReplacePage(uint pageIndex, IntPtr ptr, HostPageKind hostPageKind)
    {
        BackingPageHandle backingHandle = default;
        ReplacePage(pageIndex, ptr, ref backingHandle, hostPageKind);
    }

    internal void ReplacePage(uint pageIndex, ref BackingPageHandle backingHandle, HostPageKind hostPageKind)
    {
        ReplacePage(pageIndex, backingHandle.Pointer, ref backingHandle, hostPageKind);
    }

    private void ReplacePage(uint pageIndex, IntPtr ptr, ref BackingPageHandle backingHandle, HostPageKind hostPageKind)
    {
        ResidentPageRecord? oldPage = null;
        var pageCountDelta = 0;
        HostPageRef hostPage;

        lock (_lock)
        {
            if (_pages.TryGetValue(pageIndex, out var existing))
            {
                if (existing.Ptr == ptr)
                {
                    Touch(existing);
                    return;
                }

                oldPage = existing;
            }

            hostPage = EnsureHostPageRegistered(ptr, hostPageKind, ref backingHandle);
            var ownerBinding = _ownerBindingFactory(pageIndex);
            hostPage.BindOwnerRoot(ownerBinding);
            SetPageLocked(pageIndex, CreateVmPage(hostPage, null, null));
            Touch(_pages[pageIndex]);
            if (oldPage == null)
                pageCountDelta = 1;
        }

        ApplyPageCountDelta(pageCountDelta);
        if (oldPage != null)
            ReleasePageOwnership(pageIndex, oldPage.Value, false);
        _pageBindingChanged?.Invoke(pageIndex, oldPage?.Ptr ?? IntPtr.Zero, hostPage.Ptr);
    }

    internal IntPtr InstallHostPageIfAbsent(uint pageIndex, IntPtr ptr, ref BackingPageHandle backingHandle,
        HostPageKind hostPageKind, MappingBackedInode releaseOwner, InodePageRecord releaseRecord, out bool inserted)
    {
        ArgumentNullException.ThrowIfNull(releaseOwner);
        ArgumentNullException.ThrowIfNull(releaseRecord);
        return InstallHostPageIfAbsentCore(pageIndex, ptr, ref backingHandle, hostPageKind, releaseOwner, releaseRecord,
            out inserted);
    }

    internal void InstallHostPageRecordsIfAbsentBatch(ReadOnlySpan<InodePageRecord?> records, HostPageKind hostPageKind,
        MappingBackedInode releaseOwner, Span<IntPtr> finalPointers, Span<bool> inserted)
    {
        ArgumentNullException.ThrowIfNull(releaseOwner);
        if (finalPointers.Length < records.Length)
            throw new ArgumentException("Output span is smaller than record batch.", nameof(finalPointers));
        if (inserted.Length < records.Length)
            throw new ArgumentException("Inserted span is smaller than record batch.", nameof(inserted));

        var count = records.Length;
        if (count == 0)
            return;

        var scratch = GetInstallBatchScratch(count);
        var handles = scratch.Handles;
        var bindings = scratch.Bindings;
        var hostPages = scratch.HostPages;
        var pendingRecords = scratch.PendingRecords;
        var pendingInputIndices = scratch.PendingInputIndices;
        var accessTimestamp = MonotonicTime.GetTimestamp();
        var pageCountDelta = 0;
        var pendingCount = 0;
        try
        {
            lock (_lock)
            {
                for (var i = 0; i < count; i++)
                {
                    var record = records[i];
                    if (record == null)
                    {
                        finalPointers[i] = IntPtr.Zero;
                        inserted[i] = false;
                        continue;
                    }

                    if (_pages.TryGetValue(record.PageIndex, out var existing))
                    {
                        finalPointers[i] = existing.Ptr;
                        inserted[i] = false;
                        Touch(existing, accessTimestamp);
                        continue;
                    }

                    pendingInputIndices[pendingCount] = i;
                    pendingRecords[pendingCount] = record;
                    handles[pendingCount] = record.Handle;
                    bindings[pendingCount] = _ownerBindingFactory(record.PageIndex);
                    pendingCount++;
                }

                if (pendingCount == 0)
                    return;

                _pages.EnsureCapacity(GetBatchInsertCapacity(_pages.Count, pendingCount));
                _memoryContext.HostPages.CreateWithBackingsAndBindOwnerRoots(handles.AsSpan(0, pendingCount),
                    hostPageKind, bindings.AsSpan(0, pendingCount), accessTimestamp, hostPages.AsSpan(0, pendingCount));

                for (var i = 0; i < pendingCount; i++)
                {
                    var record = pendingRecords[i]!;
                    record.Handle = handles[i];
                    var hostPage = hostPages[i];
                    SetPageLocked(record.PageIndex, CreateVmPage(hostPage, releaseOwner, record));
                    finalPointers[pendingInputIndices[i]] = hostPage.Ptr;
                    inserted[pendingInputIndices[i]] = true;
                }

                pageCountDelta = pendingCount;
            }

            ApplyPageCountDelta(pageCountDelta);
            for (var i = 0; i < pendingCount; i++)
            {
                var record = pendingRecords[i]!;
                _pageBindingChanged?.Invoke(record.PageIndex, IntPtr.Zero, finalPointers[pendingInputIndices[i]]);
            }
        }
        finally
        {
            for (var i = 0; i < pendingCount; i++)
            {
                if (pendingRecords[i] != null)
                    pendingRecords[i]!.Handle = handles[i];
            }
            scratch.ClearPendingRecords(pendingCount);
        }
    }

    private IntPtr InstallHostPageIfAbsentCore(uint pageIndex, IntPtr ptr, ref BackingPageHandle backingHandle,
        HostPageKind hostPageKind, MappingBackedInode? releaseOwner, InodePageRecord? releaseRecord,
        out bool inserted)
    {
        var pageCountDelta = 0;
        ptr = ptr != IntPtr.Zero ? ptr : backingHandle.Pointer;
        HostPageRef hostPage;

        lock (_lock)
        {
            if (_pages.TryGetValue(pageIndex, out var existing))
            {
                inserted = false;
                Touch(existing);
                return existing.Ptr;
            }

            hostPage = EnsureHostPageRegistered(ptr, hostPageKind, ref backingHandle);
            var ownerBinding = _ownerBindingFactory(pageIndex);
            hostPage.BindOwnerRoot(ownerBinding);
            SetPageLocked(pageIndex, CreateVmPage(hostPage, releaseOwner, releaseRecord));
            Touch(_pages[pageIndex]);
            inserted = true;
            pageCountDelta = 1;
        }

        ApplyPageCountDelta(pageCountDelta);
        _pageBindingChanged?.Invoke(pageIndex, IntPtr.Zero, hostPage.Ptr);
        return hostPage.Ptr;
    }

    public IntPtr GetOrCreatePage(uint pageIndex, Func<IntPtr, bool>? onFirstCreate, out bool isNew,
        bool strictQuota, AllocationClass allocationClass, HostPageKind hostPageKind,
        AllocationSource allocationSource = AllocationSource.Unknown)
    {
        lock (_lock)
        {
            if (_pages.TryGetValue(pageIndex, out var existing))
            {
                isNew = false;
                Touch(existing);
                return existing.Ptr;
            }
        }

        BackingPageHandle backingPageHandle = default;
        if (hostPageKind == HostPageKind.Anon)
        {
            if (strictQuota)
            {
                if (!_memoryContext.BackingPagePool.TryAllocAnonPageMayFail(out backingPageHandle, allocationClass,
                        allocationSource))
                {
                    isNew = false;
                    return IntPtr.Zero;
                }
            }
            else
            {
                backingPageHandle = _memoryContext.BackingPagePool.AllocAnonPage(allocationClass, allocationSource);
            }
        }
        else
        {
            if (strictQuota)
            {
                if (!_memoryContext.BackingPagePool.TryAllocatePoolBackedPageStrict(out backingPageHandle,
                        allocationClass,
                        allocationSource))
                {
                    isNew = false;
                    return IntPtr.Zero;
                }
            }
            else
            {
                backingPageHandle =
                    _memoryContext.BackingPagePool.AllocatePoolBackedPage(allocationClass, allocationSource);
            }
        }

        var ptr = backingPageHandle.Pointer;
        if (ptr == IntPtr.Zero)
        {
            isNew = false;
            return IntPtr.Zero;
        }

        if (onFirstCreate != null && !onFirstCreate(ptr))
        {
            BackingPageHandle.Release(ref backingPageHandle);
            isNew = false;
            return IntPtr.Zero;
        }

        var pageCountDelta = 0;
        HostPageRef hostPage;
        lock (_lock)
        {
            if (_pages.TryGetValue(pageIndex, out var raced))
            {
                BackingPageHandle.Release(ref backingPageHandle);
                isNew = false;
                Touch(raced);
                var racedPtr = raced.Ptr;
                return racedPtr;
            }

            hostPage = EnsureHostPageRegistered(ptr, hostPageKind, ref backingPageHandle);
            var ownerBinding = _ownerBindingFactory(pageIndex);
            hostPage.BindOwnerRoot(ownerBinding);
            SetPageLocked(pageIndex, CreateVmPage(hostPage, null, null));
            Touch(_pages[pageIndex]);
            isNew = true;
            pageCountDelta = 1;
        }

        ApplyPageCountDelta(pageCountDelta);
        _pageBindingChanged?.Invoke(pageIndex, IntPtr.Zero, ptr);
        return ptr;
    }

    public void MarkDirty(uint pageIndex)
    {
        lock (_lock)
        {
            if (_pages.TryGetValue(pageIndex, out var entry))
            {
                entry.Dirty = true;
                Touch(entry);
            }
        }
    }

    public void MarkDirtyRange(uint startPageIndex, uint endPageIndexInclusive)
    {
        if (endPageIndexInclusive < startPageIndex)
            return;

        var accessTimestamp = MonotonicTime.GetTimestamp();
        lock (_lock)
        {
            if (_pages.Count == 0)
                return;

#if FIBER_NATIVE_KERNEL
            foreach (var pageIndex in _pages.Range(startPageIndex, (ulong)endPageIndexInclusive + 1))
            {
                var entry = _pages[pageIndex];
                entry.Dirty = true;
                Touch(entry, accessTimestamp);
            }
#else
            var rangePageCount = (ulong)endPageIndexInclusive - startPageIndex + 1;
            if (rangePageCount <= (ulong)_pages.Count)
            {
                for (var pageIndex = startPageIndex;; pageIndex++)
                {
                    if (_pages.TryGetValue(pageIndex, out var entry))
                    {
                        entry.Dirty = true;
                        Touch(entry, accessTimestamp);
                    }

                    if (pageIndex == endPageIndexInclusive)
                        break;
                }

                return;
            }

            foreach (var (pageIndex, entry) in _pages)
            {
                if (pageIndex < startPageIndex || pageIndex > endPageIndexInclusive)
                    continue;

                entry.Dirty = true;
                Touch(entry, accessTimestamp);
            }
#endif
        }
    }

    public int CountLeadingAbsentPages(uint startPageIndex, uint endPageIndexInclusive)
    {
        if (endPageIndexInclusive < startPageIndex)
            return 0;

#if FIBER_NATIVE_KERNEL
        lock (_lock) return _pages.LeadingAbsent(startPageIndex, endPageIndexInclusive);
#else
        var rangePageCount = (ulong)endPageIndexInclusive - startPageIndex + 1;
        lock (_lock)
        {
            if (_pages.Count == 0)
                return checked((int)rangePageCount);

            if (rangePageCount <= (ulong)_pages.Count)
            {
                var missingCount = 0;
                for (var pageIndex = startPageIndex;; pageIndex++)
                {
                    if (_pages.ContainsKey(pageIndex))
                        return missingCount;

                    missingCount++;
                    if (pageIndex == endPageIndexInclusive)
                        return missingCount;
                }
            }

            var firstPresentPageIndex = uint.MaxValue;
            foreach (var pageIndex in _pages.Keys)
            {
                if (pageIndex < startPageIndex || pageIndex > endPageIndexInclusive)
                    continue;
                if (pageIndex == startPageIndex)
                    return 0;
                if (pageIndex < firstPresentPageIndex)
                    firstPresentPageIndex = pageIndex;
            }

            return firstPresentPageIndex == uint.MaxValue
                ? checked((int)rangePageCount)
                : checked((int)(firstPresentPageIndex - startPageIndex));
        }
#endif
    }

    public bool IsDirty(uint pageIndex)
    {
        lock (_lock)
        {
            return _pages.TryGetValue(pageIndex, out var entry) && entry.Dirty;
        }
    }

    public void ClearDirty(uint pageIndex)
    {
        lock (_lock)
        {
            if (_pages.TryGetValue(pageIndex, out var entry))
                entry.Dirty = false;
        }
    }

    public void TruncateToSize(long size)
    {
        if (size < 0) size = 0;
        List<(uint PageIndex, ResidentPageRecord Page)>? toRelease = null;
        var pageCountDelta = 0;
        lock (_lock)
        {
            var keepPageIndex = (uint)(size / LinuxConstants.PageSize);
            var tailBytes = (int)(size % LinuxConstants.PageSize);

            if (tailBytes > 0 && _pages.TryGetValue(keepPageIndex, out var tailPage))
            {
#if FIBER_AARCH64_SMP
                DrainImmutablePageLocked(keepPageIndex);
#endif
                unsafe
                {
                    var span = new Span<byte>((void*)tailPage.Ptr, LinuxConstants.PageSize);
                    span[tailBytes..].Clear();
                }
#if FIBER_AARCH64_SMP
                PublishImmutablePageLocked(keepPageIndex, tailPage);
#endif
            }

            var removeFrom = tailBytes == 0 ? keepPageIndex : keepPageIndex + 1;
            if (_pages.Count == 0) return;

#if FIBER_NATIVE_KERNEL
            foreach (var pageIndex in _pages.Range(removeFrom, (ulong)uint.MaxValue + 1))
            {
                toRelease ??= [];
                toRelease.Add((pageIndex, _pages[pageIndex]));
            }
#else
            foreach (var (pageIndex, page) in _pages)
            {
                if (pageIndex < removeFrom)
                    continue;

                toRelease ??= [];
                toRelease.Add((pageIndex, page));
            }
#endif

            if (toRelease == null) return;
            foreach (var (pageIndex, _) in toRelease)
                RemovePageLocked(pageIndex, out _);
            pageCountDelta = -toRelease.Count;
        }

        ApplyPageCountDelta(pageCountDelta);
        foreach (var (pageIndex, page) in toRelease)
            ReleasePageOwnership(pageIndex, page, true);
    }

    public IReadOnlyList<VmPageState> SnapshotPageStates()
    {
        lock (_lock)
        {
            if (_pages.Count == 0)
                return Array.Empty<VmPageState>();

            var states = new List<VmPageState>(_pages.Count);
            foreach (var (pageIndex, entry) in _pages)
                states.Add(new VmPageState(pageIndex, entry.Ptr, entry.Dirty, entry.LastAccessTimestamp));
            return states;
        }
    }

    internal List<uint> GetDirtyPageIndicesInRangeOrdered(long startPageIndexInclusive, long endPageIndexInclusive)
    {
        if (endPageIndexInclusive < startPageIndexInclusive)
            return [];

        if (endPageIndexInclusive < 0 || startPageIndexInclusive > uint.MaxValue)
            return [];

        var startPageIndex = (uint)Math.Max(0L, startPageIndexInclusive);
        var endPageIndex = (uint)Math.Min(uint.MaxValue, endPageIndexInclusive);

        lock (_lock)
        {
            if (_pages.Count == 0)
                return [];

#if FIBER_NATIVE_KERNEL
            var dirtyPageIndices = new List<uint>();
            foreach (var pageIndex in _pages.Range(startPageIndex, (ulong)endPageIndex + 1))
                if (_pages[pageIndex].Dirty) dirtyPageIndices.Add(pageIndex);
            dirtyPageIndices.Sort();
            return dirtyPageIndices;
#else
            var dirtyPageIndices = new List<uint>();
            var rangePageCount = (ulong)endPageIndex - startPageIndex + 1;
            if (rangePageCount <= (ulong)_pages.Count)
            {
                for (var pageIndex = startPageIndex;; pageIndex++)
                {
                    if (_pages.TryGetValue(pageIndex, out var entry) && entry.Dirty)
                        dirtyPageIndices.Add(pageIndex);
                    if (pageIndex == endPageIndex)
                        break;
                }

                return dirtyPageIndices;
            }

            foreach (var (pageIndex, entry) in _pages)
            {
                if (pageIndex < startPageIndex || pageIndex > endPageIndex || !entry.Dirty)
                    continue;
                dirtyPageIndices.Add(pageIndex);
            }

            if (dirtyPageIndices.Count > 1)
                dirtyPageIndices.Sort();

            return dirtyPageIndices;
#endif
        }
    }

    public void VisitPageStates(Action<VmPageState> visitor)
    {
        ArgumentNullException.ThrowIfNull(visitor);
        lock (_lock)
        {
            if (_pages.Count == 0) return;
            foreach (var (pageIndex, entry) in _pages)
                visitor(new VmPageState(pageIndex, entry.Ptr, entry.Dirty, entry.LastAccessTimestamp));
        }
    }

    public void GetPageStats(out int totalPages, out int dirtyPages)
    {
        lock (_lock)
        {
            totalPages = _pages.Count;
            dirtyPages = 0;
            if (totalPages == 0)
                return;

            foreach (var entry in _pages.Values)
                if (entry.Dirty)
                    dirtyPages++;
        }
    }

    internal void VisitResidentPagesInRange(uint startPageIndex, uint endPageIndexExclusive,
        Action<uint, ResidentPageRecord> visitor)
    {
        ArgumentNullException.ThrowIfNull(visitor);
        if (startPageIndex >= endPageIndexExclusive)
            return;

        lock (_lock)
        {
            var rangePageCount = (ulong)endPageIndexExclusive - startPageIndex;
            if (rangePageCount < (ulong)_pages.Count)
            {
                for (var pageIndex = startPageIndex; pageIndex < endPageIndexExclusive; pageIndex++)
                    if (_pages.TryGetValue(pageIndex, out var page))
                        visitor(pageIndex, page);
                return;
            }

            foreach (var (pageIndex, page) in _pages)
                if (pageIndex >= startPageIndex && pageIndex < endPageIndexExclusive)
                    visitor(pageIndex, page);
        }
    }

    public long CountPagesInRange(uint startPageIndex, uint endPageIndex)
    {
#if FIBER_NATIVE_KERNEL
        lock (_lock) return _pages.CountRange(startPageIndex, endPageIndex);
#else
        if (startPageIndex >= endPageIndex) return 0;
        long count = 0;
        lock (_lock)
        {
            foreach (var pageIndex in _pages.Keys)
            {
                if (pageIndex < startPageIndex || pageIndex >= endPageIndex)
                    continue;
                count++;
            }
        }

        return count;
#endif
    }

    public bool TryEvictCleanPage(uint pageIndex)
    {
        ResidentPageRecord? page = null;
        var pageCountDelta = 0;
        lock (_lock)
        {
            if (!_pages.TryGetValue(pageIndex, out var entry)) return false;
#if FIBER_NATIVE_KERNEL
            if (!_pages.CanEvict(pageIndex, entry)) return false;
#else
            if (entry.Dirty) return false;
            if (entry.MapCount > 0 || entry.PinCount > 0) return false;
            if (entry.HostPage.OwnerResidentCount > 1) return false;
#endif
#if FIBER_AARCH64_SMP
            if (_immutableReadPages?.TryGetValue(pageIndex, out var published) == true &&
                !published.TryRetireForEviction())
                return false;
#endif

            page = entry;
            RemovePageLocked(pageIndex, out _);
            pageCountDelta = -1;
        }

        ApplyPageCountDelta(pageCountDelta);
        ReleasePageOwnership(pageIndex, page.Value, true);
        return true;
    }

    public bool TryMovePage(uint sourcePageIndex, OwnerPageSlots targetSlots, uint targetPageIndex, HostPageKind hostPageKind)
    {
#if FIBER_NATIVE_KERNEL
        if (!ReferenceEquals(_memoryContext, targetSlots._memoryContext))
            throw new ArgumentException("Cannot transfer a host page between runtimes.", nameof(targetSlots));
        var first = _pages.Order < targetSlots._pages.Order;
        var oldBinding = _ownerBindingFactory(sourcePageIndex);
        var newBinding = targetSlots._ownerBindingFactory(targetPageIndex);
        BackingPageHandle cow = default;
        ResidentPageRecord original, moved;
        var copied = false;
        try
        {
            while (true)
            {
                // Allocation can reclaim pages. Drop both gates and probe again
                // before copying bytes or changing the owner of any backing.
                if (copied && !_memoryContext.BackingPagePool.TryAllocAnonPageMayFail(out cow,
                        AllocationClass.Cow, AllocationSource.CowReplacePrivate))
                    throw new OutOfMemoryException("Failed to allocate COW copy during page move.");

                using var lower = (first ? _lock : targetSlots._lock).EnterScope();
                using var upper = (first ? targetSlots._lock : _lock).EnterScope();
                var slot = _pages.PrepareMove(sourcePageIndex, targetSlots._pages, targetPageIndex);
                if (slot < 0) return false;
                if (ReferenceEquals(this, targetSlots) && sourcePageIndex == targetPageIndex) return true;
                original = _pages[sourcePageIndex];
#if FIBER_AARCH64_SMP
                DrainImmutablePageLocked(sourcePageIndex);
                var committed = false;
                try
                {
#endif
                    var transfer = original.HostPage.TryTransferOwnerRoot(oldBinding, newBinding);
                    if (transfer == OwnerRootTransferResult.Invalid) return false;
                    copied = transfer == OwnerRootTransferResult.NeedsCowCopy;
                    moved = original;
                    if (copied)
                    {
                        if (!cow.IsValid) continue;
                        unsafe
                        {
                            Buffer.MemoryCopy((void*)original.Ptr, (void*)cow.Pointer,
                                LinuxConstants.PageSize, LinuxConstants.PageSize);
                        }
                        var host = EnsureHostPageRegistered(cow.Pointer, hostPageKind, ref cow);
                        host.BindOwnerRoot(newBinding);
                        moved = CreateVmPage(host);
                        moved.Dirty = original.Dirty;
                        moved.Uptodate = original.Uptodate;
                    }
                    _pages.CommitMove(sourcePageIndex, slot, targetSlots._pages, targetPageIndex, moved);
#if FIBER_AARCH64_SMP
                    committed = true;
                    RetireImmutablePageLocked(sourcePageIndex);
                    targetSlots.PublishImmutablePageLocked(targetPageIndex, moved);
                }
                finally
                {
                    if (!committed) PublishImmutablePageLocked(sourcePageIndex, original);
                }
#endif
                Touch(moved);
                break;
            }
        }
        finally
        {
            BackingPageHandle.Release(ref cow);
        }

        try
        {
            if (!ReferenceEquals(this, targetSlots))
            {
                ApplyPageCountDelta(-1);
                targetSlots.ApplyPageCountDelta(1);
            }
            _pageBindingChanged?.Invoke(sourcePageIndex, original.Ptr, IntPtr.Zero);
            targetSlots._pageBindingChanged?.Invoke(targetPageIndex, IntPtr.Zero, moved.Ptr);
            return true;
        }
        finally
        {
            if (copied) original.HostPage.UnbindOwnerRoot(oldBinding);
        }
#else
        ResidentPageRecord pageRecord;
        lock (_lock)
        {
#if FIBER_AARCH64_SMP
            // Moving may make the same backing writable under a new owner.
            DrainImmutablePageLocked(sourcePageIndex);
#endif
            if (!RemovePageLocked(sourcePageIndex, out pageRecord))
                return false;
            ApplyPageCountDelta(-1);
            _pageBindingChanged?.Invoke(sourcePageIndex, pageRecord.Ptr, IntPtr.Zero);
        }

        var hostPage = pageRecord.HostPage;
        var oldBinding = _ownerBindingFactory(sourcePageIndex);
        var ownerBinding = targetSlots._ownerBindingFactory(targetPageIndex);
        var transfer = hostPage.TryTransferOwnerRoot(oldBinding, ownerBinding);
        if (transfer == OwnerRootTransferResult.Invalid)
            return false;

        if (transfer == OwnerRootTransferResult.NeedsCowCopy)
        {
            var wasDirty = pageRecord.Dirty;
            var wasUptodate = pageRecord.Uptodate;
            if (!_memoryContext.BackingPagePool.TryAllocAnonPageMayFail(out var cowHandle, AllocationClass.Cow,
                    AllocationSource.CowReplacePrivate))
            {
                lock (_lock)
                {
                    SetPageLocked(sourcePageIndex, pageRecord);
                    ApplyPageCountDelta(1);
                    _pageBindingChanged?.Invoke(sourcePageIndex, IntPtr.Zero, pageRecord.Ptr);
                }
                throw new OutOfMemoryException("Failed to allocate COW copy during page move.");
            }

            unsafe
            {
                Buffer.MemoryCopy((void*)pageRecord.Ptr, (void*)cowHandle.Pointer,
                    LinuxConstants.PageSize, LinuxConstants.PageSize);
            }

            hostPage.UnbindOwnerRoot(oldBinding);
            targetSlots.ReplacePage(targetPageIndex, ref cowHandle, hostPageKind);
            if ((wasDirty || wasUptodate) && targetSlots.PeekVmPage(targetPageIndex) is { } movedRecord)
            {
                if (wasDirty) movedRecord.Dirty = true;
                if (wasUptodate) movedRecord.Uptodate = true;
            }
            return true;
        }

        lock (targetSlots._lock)
        {
            targetSlots.SetPageLocked(targetPageIndex,
                CreateVmPage(hostPage, pageRecord.MappingReleaseOwner, pageRecord.MappingReleaseRecord));
            Touch(targetSlots._pages[targetPageIndex]);
            targetSlots.ApplyPageCountDelta(1);
            targetSlots._pageBindingChanged?.Invoke(targetPageIndex, IntPtr.Zero, pageRecord.Ptr);
        }
        return true;
#endif
    }

    public int RemovePagesInRange(uint startPageIndex, uint endPageIndex,
        Func<ResidentPageRecord, bool>? predicate = null)
    {
        if (startPageIndex >= endPageIndex) return 0;
        if (endPageIndex - startPageIndex == 1)
        {
            ResidentPageRecord page;
            lock (_lock)
            {
                if (!_pages.TryGetValue(startPageIndex, out page) ||
                    (predicate != null && !predicate(page)))
                    return 0;

                RemovePageLocked(startPageIndex, out _);
            }

            ApplyPageCountDelta(-1);
            ReleasePageOwnership(startPageIndex, page, true);
            return 1;
        }

        List<(uint PageIndex, ResidentPageRecord Page)>? toRelease = null;
        var pageCountDelta = 0;
        lock (_lock)
        {
            if (_pages.Count == 0) return 0;
#if FIBER_NATIVE_KERNEL
            foreach (var pageIndex in _pages.Range(startPageIndex, endPageIndex))
            {
                var page = _pages[pageIndex];
#else
            foreach (var (pageIndex, page) in _pages)
            {
                if (pageIndex < startPageIndex || pageIndex >= endPageIndex)
                    continue;
#endif
                if (predicate != null && !predicate(page))
                    continue;

                toRelease ??= [];
                toRelease.Add((pageIndex, page));
            }

            if (toRelease == null) return 0;
            foreach (var (pageIndex, _) in toRelease)
                RemovePageLocked(pageIndex, out _);
            pageCountDelta = -toRelease.Count;
        }

        ApplyPageCountDelta(pageCountDelta);
        foreach (var (pageIndex, page) in toRelease)
            ReleasePageOwnership(pageIndex, page, true);
        return toRelease.Count;
    }

    public bool RemovePageIfMatches(uint pageIndex, HostPageRef expectedBacking)
    {
        ResidentPageRecord removed;
        lock (_lock)
        {
            if (!_pages.TryGetValue(pageIndex, out var existing) ||
                !existing.HostPage.SameSlot(expectedBacking)) return false;
            if (!RemovePageLocked(pageIndex, out removed)) return false;
        }

        // Release exactly the record extracted under the owner lock. A binding
        // may outlive its original resident slot and cannot supply this record.
        ApplyPageCountDelta(-1);
        ReleasePageOwnership(pageIndex, removed, true);
        return true;
    }

    public void ReleaseAll()
    {
        List<(uint PageIndex, ResidentPageRecord Page)>? toRelease = null;
        var pageCountDelta = 0;
        lock (_lock)
        {
            if (_pages.Count == 0) return;
            toRelease = new List<(uint PageIndex, ResidentPageRecord Page)>(_pages.Count);
            foreach (var (pageIndex, page) in _pages)
                toRelease.Add((pageIndex, page));
            _pages.Clear();
#if FIBER_AARCH64_SMP
            if (_immutableReadPages is { } published)
            {
                foreach (var entry in published.Values) entry.Retire();
                published.Clear();
            }
#endif
            pageCountDelta = -toRelease.Count;
        }

        ApplyPageCountDelta(pageCountDelta);
        foreach (var (pageIndex, page) in toRelease)
            ReleasePageOwnership(pageIndex, page, true);
    }

    private void ReleasePageOwnership(uint pageIndex, ResidentPageRecord pageRecord, bool notify)
    {
        if (notify)
            _pageBindingChanged?.Invoke(pageIndex, pageRecord.Ptr, IntPtr.Zero);

        if (pageRecord.MappingReleaseOwner != null && pageRecord.MappingReleaseRecord != null)
            pageRecord.MappingReleaseOwner.ReleaseInstalledMappingPage(pageRecord.MappingReleaseRecord);

        _memoryContext.HostPages.UnbindOwnerRoot(pageRecord.Ptr, _ownerBindingFactory(pageIndex));
        _memoryContext.HostPages.TryRemoveIfUnused(pageRecord.Ptr);
    }

    private static ResidentPageRecord CreateVmPage(HostPageRef hostPage, MappingBackedInode? releaseOwner = null,
        InodePageRecord? releaseRecord = null)
    {
        return new ResidentPageRecord
        {
            Ptr = hostPage.Ptr,
            HostPage = hostPage,
            MappingReleaseOwner = releaseOwner,
            MappingReleaseRecord = releaseRecord
        };
    }

    private static void Touch(ResidentPageRecord pageRecord)
    {
        Touch(pageRecord, MonotonicTime.GetTimestamp());
    }

    private static void Touch(ResidentPageRecord pageRecord, long accessTimestamp)
    {
        var hostPage = pageRecord.HostPage;
        hostPage.LastAccessTimestamp = accessTimestamp;
    }

    private HostPageRef EnsureHostPageRegistered(IntPtr ptr, HostPageKind hostPageKind,
        ref BackingPageHandle backingPageHandle)
    {
        if (ptr == IntPtr.Zero)
            throw new ArgumentException("Host page pointer must be non-zero.", nameof(ptr));

        if (!backingPageHandle.IsValid)
            return _memoryContext.HostPages.GetOrCreate(ptr, hostPageKind);

        if (backingPageHandle.Pointer != ptr)
            throw new InvalidOperationException("Backing handle pointer does not match host page pointer.");

        return _memoryContext.HostPages.CreateWithBacking(ref backingPageHandle, hostPageKind);
    }
}

internal readonly struct ResidentPageRecord
{
    public required IntPtr Ptr { get; init; }
    public required HostPageRef HostPage { get; init; }
    public MappingBackedInode? MappingReleaseOwner { get; init; }
    public InodePageRecord? MappingReleaseRecord { get; init; }
    // This diagnostic identity belongs to the file backing, not to its resident slot.
    public FilePageIdentity FileIdentity => MappingReleaseRecord?.FileIdentity ??
        MappingReleaseOwner?.GetFilePageIdentity(HostPage.OwnerPageIndex) ?? default;

    public bool Dirty
    {
        get
        {
            var hostPage = HostPage;
            return hostPage.Dirty;
        }
        set
        {
            var hostPage = HostPage;
            hostPage.Dirty = value;
        }
    }

    public bool Uptodate
    {
        get
        {
            var hostPage = HostPage;
            return hostPage.Uptodate;
        }
        set
        {
            var hostPage = HostPage;
            hostPage.Uptodate = value;
        }
    }

    public bool Writeback
    {
        get
        {
            var hostPage = HostPage;
            return hostPage.Writeback;
        }
        set
        {
            var hostPage = HostPage;
            hostPage.Writeback = value;
        }
    }

    public int MapCount
    {
        get
        {
            var hostPage = HostPage;
            return hostPage.MapCount;
        }
        set
        {
            var hostPage = HostPage;
            hostPage.MapCount = value;
        }
    }

    public int PinCount
    {
        get
        {
            var hostPage = HostPage;
            return hostPage.PinCount;
        }
        set
        {
            var hostPage = HostPage;
            hostPage.PinCount = value;
        }
    }

    public long LastAccessTimestamp
    {
        get
        {
            var hostPage = HostPage;
            return hostPage.LastAccessTimestamp;
        }
        set
        {
            var hostPage = HostPage;
            hostPage.LastAccessTimestamp = value;
        }
    }
}

public readonly record struct VmPageState(uint PageIndex, IntPtr Ptr, bool Dirty, long LastAccessTimestamp)
{
}
