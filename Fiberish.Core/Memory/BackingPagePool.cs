using System.Numerics;
using System.Runtime.InteropServices;
using Fiberish.Native;
#if FIBER_AARCH64_SMP
using System.Collections.Concurrent;
#endif

namespace Fiberish.Memory;

public enum AllocationClass
{
    Anonymous,
    Cow,
    PageCache,
    Readahead,
    KernelInternal
}

public enum AllocationSource
{
    Unknown,
    AnonFault,
    CowFirstPrivate,
    CowReplacePrivate
}

public readonly record struct AllocationClassStat(
    AllocationClass Class,
    long AllocatedPages,
    long FreedPages,
    long LivePages);

public readonly record struct AllocationSourceStat(
    AllocationSource Source,
    long AllocatedPages,
    long FreedPages,
    long LivePages);

#if FIBER_AARCH64_SMP
public readonly record struct DemandZeroPreparationStats(long Prepared, long Committed, long Discarded);
#endif

public sealed class BackingPagePool : IDisposable, IBackingPageHandleReleaseOwner
{
    // Maximum extent of a single pooled allocation (not a cross-allocation span).
    internal const int PooledSegmentBytes = 4 * 1024 * 1024;
    private const int PooledSegmentPageCount = PooledSegmentBytes / LinuxConstants.PageSize;
    private const int PooledReleaseTokenCountsBitCount = 1;
    private const int PooledReleaseTokenSourceBitCount = 2;
    private const int PooledReleaseTokenClassBitCount = 3;
    private const int PooledReleaseTokenPageIndexBitCount = 10;
    private const int PooledReleaseTokenCountsShift = 0;
    private const int PooledReleaseTokenSourceShift =
        PooledReleaseTokenCountsShift + PooledReleaseTokenCountsBitCount;
    private const int PooledReleaseTokenClassShift =
        PooledReleaseTokenSourceShift + PooledReleaseTokenSourceBitCount;
    private const int PooledReleaseTokenPageIndexShift =
        PooledReleaseTokenClassShift + PooledReleaseTokenClassBitCount;
    private const int PooledReleaseTokenSegmentIdShift =
        PooledReleaseTokenPageIndexShift + PooledReleaseTokenPageIndexBitCount;
    private const ulong PooledReleaseTokenCountsMask = (1UL << PooledReleaseTokenCountsBitCount) - 1;
    private const ulong PooledReleaseTokenSourceMask = (1UL << PooledReleaseTokenSourceBitCount) - 1;
    private const ulong PooledReleaseTokenClassMask = (1UL << PooledReleaseTokenClassBitCount) - 1;
    private const ulong PooledReleaseTokenPageIndexMask = (1UL << PooledReleaseTokenPageIndexBitCount) - 1;
    private const ulong PooledReleaseTokenSegmentIdMask = (1UL << (64 - PooledReleaseTokenSegmentIdShift)) - 1;

    private readonly MemoryRuntimeContext _memoryContext;
#if FIBER_NATIVE_KERNEL
    private readonly NativeMemoryQuota _quota = new();
#endif
#if !FIBER_NATIVE_KERNEL
    private readonly long[] _allocPagesByClass = new long[Enum.GetValues<AllocationClass>().Length];
    private readonly long[] _allocPagesBySource = new long[Enum.GetValues<AllocationSource>().Length];
    private readonly long[] _freedPagesByClass = new long[Enum.GetValues<AllocationClass>().Length];
    private readonly long[] _freedPagesBySource = new long[Enum.GetValues<AllocationSource>().Length];
#endif
    private readonly Lock _globalLock = new();
#if FIBER_NATIVE_KERNEL
    private readonly NativePageDirectory _nonFullPooledSegments = new();
#else
    private readonly List<SegmentEntry> _nonFullPooledSegments = [];
#endif
    private readonly List<SegmentEntry> _pooledSegments = [];
    private readonly int _pooledHostPageGuestSpan = 1;
    private readonly nuint _pooledHostPageSizeBytes = LinuxConstants.PageSize;
    private readonly Dictionary<long, SegmentEntry> _segments = new();
    private long _createdSegmentCount;
    private long _freedSegmentCount;
    private long _legacyAllocOverQuota;
    private long _nextSegmentId;
    private int _peakPooledSegmentCount;
    private long _strictAllocFail;
    private long _strictAllocReclaimSuccess;
    private long _strictAllocSuccess;
#if !FIBER_NATIVE_KERNEL
    private long _totalAllocatedPages;
#endif
#if FIBER_AARCH64_SMP
#if FIBER_NATIVE_KERNEL
    private readonly Dictionary<ulong, VMAManager.PreparedDemandZeroPage> _readyRoots = [];
#else
    private ConcurrentDictionary<VMAManager.PreparedDemandZeroPage, byte>? _readyDemandZeroReservations;
#endif
    private long _demandZeroPrepared;
    private long _demandZeroCommitted;
    private long _demandZeroDiscarded;
    private long _parallelDemandZeroFaults;
    private long _sharedParallelDemandZeroFaults;
#endif

