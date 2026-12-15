using Fiberish.Core;
using Fiberish.Native;
using Fiberish.VFS;
#if FIBER_NATIVE_KERNEL
using System.Runtime.CompilerServices;
#endif

namespace Fiberish.Memory;

internal static class ProcessAddressSpaceSync
{
    private static readonly Lock AddressSpaceRegistryLock = new();
#if FIBER_NATIVE_KERNEL
    private static readonly ConditionalWeakTable<VMAManager, NativeAddressSpaceRegistry> AddressSpaceRegistries = new();
#endif
    [ThreadStatic] private static Stack<EngineSnapshotBuffer>? SnapshotBufferPool;

    internal sealed class WindowsHostMappedResizeScope
    {
        public static readonly WindowsHostMappedResizeScope Empty = new([]);

        private readonly AddressSpaceResizeScope[] _plans;

        internal WindowsHostMappedResizeScope(AddressSpaceResizeScope[] plans)
        {
            _plans = plans;
        }

        internal bool HasMappings => _plans.Length > 0;

        internal void Restore(long newSize)
        {
            foreach (var plan in _plans)
                plan.AddressSpace.RestoreHostMappedFileViewsAfterResize(plan.Plan, newSize, plan.Engines);
        }
    }

    internal readonly record struct AddressSpaceResizeScope(
        VMAManager AddressSpace,
        VMAManager.WindowsHostMappedResizePlan Plan,
        Engine[] Engines);

    private static Process? ResolveProcess(Engine engine, Process? process)
    {
        return process ?? (engine.Owner as FiberTask)?.Process;
    }

    private static void AssertSchedulerThread(Engine engine, string caller)
    {
        if (engine.Owner is FiberTask task)
            task.CommonKernel.AssertSchedulerThread(caller);
    }

    internal static AddressSpaceScope EnterAddressSpaceScope(Engine engine, Process? process = null)
    {
        AssertSchedulerThread(engine, nameof(EnterAddressSpaceScope));
        var ownerProcess = ResolveProcess(engine, process);
        return new AddressSpaceScope(ownerProcess);
    }

    internal static void RegisterEngineAddressSpace(VMAManager addressSpace, Engine engine)
    {
        if (engine.State == IntPtr.Zero) return;
        engine.AddressSpaceCodeCacheSequenceSeen = addressSpace.CurrentCodeCacheSequence;

        // Native CPU addresses can be recycled by unrelated runtimes. Keep
        // membership on the actual objects through registration and teardown.
        lock (AddressSpaceRegistryLock)
        {
#if FIBER_NATIVE_KERNEL
            if (ReferenceEquals(engine.RegisteredAddressSpace, addressSpace)) return;
            var newRegistry = AddressSpaceRegistries.GetValue(addressSpace, static _ => new NativeAddressSpaceRegistry());
            var added = newRegistry.Register(engine);
            try
            {
                if (engine.RegisteredAddressSpace is { } previous && AddressSpaceRegistries.TryGetValue(previous, out var oldRegistry))
                    oldRegistry.Unregister(engine);
            }
            catch
            {
                if (added) newRegistry.Unregister(engine);
                throw;
            }
#else
            if (ReferenceEquals(engine.RegisteredAddressSpace, addressSpace)) return;
            engine.RegisteredAddressSpace?.RegisteredEngines.Remove(engine);
            addressSpace.RegisteredEngines.Add(engine);
#endif
            engine.RegisteredAddressSpace = addressSpace;
        }
        UpdateInvalidationAcknowledgment(addressSpace);
    }

    internal static void UnregisterEngineAddressSpace(VMAManager addressSpace, Engine engine)
    {
        if (engine.State == IntPtr.Zero) return;
        VMAManager current;
        lock (AddressSpaceRegistryLock)
        {
            // A private exec staging engine has mappings before registration.
            current = engine.RegisteredAddressSpace ?? addressSpace;
            current.CaptureDirtySharedPages(engine);
#if FIBER_NATIVE_KERNEL
            if (AddressSpaceRegistries.TryGetValue(current, out var registry)) registry.Unregister(engine);
#else
            current.RegisteredEngines.Remove(engine);
#endif
            engine.RegisteredAddressSpace = null;
        }
        UpdateInvalidationAcknowledgment(current);
    }

