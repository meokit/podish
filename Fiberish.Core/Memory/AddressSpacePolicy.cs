using System.Runtime.CompilerServices;
using Fiberish.Core;
using Fiberish.Native;

namespace Fiberish.Memory;

/// <summary>
///     address_space cache policy manager scoped to a single <see cref="MemoryRuntimeContext"/>.
///     Maintenance runs at syscall safe-points to avoid concurrent VM mutation.
/// </summary>
public sealed class AddressSpacePolicy : IDisposable
{
    public enum AddressSpaceCacheClass
    {
        File,
        Shmem
    }

    private readonly State _state = new();

    public TimeSpan WritebackInterval
    {
#if FIBER_NATIVE_KERNEL
        get => TimeSpan.FromTicks(_state.Native.GetConfig(2));
        set => _state.Native.SetConfig(2, value.Ticks);
#else
        get => _state.WritebackInterval;
        set => _state.WritebackInterval = value;
#endif
    }

    public long HighWatermarkBytes
    {
#if FIBER_NATIVE_KERNEL
        get => _state.Native.GetConfig(0);
        set => _state.Native.SetConfig(0, value);
#else
        get => _state.HighWatermarkBytes;
        set => _state.HighWatermarkBytes = value;
#endif
    }

    public long LowWatermarkBytes
    {
#if FIBER_NATIVE_KERNEL
        get => _state.Native.GetConfig(1);
        set => _state.Native.SetConfig(1, value);
#else
        get => _state.LowWatermarkBytes;
        set => _state.LowWatermarkBytes = value;
#endif
    }

    public void TrackAddressSpace(AddressSpace mapping,
        AddressSpaceCacheClass cacheClass = AddressSpaceCacheClass.File)
    {
        var key = RuntimeHelpers.GetHashCode(mapping);
        var initialPageCount = mapping.PageCount;
        var entry = new TrackedEntry(new WeakReference<AddressSpace>(mapping), cacheClass, initialPageCount);
        TrackedEntry? replaced = null;
        lock (_state.Gate)
        {
            if (_state.TrackedCaches.TryGetValue(key, out var existing) &&
                existing.Cache.TryGetTarget(out var existingCache) &&
                ReferenceEquals(existingCache, mapping))
                return;

            if (_state.TrackedCaches.TryGetValue(key, out existing))
                replaced = existing;
            _state.TrackedCaches[key] = entry;
        }

#if FIBER_NATIVE_KERNEL
        if (replaced != null) _state.Native.Untrack(replaced.Id);
        _state.Native.Track(entry.Id, (int)cacheClass, initialPageCount);
#else
        if (replaced != null)
        {
            var replacedPageCount = Interlocked.Read(ref replaced.PageCount);
            Interlocked.Add(ref _state.TotalTrackedPages, -replacedPageCount);
            if (replaced.Class == AddressSpaceCacheClass.Shmem)
                Interlocked.Add(ref _state.ShmemTrackedPages, -replacedPageCount);
        }

        Interlocked.Add(ref _state.TotalTrackedPages, initialPageCount);
        if (cacheClass == AddressSpaceCacheClass.Shmem)
            Interlocked.Add(ref _state.ShmemTrackedPages, initialPageCount);
#endif

        mapping.SetTrackedPageCountDeltaCallback(delta => OnTrackedPageCountDelta(_state, entry, delta));
    }

    public void MaybeRunMaintenance(VMAManager mm, Engine engine)
    {
        if (engine == null || engine.State == IntPtr.Zero) return;
        var now = DateTime.UtcNow.Ticks;
        // Serialize claiming a due maintenance run.
#if FIBER_NATIVE_KERNEL
        if (!_state.Native.Claim(now, _state.Native.GetConfig(2))) return;
#else
        if (now < Volatile.Read(ref _state.NextMaintenanceTicks)) return;
        lock (_state.Gate)
        {
            if (now < _state.NextMaintenanceTicks) return;
            Volatile.Write(ref _state.NextMaintenanceTicks, now + _state.WritebackInterval.Ticks);
        }

#endif

        try
        {
            ProcessAddressSpaceSync.SyncAllMappedSharedFiles(mm, engine);
        }
        catch
        {
        }

        try
        {
            ReclaimIfNeeded();
        }
        catch
        {
        }
    }

    public AddressSpaceStats GetAddressSpaceStats()
    {
        long dirty = 0;
        lock (_state.Gate)
        {
            var deadKeys = _state.DeadCacheKeysScratch;
            deadKeys.Clear();
            foreach (var (key, entry) in _state.TrackedCaches)
            {
                if (!entry.Cache.TryGetTarget(out var cache))
                {
                    deadKeys.Add(key);
                    continue;
                }

                cache.GetPageStats(out _, out var dirtyPages);
                dirty += dirtyPages;
            }

            RemoveDeadCachesLocked(_state, deadKeys);
        }

#if FIBER_NATIVE_KERNEL
        var (total, shmem, writeback) = _state.Native.Counts();
        return new AddressSpaceStats(total, total - dirty, dirty, shmem, writeback);
#else
        var total = Interlocked.Read(ref _state.TotalTrackedPages);
        var shmem = Interlocked.Read(ref _state.ShmemTrackedPages);
        return new AddressSpaceStats(
            total,
            total - dirty,
            dirty,
            shmem,
            Interlocked.Read(ref _state.WritebackPagesInFlight));
#endif
    }