    public BackingPagePool(MemoryRuntimeContext memoryContext)
    {
        ArgumentNullException.ThrowIfNull(memoryContext);
        _memoryContext = memoryContext;

        var hostPageSize = Math.Max(LinuxConstants.PageSize, _memoryContext.HostMemoryMapGeometry.HostPageSize);
        if (hostPageSize % LinuxConstants.PageSize == 0)
        {
            _pooledHostPageSizeBytes = checked((nuint)hostPageSize);
            _pooledHostPageGuestSpan = hostPageSize / LinuxConstants.PageSize;
        }
    }

#if FIBER_NATIVE_KERNEL
    public long MemoryQuotaBytes
    {
        get => _quota.Bytes;
        set => _quota.Bytes = value;
    }
#else
    public long MemoryQuotaBytes
    {
        get => Interlocked.Read(ref field);
        set => Interlocked.Exchange(ref field, value);
    } = 2L * 1024 * 1024 * 1024;
#endif

    public long GetAllocatedPageCount()
    {
#if FIBER_NATIVE_KERNEL
        lock (_globalLock) return _nonFullPooledSegments.Anonymous;
#else
        return Interlocked.Read(ref _totalAllocatedPages);
#endif
    }

    public long GetAllocatedBytes()
    {
        return GetAllocatedPageCount() * LinuxConstants.PageSize;
    }

    public IReadOnlyList<AllocationClassStat> GetAllocationClassStats()
    {
        var classes = Enum.GetValues<AllocationClass>();
        var stats = new List<AllocationClassStat>(classes.Length);
        foreach (var cls in classes)
        {
            var idx = (int)cls;
#if FIBER_NATIVE_KERNEL
            long allocated, freed;
            lock (_globalLock) { allocated = _nonFullPooledSegments.Stat(0, idx, false); freed = _nonFullPooledSegments.Stat(0, idx, true); }
#else
            var allocated = Interlocked.Read(ref _allocPagesByClass[idx]);
            var freed = Interlocked.Read(ref _freedPagesByClass[idx]);
#endif
            stats.Add(new AllocationClassStat(cls, allocated, freed, Math.Max(0, allocated - freed)));
        }

        return stats;
    }

    public string GetAllocationClassStatsSummary()
    {
        var stats = GetAllocationClassStats();
        return string.Join(", ",
            stats.Select(s =>
                $"{s.Class}:live={s.LivePages},alloc={s.AllocatedPages},free={s.FreedPages}"));
    }

    public IReadOnlyList<AllocationSourceStat> GetAllocationSourceStats()
    {
        var sources = Enum.GetValues<AllocationSource>();
        var stats = new List<AllocationSourceStat>(sources.Length);
        foreach (var source in sources)
        {
            var idx = (int)source;
#if FIBER_NATIVE_KERNEL
            long allocated, freed;
            lock (_globalLock) { allocated = _nonFullPooledSegments.Stat(1, idx, false); freed = _nonFullPooledSegments.Stat(1, idx, true); }
#else
            var allocated = Interlocked.Read(ref _allocPagesBySource[idx]);
            var freed = Interlocked.Read(ref _freedPagesBySource[idx]);
#endif
            stats.Add(new AllocationSourceStat(source, allocated, freed, Math.Max(0, allocated - freed)));
        }

        return stats;
    }

    public BackingPagePoolSegmentStatsSnapshot CaptureSegmentStats()
    {
        lock (_globalLock)
        {
            long livePages = 0;
            var emptySegments = 0;
            var fullSegments = 0;
            foreach (var segment in _pooledSegments)
            {
                livePages += segment.LivePages;
                if (segment.LivePages == 0)
                    emptySegments++;
                if (segment.LivePages >= segment.PageCount)
                    fullSegments++;
            }

            var segmentCount = _pooledSegments.Count;
            long reservedBytes = 0;
            long reservedPages = 0;
            foreach (var segment in _pooledSegments)
            {
                reservedBytes += checked((long)segment.Reservation.Size);
                reservedPages += segment.PageCount;
            }
            return new BackingPagePoolSegmentStatsSnapshot(
                segmentCount,
                _nonFullPooledSegments.Count,
                emptySegments,
                fullSegments,
                reservedBytes,
                livePages,
                Math.Max(0, reservedPages - livePages),
                Interlocked.Read(ref _createdSegmentCount),
                Interlocked.Read(ref _freedSegmentCount),
                Volatile.Read(ref _peakPooledSegmentCount));
        }
    }