    internal static void RebindEngineAddressSpace(VMAManager oldAddressSpace, VMAManager newAddressSpace, Engine engine)
    {
        if (ReferenceEquals(oldAddressSpace, newAddressSpace)) return;
        UnregisterEngineAddressSpace(oldAddressSpace, engine);
        RegisterEngineAddressSpace(newAddressSpace, engine);
    }

    private static EngineSnapshotLease RentEngineSnapshot()
    {
        var pool = SnapshotBufferPool ??= new Stack<EngineSnapshotBuffer>();
        if (!pool.TryPop(out var buffer))
            buffer = new EngineSnapshotBuffer();
        return new EngineSnapshotLease(buffer);
    }

    private static void FillAddressSpaceEngineSnapshot(VMAManager addressSpace, List<Engine> engines,
        HashSet<IntPtr> seenStates, Engine? includeEngine = null)
    {
        if (includeEngine != null && includeEngine.State != IntPtr.Zero)
        {
            engines.Add(includeEngine);
            seenStates.Add(includeEngine.State);
        }

        lock (AddressSpaceRegistryLock)
        {
#if FIBER_NATIVE_KERNEL
            if (AddressSpaceRegistries.TryGetValue(addressSpace, out var registry)) registry.Fill(engines, seenStates);
#else
            foreach (var engine in addressSpace.RegisteredEngines)
            {
                var state = engine.State;
                if (state == IntPtr.Zero) continue;
                if (!seenStates.Add(state)) continue;
                engines.Add(engine);
            }
#endif
        }
    }

#if FIBER_NATIVE_KERNEL
    internal static IReadOnlyCollection<Engine> SnapshotRegisteredEngines(VMAManager addressSpace)
    {
        lock (AddressSpaceRegistryLock)
        {
            if (!AddressSpaceRegistries.TryGetValue(addressSpace, out var registry)) return Array.Empty<Engine>();
            var engines = new List<Engine>();
            registry.Fill(engines);
            return engines;
        }
    }
#endif

    private static long GetMinSeenSequence(VMAManager addressSpace)
    {
        lock (AddressSpaceRegistryLock)
        {
#if FIBER_NATIVE_KERNEL
            return AddressSpaceRegistries.TryGetValue(addressSpace, out var registry) ? registry.MinSeen() : long.MaxValue;
#else
            var min = long.MaxValue;
            foreach (var engine in addressSpace.RegisteredEngines)
            {
                if (engine.State == IntPtr.Zero) continue;
                if (engine.AddressSpaceCodeCacheSequenceSeen < min)
                    min = engine.AddressSpaceCodeCacheSequenceSeen;
            }
            return min;
#endif
        }
    }

    private static ulong AlignLengthToPage(ulong len)
    {
        if (len > ulong.MaxValue - LinuxConstants.PageOffsetMask)
            throw new OutOfMemoryException("Mapping length overflow");
        return (len + LinuxConstants.PageOffsetMask) & LinuxConstants.PageMask64;
    }

    private static ulong ComputeRangeEnd(ulong addr, ulong len)
    {
        var end = unchecked(addr + len);
        return end < addr ? ulong.MaxValue : end;
    }

    private static bool HasExecRole(Protection perms)
    {
        return (perms & Protection.Exec) != 0;
    }

    private static bool HasSharedWriterRole(MapFlags flags, Protection perms)
    {
        return (flags & MapFlags.Shared) != 0 && (perms & Protection.Write) != 0;
    }

    private static bool ShouldApplyWxForMapping(MapFlags flags, Protection perms)
    {
#if FIBER_NATIVE_KERNEL
        return NativeCoherence.NeedsWx(flags, perms);
#else
        return HasExecRole(perms) || HasSharedWriterRole(flags, perms);
#endif
    }