    public long GetTotalCachedPages()
    {
        return GetTrackedPageCounts().TotalPages;
    }

    public AddressSpaceTrackedPageCounts GetTrackedPageCounts()
    {
#if FIBER_NATIVE_KERNEL
        var (total, shmem, _) = _state.Native.Counts();
        return new AddressSpaceTrackedPageCounts(total, shmem);
#else
        return new AddressSpaceTrackedPageCounts(
            Interlocked.Read(ref _state.TotalTrackedPages),
            Interlocked.Read(ref _state.ShmemTrackedPages));
#endif
    }

    public IReadOnlyList<AddressSpacePageState> GetAddressSpacePageStatesSnapshot()
    {
        var caches = GetLiveCaches(_state);
        if (caches.Count == 0) return Array.Empty<AddressSpacePageState>();

        var states = new List<AddressSpacePageState>();
        foreach (var (cache, cacheClass) in caches)
        {
            var cacheStates = cache.SnapshotPageStates();
            foreach (var state in cacheStates)
                states.Add(new AddressSpacePageState(cacheClass, state.Dirty, state.LastAccessTimestamp));
        }

        return states;
    }

    public void BeginAddressSpaceWriteback(int pages = 1)
    {
#if FIBER_NATIVE_KERNEL
        _state.Native.Writeback(pages, true);
#else
        if (pages <= 0) return;
        Interlocked.Add(ref _state.WritebackPagesInFlight, pages);
#endif
    }

    public void EndAddressSpaceWriteback(int pages = 1)
    {
#if FIBER_NATIVE_KERNEL
        _state.Native.Writeback(pages, false);
#else
        if (pages <= 0) return;
        var current = Interlocked.Add(ref _state.WritebackPagesInFlight, -pages);
        if (current >= 0) return;
        Interlocked.Exchange(ref _state.WritebackPagesInFlight, 0);
#endif
    }

    public long TryReclaimBytes(long targetBytes)
    {
        if (targetBytes <= 0) return 0;
        var caches = GetLiveCaches(_state);
        return ReclaimFromCaches(caches, targetBytes);
    }

    public void Dispose()
    {
        lock (_state.Gate)
        {
            _state.TrackedCaches.Clear();
            _state.DeadCacheKeysScratch.Clear();
#if FIBER_NATIVE_KERNEL
            _state.Native.Reset();
#else
            Volatile.Write(ref _state.NextMaintenanceTicks, 0);
            _state.ShmemTrackedPages = 0;
            _state.TotalTrackedPages = 0;
            _state.WritebackPagesInFlight = 0;
#endif
        }
    }

    private void ReclaimIfNeeded()
    {
        var caches = GetLiveCaches(_state);

        if (caches.Count == 0) return;

#if FIBER_NATIVE_KERNEL
        var targetFree = NativePressure.fk_pressure_target(_state.Native.Counts().Total,
            _state.Native.GetConfig(0), _state.Native.GetConfig(1));
#else
        var totalBytes = Interlocked.Read(ref _state.TotalTrackedPages) * LinuxConstants.PageSize;
        if (totalBytes <= _state.HighWatermarkBytes) return;

        var targetFree = totalBytes - _state.LowWatermarkBytes;
#endif
        if (targetFree <= 0) return;
        ReclaimFromCaches(caches, targetFree);
    }

    private static List<(AddressSpace Cache, AddressSpaceCacheClass Class)> GetLiveCaches(State state)
    {
        lock (state.Gate)
        {
            var caches = new List<(AddressSpace Cache, AddressSpaceCacheClass Class)>(state.TrackedCaches.Count);
            var deadKeys = state.DeadCacheKeysScratch;
            deadKeys.Clear();
            foreach (var (key, entry) in state.TrackedCaches)
                if (entry.Cache.TryGetTarget(out var cache))
                    caches.Add((cache, entry.Class));
                else
                    deadKeys.Add(key);

            RemoveDeadCachesLocked(state, deadKeys);
            return caches;
        }
    }

    private static void RemoveDeadCachesLocked(State state, List<int> deadKeys)
    {
        if (deadKeys.Count == 0)
            return;

        foreach (var dead in deadKeys)
            if (state.TrackedCaches.Remove(dead, out var entry))
            {
#if FIBER_NATIVE_KERNEL
                state.Native.Untrack(entry.Id, true);
#else
                var pageCount = Interlocked.Read(ref entry.PageCount);
                Interlocked.Add(ref state.TotalTrackedPages, -pageCount);
                if (entry.Class == AddressSpaceCacheClass.Shmem)
                    Interlocked.Add(ref state.ShmemTrackedPages, -pageCount);
#endif
            }
        deadKeys.Clear();
    }