    public BackingPageHandle AllocAnonPage(
        AllocationClass allocationClass = AllocationClass.KernelInternal,
        AllocationSource allocationSource = AllocationSource.Unknown)
    {
        ValidateAnonAllocationClass(allocationClass);
#if FIBER_NATIVE_KERNEL
        var overQuota = MemoryQuotaBytes > 0 &&
                        !_quota.Capacity(_memoryContext.GetTotalTrackedBytes(), LinuxConstants.PageSize);
#else
        var overQuota = MemoryQuotaBytes > 0 &&
                        _memoryContext.GetTotalTrackedBytes() + LinuxConstants.PageSize > MemoryQuotaBytes;
#endif
        if (!TryAllocatePooledPageCore(allocationClass, allocationSource, true, out var handle))
            return default;

        if (overQuota) Interlocked.Increment(ref _legacyAllocOverQuota);
        return handle;
    }

    public bool TryAllocAnonPageMayFail(
        out BackingPageHandle handle,
        AllocationClass allocationClass,
        AllocationSource allocationSource = AllocationSource.Unknown)
    {
        ValidateAnonAllocationClass(allocationClass);
        return TryAllocatePooledPageStrictCore(out handle, allocationClass, allocationSource, true, true);
    }

#if FIBER_AARCH64_SMP
#if FIBER_NATIVE_KERNEL
    internal void TrackReadyDemandZeroPage(VMAManager.PreparedDemandZeroPage reservation)
    {
        lock (_globalLock)
        {
            if (reservation.QuotaId != 0) return;
            _readyRoots.EnsureCapacity(checked(_readyRoots.Count + 1));
            var id = _quota.Track();
            if (id == 0) throw new OverflowException("Demand-zero reservation identifiers exhausted.");
            _readyRoots.Add(id, reservation);
            reservation.QuotaId = id;
            Interlocked.Increment(ref _demandZeroPrepared);
        }
    }

    internal void UntrackReadyDemandZeroPage(VMAManager.PreparedDemandZeroPage reservation)
    {
        lock (_globalLock)
        {
            if (reservation.QuotaId == 0) return;
            if (!_quota.Untrack(reservation.QuotaId) || !_readyRoots.Remove(reservation.QuotaId))
                throw new InvalidOperationException("Demand-zero reservation lost its quota registration.");
            reservation.QuotaId = 0;
        }
    }
#else
    internal void TrackReadyDemandZeroPage(VMAManager.PreparedDemandZeroPage reservation)
    {
        if (LazyInitializer.EnsureInitialized(ref _readyDemandZeroReservations).TryAdd(reservation, 0))
            Interlocked.Increment(ref _demandZeroPrepared);
    }

    internal void UntrackReadyDemandZeroPage(VMAManager.PreparedDemandZeroPage reservation) =>
        _readyDemandZeroReservations?.TryRemove(reservation, out _);

#endif

    internal void RecordDemandZeroCommit(bool committed)
    {
        if (committed)
        {
            Interlocked.Increment(ref _demandZeroCommitted);
            Interlocked.Increment(ref _strictAllocSuccess);
        }
        else
            Interlocked.Increment(ref _demandZeroDiscarded);
    }

    public DemandZeroPreparationStats GetDemandZeroPreparationStats() => new(
        Interlocked.Read(ref _demandZeroPrepared), Interlocked.Read(ref _demandZeroCommitted),
        Interlocked.Read(ref _demandZeroDiscarded));

    internal void RecordParallelDemandZeroFault(bool shared)
    {
        if (shared) Interlocked.Increment(ref _sharedParallelDemandZeroFaults);
        else Interlocked.Increment(ref _parallelDemandZeroFaults);
        Interlocked.Increment(ref _strictAllocSuccess);
    }

    public long GetParallelDemandZeroFaults() =>
        Interlocked.Read(ref _parallelDemandZeroFaults) + GetSharedParallelDemandZeroFaults();

    public long GetSharedParallelDemandZeroFaults() => Interlocked.Read(ref _sharedParallelDemandZeroFaults);

#if !FIBER_NATIVE_KERNEL
    private void ReleaseReadyDemandZeroPagesForQuota()
    {
        var ready = Volatile.Read(ref _readyDemandZeroReservations);
        if (ready == null) return;
        foreach (var reservation in ready)
        {
            reservation.Key.Discard();
            if (HasQuotaCapacity()) break;
        }
    }

#endif
    internal bool TryReserveDemandZeroPage(out BackingPageHandle handle)
    {
        lock (_globalLock)
        {
            handle = default;
            // Worker faults must not invoke reclaim. Keep the quota check and
            // charge in the same critical section for concurrent reservations.
            if (!HasQuotaCapacity()) return false;
            return TryAllocatePooledPageLocked(AllocationClass.Cow, AllocationSource.CowFirstPrivate, true,
                out handle);
        }
    }
#endif