    private static bool WouldMprotectAffectTbCoh(VMAManager vmaManager, ulong addr, ulong len, Protection newProt)
    {
        if (len == 0) return false;

        var end = ComputeRangeEnd(addr, len);
        var changed = false;
        vmaManager.VisitVmAreasInRange(addr, end, vma =>
        {
            if (changed)
                return;

            var overlapStart = Math.Max(vma.Start, addr);
            var overlapEnd = Math.Min(vma.End, end);
            if (overlapStart >= overlapEnd)
                return;

#if FIBER_NATIVE_KERNEL
            if (NativeCoherence.RolesChanged(vma.Flags, vma.Perms, newProt))
#else
            if (HasExecRole(vma.Perms) != HasExecRole(newProt) ||
                HasSharedWriterRole(vma.Flags, vma.Perms) != HasSharedWriterRole(vma.Flags, newProt))
#endif
                changed = true;
        });
        return changed;
    }

    private static void SyncSharedMappingsForEngines(VMAManager vmaManager, IReadOnlyList<Engine> engines, ulong addr,
        ulong len)
    {
        if (len == 0) return;
        if (engines.Count == 0) return;
        var end = ComputeRangeEnd(addr, len);
        vmaManager.VisitVmAreasInRange(addr, end, vma =>
        {
            if ((vma.Flags & MapFlags.Shared) == 0 || vma.File == null) return;
            VMAManager.SyncVmArea(vma, engines, addr, end);
        });
    }

    private static int MunmapCore(VMAManager vmaManager, Engine engine, ulong addr, ulong len)
    {
        // Invalid overflow ranges fail before any edit; do not claim a
        // retirement guard or publish an invalidation for a rejected request.
        if (len > ulong.MaxValue - addr)
            return vmaManager.Munmap(addr, len, engine);
        using var retirementGuard = vmaManager.MemoryContext.Lifetime.EnterRetirementGuard();
        using var retirement = vmaManager.MemoryContext.Lifetime.EnterRetirementScope(vmaManager);
        using var snapshot = RentEngineSnapshot();
        FillAddressSpaceEngineSnapshot(vmaManager, snapshot.Engines, snapshot.SeenStates, engine);
        SyncSharedMappingsForEngines(vmaManager, snapshot.Engines, addr, len);
        var rc = vmaManager.Munmap(addr, len, engine);
        if (rc == 0)
            PublishCodeCacheInvalidation(vmaManager, engine, addr, len);
        return rc;
    }

    internal static int Munmap(VMAManager vmaManager, Engine engine, ulong addr, ulong len, Process? process = null)
    {
        if (len == 0) return 0;
        using var scope = EnterAddressSpaceScope(engine, process);
        return MunmapCore(vmaManager, engine, addr, len);
    }

    internal static int RemapFileRange(VMAManager vmaManager, Engine engine, ulong addr, ulong len,
        long newOffset, ulong newPgoff, Process? process = null)
    {
        if (len == 0) return 0;
        using var scope = EnterAddressSpaceScope(engine, process);
        using var retirementGuard = vmaManager.MemoryContext.Lifetime.EnterRetirementGuard();
        using var retirement = vmaManager.MemoryContext.Lifetime.EnterRetirementScope(vmaManager);
        using var snapshot = RentEngineSnapshot();
        FillAddressSpaceEngineSnapshot(vmaManager, snapshot.Engines, snapshot.SeenStates, engine);
        SyncSharedMappingsForEngines(vmaManager, snapshot.Engines, addr, len);
        var rc = vmaManager.RemapFileRange(addr, len, newOffset, newPgoff, engine);
        if (rc == 0)
            PublishCodeCacheInvalidation(vmaManager, engine, addr, len);
        return rc;
    }