    private static void OnTrackedPageCountDelta(State state, TrackedEntry entry, int delta)
    {
#if FIBER_NATIVE_KERNEL
        state.Native.Delta(entry.Id, delta);
#else
        if (delta == 0)
            return;

        Interlocked.Add(ref entry.PageCount, delta);
        Interlocked.Add(ref state.TotalTrackedPages, delta);
        if (entry.Class == AddressSpaceCacheClass.Shmem)
            Interlocked.Add(ref state.ShmemTrackedPages, delta);
#endif
    }

    private static long ReclaimFromCaches(List<(AddressSpace Cache, AddressSpaceCacheClass Class)> caches,
        long targetFreeBytes)
    {
#if FIBER_NATIVE_KERNEL
        if (targetFreeBytes <= 0) return 0;
        using var plan = new NativeReclaimPlan(targetFreeBytes);
        for (var i = 0; i < caches.Count; i++)
        {
            var (cache, cacheClass) = caches[i];
            if (NativePressure.fk_pressure_candidate((int)cacheClass, 0) == 0) continue;
            foreach (var state in cache.SnapshotPageStates())
                plan.Add(i, state.PageIndex, cacheClass, state.Dirty, state.LastAccessTimestamp);
        }
        plan.Sort();
        while (plan.Next(out var cache, out var page))
            if (caches[cache].Cache.TryEvictCleanPage(page)) plan.Succeeded();
        return plan.Freed;
#else
        if (targetFreeBytes <= 0) return 0;
        var candidates = new List<(AddressSpace Cache, uint PageIndex, long LastAccessTimestamp)>();
        foreach (var (cache, cacheClass) in caches)
        {
#if FIBER_NATIVE_KERNEL
            if (NativePressure.fk_pressure_candidate((int)cacheClass, 0) == 0) continue;
#else
            if (cacheClass == AddressSpaceCacheClass.Shmem) continue;
#endif
            var states = cache.SnapshotPageStates();
            foreach (var state in states)
            {
#if FIBER_NATIVE_KERNEL
                if (NativePressure.fk_pressure_candidate((int)cacheClass, state.Dirty ? 1 : 0) == 0) continue;
#else
                if (state.Dirty) continue;
#endif
                candidates.Add((cache, state.PageIndex, state.LastAccessTimestamp));
            }
        }

        if (candidates.Count == 0) return 0;
#if FIBER_NATIVE_KERNEL
        var times = candidates.Select(static c => c.LastAccessTimestamp).ToArray();
        var order = new nuint[candidates.Count];
        NativePressure.fk_pressure_order(times, (nuint)times.Length, order);
        var orderedCandidates = order.Select(index => candidates[checked((int)index)]);
#else
        candidates.Sort(static (a, b) => a.LastAccessTimestamp.CompareTo(b.LastAccessTimestamp));
        var orderedCandidates = candidates;
#endif
        long freed = 0;
        foreach (var candidate in orderedCandidates)
            if (candidate.Cache.TryEvictCleanPage(candidate.PageIndex))
            {
                freed += LinuxConstants.PageSize;
                if (freed >= targetFreeBytes) break;
            }

        return freed;
#endif
    }

    private sealed class State
    {
#if FIBER_NATIVE_KERNEL
        public readonly NativePressureAccounting Native = new();
#endif
        public readonly List<int> DeadCacheKeysScratch = [];
        public readonly Lock Gate = new();
        public readonly Dictionary<int, TrackedEntry> TrackedCaches = [];
#if !FIBER_NATIVE_KERNEL
        public long HighWatermarkBytes = 256L * 1024 * 1024;
        public long LowWatermarkBytes = 192L * 1024 * 1024;
        public long NextMaintenanceTicks;
        public long ShmemTrackedPages;
        public long TotalTrackedPages;
        public long WritebackPagesInFlight;
        public TimeSpan WritebackInterval = TimeSpan.FromSeconds(5);
#endif
    }

    private sealed class TrackedEntry
    {
#if FIBER_NATIVE_KERNEL
        private static long _nextId;
        public readonly ulong Id = unchecked((ulong)Interlocked.Increment(ref _nextId));
#endif
        public TrackedEntry(WeakReference<AddressSpace> cache, AddressSpaceCacheClass @class, long pageCount)
        {
            Cache = cache;
            Class = @class;
#if !FIBER_NATIVE_KERNEL
            PageCount = pageCount;
#endif
        }

        public WeakReference<AddressSpace> Cache { get; }
        public AddressSpaceCacheClass Class { get; }
#if !FIBER_NATIVE_KERNEL
        public long PageCount;
#endif
    }

    public readonly record struct AddressSpaceStats(
        long TotalPages,
        long CleanPages,
        long DirtyPages,
        long ShmemPages,
        long WritebackPages);

    public readonly record struct AddressSpaceTrackedPageCounts(long TotalPages, long ShmemPages);

    public readonly record struct AddressSpacePageState(AddressSpaceCacheClass Class, bool Dirty,
        long LastAccessTimestamp);
}