    internal BackingPageHandle AllocatePoolBackedPage(
        AllocationClass allocationClass = AllocationClass.PageCache,
        AllocationSource allocationSource = AllocationSource.Unknown)
    {
        return TryAllocatePooledPageCore(allocationClass, allocationSource, false, out var handle)
            ? handle
            : default;
    }

    internal bool TryAllocatePoolBackedPageStrict(
        out BackingPageHandle handle,
        AllocationClass allocationClass = AllocationClass.PageCache,
        AllocationSource allocationSource = AllocationSource.Unknown)
    {
        return TryAllocatePooledPageStrictCore(out handle, allocationClass, allocationSource, false, false);
    }

    internal static long CreatePooledReleaseToken(long segmentId, int pageIndex,
        AllocationClass allocationClass, AllocationSource allocationSource,
        bool countsTowardAnonymousAllocationTotals)
    {
        if (segmentId <= 0 || (ulong)segmentId > PooledReleaseTokenSegmentIdMask)
            throw new ArgumentOutOfRangeException(nameof(segmentId), segmentId,
                "Pooled segment id does not fit inside the packed release token.");
        if ((uint)pageIndex > PooledReleaseTokenPageIndexMask)
            throw new ArgumentOutOfRangeException(nameof(pageIndex), pageIndex,
                "Pooled page index does not fit inside the packed release token.");
        if ((ulong)(uint)allocationClass > PooledReleaseTokenClassMask)
            throw new ArgumentOutOfRangeException(nameof(allocationClass), allocationClass,
                "Allocation class does not fit inside the packed release token.");
        if ((ulong)(uint)allocationSource > PooledReleaseTokenSourceMask)
            throw new ArgumentOutOfRangeException(nameof(allocationSource), allocationSource,
                "Allocation source does not fit inside the packed release token.");

        var rawToken =
            ((ulong)segmentId << PooledReleaseTokenSegmentIdShift) |
            ((ulong)(uint)pageIndex << PooledReleaseTokenPageIndexShift) |
            ((ulong)(uint)allocationClass << PooledReleaseTokenClassShift) |
            ((ulong)(uint)allocationSource << PooledReleaseTokenSourceShift) |
            ((countsTowardAnonymousAllocationTotals ? 1UL : 0UL) << PooledReleaseTokenCountsShift);
        return unchecked((long)rawToken);
    }

    // A contiguous native span must stay inside a single pool allocation.
    internal static bool SamePooledSegment(long firstToken, long secondToken)
        => ((ulong)firstToken >> PooledReleaseTokenSegmentIdShift) ==
           ((ulong)secondToken >> PooledReleaseTokenSegmentIdShift);

    private static PooledReleaseToken DecodePooledReleaseToken(long releaseToken)
    {
        var rawToken = unchecked((ulong)releaseToken);
        return new PooledReleaseToken(
            (long)((rawToken >> PooledReleaseTokenSegmentIdShift) & PooledReleaseTokenSegmentIdMask),
            (int)((rawToken >> PooledReleaseTokenPageIndexShift) & PooledReleaseTokenPageIndexMask),
            (AllocationClass)((rawToken >> PooledReleaseTokenClassShift) & PooledReleaseTokenClassMask),
            (AllocationSource)((rawToken >> PooledReleaseTokenSourceShift) & PooledReleaseTokenSourceMask),
            ((rawToken >> PooledReleaseTokenCountsShift) & PooledReleaseTokenCountsMask) != 0);
    }

    internal void ReleasePooledPage(IntPtr ptr, long segmentId, int pageIndex,
        AllocationClass allocationClass, AllocationSource allocationSource,
        bool countsTowardAnonymousAllocationTotals)
    {
        if (ptr == IntPtr.Zero)
            return;

        lock (_globalLock)
        {
            if (!_segments.TryGetValue(segmentId, out var segment))
                throw new InvalidOperationException($"Unknown anonymous pooled segment {segmentId} for 0x{ptr.ToInt64():X}.");

#if !FIBER_NATIVE_KERNEL
            if (segment.PoolBitmap == null)
                throw new InvalidOperationException($"Anonymous pooled segment {segmentId} is missing its bitmap.");
#endif

            var expectedPtr = segment.BasePtr + pageIndex * LinuxConstants.PageSize;
            if (expectedPtr != ptr)
                throw new InvalidOperationException(
                    $"Anonymous pooled page handle mismatch: segment={segmentId}, index={pageIndex}, expected=0x{expectedPtr.ToInt64():X}, actual=0x{ptr.ToInt64():X}.");

            var wasFull = segment.LivePages >= segment.PageCount;
#if FIBER_NATIVE_KERNEL
            var releaseResult = segment.NativeState!.Release(pageIndex, allocationClass, allocationSource, countsTowardAnonymousAllocationTotals);
            if (releaseResult < 0)
                throw new InvalidOperationException($"Anonymous pooled page {pageIndex} is not allocated in segment {segmentId}.");
            var hostPageBecameEmpty = releaseResult != 0;
            _nonFullPooledSegments.Account(allocationClass, allocationSource, countsTowardAnonymousAllocationTotals, true);
#else
            var hostPageBecameEmpty = DecrementHostPageLiveCountLocked(segment, pageIndex);
#endif
            unsafe
            {
                new Span<byte>((void*)ptr, LinuxConstants.PageSize).Clear();
            }

#if !FIBER_NATIVE_KERNEL
            ClearPoolBit(segment, pageIndex);
#endif
            if (segment.LivePages > 0)
                segment.LivePages--;
            if (segment.LivePages == 0)
            {
                FreePooledSegmentLocked(segment);
            }
            else
            {
                if (hostPageBecameEmpty)
                    _ = TryAdviseUnusedHostPageLocked(segment, pageIndex);
                if (wasFull)
                    AddNonFullSegmentLocked(segment);
            }
        }

#if !FIBER_NATIVE_KERNEL
        if (countsTowardAnonymousAllocationTotals)
            Interlocked.Decrement(ref _totalAllocatedPages);
        Interlocked.Increment(ref _freedPagesByClass[(int)allocationClass]);
        Interlocked.Increment(ref _freedPagesBySource[(int)allocationSource]);
#endif
    }