    internal static int Mprotect(VMAManager vmaManager, Engine engine, ulong addr, ulong len, Protection prot,
        Process? process = null)
    {
        if (len == 0) return 0;
        using var scope = EnterAddressSpaceScope(engine, process);
        var shouldApplyWx = WouldMprotectAffectTbCoh(vmaManager, addr, len, prot);
        using var tbCohWorkSet = shouldApplyWx ? new TbCohWorkSet() : null;
        using var retirementGuard = vmaManager.MemoryContext.Lifetime.EnterRetirementGuard();
        using var retirement = vmaManager.MemoryContext.Lifetime.EnterRetirementScope(vmaManager);
        using var snapshot = RentEngineSnapshot();
        FillAddressSpaceEngineSnapshot(vmaManager, snapshot.Engines, snapshot.SeenStates, engine);
        SyncSharedMappingsForEngines(vmaManager, snapshot.Engines, addr, len);
        var rc = vmaManager.Mprotect(addr, len, prot, engine, out var resetCodeCacheRange, tbCohWorkSet);
        if (rc == 0)
        {
            tbCohWorkSet?.Visit(hostPagePtr => TbCoh.ApplyWx(vmaManager.MemoryContext, hostPagePtr));
            if (resetCodeCacheRange)
                PublishCodeCacheInvalidation(vmaManager, engine, addr, len);
        }
        return rc;
    }

    internal static int MadviseForkInheritance(VMAManager vmaManager, Engine engine, ulong addr, ulong len,
        bool dontFork, Process? process = null)
    {
        if (len == 0) return 0;
        using var scope = EnterAddressSpaceScope(engine, process);
        return vmaManager.MadviseForkInheritance(addr, len, dontFork);
    }

    internal static int MadviseWipeOnFork(VMAManager vmaManager, Engine engine, ulong addr, ulong len,
        bool wipeOnFork, Process? process = null)
    {
        if (len == 0) return 0;
        using var scope = EnterAddressSpaceScope(engine, process);
        return vmaManager.MadviseWipeOnFork(addr, len, wipeOnFork);
    }

    internal static int MadviseDontNeed(VMAManager vmaManager, Engine engine, ulong addr, ulong len,
        Process? process = null)
    {
        if (len == 0) return 0;
        using var scope = EnterAddressSpaceScope(engine, process);
        using var retirementGuard = vmaManager.MemoryContext.Lifetime.EnterRetirementGuard();
        using var retirement = vmaManager.MemoryContext.Lifetime.EnterRetirementScope(vmaManager);
        using var snapshot = RentEngineSnapshot();
        FillAddressSpaceEngineSnapshot(vmaManager, snapshot.Engines, snapshot.SeenStates, engine);
        SyncSharedMappingsForEngines(vmaManager, snapshot.Engines, addr, len);
        var rc = vmaManager.MadviseDontNeed(addr, len, engine, out var resetCodeCacheRange);
        if (rc == 0 && resetCodeCacheRange)
            PublishCodeCacheInvalidation(vmaManager, engine, addr, len);
        return rc;
    }

    internal static void SyncEngineBeforeRun(VMAManager vmaManager, Engine engine, Process? process = null)
    {
        if (vmaManager == null) return;
        using var scope = EnterAddressSpaceScope(engine, process);
        vmaManager.ApplyPendingMetadataOnlyNativeRemaps(engine, invalidateCodeRanges: false);
        TbCoh.SyncWp(vmaManager, engine);
        if (!engine.NeedsCodeCacheSync(vmaManager.CurrentCodeCacheSequence))
        {
            UpdateInvalidationAcknowledgment(vmaManager);
            return;
        }

        var ranges = engine.AddressSpaceInvalidationScratch;
        ranges.Clear();
        var currentSeq = vmaManager.CollectCodeCacheResetRangesSince(engine.AddressSpaceCodeCacheSequenceSeen, ranges);
        if (!engine.NeedsCodeCacheSync(currentSeq))
        {
            UpdateInvalidationAcknowledgment(vmaManager);
            return;
        }

        foreach (var range in ranges)
            engine.ResetCodeCacheByRange(range.Start, range.Length);
        engine.AddressSpaceCodeCacheSequenceSeen = currentSeq;
        UpdateInvalidationAcknowledgment(vmaManager);

        var minSeen = GetMinSeenSequence(vmaManager);
        if (minSeen != long.MaxValue)
            vmaManager.PruneCodeCacheResetRanges(minSeen);
    }

