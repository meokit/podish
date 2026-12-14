using Fiberish.Core;
using Fiberish.Native;

namespace Fiberish.Memory;

internal static class TbCoh
{
    private sealed class ScratchState
    {
        public readonly HashSet<IntPtr> HostPages = [];
#if FIBER_NATIVE_KERNEL
        public readonly Dictionary<VMAManager, int> TargetSlots = new(ReferenceEqualityComparer.Instance);
        public readonly List<VMAManager> Targets = [];
        public readonly NativeInvalidationBatch Batch = new();
#else
        public readonly Dictionary<VMAManager, HashSet<ulong>> InvalidationPagesByMm = [];
        public readonly List<HashSet<ulong>> InvalidationPageSetPool = [];
#endif
    }

    private struct InvalidationScanState
    {
#if !FIBER_NATIVE_KERNEL
        public required Dictionary<VMAManager, HashSet<ulong>> InvalidationPagesByMm;
#endif
        public required ScratchState Scratch;
        public nuint WriterIdentity;
#if !FIBER_NATIVE_KERNEL
        public int UsedSetCount;
#endif
    }

    [ThreadStatic] private static ScratchState? _scratch;

    private static nuint GetCoherenceIdentity(VMAManager mm)
    {
        return mm.AddressSpaceIdentity;
    }

    private static ScratchState GetScratch()
    {
        return _scratch ??= new ScratchState();
    }

#if !FIBER_NATIVE_KERNEL
    private static HashSet<ulong> RentInvalidationPageSet(ScratchState scratch, ref int usedSetCount)
    {
        if (usedSetCount < scratch.InvalidationPageSetPool.Count)
        {
            var existing = scratch.InvalidationPageSetPool[usedSetCount++];
            existing.Clear();
            return existing;
        }

        var created = new HashSet<ulong>();
        scratch.InvalidationPageSetPool.Add(created);
        usedSetCount++;
        return created;
    }

#endif

    private static void CollectInvalidations(VMAManager mm, ulong guestPageStart, ref InvalidationScanState state)
    {
#if FIBER_NATIVE_KERNEL
        if (!state.Scratch.TargetSlots.TryGetValue(mm, out var target))
        {
            target = state.Scratch.Targets.Count;
            state.Scratch.Targets.Add(mm);
            state.Scratch.TargetSlots.Add(mm, target);
        }
        state.Scratch.Batch.Add(state.WriterIdentity, GetCoherenceIdentity(mm), target, guestPageStart);
#else
        if (GetCoherenceIdentity(mm) == state.WriterIdentity)
            return;

        var invByMm = state.InvalidationPagesByMm;
        if (!invByMm.TryGetValue(mm, out var pages))
        {
            pages = RentInvalidationPageSet(state.Scratch, ref state.UsedSetCount);
            invByMm[mm] = pages;
        }

        pages.Add(guestPageStart);
#endif
    }

    internal static void SyncWp(VMAManager mm, Engine engine)
    {
        var pages = mm.SnapshotTbWpPages();
        if (pages.Count == 0) return;


        foreach (var pageStart in pages)
        {
            var vma = mm.FindVmArea(pageStart);
#if FIBER_NATIVE_KERNEL
            var writable = vma != null && (vma.Perms & Protection.Write) != 0;
            var mapped = writable && mm.PageMapping.TryGet(pageStart, out _);
            var action = NativeCoherence.SyncWpAction(vma != null, writable, mapped);
            if (action == 1) { mm.UnmarkTbWp(pageStart); continue; }
            if (action == 0) continue;
            engine.MemProtect(pageStart, LinuxConstants.PageSize, (byte)(vma!.Perms & ~Protection.Write));
#else
            if (vma == null || (vma.Perms & Protection.Write) == 0)
            {
                mm.UnmarkTbWp(pageStart);
                continue;
            }

            if (!mm.PageMapping.TryGet(pageStart, out _))
                continue;

            engine.MemProtect(pageStart, LinuxConstants.PageSize, (byte)(vma.Perms & ~Protection.Write));
#endif
        }
    }

    internal static void ApplyWxRange(VMAManager mm, ulong addr, ulong len)
    {
        if (len == 0) return;

        var scratch = GetScratch();
        var hostPages = scratch.HostPages;
        hostPages.Clear();
        mm.CollectManagedHostPagesInRange(addr, len, hostPages);
        foreach (var hostPagePtr in hostPages)
            ApplyWx(mm.MemoryContext, hostPagePtr);
        hostPages.Clear();
    }

    internal static void ApplyWx(MemoryRuntimeContext memoryContext, IntPtr hostPagePtr)
    {
        ArgumentNullException.ThrowIfNull(memoryContext);
        if (hostPagePtr == IntPtr.Zero)
            return;

        var result = memoryContext.HostPages.ApplyTbCohPolicyIfChanged(hostPagePtr);
        TbCohDiagnosticsScope.Record(result);
    }

    internal static void OnWriteFault(VMAManager writerMm, ulong pageStart, IntPtr hostPagePtr)
    {
        ArgumentNullException.ThrowIfNull(writerMm);
        if (hostPagePtr == IntPtr.Zero)
            return;

        var scratch = GetScratch();
#if FIBER_NATIVE_KERNEL
        scratch.TargetSlots.Clear();
        scratch.Targets.Clear();
        scratch.Batch.Clear();
        var invalidationState = new InvalidationScanState
        {
            Scratch = scratch,
            WriterIdentity = GetCoherenceIdentity(writerMm)
        };
        if (!writerMm.MemoryContext.HostPages.VisitTbCohExecPages(hostPagePtr, ref invalidationState, CollectInvalidations))
        {
            scratch.TargetSlots.Clear();
            scratch.Targets.Clear();
            return;
        }
        var entries = scratch.Batch.Snapshot();
        if (entries.Length == 0)
        {
            scratch.TargetSlots.Clear();
            scratch.Targets.Clear();
            return;
        }
        ApplyWx(writerMm.MemoryContext, hostPagePtr);
        writerMm.MarkTbWp(pageStart);
        var previous = -1;
        long sequence = 0;
        foreach (var entry in entries)
        {
            var target = checked((int)entry.Target);
            var mm = scratch.Targets[target];
            if (target != previous) { sequence = mm.BumpCodeCacheSequence(); previous = target; }
            mm.RecordCodeCacheResetRange(sequence, entry.Page, LinuxConstants.PageSize);
        }
        scratch.Batch.Clear();
        scratch.TargetSlots.Clear();
        scratch.Targets.Clear();
#else
        var invByMm = scratch.InvalidationPagesByMm;
        foreach (var pages in invByMm.Values)
            pages.Clear();
        invByMm.Clear();
        var invalidationState = new InvalidationScanState
        {
            InvalidationPagesByMm = invByMm,
            Scratch = scratch,
            WriterIdentity = GetCoherenceIdentity(writerMm),
            UsedSetCount = 0
        };
        if (!writerMm.MemoryContext.HostPages.VisitTbCohExecPages(hostPagePtr, ref invalidationState, CollectInvalidations))
            return;

        if (invByMm.Count == 0)
            return;

        ApplyWx(writerMm.MemoryContext, hostPagePtr);
        writerMm.MarkTbWp(pageStart);

        foreach (var (targetMm, pages) in invByMm)
        {
            var sequence = targetMm.BumpCodeCacheSequence();
            foreach (var guestPage in pages)
                targetMm.RecordCodeCacheResetRange(sequence, guestPage, LinuxConstants.PageSize);
        }

        foreach (var pages in invByMm.Values)
            pages.Clear();
        invByMm.Clear();
#endif
    }
}