    void IBackingPageHandleReleaseOwner.ReleaseBackingPageHandle(IntPtr pointer, long releaseToken)
    {
        var pooledRelease = DecodePooledReleaseToken(releaseToken);
        ReleasePooledPage(pointer, pooledRelease.SegmentId, pooledRelease.PageIndex, pooledRelease.AllocationClass,
            pooledRelease.AllocationSource, pooledRelease.CountsTowardAnonymousAllocationTotals);
    }

    public void Dispose()
    {
        lock (_globalLock)
        {
            foreach (var segment in _pooledSegments)
            {
#if FIBER_NATIVE_KERNEL
                segment.NativeState?.Dispose();
#endif
                ReleasePooledSegmentMemory(segment);
            }

            _pooledSegments.Clear();
            _nonFullPooledSegments.Clear();
            _segments.Clear();
        }
    }

    private bool TryAllocatePooledPageStrictCore(
        out BackingPageHandle handle,
        AllocationClass allocationClass,
        AllocationSource allocationSource,
        bool countsTowardAnonymousAllocationTotals,
        bool recordStrictAnonStats)
    {
        handle = default;
        var reclaimed = false;
#if FIBER_NATIVE_KERNEL
        NativeMemoryQuota.Cursor cursor = default;
        while (true)
        {
#if FIBER_AARCH64_SMP
            VMAManager.PreparedDemandZeroPage? victim = null;
#endif
            lock (_globalLock)
            {
                var action = _quota.Step(_memoryContext.GetTotalTrackedBytes(), LinuxConstants.PageSize, ref cursor);
                if (action == NativeMemoryQuota.Action.Allocate)
                {
                    // Serialize the limit check with the backing-page charge.
                    TryAllocatePooledPageLocked(allocationClass, allocationSource, countsTowardAnonymousAllocationTotals,
                        out handle);
                    break;
                }
                if (action == NativeMemoryQuota.Action.Fail) break;
#if FIBER_AARCH64_SMP
                if (action == NativeMemoryQuota.Action.Discard) victim = _readyRoots[cursor.Victim];
#endif
            }
#if FIBER_AARCH64_SMP
            if (victim != null)
            {
                victim.Discard();
                continue;
            }
#endif
            reclaimed = _memoryContext.MemoryPressure.TryReclaimForAllocation(
                LinuxConstants.PageSize, allocationClass, allocationSource) > 0;
        }
#else
        var hasCapacity = HasQuotaCapacity();
#if FIBER_AARCH64_SMP
        // Unpublished first-write reservations can be dropped before reclaim.
        // Workers still preparing their bytes have not published a reclaimable handle.
        if (!hasCapacity)
        {
            ReleaseReadyDemandZeroPagesForQuota();
            hasCapacity = HasQuotaCapacity();
        }
#endif
        if (!hasCapacity)
        {
            reclaimed = _memoryContext.MemoryPressure.TryReclaimForAllocation(
                LinuxConstants.PageSize,
                allocationClass,
                allocationSource) > 0;

            if (!HasQuotaCapacity())
            {
                if (recordStrictAnonStats)
                    Interlocked.Increment(ref _strictAllocFail);
                return false;
            }
        }

        if (!TryAllocatePooledPageCore(allocationClass, allocationSource, countsTowardAnonymousAllocationTotals,
                out handle))
        {
            if (recordStrictAnonStats)
                Interlocked.Increment(ref _strictAllocFail);
            return false;
        }

#endif
        if (!handle.IsValid)
        {
            if (recordStrictAnonStats)
                Interlocked.Increment(ref _strictAllocFail);
            return false;
        }

        if (recordStrictAnonStats)
            if (reclaimed)
                Interlocked.Increment(ref _strictAllocReclaimSuccess);
            else
                Interlocked.Increment(ref _strictAllocSuccess);
        return true;
    }