    internal static ulong Mmap(VMAManager vmaManager, Engine engine, ulong addr, ulong len, Protection perms,
        MapFlags flags,
        LinuxFile? file, long offset, string name, Process? process = null)
    {
        using var scope = EnterAddressSpaceScope(engine, process);
        var alignedLen = AlignLengthToPage(len);
        var shouldApplyWx = alignedLen != 0 && ShouldApplyWxForMapping(flags, perms);
        using var tbCohWorkSet = shouldApplyWx ? new TbCohWorkSet() : null;
        var fixedReplace = (flags & MapFlags.Fixed) != 0 && (flags & MapFlags.FixedNoReplace) == 0;
        if (fixedReplace && addr != 0 && alignedLen != 0)
        {
            if ((addr & LinuxConstants.PageOffsetMask) != 0)
                throw new ArgumentException("Address not aligned", nameof(addr));
            var taskSize = vmaManager.GetTaskSize(engine);
            if (addr >= taskSize || alignedLen > taskSize - addr)
                throw new OutOfMemoryException("Mapping exceeds user task address space");
            MunmapCore(vmaManager, engine, addr, alignedLen);
        }

        var mapped = vmaManager.Mmap(addr, len, perms, flags, file, offset, name, engine, tbCohWorkSet);
        tbCohWorkSet?.Visit(hostPagePtr => TbCoh.ApplyWx(vmaManager.MemoryContext, hostPagePtr));
        return mapped;
    }

    internal static async ValueTask<int> SyncSharedRangeAsync(VMAManager manager, Engine engine, ulong start,
        ulong end, uint flags)
    {
        var task = engine.Owner as FiberTask;
        using var writes = new VMAManager.MappedWrites();
        int rc;
        using (EnterAddressSpaceScope(engine, null))
        using (var snapshot = RentEngineSnapshot())
        {
            FillAddressSpaceEngineSnapshot(manager, snapshot.Engines, snapshot.SeenStates, engine);
            rc = manager.CaptureMappedWrites(start, end, flags, snapshot.Engines, writes);
        }
        if (writes.Count == 0) return rc;

        // A retired syscall may never resume its continuation. Release its
        // mapping holds there as well as on success, error and exceptions.
        using var registration = task == null ? null : BrowserSchedulerHostBridge.TrackHostIoRequest(task, writes);
        var result = await writes.FlushAsync(task);
        return result < 0 ? result : rc;
    }

    internal static void SyncMappedFile(VMAManager vmaManager, Engine engine, LinuxFile file, Process? process = null, bool captureOnly = false)
    {
        using var scope = EnterAddressSpaceScope(engine, process);
        var inode = file.OpenedInode;
        if (inode == null)
        {
            using var snapshot = RentEngineSnapshot();
            FillAddressSpaceEngineSnapshot(vmaManager, snapshot.Engines, snapshot.SeenStates, engine);
            vmaManager.SyncMappedFile(file, snapshot.Engines, captureOnly);
            return;
        }

        var targets = inode.SnapshotMappedAddressSpaces();
        if (targets.Length == 0)
        {
            using var snapshot = RentEngineSnapshot();
            FillAddressSpaceEngineSnapshot(vmaManager, snapshot.Engines, snapshot.SeenStates, engine);
            vmaManager.SyncMappedFile(file, snapshot.Engines.Count == 0 ? [engine] : snapshot.Engines, captureOnly);
            return;
        }

        foreach (var target in targets)
        {
            var fallback = ReferenceEquals(target, vmaManager) ? engine : null;
            using var snapshot = RentEngineSnapshot();
            FillAddressSpaceEngineSnapshot(target, snapshot.Engines, snapshot.SeenStates, fallback);
            if (snapshot.Engines.Count == 0)
            {
                target.SyncMappedFile(file, [engine], captureOnly);
                continue;
            }

            target.SyncMappedFile(file, snapshot.Engines, captureOnly);
        }
    }