    private bool TryAllocatePooledPageCore(AllocationClass allocationClass,
        AllocationSource allocationSource, bool countsTowardAnonymousAllocationTotals, out BackingPageHandle handle)
    {
        lock (_globalLock)
            return TryAllocatePooledPageLocked(allocationClass, allocationSource, countsTowardAnonymousAllocationTotals,
                out handle);
    }

    private bool TryAllocatePooledPageLocked(AllocationClass allocationClass,
        AllocationSource allocationSource, bool countsTowardAnonymousAllocationTotals, out BackingPageHandle handle)
    {
        while (_nonFullPooledSegments.Count > 0)
        {
#if FIBER_NATIVE_KERNEL
            var segment = _segments[_nonFullPooledSegments.Last];
#else
            var segment = _nonFullPooledSegments[^1];
#endif
            if (TryAllocateFromPoolSegmentLocked(segment, allocationClass, allocationSource,
                    countsTowardAnonymousAllocationTotals, out handle))
                return true;

            RemoveNonFullSegmentLocked(segment);
        }

        var created = CreatePooledSegmentLocked();
        if (created != null &&
            TryAllocateFromPoolSegmentLocked(created, allocationClass, allocationSource,
                countsTowardAnonymousAllocationTotals, out handle))
            return true;

        handle = default;
        return false;
    }

    private SegmentEntry? CreatePooledSegmentLocked()
    {
        var reservation = PooledSegmentMemory.Allocate(PooledSegmentBytes);
        if (!reservation.IsAllocated)
            return null;

        if (!reservation.IsZeroInitialized)
            unsafe
            {
                new Span<byte>((void*)reservation.BasePtr, PooledSegmentBytes).Clear();
            }

        var segment = new SegmentEntry
        {
            SegmentId = Interlocked.Increment(ref _nextSegmentId),
            Reservation = reservation,
            PageCount = PooledSegmentPageCount,
            LivePages = 0,
#if FIBER_NATIVE_KERNEL
            NativeState = new NativePageSegment(PooledSegmentPageCount, _pooledHostPageGuestSpan)
#else
            HostPageLiveCounts = new ushort[GetHostPageCount(PooledSegmentPageCount)],
            PoolBitmap = new ulong[(PooledSegmentPageCount + 63) / 64]
#endif
        };
        _segments[segment.SegmentId] = segment;
        _pooledSegments.Add(segment);
        Interlocked.Increment(ref _createdSegmentCount);
        UpdatePeakPooledSegmentCount(_pooledSegments.Count);
        AddNonFullSegmentLocked(segment);
        return segment;
    }

    private static void ReleasePooledSegmentMemory(SegmentEntry segment)
    {
        PooledSegmentMemory.Free(segment.Reservation);
    }

    private bool TryAllocateFromPoolSegmentLocked(SegmentEntry segment, AllocationClass allocationClass,
        AllocationSource allocationSource, bool countsTowardAnonymousAllocationTotals, out BackingPageHandle handle)
    {
#if FIBER_NATIVE_KERNEL
        if (segment.LivePages >= segment.PageCount)
#else
        if (segment.PoolBitmap == null || segment.LivePages >= segment.PageCount)
#endif
        {
            handle = default;
            return false;
        }

#if FIBER_NATIVE_KERNEL
        var pageIndex = segment.NativeState!.Allocate(allocationClass, allocationSource, countsTowardAnonymousAllocationTotals);
#else
        var pageIndex = FindFirstAvailablePageIndexLocked(segment);
#endif
        if (pageIndex < 0 || pageIndex >= segment.PageCount)
        {
            handle = default;
            return false;
        }

#if !FIBER_NATIVE_KERNEL
        SetPoolBit(segment, pageIndex);
        IncrementHostPageLiveCountLocked(segment, pageIndex);
#endif
        segment.LivePages++;
        if (segment.LivePages >= segment.PageCount)
            RemoveNonFullSegmentLocked(segment);

        var pagePtr = segment.BasePtr + pageIndex * LinuxConstants.PageSize;
#if FIBER_NATIVE_KERNEL
        _nonFullPooledSegments.Account(allocationClass, allocationSource, countsTowardAnonymousAllocationTotals, false);
#else
        if (countsTowardAnonymousAllocationTotals)
            Interlocked.Increment(ref _totalAllocatedPages);
        Interlocked.Increment(ref _allocPagesByClass[(int)allocationClass]);
        Interlocked.Increment(ref _allocPagesBySource[(int)allocationSource]);
#endif
        handle = BackingPageHandle.CreatePooled(this, pagePtr, segment.SegmentId, pageIndex, allocationClass,
            allocationSource, countsTowardAnonymousAllocationTotals);
        return true;
    }

    private int FindFirstAvailablePageIndexLocked(SegmentEntry segment)
    {
        var bitmap = segment.PoolBitmap;
        if (bitmap == null || bitmap.Length == 0)
            return -1;

        var startWordIndex = segment.NextFreeWordHint;
        if ((uint)startWordIndex >= (uint)bitmap.Length)
            startWordIndex = 0;

        for (var pass = 0; pass < 2; pass++)
        {
            var start = pass == 0 ? startWordIndex : 0;
            var end = pass == 0 ? bitmap.Length : startWordIndex;
            for (var wordIndex = start; wordIndex < end; wordIndex++)
            {
                var available = ~bitmap[wordIndex];
                while (available != 0)
                {
                    var bitIndex = BitOperations.TrailingZeroCount(available);
                    var candidate = wordIndex * 64 + bitIndex;
                    if (candidate < segment.PageCount)
                        return candidate;
                    available &= available - 1;
                }
            }
        }

        return -1;
    }

    private static int FindFirstZeroUniversal(ReadOnlySpan<ulong> data, int startWordIndex = 0)
    {
        if (data.Length == 0)
            return -1;

        if ((uint)startWordIndex >= (uint)data.Length)
            startWordIndex = 0;

        if (startWordIndex > 0)
        {
            var tailResult = FindFirstZeroUniversalCore(data.Slice(startWordIndex));
            if (tailResult >= 0)
                return startWordIndex * 64 + tailResult;
        }

        if (startWordIndex == 0)
            return FindFirstZeroUniversalCore(data);

        return FindFirstZeroUniversalCore(data[..startWordIndex]);
    }

    private static int FindFirstZeroUniversalCore(ReadOnlySpan<ulong> data)
    {
        var vCount = Vector<ulong>.Count;
        var i = 0;

        for (; i <= data.Length - vCount; i += vCount)
        {
            var vector = new Vector<ulong>(data.Slice(i, vCount));
            var inverted = Vector.OnesComplement(vector);

            if (inverted != Vector<ulong>.Zero)
                for (var j = 0; j < vCount; j++)
                    if (inverted[j] != 0)
                        return (i + j) * 64 + BitOperations.TrailingZeroCount(inverted[j]);
        }

        for (; i < data.Length; i++)
            if (data[i] != ulong.MaxValue)
                return i * 64 + BitOperations.TrailingZeroCount(~data[i]);

        return -1;
    }

    private static void SetPoolBit(SegmentEntry segment, int pageIndex)
    {
        var wordIndex = pageIndex >> 6;
        var bitIndex = pageIndex & 63;
        var bitmap = segment.PoolBitmap!;
        bitmap[wordIndex] |= 1UL << bitIndex;
        segment.NextFreeWordHint = bitmap[wordIndex] == ulong.MaxValue
            ? wordIndex + 1 < bitmap.Length ? wordIndex + 1 : 0
            : wordIndex;
    }

    private static void ClearPoolBit(SegmentEntry segment, int pageIndex)
    {
        var wordIndex = pageIndex >> 6;
        var bitIndex = pageIndex & 63;
        segment.PoolBitmap![wordIndex] &= ~(1UL << bitIndex);
        segment.NextFreeWordHint = wordIndex;
    }

    private void IncrementHostPageLiveCountLocked(SegmentEntry segment, int pageIndex)
    {
        var hostPageLiveCounts = segment.HostPageLiveCounts;
        if (hostPageLiveCounts == null)
            throw new InvalidOperationException($"Anonymous pooled segment {segment.SegmentId} is missing host-page counters.");

        var hostPageIndex = GetHostPageIndex(pageIndex);
        if ((uint)hostPageIndex >= (uint)hostPageLiveCounts.Length)
            throw new InvalidOperationException(
                $"Anonymous pooled page host-page index out of range: segment={segment.SegmentId}, pageIndex={pageIndex}, hostPageIndex={hostPageIndex}.");

        checked
        {
            hostPageLiveCounts[hostPageIndex]++;
        }
    }

    private bool DecrementHostPageLiveCountLocked(SegmentEntry segment, int pageIndex)
    {
        var hostPageLiveCounts = segment.HostPageLiveCounts;
        if (hostPageLiveCounts == null)
            throw new InvalidOperationException($"Anonymous pooled segment {segment.SegmentId} is missing host-page counters.");

        var hostPageIndex = GetHostPageIndex(pageIndex);
        if ((uint)hostPageIndex >= (uint)hostPageLiveCounts.Length)
            throw new InvalidOperationException(
                $"Anonymous pooled page host-page index out of range: segment={segment.SegmentId}, pageIndex={pageIndex}, hostPageIndex={hostPageIndex}.");
        if (hostPageLiveCounts[hostPageIndex] == 0)
            throw new InvalidOperationException(
                $"Anonymous pooled page host-page counter underflow: segment={segment.SegmentId}, pageIndex={pageIndex}, hostPageIndex={hostPageIndex}.");

        hostPageLiveCounts[hostPageIndex]--;
        return hostPageLiveCounts[hostPageIndex] == 0;
    }