    internal static void NotifyFileContentChanged(VMAManager vmaManager, Engine engine, Inode inode, long start,
        long len, Process? process = null)
    {
        if (len <= 0) return;
        using var scope = EnterAddressSpaceScope(engine, process);
        var targets = inode.SnapshotMappedAddressSpaces();
        foreach (var target in targets)
        {
            var fallback = ReferenceEquals(target, vmaManager) ? engine : null;
            using var snapshot = RentEngineSnapshot();
            FillAddressSpaceEngineSnapshot(target, snapshot.Engines, snapshot.SeenStates, fallback);
            target.NotifyFileContentChanged(inode, start, len, snapshot.Engines.Count == 0 ? [] : snapshot.Engines);
        }
    }

    internal static WindowsHostMappedResizeScope SuspendHostMappedFileViewsForResize(Inode inode,
        in FileMutationContext context)
    {
        if (!OperatingSystem.IsWindows())
            return WindowsHostMappedResizeScope.Empty;

        var targets = inode.SnapshotMappedAddressSpaces();
        if (targets.Length == 0)
        {
            if (!context.HasLiveAddressSpace)
                return WindowsHostMappedResizeScope.Empty;

            using var snapshot = RentEngineSnapshot();
            FillAddressSpaceEngineSnapshot(context.AddressSpace!, snapshot.Engines, snapshot.SeenStates, context.Engine);
            Engine[] fallbackEngines = snapshot.Engines.Count == 0 ? [context.Engine!] : [.. snapshot.Engines];
            var fallbackPlan = context.AddressSpace!.SuspendHostMappedFileViewsForResize(inode, fallbackEngines);
            return fallbackPlan.GuestPages.Length == 0
                ? WindowsHostMappedResizeScope.Empty
                : new WindowsHostMappedResizeScope([new AddressSpaceResizeScope(context.AddressSpace!, fallbackPlan, fallbackEngines)]);
        }

        List<AddressSpaceResizeScope>? plans = null;
        foreach (var target in targets)
        {
            var fallback = ReferenceEquals(target, context.AddressSpace) ? context.Engine : null;
            using var snapshot = RentEngineSnapshot();
            FillAddressSpaceEngineSnapshot(target, snapshot.Engines, snapshot.SeenStates, fallback);
            Engine[] engines = snapshot.Engines.Count == 0 ? [] : [.. snapshot.Engines];
            var plan = target.SuspendHostMappedFileViewsForResize(inode, engines);
            if (plan.GuestPages.Length == 0)
                continue;

            (plans ??= []).Add(new AddressSpaceResizeScope(target, plan, engines));
        }

        return plans == null ? WindowsHostMappedResizeScope.Empty : new WindowsHostMappedResizeScope([.. plans]);
    }

    internal static void NotifyInodeTruncated(Inode inode, long newSize)
    {
        NotifyInodeTruncated(inode, newSize, default);
    }

    internal static void NotifyInodeTruncated(Inode inode, long newSize, in FileMutationContext context)
    {
        if (context.HasLiveAddressSpace)
        {
            using var scope = EnterAddressSpaceScope(context.Engine!, context.Process);
            NotifyInodeTruncatedCore(inode, newSize, context.AddressSpace, context.Engine);
            return;
        }

        NotifyInodeTruncatedCore(inode, newSize, null, null);
    }

    private static void NotifyInodeTruncatedCore(Inode inode, long newSize, VMAManager? fallbackAddressSpace,
        Engine? fallbackEngine)
    {
        var targets = inode.SnapshotMappedAddressSpaces();
        if (targets.Length == 0)
        {
            if (fallbackAddressSpace == null || fallbackEngine == null)
                return;
            using var snapshot = RentEngineSnapshot();
            FillAddressSpaceEngineSnapshot(fallbackAddressSpace, snapshot.Engines, snapshot.SeenStates, fallbackEngine);
            if (snapshot.Engines.Count == 0) snapshot.Engines.Add(fallbackEngine);
            fallbackAddressSpace.OnFileTruncate(inode, newSize, snapshot.Engines);
            return;
        }

        foreach (var target in targets)
        {
            var fallback = ReferenceEquals(target, fallbackAddressSpace) ? fallbackEngine : null;
            using var snapshot = RentEngineSnapshot();
            FillAddressSpaceEngineSnapshot(target, snapshot.Engines, snapshot.SeenStates, fallback);
            target.OnFileTruncate(inode, newSize, snapshot.Engines.Count == 0 ? [] : snapshot.Engines);
        }
    }