    private bool TryAdviseUnusedHostPageLocked(SegmentEntry segment, int pageIndex)
    {
        var hostPageStart = GetHostPageStart(segment, pageIndex);
        return PooledSegmentMemory.TryAdviseUnused(
            segment.Reservation,
            hostPageStart,
            _pooledHostPageSizeBytes);
    }

    private void FreePooledSegmentLocked(SegmentEntry segment)
    {
        RemoveNonFullSegmentLocked(segment);
        _segments.Remove(segment.SegmentId);
        _pooledSegments.Remove(segment);
        segment.HostPageLiveCounts = null;
        segment.PoolBitmap = null;
#if FIBER_NATIVE_KERNEL
        segment.NativeState?.Dispose();
#endif
        Interlocked.Increment(ref _freedSegmentCount);
        ReleasePooledSegmentMemory(segment);
    }

    private void UpdatePeakPooledSegmentCount(int currentCount)
    {
        while (true)
        {
            var peak = Volatile.Read(ref _peakPooledSegmentCount);
            if (currentCount <= peak)
                return;
            if (Interlocked.CompareExchange(ref _peakPooledSegmentCount, currentCount, peak) == peak)
                return;
        }
    }

    private void AddNonFullSegmentLocked(SegmentEntry segment)
    {
#if FIBER_NATIVE_KERNEL
        _nonFullPooledSegments.Add(segment.SegmentId);
#else
        if (segment.NonFullListIndex >= 0)
            return;

        segment.NonFullListIndex = _nonFullPooledSegments.Count;
        _nonFullPooledSegments.Add(segment);
#endif
    }

    private void RemoveNonFullSegmentLocked(SegmentEntry segment)
    {
#if FIBER_NATIVE_KERNEL
        _nonFullPooledSegments.Remove(segment.SegmentId);
#else
        var index = segment.NonFullListIndex;
        if (index < 0)
            return;

        var lastIndex = _nonFullPooledSegments.Count - 1;
        var last = _nonFullPooledSegments[lastIndex];
        _nonFullPooledSegments[index] = last;
        last.NonFullListIndex = index;
        _nonFullPooledSegments.RemoveAt(lastIndex);
        segment.NonFullListIndex = -1;
#endif
    }

    private bool HasQuotaCapacity()
    {
#if FIBER_NATIVE_KERNEL
        if (MemoryQuotaBytes <= 0) return true;
        return _quota.Capacity(_memoryContext.GetTotalTrackedBytes(), LinuxConstants.PageSize);
#else
        if (MemoryQuotaBytes <= 0) return true;
        var next = _memoryContext.GetTotalTrackedBytes() + LinuxConstants.PageSize;
        return next <= MemoryQuotaBytes;
#endif
    }

    private int GetHostPageIndex(int logicalPageIndex)
    {
        return logicalPageIndex / _pooledHostPageGuestSpan;
    }

    private int GetHostPageCount(int logicalPageCount)
    {
        if (logicalPageCount <= 0)
            return 0;

        return checked(GetHostPageIndex(logicalPageCount - 1) + 1);
    }

    private nint GetHostPageStart(SegmentEntry segment, int logicalPageIndex)
    {
        var hostPageByteOffset = checked(GetHostPageIndex(logicalPageIndex) * (int)_pooledHostPageSizeBytes);
        return segment.BasePtr + hostPageByteOffset;
    }

    private static void ValidateAnonAllocationClass(AllocationClass allocationClass)
    {
        if (allocationClass is AllocationClass.PageCache or AllocationClass.Readahead)
            throw new InvalidOperationException(
                $"{allocationClass} pages must be allocated through inode-managed page backing.");
    }

    private sealed class SegmentEntry
    {
#if FIBER_NATIVE_KERNEL
        public NativePageSegment? NativeState;
#endif
        public ushort[]? HostPageLiveCounts;
        public int LivePages;
        public int NextFreeWordHint;
        public int NonFullListIndex = -1;
        public required int PageCount;
        public ulong[]? PoolBitmap;
        public required PooledSegmentMemoryReservation Reservation;
        public long SegmentId;

        public nint BasePtr => Reservation.BasePtr;
    }

    private readonly record struct PooledReleaseToken(
        long SegmentId,
        int PageIndex,
        AllocationClass AllocationClass,
        AllocationSource AllocationSource,
        bool CountsTowardAnonymousAllocationTotals);
}