    internal static void UnmapMappingRange(Inode inode, long start, long len, bool evenCows)
    {
        if (len <= 0) return;
        var targets = inode.SnapshotMappedAddressSpaces();
        foreach (var target in targets)
        {
            using var snapshot = RentEngineSnapshot();
            FillAddressSpaceEngineSnapshot(target, snapshot.Engines, snapshot.SeenStates);
            target.UnmapMappingRange(inode, start, len, evenCows, snapshot.Engines.Count == 0 ? [] : snapshot.Engines);
        }
    }

    internal static void MigrateOverlayMappings(OverlayInode inode, Inode newBackingInode)
    {
        var targets = inode.SnapshotMappedAddressSpaces();
        foreach (var target in targets)
        {
            using var snapshot = RentEngineSnapshot();
            FillAddressSpaceEngineSnapshot(target, snapshot.Engines, snapshot.SeenStates);
            target.MigrateOverlayMappings(inode, newBackingInode, snapshot.Engines.Count == 0 ? [] : snapshot.Engines);
        }
    }

    internal static void SyncAllMappedSharedFiles(VMAManager vmaManager, Engine engine, Process? process = null)
    {
        using var scope = EnterAddressSpaceScope(engine, process);
        using var snapshot = RentEngineSnapshot();
        FillAddressSpaceEngineSnapshot(vmaManager, snapshot.Engines, snapshot.SeenStates, engine);
        vmaManager.SyncAllMappedSharedFiles(snapshot.Engines.Count == 0 ? [engine] : snapshot.Engines);
    }

    internal static void UpdateInvalidationAcknowledgment(VMAManager vmaManager, bool force = false)
    {
        if (!force && !vmaManager.MemoryContext.Lifetime.HasPendingDeferredReleases) return;
        var minSeen = GetMinSeenSequence(vmaManager);
        if (minSeen == long.MaxValue) minSeen = vmaManager.CurrentCodeCacheSequence;
        if (minSeen < 0) minSeen = 0;
        vmaManager.MemoryContext.Lifetime.AcknowledgeInvalidation(vmaManager.MappingOwnerId, (ulong)minSeen);
    }

    private static void PublishCodeCacheInvalidation(VMAManager vmaManager, Engine engine, ulong addr, ulong len)
    {
        if (len == 0) return;
        var sequence = vmaManager.BumpCodeCacheSequence();
        engine.AddressSpaceCodeCacheSequenceSeen = sequence;
        var minSeen = GetMinSeenSequence(vmaManager);
        UpdateInvalidationAcknowledgment(vmaManager);
        if (minSeen >= sequence)
        {
            vmaManager.PruneCodeCacheResetRanges(minSeen);
            return;
        }

        vmaManager.RecordCodeCacheResetRange(sequence, addr, len);
    }

    private sealed class EngineSnapshotBuffer
    {
        public readonly List<Engine> Engines = [];
        public readonly HashSet<IntPtr> SeenStates = [];
    }

    private readonly struct EngineSnapshotLease : IDisposable
    {
        private readonly EngineSnapshotBuffer _buffer;

        public EngineSnapshotLease(EngineSnapshotBuffer buffer)
        {
            _buffer = buffer;
        }

        public List<Engine> Engines => _buffer.Engines;
        public HashSet<IntPtr> SeenStates => _buffer.SeenStates;

        public void Dispose()
        {
            _buffer.Engines.Clear();
            _buffer.SeenStates.Clear();
            (SnapshotBufferPool ??= new Stack<EngineSnapshotBuffer>()).Push(_buffer);
        }
    }

    internal readonly struct AddressSpaceScope : IDisposable
    {
        public AddressSpaceScope(Process? process)
        {
            _ = process;
        }

        public void Dispose()
        {
            // No-op for single-thread scheduler. Keep scope shape for future lock integration.
        }
    }
}
