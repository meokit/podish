using System.Buffers;
using System.Diagnostics;
using Fiberish.Core;
using Fiberish.Diagnostics;
using Fiberish.Native;
using Fiberish.VFS;
using Fiberish.X86.Native;
using Microsoft.Extensions.Logging;

namespace Fiberish.Memory;

public enum FaultResult
{
    Handled = 0,
    Segv = 1,
    BusError = 2,
    Oom = 3
}

public partial class VMAManager
{
    private const int MaxInvalidationEntries = 4096;
    private static readonly ILogger Logger = Logging.CreateLogger<VMAManager>();
    private static long _cowAllocFirstCount;
    private static long _cowAllocReplaceCount;
#if FIBER_NATIVE_KERNEL
    internal NativeVmaIndex MappingIndex => _vmas.Index;
#else
    private readonly Dictionary<Inode, int> _mappedInodeRefCounts = [];
#endif

#if FIBER_NATIVE_KERNEL
    private readonly NativeCoherence _coherence = new();
#else
    private readonly List<CodeCacheResetEntry> _pendingCodeCacheResets = [];
    private readonly List<NativeRange> _pendingMetadataOnlyNativeRemaps = [];
    private readonly HashSet<ulong> _tbWpPages = [];
#endif
#if !FIBER_NATIVE_KERNEL
    private readonly Dictionary<ulong, LockedGuestPageEntry> _lockedGuestPages = [];
#endif
    private readonly VmaList _vmas = new();
#if !FIBER_NATIVE_KERNEL
    private int _futexKeyRefCount = 1;
    private VmArea? _lastFaultVma;
    private long _codeCacheSequence;
#endif
#if !FIBER_NATIVE_KERNEL
    private int _sharedRefCount = 1;
#endif

    public VMAManager(MemoryRuntimeContext memoryContext)
    {
        ArgumentNullException.ThrowIfNull(memoryContext);
        MemoryContext = memoryContext;
        PageMapping = new ProcessPageManager(memoryContext);
    }

    public ProcessPageManager PageMapping { get; }
    public GuestAddressSpaceLayout? Layout { get; set; }
    internal ProcessAddressSpaceHandle? AddressSpaceHandle { get; private set; }
    internal MemoryRuntimeContext MemoryContext { get; }
#if FIBER_NATIVE_KERNEL
    internal IReadOnlyCollection<Engine> RegisteredEngines => ProcessAddressSpaceSync.SnapshotRegisteredEngines(this);
#else
    internal HashSet<Engine> RegisteredEngines { get; } = new(ReferenceEqualityComparer.Instance);
#endif
#if FIBER_I386_SMP
    // Restore prefaults executable pages before the engine has a task owner.
    internal bool CheckpointI386SmpPrefault { get; set; }
#endif
#if !FIBER_NATIVE_KERNEL
    public bool LockFutureMappings { get; set; }
    public bool LockFutureOnFault { get; set; }

#endif
    internal nuint AddressSpaceIdentity => AddressSpaceHandle?.Identity ?? 0;

#if FIBER_NATIVE_KERNEL
    private bool HasPendingRemaps => _coherence.HasRemaps;
    private bool IsTbWriteProtected(ulong page) => _coherence.Protected(page);
    internal long CurrentCodeCacheSequence => _coherence.Sequence;
#else
    private bool HasPendingRemaps => _pendingMetadataOnlyNativeRemaps.Count != 0;
    private bool IsTbWriteProtected(ulong page) => _tbWpPages.Contains(page);
    internal long CurrentCodeCacheSequence => Interlocked.Read(ref _codeCacheSequence);
#endif
    public long CurrentMapSequence => CurrentCodeCacheSequence;
#if FIBER_NATIVE_KERNEL
    // Changes to VMA membership, bounds or native scalar metadata. This is
    // distinct from the code-cache sequence, which tracks invalidation work.
    internal ulong MappingGeneration => NativeVmaIndex.fk_vm_generation(_vmas.Index);

#endif
#if FIBER_AARCH64_SMP || FIBER_I386_SMP
#if FIBER_NATIVE_KERNEL
    internal ulong TbWriteProtectSequence => _coherence.WriteProtectSequence;
#else
    internal ulong TbWriteProtectSequence { get; private set; }
#endif
#endif

    public IReadOnlyList<VmArea> VMAs => _vmas;

    internal ulong GetTaskSize(Engine engine) => Layout?.TaskSize ??
        (engine.IsAArch64 ? LinuxConstants.TaskSizeAArch64 : LinuxConstants.TaskSize32);

    public bool CanAllocateVmas(int count)
    {
        return _vmas.Count + count <= MemoryContext.MaxMapCount;
    }

    public static (long First, long Replace) GetCowAllocationCounters()
    {
        return (Interlocked.Read(ref _cowAllocFirstCount), Interlocked.Read(ref _cowAllocReplaceCount));
    }

    public int GetSharedRefCount()
    {
#if FIBER_NATIVE_KERNEL
        return NativeVmaIndex.fk_vm_ref(_vmas.Index, 0, 0);
#else
        return Volatile.Read(ref _sharedRefCount);
#endif
    }

    internal void AcquireFutexKeyRef()
    {
#if FIBER_NATIVE_KERNEL
        if (NativeVmaIndex.fk_vm_ref(_vmas.Index, 1, 1) < 0) throw new ObjectDisposedException(nameof(VMAManager));
#else
        Interlocked.Increment(ref _futexKeyRefCount);
#endif
    }

    internal void ReleaseFutexKeyRef()
    {
#if FIBER_NATIVE_KERNEL
        _ = NativeVmaIndex.fk_vm_ref(_vmas.Index, 1, -1);
#else
        var remaining = Interlocked.Decrement(ref _futexKeyRefCount);
        if (remaining >= 0) return;
        Interlocked.Exchange(ref _futexKeyRefCount, 0);
#endif
    }

    internal long BumpCodeCacheSequence()
    {
#if FIBER_NATIVE_KERNEL
        return _coherence.Bump();
#else
        return Interlocked.Increment(ref _codeCacheSequence);
#endif
    }

    internal void RecordCodeCacheResetRange(long sequence, ulong addr, ulong len)
    {
        if (len == 0) return;
        var (start, endExclusive) = ComputePageAlignedRange(addr, len);
        if (endExclusive <= start) return;
#if FIBER_NATIVE_KERNEL
        _coherence.Record(sequence, start, endExclusive - start);
#else
        var range = new NativeRange(start, endExclusive - start);
        _pendingCodeCacheResets.Add(new CodeCacheResetEntry(sequence, range));
        if (_pendingCodeCacheResets.Count > MaxInvalidationEntries)
            CompactCodeCacheResetRanges(sequence);
#endif
    }

    internal long CollectCodeCacheResetRangesSince(long seenSequence, List<NativeRange> output)
    {
#if FIBER_NATIVE_KERNEL
        return _coherence.Collect(seenSequence, output);
#else
        output.Clear();
        var current = CurrentCodeCacheSequence;
        if (seenSequence >= current) return current;

        foreach (var entry in _pendingCodeCacheResets)
        {
            if (entry.Sequence <= seenSequence) continue;
            output.Add(entry.Range);
        }

        if (output.Count > 1)
            MergeRangesInPlace(output);

        return current;
#endif
    }

    internal void PruneCodeCacheResetRanges(long minSeenSequence)
    {
#if FIBER_NATIVE_KERNEL
        _coherence.Prune(minSeenSequence);
#else
        if (_pendingCodeCacheResets.Count == 0) return;
        var removeCount = 0;
        while (removeCount < _pendingCodeCacheResets.Count &&
               _pendingCodeCacheResets[removeCount].Sequence <= minSeenSequence)
            removeCount++;
        if (removeCount > 0)
            _pendingCodeCacheResets.RemoveRange(0, removeCount);
#endif
    }

    internal void MarkTbWp(ulong pageStart)
    {
#if FIBER_NATIVE_KERNEL
        _coherence.Mark(pageStart);
#elif FIBER_AARCH64_SMP || FIBER_I386_SMP
        if (_tbWpPages.Add(pageStart & LinuxConstants.PageMask64)) ++TbWriteProtectSequence;
#else
        _tbWpPages.Add(pageStart & LinuxConstants.PageMask64);
#endif
    }

    internal void UnmarkTbWp(ulong pageStart)
    {
#if FIBER_NATIVE_KERNEL
        _coherence.Unmark(pageStart);
#elif FIBER_AARCH64_SMP || FIBER_I386_SMP
        if (_tbWpPages.Remove(pageStart & LinuxConstants.PageMask64)) ++TbWriteProtectSequence;
#else
        _tbWpPages.Remove(pageStart & LinuxConstants.PageMask64);
#endif
    }

    internal IReadOnlyList<ulong> SnapshotTbWpPages()
    {
#if FIBER_NATIVE_KERNEL
        return _coherence.ProtectedPages();
#else
        if (_tbWpPages.Count == 0) return Array.Empty<ulong>();
        return _tbWpPages.ToArray();
#endif
    }

    internal void ClearTbWpRange(ulong addr, ulong len)
    {
        if (len == 0) return;
        var (start, endExclusive) = ComputePageAlignedRange(addr, len);
        if (endExclusive <= start) return;

#if FIBER_NATIVE_KERNEL
        _coherence.ClearProtected(start, endExclusive);
#elif FIBER_AARCH64_SMP || FIBER_I386_SMP
        if (_tbWpPages.RemoveWhere(page => page >= start && page < endExclusive) != 0)
            ++TbWriteProtectSequence;
#else
        _tbWpPages.RemoveWhere(page => page >= start && page < endExclusive);
#endif
    }

#if !FIBER_NATIVE_KERNEL
    private void CompactCodeCacheResetRanges(long sequence)
    {
        if (_pendingCodeCacheResets.Count == 0) return;
        var ranges = new List<NativeRange>(_pendingCodeCacheResets.Count);
        foreach (var entry in _pendingCodeCacheResets)
            ranges.Add(entry.Range);
        MergeRangesInPlace(ranges);
        _pendingCodeCacheResets.Clear();
        foreach (var range in ranges)
            _pendingCodeCacheResets.Add(new CodeCacheResetEntry(sequence, range));
    }

#endif

    public int AddSharedRef()
    {
#if FIBER_NATIVE_KERNEL
        var count = NativeVmaIndex.fk_vm_ref(_vmas.Index, 0, 1);
        return count < 0 ? throw new ObjectDisposedException(nameof(VMAManager)) : count;
#else
        return Interlocked.Increment(ref _sharedRefCount);
#endif
    }

    public int ReleaseSharedRef(Engine engine)
    {
#if FIBER_NATIVE_KERNEL
        var remaining = NativeVmaIndex.fk_vm_ref(_vmas.Index, 0, -1);
        if (remaining != 0) return Math.Max(0, remaining);
#else
        var remaining = Interlocked.Decrement(ref _sharedRefCount);
        if (remaining > 0) return remaining;
        if (remaining < 0)
        {
            Interlocked.Exchange(ref _sharedRefCount, 0);
            return 0;
        }

#endif
        Clear(engine);
        AddressSpaceHandle?.Dispose();
        AddressSpaceHandle = null;
        return 0;
    }

    internal void BindAddressSpaceHandle(ProcessAddressSpaceHandle handle)
    {
        ArgumentNullException.ThrowIfNull(handle);
        if (AddressSpaceHandle == null)
        {
            AddressSpaceHandle = handle;
            return;
        }

        if (AddressSpaceHandle.Identity == handle.Identity)
        {
            handle.Dispose();
            return;
        }

        AddressSpaceHandle.Dispose();
        AddressSpaceHandle = handle;
    }

    internal void BindOrAssertAddressSpaceHandle(Engine engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        if (AddressSpaceHandle == null)
        {
            AddressSpaceHandle = ProcessAddressSpaceHandle.CaptureAttachedEngine(engine);
            return;
        }

        if (!AddressSpaceHandle.IsAttachedTo(engine))
            throw new InvalidOperationException(
                $"Engine MMU identity {engine.CurrentMmuIdentityInternal} does not match address-space MMU identity {AddressSpaceHandle.Identity}.");
    }

    internal bool TryAttachEngineToBoundAddressSpace(Engine engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        if (AddressSpaceHandle == null)
            return false;

        if (AddressSpaceHandle.IsAttachedTo(engine))
            return true;

        AddressSpaceHandle.AttachEngine(engine);
        return true;
    }

    private static MappingBackedInode? ResolveInitialFileMappingBacking(LinuxFile? file)
    {
        return file?.OpenedInode switch
        {
            OverlayInode overlayInode => overlayInode.ResolveMmapSource(file) as MappingBackedInode ??
                                         file.OpenedInode as MappingBackedInode,
            MappingBackedInode mappingBackedInode => mappingBackedInode,
            _ => null
        };
    }

    private static MappingBackedInode? ResolveCurrentFileMappingBacking(VmaFileMapping? fileMapping)
    {
        if (fileMapping == null)
            return null;

        if (fileMapping.LogicalInode is OverlayInode overlayInode)
        {
            var backingInode = overlayInode.ResolveMmapSource(fileMapping.File) as MappingBackedInode ??
                               fileMapping.BackingInode;
            fileMapping.SetBackingInode(backingInode);
            return backingInode;
        }

        return fileMapping.BackingInode;
    }

    private static void ResolveMappedVmaInodes(VmArea vma, out Inode? logicalInode, out MappingBackedInode? backingInode)
    {
        logicalInode = vma.LogicalInode;
        backingInode = ResolveCurrentFileMappingBacking(vma.FileMapping);
        if (ReferenceEquals(logicalInode, backingInode))
            backingInode = null;
    }

    private static bool VmaReferencesInode(VmArea vma, Inode inode)
    {
        ResolveMappedVmaInodes(vma, out var logicalInode, out var backingInode);
        return ReferenceEquals(logicalInode, inode) || ReferenceEquals(backingInode, inode);
    }

    private bool SyncFileBackedVmaMapping(VmArea vma, Engine engine)
    {
        var previousBacking = vma.BackingInode;
        var backingInode = ResolveCurrentFileMappingBacking(vma.FileMapping);
        if (backingInode == null)
            return false;

        UpdateTrackedMappedBackingInode(vma, previousBacking, backingInode);

        var resolvedMapping = backingInode.AcquireMappingRef();
        if (ReferenceEquals(vma.VmMapping, resolvedMapping))
        {
            resolvedMapping.Release();
            return false;
        }

        BindOrAssertAddressSpaceHandle(engine);
        vma.VmMapping?.RemoveRmapAttachments(vma);
        vma.VmMapping?.Release();
        vma.VmMapping = resolvedMapping;
        RegisterVmAreaMappingAttachment(vma);
        if (vma.Length == 0)
            return true;

        var sequence = BumpCodeCacheSequence();
        RecordCodeCacheResetRange(sequence, vma.Start, vma.Length);
        TearDownNativeMappings(engine, vma.Start, vma.Length, false, true, preserveOwnerBinding: true);
        engine.AddressSpaceCodeCacheSequenceSeen = sequence;
        return true;
    }

    private static AnonVma? ShareVmAnonVmaForSplit(VmArea vma)
    {
        var privateObject = vma.VmAnonVma;
        privateObject?.AddRef();
        return privateObject;
    }

    private static (uint StartPageIndex, uint EndPageIndexExclusive) GetObjectPageRange(VmArea vma, ulong guestStart,
        ulong guestEndExclusive)
    {
        var startPage = guestStart & LinuxConstants.PageMask64;
        var endPage = (guestEndExclusive + LinuxConstants.PageOffsetMask) & LinuxConstants.PageMask64;
        var startPageIndex = vma.GetPageIndex(startPage);
        var endPageIndexExclusive = checked(startPageIndex + (uint)((endPage - startPage) / LinuxConstants.PageSize));
        return (startPageIndex, endPageIndexExclusive);
    }

    private static (uint StartPageIndex, uint EndPageIndexExclusive) GetVmAreaPageRange(VmArea vma)
    {
        if (vma.Length == 0)
            return (0, 0);

        var startPageIndex = vma.GetPageIndex(vma.Start);
        return (startPageIndex, checked(startPageIndex + (uint)(vma.Length / LinuxConstants.PageSize)));
    }

    private void RegisterVmAreaMappingAttachment(VmArea vma, TbCohWorkSet? tbCohWorkSet = null)
    {
        if (vma.VmMapping == null || vma.Length == 0)
            return;

        var (startPageIndex, endPageIndexExclusive) = GetVmAreaPageRange(vma);
        vma.VmMapping.AddRmapAttachment(this, vma, startPageIndex, endPageIndexExclusive, tbCohWorkSet);
    }

    private void RegisterVmAreaAnonAttachment(VmArea vma, TbCohWorkSet? tbCohWorkSet = null)
    {
        if (vma.VmAnonVma == null || vma.Length == 0)
            return;

        var (startPageIndex, endPageIndexExclusive) = GetVmAreaPageRange(vma);
        vma.VmAnonVma.AddRmapAttachment(this, vma, startPageIndex, endPageIndexExclusive, tbCohWorkSet);
    }

    private void RegisterVmAreaAttachments(VmArea vma, TbCohWorkSet? tbCohWorkSet = null)
    {
        RegisterVmAreaMappingAttachment(vma, tbCohWorkSet);
        RegisterVmAreaAnonAttachment(vma, tbCohWorkSet);
    }

    private static void UnregisterVmAreaAttachments(VmArea vma, TbCohWorkSet? tbCohWorkSet = null)
    {
        vma.VmMapping?.RemoveRmapAttachments(vma, tbCohWorkSet);
        vma.VmAnonVma?.RemoveRmapAttachments(vma, tbCohWorkSet);
    }

    private static void QueueUnmappedObjectPages(VmArea vma, ulong guestStart, ulong guestEndExclusive,
        List<(AnonVma AnonVma, uint StartPageIndex, uint EndPageIndexExclusive)> pendingObjectPageReleases)
    {
        ArgumentNullException.ThrowIfNull(pendingObjectPageReleases);
        if (guestStart >= guestEndExclusive || vma.VmAnonVma == null)
            return;

        var (startPageIndex, endPageIndexExclusive) = GetObjectPageRange(vma, guestStart, guestEndExclusive);
        if (startPageIndex >= endPageIndexExclusive)
            return;

        vma.VmAnonVma.AddRef();
        pendingObjectPageReleases.Add((vma.VmAnonVma, startPageIndex, endPageIndexExclusive));
    }

    private static void ReleasePendingObjectPages(
        List<(AnonVma AnonVma, uint StartPageIndex, uint EndPageIndexExclusive)>? pendingObjectPageReleases,
        bool releasePages)
    {
        if (pendingObjectPageReleases == null)
            return;

        foreach (var (anonVma, startPageIndex, endPageIndexExclusive) in pendingObjectPageReleases)
            try
            {
                if (releasePages)
                    anonVma.RemovePagesInRange(startPageIndex, endPageIndexExclusive);
            }
            finally
            {
                anonVma.Release();
            }
    }

    private static uint GetVmaPageIndex(VmArea vma, ulong guestPageStart)
    {
        return vma.GetPageIndex(guestPageStart);
    }

    internal void CollectManagedHostPagesInRange(ulong addr, ulong len, HashSet<IntPtr> output)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (len == 0) return;

        var endExclusive = ComputeRangeEnd(addr, len);
        foreach (var vma in FindVmAreasInRange(addr, endExclusive))
        {
            var overlapStart = Math.Max(vma.Start, addr);
            var overlapEnd = Math.Min(vma.End, endExclusive);
            CollectHostPagesForVmaRange(vma, overlapStart, overlapEnd, output);
        }
    }

    private static void CollectHostPagesForVmaRange(VmArea vma, ulong guestStart, ulong guestEndExclusive,
        HashSet<IntPtr> output)
    {
        ArgumentNullException.ThrowIfNull(vma);
        ArgumentNullException.ThrowIfNull(output);
        VisitBackingPagesInRange(vma, guestStart, guestEndExclusive, (_, ptr, _) => output.Add(ptr));
    }

    private static void VisitBackingPagesInRange(VmArea vma, ulong guestStart, ulong guestEndExclusive,
        Action<uint, IntPtr, HostPageOwnerKind> visitor)
    {
        if (guestStart >= guestEndExclusive) return;
        var (start, end) = GetObjectPageRange(vma, guestStart, guestEndExclusive);
        var privatePages = vma.VmAnonVma?.Pages;
        var sharedPages = vma.VmMapping?.Pages;
#if FIBER_NATIVE_KERNEL
        OwnerPageSlots.VisitVisible(privatePages, sharedPages, start, end, visitor);
#else
        var backingCount = (privatePages?.PageCount ?? 0) + (long)(sharedPages?.PageCount ?? 0);
        if (end - start <= backingCount)
        {
            for (var index = start; index < end; index++)
            {
                var ptr = privatePages?.PeekPage(index) ?? IntPtr.Zero;
                if (ptr != IntPtr.Zero)
                    visitor(index, ptr, HostPageOwnerKind.AnonVma);
                else if ((ptr = sharedPages?.PeekPage(index) ?? IntPtr.Zero) != IntPtr.Zero)
                    visitor(index, ptr, HostPageOwnerKind.AddressSpace);
            }
            return;
        }

        // Snapshot the resident entries before running callbacks that acquire
        // reverse-map locks. Large reservations may contain no resident pages.
        var pool = ArrayPool<(uint Index, IntPtr Ptr, HostPageOwnerKind Owner)>.Shared;
        (uint Index, IntPtr Ptr, HostPageOwnerKind Owner)[]? pages = null;
        var count = 0;

        void AddPage(uint index, IntPtr ptr, HostPageOwnerKind owner)
        {
            if (pages == null)
                pages = pool.Rent((int)Math.Clamp(backingCount, 1, 256));
            else if (count == pages.Length)
            {
                var larger = pool.Rent(checked(count * 2));
                Array.Copy(pages, larger, count);
                pool.Return(pages);
                pages = larger;
            }
            pages[count++] = (index, ptr, owner);
        }

        try
        {
            privatePages?.VisitResidentPagesInRange(start, end,
                (index, page) => AddPage(index, page.Ptr, HostPageOwnerKind.AnonVma));
            sharedPages?.VisitResidentPagesInRange(start, end,
                (index, page) => AddPage(index, page.Ptr, HostPageOwnerKind.AddressSpace));
            if (pages == null) return;
            for (var i = 0; i < count; i++)
            {
                var (index, ptr, owner) = pages[i];
                if (owner == HostPageOwnerKind.AnonVma || (privatePages?.PeekPage(index) ?? IntPtr.Zero) == IntPtr.Zero)
                    visitor(index, ptr, owner);
            }
        }
        finally
        {
            if (pages != null)
                pool.Return(pages);
        }
#endif
    }

    private void UpdateTbCohRolesForVmaRange(VmArea vma, ulong guestStart, ulong guestEndExclusive, Protection oldPerms,
        Protection newPerms, TbCohWorkSet? tbCohWorkSet = null)
    {
        if (guestStart >= guestEndExclusive)
            return;
        if (((oldPerms ^ newPerms) & (Protection.Exec | Protection.Write)) == 0)
            return;

        VisitBackingPagesInRange(vma, guestStart, guestEndExclusive, (pageIndex, hostPagePtr, ownerKind) =>
        {
            var page = vma.GetGuestPageStart(pageIndex);
            var changed = MemoryContext.HostPages.UpdateTbCohRolesForRmapRef(hostPagePtr, this, vma, ownerKind, pageIndex,
                page, oldPerms, newPerms);
            tbCohWorkSet?.AddIfChanged(hostPagePtr, changed);
        });
    }

    private void RebindRmapRefsForVmaRange(VmArea sourceVma, VmArea targetVma, ulong guestStart, ulong guestEndExclusive,
        Protection oldPerms, Protection newPerms, TbCohWorkSet? tbCohWorkSet = null)
    {
        if (guestStart >= guestEndExclusive)
            return;

        VisitBackingPagesInRange(sourceVma, guestStart, guestEndExclusive, (pageIndex, hostPagePtr, ownerKind) =>
        {
            var page = sourceVma.GetGuestPageStart(pageIndex);
            var changed = MemoryContext.HostPages.RebindRmapRef(hostPagePtr, this, sourceVma, targetVma, ownerKind,
                pageIndex, page, oldPerms, newPerms);
            tbCohWorkSet?.AddIfChanged(hostPagePtr, changed);
        });
    }

    private void ResetVmAreaAttachmentsForSplit(VmArea retainedVma, VmArea? extraVma0 = null, VmArea? extraVma1 = null)
    {
        retainedVma.VmMapping?.ResetRmapAttachmentsForSplit(this, retainedVma, extraVma0, extraVma1);
        retainedVma.VmAnonVma?.ResetRmapAttachmentsForSplit(this, retainedVma, extraVma0, extraVma1);
    }

    private MappedPageBinding CreateResolvedPageBinding(VmArea vma, uint pageIndex, IntPtr pagePtr)
    {
#if FIBER_NATIVE_KERNEL
        var privateSlot = vma.VmAnonVma?.PeekVmPage(pageIndex);
        var sharedSlot = vma.VmMapping?.PeekVmPage(pageIndex);
        switch (NativePageIndex.fk_page_rebuild(pagePtr, privateSlot?.Ptr ?? 0, sharedSlot?.Ptr ?? 0))
        {
            case 1: return MappedPageBinding.FromAnonVmaPage(vma.VmAnonVma!, pageIndex, privateSlot!.Value);
            case 2: return MappedPageBinding.FromAddressSpacePage(vma.VmMapping!, pageIndex, sharedSlot!.Value);
        }
#else
        if (vma.VmAnonVma?.PeekVmPage(pageIndex) is { } privatePage && privatePage.Ptr == pagePtr)
            return MappedPageBinding.FromAnonVmaPage(vma.VmAnonVma, pageIndex, privatePage);

        if (vma.VmMapping?.PeekVmPage(pageIndex) is { } sharedPage && sharedPage.Ptr == pagePtr)
            return MappedPageBinding.FromAddressSpacePage(vma.VmMapping, pageIndex, sharedPage);

#endif
        throw new InvalidOperationException(
            $"Failed to resolve managed page binding for VMA '{vma.Name}' pageIndex={pageIndex} ptr={pagePtr}.");
    }

    private void AddMappedInodeRef(Inode inode)
    {
#if !FIBER_NATIVE_KERNEL
        if (_mappedInodeRefCounts.TryGetValue(inode, out var existing))
        {
            _mappedInodeRefCounts[inode] = existing + 1;
            return;
        }

        _mappedInodeRefCounts[inode] = 1;
#endif
        inode.RegisterMappedAddressSpace(this);
    }

    private void RemoveMappedInodeRef(Inode inode)
    {
#if FIBER_NATIVE_KERNEL
        inode.UnregisterMappedAddressSpace(this);
#else
        if (!_mappedInodeRefCounts.TryGetValue(inode, out var existing))
            return;

        if (existing <= 1)
        {
            _mappedInodeRefCounts.Remove(inode);
            inode.UnregisterMappedAddressSpace(this);
            return;
        }

        _mappedInodeRefCounts[inode] = existing - 1;
#endif
    }

    private void TrackMappedInodeOnVmaAdded(VmArea vma)
    {
        ResolveMappedVmaInodes(vma, out var logicalInode, out var backingInode);
        if (logicalInode != null)
            AddMappedInodeRef(logicalInode);
        if (backingInode != null)
            AddMappedInodeRef(backingInode);
    }

    private void TrackMappedInodeOnVmaRemoved(VmArea vma)
    {
        ResolveMappedVmaInodes(vma, out var logicalInode, out var backingInode);
        if (backingInode != null)
            RemoveMappedInodeRef(backingInode);
        if (logicalInode != null)
            RemoveMappedInodeRef(logicalInode);
    }

    private void UpdateTrackedMappedBackingInode(VmArea vma, MappingBackedInode? previousBacking,
        MappingBackedInode? nextBacking)
    {
        if (ReferenceEquals(previousBacking, nextBacking))
            return;

        var logicalInode = vma.LogicalInode;
        if (previousBacking != null && !ReferenceEquals(previousBacking, logicalInode))
            RemoveMappedInodeRef(previousBacking);
        if (nextBacking != null && !ReferenceEquals(nextBacking, logicalInode))
            AddMappedInodeRef(nextBacking);
    }

    private void InsertVmaSorted(VmArea vma)
    {
        ValidateVmaBindings(vma);

#if FIBER_NATIVE_KERNEL
        var insertIndex = NativeVmaIndex.fk_vm_lower_bound(_vmas.Index, vma.End);
#else
        var count = _vmas.Count;
        if (count == 0 || vma.Start >= _vmas[count - 1].End)
        {
            _vmas.Add(vma);
            TrackMappedInodeOnVmaAdded(vma);
            return;
        }

        var left = 0;
        var right = count - 1;
        var insertIndex = count;

        while (left <= right)
        {
            var mid = left + (right - left) / 2;
            if (_vmas[mid].Start >= vma.End)
            {
                insertIndex = mid;
                right = mid - 1;
            }
            else
            {
                left = mid + 1;
            }
        }

#endif
        _vmas.Insert(insertIndex, vma);
        TrackMappedInodeOnVmaAdded(vma);
    }

    private static void ValidateVmaBindings(VmArea vma)
    {
        if ((vma.Flags & MapFlags.Shared) == 0)
            return;

        if (vma.LogicalInode != null)
            return;

        VfsDebugTrace.FailInvariant(
            $"Shared VMA missing file backing start=0x{vma.Start:X8} end=0x{vma.End:X8} flags={vma.Flags} perms={vma.Perms}");
    }

    public VmArea? FindVmArea(ulong addr)
    {
#if FIBER_NATIVE_KERNEL
        return FindVmAreaWithoutCaching(addr);
#else
        var cached = _lastFaultVma;
        if (cached != null && addr >= cached.Start && addr < cached.End)
            return cached;

        var found = FindVmAreaWithoutCaching(addr);
        if (found != null) _lastFaultVma = found;
        return found;
#endif
    }

    private VmArea? FindVmAreaWithoutCaching(ulong addr)
    {
#if FIBER_NATIVE_KERNEL
        int index = NativeVmaIndex.fk_vm_find(_vmas.Index, addr);
        return index < 0 ? null : _vmas[index];
#else
        var left = 0;
        var right = _vmas.Count - 1;
        while (left <= right)
        {
            var mid = left + (right - left) / 2;
            var vma = _vmas[mid];
            if (addr >= vma.Start && addr < vma.End) return vma;

            if (addr < vma.Start)
                right = mid - 1;
            else
                left = mid + 1;
        }

        return null;
#endif
    }

    public List<VmArea> FindVmAreasInRange(ulong start, ulong end)
    {
        var result = new List<VmArea>();
        VisitVmAreasInRange(start, end, result.Add);
        return result;
    }

    public void VisitVmAreasInRange(ulong start, ulong end, Action<VmArea> visitor)
    {
        ArgumentNullException.ThrowIfNull(visitor);
        if (start >= end) return;

        var firstMatch = FirstAreaEndingAfter(_vmas, start);
        for (var i = firstMatch; i < _vmas.Count && _vmas[i].Start < end; i++)
            visitor(_vmas[i]);
    }

    internal static int FirstAreaEndingAfter(IReadOnlyList<VmArea> areas, ulong start)
    {
#if FIBER_NATIVE_KERNEL
        if (areas is VmaList list) return NativeVmaIndex.fk_vm_first_after(list.Index, start);
#endif
        var left = 0;
        var right = areas.Count - 1;
        var firstMatch = areas.Count;

        while (left <= right)
        {
            var mid = left + (right - left) / 2;
            if (areas[mid].End > start)
            {
                firstMatch = mid;
                right = mid - 1;
            }
            else
            {
                left = mid + 1;
            }
        }

        return firstMatch;
    }

    internal bool TryGetVmaWindowForSyscall(ulong start, ulong end, out int startIndex, out int endIndexExclusive)
    {
        return TryGetVmAreaWindow(start, end, out startIndex, out endIndexExclusive);
    }

    internal bool TryGetContiguousVmaWindow(ulong start, ulong end, out int startIndex, out int endIndexExclusive)
    {
#if FIBER_NATIVE_KERNEL
        return NativeVmaIndex.fk_vm_contiguous_window(_vmas.Index, start, end, out startIndex, out endIndexExclusive) != 0;
#else
        if (!TryGetVmAreaWindow(start, end, out startIndex, out endIndexExclusive))
            return false;

        var cursor = start;
        for (var i = startIndex; i < endIndexExclusive; i++)
        {
            var vma = _vmas[i];
            if (vma.Start > cursor)
                return false;
            if (vma.End > cursor)
                cursor = vma.End;
            if (cursor >= end)
                return true;
        }

        return cursor >= end;
#endif
    }

    private bool TryGetVmAreaWindow(ulong start, ulong end, out int startIndex, out int endIndexExclusive)
    {
#if FIBER_NATIVE_KERNEL
        return NativeVmaIndex.fk_vm_window(_vmas.Index, start, end, out startIndex, out endIndexExclusive) != 0;
#else
        startIndex = 0;
        endIndexExclusive = 0;
        if (start >= end || _vmas.Count == 0)
            return false;

        var left = 0;
        var right = _vmas.Count - 1;
        var firstMatch = _vmas.Count;

        while (left <= right)
        {
            var mid = left + (right - left) / 2;
            if (_vmas[mid].End > start)
            {
                firstMatch = mid;
                right = mid - 1;
            }
            else
            {
                left = mid + 1;
            }
        }

        if (firstMatch == _vmas.Count || _vmas[firstMatch].Start >= end)
            return false;

        var lastExclusive = firstMatch;
        while (lastExclusive < _vmas.Count && _vmas[lastExclusive].Start < end)
            lastExclusive++;

        startIndex = firstMatch;
        endIndexExclusive = lastExclusive;
        return true;
#endif
    }

    private void ReplaceVmaWindow(int startIndex, int removeCount, IReadOnlyList<VmArea> replacements)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(startIndex);
        ArgumentOutOfRangeException.ThrowIfNegative(removeCount);
        ArgumentNullException.ThrowIfNull(replacements);

        var commonCount = Math.Min(removeCount, replacements.Count);
        for (var i = 0; i < commonCount; i++)
            _vmas[startIndex + i] = replacements[i];

        var removeTailCount = removeCount - commonCount;
        if (removeTailCount > 0)
            _vmas.RemoveRange(startIndex + commonCount, removeTailCount);

        var insertTailCount = replacements.Count - commonCount;
        if (insertTailCount > 0)
            _vmas.InsertRange(startIndex + commonCount, replacements, commonCount, insertTailCount);
    }

    private static ulong ComputeRangeEnd(ulong addr, ulong len)
    {
        var end = unchecked(addr + len);
        return end < addr ? ulong.MaxValue : end;
    }

    private (ulong Start, ulong EndExclusive) ComputePageAlignedRange(ulong addr, ulong len)
    {
        if (len == 0) return (0, 0);
        var start = addr & LinuxConstants.PageMask64;
        var maxExclusive = Layout?.TaskSize ?? LinuxConstants.TaskSizeAArch64;
        if (addr >= maxExclusive) return (0, 0);
        var rawEndExclusive = addr + Math.Min(maxExclusive - addr, len);

        var endExclusive = (rawEndExclusive + LinuxConstants.PageOffsetMask) & LinuxConstants.PageMask64;
        if (endExclusive > maxExclusive) endExclusive = maxExclusive;
        return (start, endExclusive);
    }

    [Conditional("DEBUG")]
    private static void DebugAssert(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    [Conditional("DEBUG")]
    private void AssertPageBindingsReleasedForRange(ulong addr, ulong len, string source)
    {
        if (len == 0) return;
        var (start, endExclusive) = ComputePageAlignedRange(addr, len);
        PageMapping.VisitMappedPages(start, endExclusive, (page, binding) =>
            throw new InvalidOperationException(
                $"{source}: stale page binding remains at 0x{page:x8}, ptr=0x{binding.Ptr.ToInt64():x}"));
    }

    private static void MergeRangesInPlace(List<NativeRange> ranges)
    {
        if (ranges.Count <= 1) return;
#if FIBER_NATIVE_KERNEL
        unsafe
        {
            int count;
            fixed (NativeRange* data = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(ranges))
                count = checked((int)NativeVmaIndex.fk_vm_merge_ranges(data, (nuint)ranges.Count));
            if (count < ranges.Count) ranges.RemoveRange(count, ranges.Count - count);
        }
#else
        ranges.Sort(static (a, b) => a.Start.CompareTo(b.Start));
        var writeIndex = 0;
        for (var readIndex = 1; readIndex < ranges.Count; readIndex++)
        {
            var current = ranges[readIndex];
            var last = ranges[writeIndex];
            var lastEnd = last.Start + last.Length;
            if (current.Start <= lastEnd)
            {
                var currentEnd = current.Start + current.Length;
                var mergedEnd = Math.Max(lastEnd, currentEnd);
                ranges[writeIndex] = new NativeRange(last.Start, mergedEnd - last.Start);
                continue;
            }

            writeIndex++;
            ranges[writeIndex] = current;
        }

        if (writeIndex + 1 < ranges.Count)
            ranges.RemoveRange(writeIndex + 1, ranges.Count - (writeIndex + 1));
#endif
    }

    private static Engine? GetPrimarySharedMmuEngine(IReadOnlyList<Engine> engines, string caller)
    {
        if (engines.Count == 0)
            return null;

        var primary = engines[0];
        foreach (var engine in engines)
            if (engine.CurrentMmuIdentityInternal != primary.CurrentMmuIdentityInternal)
                throw new InvalidOperationException(
                    $"{caller} requires all engines in the same address space to share one MMU core.");

        return primary;
    }

#if FIBER_NATIVE_KERNEL
    private void RecordPendingMetadataOnlyNativeRemaps(IEnumerable<NativeRange> ranges)
    {
        foreach (var range in ranges) _coherence.AddRemap(range.Start, range.Length);
    }
    private bool TryTakePendingMetadataOnlyNativeRemap(ulong guestPageStart, out NativeRange range) =>
        _coherence.TakeRemap(guestPageStart, out range);
#else
    private void RecordPendingMetadataOnlyNativeRemaps(IEnumerable<NativeRange> ranges)
    {
        foreach (var range in ranges)
        {
            if (range.Length == 0)
                continue;
            _pendingMetadataOnlyNativeRemaps.Add(range);
        }

        MergeRangesInPlace(_pendingMetadataOnlyNativeRemaps);
    }

    private bool TryTakePendingMetadataOnlyNativeRemap(ulong guestPageStart, out NativeRange range)
    {
        for (var i = 0; i < _pendingMetadataOnlyNativeRemaps.Count; i++)
        {
            var candidate = _pendingMetadataOnlyNativeRemaps[i];
            var candidateEnd = candidate.Start + candidate.Length;
            if (guestPageStart < candidate.Start || guestPageStart >= candidateEnd)
                continue;

            range = candidate;
            _pendingMetadataOnlyNativeRemaps.RemoveAt(i);
            return true;
        }

        range = default;
        return false;
    }

#endif

    private void ApplyPendingMetadataOnlyNativeRemap(ulong guestPageStart, Engine engine)
    {
        if (!TryTakePendingMetadataOnlyNativeRemap(guestPageStart, out var range))
            return;

        BindOrAssertAddressSpaceHandle(engine);
        TearDownNativeMappings(engine, range.Start, range.Length, false, true, preserveOwnerBinding: true);
    }

    internal void ApplyPendingMetadataOnlyNativeRemaps(Engine engine, bool invalidateCodeRanges)
    {
        if (!HasPendingRemaps)
            return;

        BindOrAssertAddressSpaceHandle(engine);
#if FIBER_NATIVE_KERNEL
        foreach (var range in _coherence.Remaps())
#else
        foreach (var range in _pendingMetadataOnlyNativeRemaps)
#endif
            TearDownNativeMappings(
                engine,
                range.Start,
                range.Length,
                false,
                invalidateCodeRanges,
                preserveOwnerBinding: true);

#if FIBER_NATIVE_KERNEL
        _coherence.ClearRemaps();
#else
        _pendingMetadataOnlyNativeRemaps.Clear();
#endif
    }

    public void TearDownNativeMappings(Engine engine, ulong addr, ulong len, bool captureDirtySharedPages,
        bool invalidateCodeRange, bool preserveOwnerBinding = false)
    {
        if (len == 0) return;
        if (captureDirtySharedPages)
        {
            var end = ComputeRangeEnd(addr, len);
            CaptureDirtySharedPages(engine, addr, end);
        }

        if (invalidateCodeRange)
            engine.ResetCodeCacheByRange(addr, len);
        engine.MemUnmap(addr, len);
        PageMapping.ReleaseRange(addr, len, preserveOwnerBinding);
        AssertPageBindingsReleasedForRange(addr, len, "TearDownNativeMappings");
    }

    public void ReprotectNativeMappings(Engine engine, ulong addr, ulong len, Protection perms,
        bool resetCodeCacheRange)
    {
        if (len == 0) return;

        if ((perms & Protection.Write) == 0)
        {
            engine.MemProtect(addr, len, (byte)perms);
        }
        else
        {
            // Grant Write per page, but never to a backing page that is still
            // shared: a MAP_PRIVATE page that has not been copied yet must stay
            // read-only so the store faults into the CoW path instead of
            // modifying the file cache (or another address space's backing).
            var (start, end) = ComputePageAlignedRange(addr, len);
            VisitNativeMappedPages(engine, start, end, mapping =>
            {
                var pagePerms = perms;
                if (IsCowSharedBackingPage(mapping.GuestPage))
                    pagePerms &= ~Protection.Write;
                engine.MemProtect(mapping.GuestPage, LinuxConstants.PageSize, (byte)pagePerms);
            });
        }

        if (resetCodeCacheRange)
            engine.ResetCodeCacheByRange(addr, len);
    }

    /// <summary>
    /// True when the page is a populated private mapping whose native backing is
    /// still shared (file cache or the shared zero page), i.e. a write must go
    /// through copy-on-write before Write may be granted natively.
    /// </summary>
    private bool IsCowSharedBackingPage(ulong pageAddr)
    {
        var vma = FindVmArea(pageAddr);
        if (vma == null) return false;
        if ((vma.Flags & MapFlags.Private) == 0) return false;
        var privateObject = vma.VmAnonVma;
        if (privateObject == null) return true;

        var pageIndex = vma.GetPageIndex(pageAddr);
        var privatePage = privateObject.PeekVmPage(pageIndex);
        return privatePage == null || privatePage.Value.HostPage.Kind == HostPageKind.Zero || privatePage.Value.HostPage.OwnerResidentCount > 1;
    }

    private static void VisitNativeMappedPages(Engine engine, ulong start, ulong end,
        Action<X86Native.PageMapping64> visitor) =>
        VisitNativeMappedPages(engine, start, end, visitor, static (page, callback) => callback(page));

    private static void VisitNativeMappedPages<TState>(Engine engine, ulong start, ulong end,
        TState state, Action<X86Native.PageMapping64, TState> visitor)
    {
        Span<X86Native.PageMapping64> buffer = stackalloc X86Native.PageMapping64[256];
        for (var cursor = start; cursor < end;)
        {
            var count = engine.CollectMappedPages(cursor, end - cursor, buffer);
            for (var i = 0; i < count; i++)
                visitor(buffer[i], state);
            if (count < buffer.Length) break;
            cursor = buffer[count - 1].GuestPage + LinuxConstants.PageSize;
        }
    }

    public void RebuildPageBindingsFromNative(Engine engine, IEnumerable<VmArea> vmas)
    {
        foreach (var vma in vmas)
            VisitNativeMappedPages(engine, vma.Start, vma.End, mapping =>
            {
                var pageIndex = GetVmaPageIndex(vma, mapping.GuestPage);
                var binding = CreateResolvedPageBinding(vma, pageIndex, mapping.HostPage);
                PageMapping.AddBinding(mapping.GuestPage, binding, out _);
            });
    }

    private readonly record struct FileTruncateMetadata(List<NativeRange> Ranges, List<AnonVma> PrivateObjects);

    private FileTruncateMetadata CollectFileTruncateMetadata(Inode inode, long newSize)
    {
        if (newSize < 0) newSize = 0;

        var ranges = new List<NativeRange>();
        var touchedVmAnonVmas = new HashSet<AnonVma>();
        foreach (var vma in _vmas)
        {
            if (!VmaReferencesInode(vma, inode)) continue;

#if FIBER_NATIVE_KERNEL
            var status = NativeRangeHandle.fk_area_truncate(vma.Range, (ulong)newSize, out var plan);
            if (status < 0) throw new OverflowException();
            if (status == 0) continue;
            if (vma.VmAnonVma != null) touchedVmAnonVmas.Add(vma.VmAnonVma);
            if (plan.TailAction != 0)
            {
                var privatePresent = plan.TailAction == 2 &&
                    (vma.VmAnonVma?.PeekPage(plan.TailIndex) ?? IntPtr.Zero) != IntPtr.Zero;
                var hostWindow = !privatePresent && ResolveCurrentFileMappingBacking(vma.FileMapping) is { } mappingInode &&
                    mappingInode.TryGetMappingPageRecord(plan.TailIndex, out var tailRecord) &&
                    tailRecord.BackingKind == FilePageBackingKind.HostMappedWindow;
                if (NativeBackingPolicy.fk_area_truncate_tail(plan.TailAction, privatePresent ? 1 : 0, hostWindow ? 1 : 0) != 0)
                    ranges.Add(new NativeRange(plan.Tail, LinuxConstants.PageSize));
            }
            if (plan.Length != 0) ranges.Add(new NativeRange(plan.From, plan.Length));
#else
            var validBytes = newSize > vma.Offset ? newSize - vma.Offset : 0;
            if (validBytes > (long)vma.Length) validBytes = (long)vma.Length;

            if (validBytes >= (long)vma.Length) continue;
            if (vma.VmAnonVma != null)
                touchedVmAnonVmas.Add(vma.VmAnonVma);

            if (validBytes > 0 &&
                (validBytes & LinuxConstants.PageOffsetMask) != 0 &&
                ResolveCurrentFileMappingBacking(vma.FileMapping) is { } mappingInode)
            {
                var tailPageStart = vma.Start + (ulong)(validBytes / LinuxConstants.PageSize * LinuxConstants.PageSize);
                var tailPageIndex = vma.GetPageIndex(tailPageStart);
                var needsTailInvalidation = !IsPrivateVma(vma) ||
                                            (vma.VmAnonVma?.PeekPage(tailPageIndex) ?? IntPtr.Zero) == IntPtr.Zero;
                if (needsTailInvalidation &&
                    mappingInode.TryGetMappingPageRecord(tailPageIndex, out var tailRecord) &&
                    tailRecord.BackingKind == FilePageBackingKind.HostMappedWindow)
                    ranges.Add(new NativeRange(tailPageStart, LinuxConstants.PageSize));
            }

            var tearDownFrom = validBytes <= 0
                ? vma.Start
                : vma.Start + (ulong)((validBytes + LinuxConstants.PageOffsetMask) / LinuxConstants.PageSize *
                                     LinuxConstants.PageSize);
            if (tearDownFrom < vma.End)
                ranges.Add(new NativeRange(tearDownFrom, vma.End - tearDownFrom));
#endif
        }

        MergeRangesInPlace(ranges);
        return new FileTruncateMetadata(ranges, [.. touchedVmAnonVmas]);
    }

    private List<NativeRange> CollectExecutableFileContentRanges(Inode inode, long start, long len)
    {
        var ranges = new List<NativeRange>();
        if (len <= 0) return ranges;

#if FIBER_NATIVE_KERNEL
        foreach (var area in _vmas)
        {
            if (VmaReferencesInode(area, inode) &&
                NativeRangeHandle.fk_area_code_range(area.Range, start, len, out var guest, out var count) != 0)
                ranges.Add(new NativeRange(guest, count));
        }
#else
        long end;
        try
        {
            end = checked(start + len);
        }
        catch (OverflowException)
        {
            end = long.MaxValue;
        }

        foreach (var vma in _vmas)
        {
            if ((vma.Perms & Protection.Exec) == 0) continue;
            if (!VmaReferencesInode(vma, inode)) continue;

            var mappingStart = vma.Offset;
            long mappingEnd;
            try
            {
                mappingEnd = checked(vma.Offset + (long)vma.Length);
            }
            catch (OverflowException)
            {
                mappingEnd = long.MaxValue;
            }

            var overlapStart = Math.Max(start, mappingStart);
            var overlapEnd = Math.Min(end, mappingEnd);
            if (overlapStart >= overlapEnd) continue;

            var guestStart = vma.Start + (ulong)(overlapStart - mappingStart);
            var guestLen = (ulong)(overlapEnd - overlapStart);
            ranges.Add(new NativeRange(guestStart, guestLen));
        }

#endif
        MergeRangesInPlace(ranges);
        return ranges;
    }

    public void NotifyFileContentChanged(Inode inode, long start, long len, IReadOnlyList<Engine> engines)
    {
        var ranges = CollectExecutableFileContentRanges(inode, start, len);
        if (ranges.Count == 0)
            return;

        var sequence = BumpCodeCacheSequence();
        foreach (var range in ranges)
            RecordCodeCacheResetRange(sequence, range.Start, range.Length);

        if (engines.Count == 0)
            return;

        foreach (var engine in engines)
        {
            foreach (var range in ranges)
                engine.ResetCodeCacheByRange(range.Start, range.Length);
            engine.AddressSpaceCodeCacheSequenceSeen = sequence;
        }
    }

    public void OnFileTruncate(Inode inode, long newSize, Engine engine)
    {
        OnFileTruncate(inode, newSize, [engine]);
    }

    public void OnFileTruncate(Inode inode, long newSize, IReadOnlyList<Engine> engines)
    {
        var metadata = CollectFileTruncateMetadata(inode, newSize);
        var ranges = metadata.Ranges;

        if (ranges.Count == 0)
        {
            foreach (var privateObject in metadata.PrivateObjects)
                privateObject.TruncateFilePrivatePagesToSize(newSize);
            return;
        }

        var sequence = BumpCodeCacheSequence();
        foreach (var range in ranges)
            RecordCodeCacheResetRange(sequence, range.Start, range.Length);

        if (engines.Count == 0)
        {
            foreach (var range in ranges)
                ReleaseGuestPageLocksInRange(range.Start, range.Start + range.Length);
            RecordPendingMetadataOnlyNativeRemaps(ranges);
        }
        else
        {
            var primary = GetPrimarySharedMmuEngine(engines, nameof(OnFileTruncate))!;

            foreach (var range in ranges)
            {
                ReleaseGuestPageLocksInRange(range.Start, range.Start + range.Length);
                TearDownNativeMappings(
                    primary,
                    range.Start,
                    range.Length,
                    false,
                    true);
            }

            primary.AddressSpaceCodeCacheSequenceSeen = sequence;

            foreach (var range in ranges)
                AssertPageBindingsReleasedForRange(range.Start, range.Length, "OnFileTruncate");
        }

        foreach (var privateObject in metadata.PrivateObjects)
            privateObject.TruncateFilePrivatePagesToSize(newSize);
    }

    internal WindowsHostMappedResizePlan SuspendHostMappedFileViewsForResize(Inode inode, IReadOnlyList<Engine> engines)
    {
        if (!OperatingSystem.IsWindows())
            return WindowsHostMappedResizePlan.Empty;

        var guestPages = new List<ulong>();
        var seenGuestPages = new HashSet<ulong>();
        var invalidateRanges = new List<NativeRange>();
        Dictionary<MappingBackedInode, HashSet<uint>>? retireByInode = null;
        if (inode is MappingBackedInode mappingBackedInode)
        {
            foreach (var record in mappingBackedInode.SnapshotMappingPageRecords())
            {
                if (record.BackingKind != FilePageBackingKind.HostMappedWindow)
                    continue;

                retireByInode ??= [];
                if (!retireByInode.TryGetValue(mappingBackedInode, out var retiredPages))
                {
                    retiredPages = [];
                    retireByInode[mappingBackedInode] = retiredPages;
                }

                retiredPages.Add(record.PageIndex);
            }
        }

        foreach (var pageAddr in PageMapping.SnapshotMappedPages())
        {
            if (!PageMapping.TryGetBinding(pageAddr, out var bindingNullable) || !bindingNullable.HasValue)
                continue;

            var binding = bindingNullable.Value;
            if (binding.OwnerKind != MappedPageOwnerKind.AddressSpace)
                continue;

            var vma = FindVmArea(pageAddr);
            if (vma == null || !VmaReferencesInode(vma, inode))
                continue;

            if (!ReferenceEquals(binding.Mapping, vma.VmMapping))
                continue;

            var mappingInode = ResolveCurrentFileMappingBacking(vma.FileMapping);
            if (mappingInode == null)
                continue;

            var pageIndex = GetVmaPageIndex(vma, pageAddr);
            if (!mappingInode.TryGetMappingPageRecord(pageIndex, out var record) ||
                record.BackingKind != FilePageBackingKind.HostMappedWindow)
                continue;

            if (!seenGuestPages.Add(pageAddr))
                continue;

            guestPages.Add(pageAddr);
            invalidateRanges.Add(new NativeRange(pageAddr, LinuxConstants.PageSize));
            retireByInode ??= [];
            if (!retireByInode.TryGetValue(mappingInode, out var retiredPages))
            {
                retiredPages = [];
                retireByInode[mappingInode] = retiredPages;
            }

            retiredPages.Add(pageIndex);
        }

        if (guestPages.Count == 0 && (retireByInode == null || retireByInode.Count == 0))
            return WindowsHostMappedResizePlan.Empty;

        if (inode is MappingBackedInode releaseTargetInode)
            ReleaseHostMappedGuestLocksForInode(releaseTargetInode);

        if (invalidateRanges.Count > 0)
        {
            guestPages.Sort();
            MergeRangesInPlace(invalidateRanges);
            var sequence = BumpCodeCacheSequence();
            foreach (var range in invalidateRanges)
                RecordCodeCacheResetRange(sequence, range.Start, range.Length);

            if (engines.Count > 0)
            {
                var primary = GetPrimarySharedMmuEngine(engines, nameof(SuspendHostMappedFileViewsForResize))!;
                foreach (var range in invalidateRanges)
                    TearDownNativeMappings(primary, range.Start, range.Length, false, true);
                primary.AddressSpaceCodeCacheSequenceSeen = sequence;
            }
        }

        if (retireByInode != null)
        {
            foreach (var entry in retireByInode)
            {
                var mapping = entry.Key.AcquireMappingRef();
                try
                {
                    foreach (var pageIndex in entry.Value)
                    {
                        if (!entry.Key.TryGetMappingPageRecord(pageIndex, out var record) ||
                            record.BackingKind != FilePageBackingKind.HostMappedWindow)
                            continue;

                        var removedResidentPages = mapping.RemovePagesInRange(pageIndex, pageIndex + 1);
                        if (removedResidentPages == 0)
                        {
                            if (entry.Key.TryGetMappingPageRecord(pageIndex, out record) &&
                                record.BackingKind == FilePageBackingKind.HostMappedWindow)
                                entry.Key.ReleaseInstalledMappingPage(record);
                        }
                        else if (entry.Key.TryGetMappingPageRecord(pageIndex, out record) &&
                                 record.BackingKind == FilePageBackingKind.HostMappedWindow)
                        {
                            entry.Key.ReleaseInstalledMappingPage(record);
                        }
                    }
                }
                finally
                {
                    mapping.Release();
                }
            }
        }

        return new WindowsHostMappedResizePlan([.. guestPages]);
    }

    internal void RestoreHostMappedFileViewsAfterResize(WindowsHostMappedResizePlan plan, long newSize,
        IReadOnlyList<Engine> engines)
    {
        if (!OperatingSystem.IsWindows() || plan.GuestPages.Length == 0)
            return;

        if (engines.Count == 0)
            return;

        var primary = GetPrimarySharedMmuEngine(engines, nameof(RestoreHostMappedFileViewsAfterResize))!;
        foreach (var guestPageStart in plan.GuestPages)
        {
            if (newSize <= 0 || guestPageStart >= (ulong)newSize)
                continue;

            if (HandleFaultDetailed(guestPageStart, false, primary) != FaultResult.Handled)
            {
                throw new InvalidOperationException(
                    $"Failed to restore host-mapped file page after truncate at 0x{guestPageStart:X8}.");
            }
        }
    }

    public void UnmapMappingRange(Inode inode, long start, long len, bool evenCows, IReadOnlyList<Engine> engines)
    {
        if (len <= 0) return;
#if !FIBER_NATIVE_KERNEL
        long end;
        try
        {
            end = checked(start + len);
        }
        catch (OverflowException)
        {
            end = long.MaxValue;
        }
#endif

        var ranges = new List<NativeRange>();
        foreach (var vma in _vmas)
        {
            if (!VmaReferencesInode(vma, inode)) continue;

#if FIBER_NATIVE_KERNEL
            var anonVma = vma.VmAnonVma;
            var status = NativeBackingPolicy.fk_area_unmap_backing(vma.Range, start, len,
                evenCows ? 1 : 0, anonVma != null ? 1 : 0, out var plan);
            if (status < 0) throw new OverflowException("Invalid backing unmap range.");
            if (status == 0) continue;
            if (plan.ExcludeCow == 0)
            {
                ranges.Add(new NativeRange(plan.Start, plan.End - plan.Start));
                continue;
            }
            var shadows = new List<uint>();
            var first = checked((uint)plan.First);
            var normalAfter = (uint)Math.Min(plan.After, uint.MaxValue);
            if (first < normalAfter)
                anonVma!.Pages.VisitResidentPagesInRange(first, normalAfter, (index, page) =>
                {
                    if (page.Ptr != IntPtr.Zero) shadows.Add(index);
                });
            if (plan.After > uint.MaxValue && anonVma!.PeekVmPage(uint.MaxValue) is { } last && last.Ptr != IntPtr.Zero)
                shadows.Add(uint.MaxValue);
            NativeBackingPolicy.AddUnshadowedRanges(plan, shadows, ranges);
#else
            var mappingStart = vma.Offset;
            var mappingEnd = vma.Offset + (long)vma.Length;
            var overlapStart = Math.Max(start, mappingStart);
            var overlapEnd = Math.Min(end, mappingEnd);
            if (overlapStart >= overlapEnd) continue;

            var guestStart = (vma.Start + (ulong)(overlapStart - mappingStart)) & LinuxConstants.PageMask64;
            var guestEnd = (vma.Start + (ulong)(overlapEnd - mappingStart) + LinuxConstants.PageOffsetMask) &
                           LinuxConstants.PageMask64;
            if (guestEnd <= guestStart) continue;

            if (!evenCows && (vma.Flags & MapFlags.Private) != 0 && vma.VmAnonVma is { } anonVma)
            {
                // Preserve materialized COW private pages, but invalidate clean private pages
                // that still read directly from the shared backing page cache.
                for (var p = guestStart; p < guestEnd; p += LinuxConstants.PageSize)
                {
                    if (anonVma.PeekPage(vma.GetPageIndex(p)) == IntPtr.Zero)
                        ranges.Add(new NativeRange(p, LinuxConstants.PageSize));
                }
                continue;
            }

            ranges.Add(new NativeRange(guestStart, guestEnd - guestStart));
#endif
        }

        if (ranges.Count == 0) return;
        MergeRangesInPlace(ranges);
        var sequence = BumpCodeCacheSequence();
        foreach (var range in ranges)
            RecordCodeCacheResetRange(sequence, range.Start, range.Length);

        if (engines.Count == 0)
        {
            foreach (var range in ranges)
                ReleaseGuestPageLocksInRange(range.Start, range.Start + range.Length);
            RecordPendingMetadataOnlyNativeRemaps(ranges);
            return;
        }

        var primary = GetPrimarySharedMmuEngine(engines, nameof(UnmapMappingRange))!;
        foreach (var range in ranges)
        {
            ReleaseGuestPageLocksInRange(range.Start, range.Start + range.Length);
            TearDownNativeMappings(primary, range.Start, range.Length, false, true);
        }
        primary.AddressSpaceCodeCacheSequenceSeen = sequence;
    }

    // A device staging allocation belongs to the current guest address space and is
    // recreated by the driver after fork, independently of the parent's device session.
    public VmArea MapDeviceStaging(Engine engine, ulong length, string name)
        => MapDevicePrivateRegion(engine, length, name, deviceContents: true);

    // Guest-visible dispatch/string metadata contains no native device memory.
    public VmArea MapDeviceGuestMetadata(Engine engine, ulong length, string name)
        => MapDevicePrivateRegion(engine, length, name, deviceContents: false);

    private VmArea MapDevicePrivateRegion(Engine engine, ulong length, string name, bool deviceContents)
    {
        using var scope = ProcessAddressSpaceSync.EnterAddressSpaceScope(engine);
        var address = Mmap(0, length, Protection.Read | Protection.Write,
            MapFlags.Private | MapFlags.Anonymous, null, 0, name, engine);
        var area = FindVmArea(address)!;
        area.DontFork = true;
        area.IsDeviceStaging = deviceContents;
        return area;
    }

    public void UnmapDeviceStaging(Engine engine, VmArea area, ulong address, ulong length)
    {
        using var scope = ProcessAddressSpaceSync.EnterAddressSpaceScope(engine);
        if (ReferenceEquals(FindVmArea(address), area) && area.Start == address && area.Length == length)
            ProcessAddressSpaceSync.Munmap(this, engine, address, length);
    }

    /// <summary>
    ///     True when any part of [address, address+length) is still covered by a VMA the caller still owns.
    ///     A guest mprotect or partial munmap splits the recorded VMA, so identity of the original
    ///     <see cref="VmArea" /> is not a usable liveness test for a device mapping.
    ///     Runs under the address-space scope like every other mapping mutation, so the answer and the
    ///     teardown it authorizes observe the same address-space state on the scheduler thread.
    /// </summary>
    public bool HasDeviceMapping(Engine engine, ulong address, ulong length, Func<VmArea, bool> owns)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(owns);
        using var scope = ProcessAddressSpaceSync.EnterAddressSpaceScope(engine);
        return HasOwnedDeviceFragment(address, length, owns);
    }

    private bool HasOwnedDeviceFragment(ulong address, ulong length, Func<VmArea, bool> owns)
    {
        if (length == 0) return false;
        var end = checked(address + length);
        var live = false;
        VisitVmAreasInRange(address, end, vma =>
        {
            if (owns(vma)) live = true;
        });
        return live;
    }

    private bool HasForeignDeviceFragment(ulong address, ulong length, Func<VmArea, bool> owns)
    {
        var end = checked(address + length);
        var foreign = false;
        VisitVmAreasInRange(address, end, vma =>
        {
            if (!owns(vma)) foreign = true;
        });
        return foreign;
    }

    /// <summary>
    ///     Unmap [address, address+length) while every VMA covering it still belongs to the caller.
    ///     Returns false without unmapping anything when an unrelated mapping has taken over part of the
    ///     range, so a caller never tears down a mapping it does not own. The ownership decision and the
    ///     teardown it authorizes run in the same address-space scope.
    /// </summary>
    public bool TryUnmapDeviceMapping(Engine engine, ulong address, ulong length, Func<VmArea, bool> owns)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(owns);
        if (length == 0) return true;
        using var scope = ProcessAddressSpaceSync.EnterAddressSpaceScope(engine);
        if (HasForeignDeviceFragment(address, length, owns)) return false;
        return ProcessAddressSpaceSync.Munmap(this, engine, address, length) == 0;
    }

    public ulong Mmap(ulong addr, ulong len, Protection perms, MapFlags flags, LinuxFile? file, long offset,
        string name, Engine engine)
    {
        return Mmap(addr, len, perms, flags, file, offset, name, engine, null);
    }

    internal ulong Mmap(ulong addr, ulong len, Protection perms, MapFlags flags, LinuxFile? file, long offset,
        string name, Engine engine, TbCohWorkSet? tbCohWorkSet)
    {
#if FIBER_NATIVE_KERNEL
        var vma = new VmArea { Name = name };
        var layout = GetNativeLayout(GetTaskSize(engine));
        var rc = NativeVmaIndex.fk_vm_prepare_map(_vmas.Index, in layout, vma.Range, addr, len, perms, flags,
            offset, file == null ? 0 : 1, out var plan);
        switch (rc)
        {
            case -(int)Errno.EINVAL:
                throw new ArgumentException("Mapping requires a page-aligned address and nonzero length.");
            case -(int)Errno.EEXIST:
                throw new InvalidOperationException("Overlap detected");
            case 0:
                break;
            default:
                throw new OutOfMemoryException("Mapping exceeds address space, page index or VMA limit.");
        }
        addr = plan.Start;
        len = plan.End - addr;
#else
        // Align to 4k
        if ((addr & LinuxConstants.PageOffsetMask) != 0)
            throw new ArgumentException("Address not aligned");

        // Round up len to 4k
        if (len > ulong.MaxValue - LinuxConstants.PageOffsetMask)
            throw new OutOfMemoryException("Mapping length overflow");
        len = (len + LinuxConstants.PageOffsetMask) & LinuxConstants.PageMask64;
        if (len == 0)
            throw new ArgumentException("Mapping length must be non-zero", nameof(len));

        var isFixedNoReplace = (flags & MapFlags.FixedNoReplace) != 0;
        var isFixed = (flags & MapFlags.Fixed) != 0 || isFixedNoReplace;

        var taskSize = GetTaskSize(engine);
        if (addr == 0)
        {
            addr = FindFreeRegion(len, taskSize);
            if (addr == 0)
                throw new OutOfMemoryException("Execution out of memory");
        }

        ulong end;
        try
        {
            end = checked(addr + len);
        }
        catch (OverflowException)
        {
            throw new OutOfMemoryException("Mapping range overflow");
        }

        if (end > taskSize)
            throw new OutOfMemoryException("Mapping exceeds user task address space");

        if (!CanAllocateVmas(1))
            throw new OutOfMemoryException("Execution out of memory (max_map_count exceeded)");

        if (CheckOverlap(addr, end))
        {
            if (isFixed)
                throw new InvalidOperationException("Overlap detected");

            // Linux treats a non-MAP_FIXED address as a hint. If the hinted range is busy,
            // the kernel is free to place the mapping elsewhere instead of failing.
            addr = FindFreeRegion(len, taskSize);
            if (addr == 0)
                throw new OutOfMemoryException("Execution out of memory");

            end = checked(addr + len);
        }

        var isShared = (flags & MapFlags.Shared) != 0;
        var isPrivate = (flags & MapFlags.Private) != 0;
#endif
        AddressSpace? sharedObj = null;
        AnonVma? privateObj = null;
#if !FIBER_NATIVE_KERNEL
        ulong vmPgoff = 0;
#endif
        VmaFileMapping? fileMapping = null;

        LinuxFile? anonymousSharedFile = null;
        VmArea? createdVma = null;
        try
        {
#if FIBER_NATIVE_KERNEL
            if (plan.Backing == NativeVmaIndex.Backing.Shmem)
                file = anonymousSharedFile = MemoryContext.CreateSharedAnonymousMappingFile(len);
            if (plan.Backing is NativeVmaIndex.Backing.File or NativeVmaIndex.Backing.Shmem)
            {
                var backing = ResolveInitialFileMappingBacking(file)!;
                sharedObj = backing.AcquireMappingRef();
                fileMapping = new VmaFileMapping(file!, file!.OpenedInode, backing);
            }
            else if (plan.Backing == NativeVmaIndex.Backing.Zero)
                sharedObj = MemoryContext.AcquireZeroMappingRef();

            vma.FileMapping = fileMapping;
            vma.VmMapping = sharedObj;
            ValidateVmaBindings(vma);
            _vmas.Publish(in plan, vma);
            createdVma = vma;
            TrackMappedInodeOnVmaAdded(vma);
#else
            if (file == null)
            {
                if (isShared)
                {
                    // Linux models MAP_SHARED|MAP_ANONYMOUS with an internal shmem/tmpfs backing object.
                    anonymousSharedFile = MemoryContext.CreateSharedAnonymousMappingFile(len);
                    file = anonymousSharedFile;
                    var backingInode = ResolveInitialFileMappingBacking(file)!;
                    sharedObj = backingInode.AcquireMappingRef();
                    fileMapping = new VmaFileMapping(file, file.OpenedInode, backingInode);
                    vmPgoff = (flags & MapFlags.GrowDown) != 0 ? addr / LinuxConstants.PageSize : 0;
                }
                else if (isPrivate)
                {
                    sharedObj = MemoryContext.AcquireZeroMappingRef();
                    vmPgoff = (flags & MapFlags.GrowDown) != 0 ? addr / LinuxConstants.PageSize : 0;
                }
            }
            else if (isShared)
            {
                // MAP_SHARED file: share the inode's global page cache
                var backingInode = ResolveInitialFileMappingBacking(file)!;
                sharedObj = backingInode.AcquireMappingRef();
                vmPgoff = (ulong)(offset / LinuxConstants.PageSize);
                fileMapping = new VmaFileMapping(file, file.OpenedInode, backingInode);
            }
            else
            {
                // MAP_PRIVATE file: clean reads come from inode mapping, private COW pages are created lazily.
                var backingInode = ResolveInitialFileMappingBacking(file)!;
                sharedObj = backingInode.AcquireMappingRef();
                vmPgoff = (ulong)(offset / LinuxConstants.PageSize);
                fileMapping = new VmaFileMapping(file, file.OpenedInode, backingInode);
            }

            var vma = new VmArea
            {
                Start = addr,
                End = end,
                Perms = perms,
                Flags = flags,
                FileMapping = fileMapping,
                Offset = offset,
                VmPgoff = vmPgoff,
                DontFork = false,
                Name = name,
                VmMapping = sharedObj,
                VmAnonVma = privateObj
            };
            createdVma = vma;

            InsertVmaSorted(vma);
#endif
            RegisterVmAreaAttachments(vma, tbCohWorkSet);
            anonymousSharedFile = null;
            return addr;
        }
        catch
        {
            // The caller still owns `file` when Mmap fails, so do not release
            // fileMapping here. Remove a partially inserted VMA and balance every
            // object/mapping reference acquired above instead.
            if (createdVma != null &&
                TryGetVmAreaWindow(createdVma.Start, createdVma.End, out var removeIndex, out _) &&
                ReferenceEquals(_vmas[removeIndex], createdVma))
            {
                try
                {
                    UnregisterVmAreaAttachments(createdVma);
                }
                catch
                {
                    // Preserve the original mapping failure; cleanup is best effort.
                }

                _vmas.RemoveRange(removeIndex, 1);
                TrackMappedInodeOnVmaRemoved(createdVma);
            }

            privateObj?.Release();
            sharedObj?.Release();
            anonymousSharedFile?.Close();
            throw;
        }
    }

    public VMAManager Clone()
    {
        return Clone(out _);
    }

    internal VMAManager Clone(out List<NativeRange> skippedDontForkRanges)
    {
        skippedDontForkRanges = [];
        var newMM = new VMAManager(MemoryContext);
        newMM.Layout = Layout?.Clone();
#if FIBER_NATIVE_KERNEL
        newMM._vmas.EnsureCapacity(NativeVmaIndex.fk_vm_inherited_count(_vmas.Index));
        foreach (var vma in _vmas)
        {
            var child = vma.CopyRange(MemoryContext, out var skipPages);
            if (skipPages && vma.Length != 0)
                skippedDontForkRanges.Add(new NativeRange(vma.Start, vma.Length));
            if (child == null) continue;
            newMM._vmas.Add(child);
            newMM.TrackMappedInodeOnVmaAdded(child);
            newMM.RegisterVmAreaAttachments(child);
        }
#else
        var inheritedVmaCount = 0;
        foreach (var vma in _vmas)
            if (!vma.DontFork) inheritedVmaCount++;
        newMM._vmas.EnsureCapacity(inheritedVmaCount);
        foreach (var vma in _vmas)
        {
            if (vma.DontFork)
            {
                if (vma.Length != 0)
                    skippedDontForkRanges.Add(new NativeRange(vma.Start, vma.Length));
                continue;
            }

            if (vma.WipeOnFork)
            {
                if (vma.Length != 0)
                    skippedDontForkRanges.Add(new NativeRange(vma.Start, vma.Length));
                var wiped = vma.Clone();
                wiped.Flags &= ~MapFlags.Locked;
                wiped.LockOnFault = false;
                wiped.VmAnonVma?.Release();
                wiped.VmAnonVma = null;
                wiped.VmMapping?.Release();
                wiped.VmMapping = MemoryContext.AcquireZeroMappingRef();
                newMM._vmas.Add(wiped);
                newMM.TrackMappedInodeOnVmaAdded(wiped);
                newMM.RegisterVmAreaAttachments(wiped);
                continue;
            }

            var cloned = vma.Clone();
            cloned.Flags &= ~MapFlags.Locked;
            cloned.LockOnFault = false;
            newMM._vmas.Add(cloned);
            newMM.TrackMappedInodeOnVmaAdded(cloned);
            newMM.RegisterVmAreaAttachments(cloned);
        }

#endif
        if (skippedDontForkRanges.Count > 1)
            MergeRangesInPlace(skippedDontForkRanges);
        else if (skippedDontForkRanges.Count == 0)
            newMM.PageMapping.EnsureCapacityFrom(PageMapping);

        foreach (var pageAddr in PageMapping.SnapshotMappedPages())
        {
            if (!PageMapping.TryGetBinding(pageAddr, out var bindingNullable) || !bindingNullable.HasValue) continue;

            var binding = bindingNullable.Value;
            var clonedVma = newMM.FindVmArea(pageAddr);
            if (clonedVma == null)
            {
                if (FindVmArea(pageAddr)?.DontFork == true)
                    continue;

                throw new InvalidOperationException(
                    $"Cloned page binding lost VMA context: page=0x{pageAddr:X8}, owner={binding.OwnerKind}");
            }

            if (clonedVma.WipeOnFork)
                continue;

            var pageIndex = clonedVma.GetPageIndex(pageAddr);
            MappedPageBinding clonedBinding;
            if (binding.OwnerKind == MappedPageOwnerKind.AnonVma &&
                clonedVma.VmAnonVma?.PeekVmPage(pageIndex) is { } anonPage)
                clonedBinding = MappedPageBinding.FromAnonVmaPage(clonedVma.VmAnonVma, pageIndex, anonPage);
            else if (binding.OwnerKind == MappedPageOwnerKind.AddressSpace &&
                     clonedVma.VmMapping?.PeekVmPage(pageIndex) is { } sharedPage)
                clonedBinding = MappedPageBinding.FromAddressSpacePage(clonedVma.VmMapping, pageIndex, sharedPage);
            else
                throw new InvalidOperationException(
                    $"Clone encountered unmanaged page binding owner={binding.OwnerKind} page=0x{pageAddr:X8}.");

            _ = newMM.PageMapping.AddBinding(pageAddr, clonedBinding, out _);
        }
        newMM.PageMapping.CompleteCloneReservation();
        return newMM;
    }

    public int MadviseForkInheritance(ulong addr, ulong len, bool dontFork)
    {
#if FIBER_NATIVE_KERNEL
        return NativeFlags(addr, len, EditKind.DontFork, dontFork);
#else
        return ApplyVmaFlagRange(addr, len, vma => vma.DontFork = dontFork);
#endif
    }

    public int SetAnonymousVmaName(ulong addr, ulong len, string? name)
    {
#if FIBER_NATIVE_KERNEL
        if (len == 0) return 0;
        if (len > ulong.MaxValue - addr) return -(int)Errno.ENOMEM;
        return EditWindow(addr, addr + len, EditKind.Split, out _, name: name, setName: true);
#else
        if (len == 0) return 0;
        if (len > ulong.MaxValue - addr ||
            !TryGetContiguousVmaWindow(addr, addr + len, out var start, out var end))
            return -(int)Errno.ENOMEM;

        var unchanged = true;
        for (var i = start; i < end; i++)
        {
            if (_vmas[i].IsFileBacked || (_vmas[i].Flags & MapFlags.Anonymous) == 0)
                return -(int)Errno.EINVAL;
            unchanged &= string.Equals(_vmas[i].AnonymousName, name, StringComparison.Ordinal);
        }
        if (unchanged) return 0;

        // Naming is metadata only: reuse the VMA range splitter so partially
        // covered mappings retain their permissions, backing and page identity.
        return ApplyVmaFlagRange(addr, len, vma => vma.AnonymousName = name);
#endif
    }

    public int MadviseWipeOnFork(ulong addr, ulong len, bool wipeOnFork)
    {
#if FIBER_NATIVE_KERNEL
        return NativeFlags(addr, len, EditKind.Wipe, wipeOnFork);
#else
        if (len == 0) return 0;
        ulong end;
        try
        {
            end = checked(addr + len);
        }
        catch (OverflowException)
        {
            return -(int)Errno.ENOMEM;
        }

        if (!TryGetContiguousVmaWindow(addr, end, out var startIndex, out var endIndexExclusive))
            return -(int)Errno.ENOMEM;

        for (var i = startIndex; i < endIndexExclusive; i++)
        {
            var vma = _vmas[i];
            if (vma.IsFileBacked || (vma.Flags & MapFlags.Private) == 0 || (vma.Flags & MapFlags.Shared) != 0)
                return -(int)Errno.EINVAL;
        }

        return ApplyVmaFlagRange(addr, len, vma => vma.WipeOnFork = wipeOnFork);
#endif
    }

#if !FIBER_NATIVE_KERNEL
    private int ApplyVmaFlagRange(ulong addr, ulong len, Action<VmArea> mutateVma)
    {
        if (len == 0) return 0;

        ulong end;
        try
        {
            end = checked(addr + len);
        }
        catch (OverflowException)
        {
            return -(int)Errno.ENOMEM;
        }

        if (!TryGetContiguousVmaWindow(addr, end, out var startIndex, out var endIndexExclusive))
            return -(int)Errno.ENOMEM;

        var additionalVmas = 0;
        for (var i = startIndex; i < endIndexExclusive; i++)
        {
            var v = _vmas[i];
            var overlapStart = Math.Max(v.Start, addr);
            var overlapEnd = Math.Min(v.End, end);
            if (overlapStart >= overlapEnd) continue;
            if (overlapStart > v.Start && overlapEnd < v.End)
                additionalVmas += 2;
            else if (overlapStart > v.Start || overlapEnd < v.End)
                additionalVmas += 1;
        }
        if (additionalVmas > 0 && !CanAllocateVmas(additionalVmas))
            return -(int)Errno.ENOMEM;

        var replacements = new List<VmArea>(endIndexExclusive - startIndex + 2);
        List<VmArea>? addedVmas = null;

        for (var i = startIndex; i < endIndexExclusive; i++)
        {
            var vma = _vmas[i];
            var overlapStart = Math.Max(vma.Start, addr);
            var overlapEnd = Math.Min(vma.End, end);
            if (overlapStart >= overlapEnd)
                continue;

            var oldStart = vma.Start;
            var oldEnd = vma.End;
            var oldOffset = vma.Offset;

            if (overlapStart == oldStart && overlapEnd == oldEnd)
            {
                mutateVma(vma);
                replacements.Add(vma);
                continue;
            }

            var originalFileMapping = vma.FileMapping;
            var midDiff = (long)(overlapStart - oldStart);
            var mid = new VmArea
            {
                Start = overlapStart,
                End = overlapEnd,
                Perms = vma.Perms,
                Flags = vma.Flags,
                FileMapping = null,
                Offset = vma.File != null ? oldOffset + midDiff : 0,
                VmPgoff = vma.GetPageIndex(overlapStart),
                DontFork = vma.DontFork,
                IsDeviceStaging = vma.IsDeviceStaging,
                WipeOnFork = vma.WipeOnFork,
                LockOnFault = vma.LockOnFault,
                GrowDownLimit = vma.GrowDownLimit,
                GrowDownGuardGap = vma.GrowDownGuardGap,
                Name = vma.Name,
                AnonymousName = vma.AnonymousName,
                VmMapping = vma.VmMapping,
                VmAnonVma = ShareVmAnonVmaForSplit(vma),
                SyntheticZeroStart = vma.SyntheticZeroStart,
                SyntheticZeroEnd = vma.SyntheticZeroEnd
            };
            vma.VmMapping?.AddRef();
            mid.TrimSyntheticZeroRangeToBounds();
            mutateVma(mid);

            var hasLeft = overlapStart > oldStart;
            var hasRight = overlapEnd < oldEnd;
            mid.FileMapping = hasLeft ? originalFileMapping?.AddRef() : originalFileMapping;

            // Copy both siblings before clamping the original synthetic-zero range.
            VmArea? right = null;
            if (hasRight)
            {
                var rightDiff = (long)(overlapEnd - oldStart);
                right = new VmArea
                {
                    Start = overlapEnd,
                    End = oldEnd,
                    Perms = vma.Perms,
                    Flags = vma.Flags,
                    FileMapping = originalFileMapping?.AddRef(),
                    Offset = vma.File != null ? oldOffset + rightDiff : 0,
                    VmPgoff = vma.GetPageIndex(overlapEnd),
                    DontFork = vma.DontFork,
                    IsDeviceStaging = vma.IsDeviceStaging,
                    WipeOnFork = vma.WipeOnFork,
                    LockOnFault = vma.LockOnFault,
                    GrowDownLimit = vma.GrowDownLimit,
                    GrowDownGuardGap = vma.GrowDownGuardGap,
                    Name = vma.Name,
                    AnonymousName = vma.AnonymousName,
                    VmMapping = vma.VmMapping,
                    VmAnonVma = ShareVmAnonVmaForSplit(vma),
                    SyntheticZeroStart = vma.SyntheticZeroStart,
                    SyntheticZeroEnd = vma.SyntheticZeroEnd
                };
                vma.VmMapping?.AddRef();
                right.TrimSyntheticZeroRangeToBounds();
            }

            if (!hasLeft)
            {
                var oldPrivate = vma.VmAnonVma;
                vma.Start = mid.Start;
                vma.End = mid.End;
                vma.Perms = mid.Perms;
                vma.Flags = mid.Flags;
                vma.FileMapping = mid.FileMapping;
                vma.Offset = mid.Offset;
                vma.VmPgoff = mid.VmPgoff;
                vma.DontFork = mid.DontFork;
                vma.IsDeviceStaging = mid.IsDeviceStaging;
                vma.WipeOnFork = mid.WipeOnFork;
                vma.LockOnFault = mid.LockOnFault;
                vma.GrowDownLimit = mid.GrowDownLimit;
                vma.GrowDownGuardGap = mid.GrowDownGuardGap;
                vma.Name = mid.Name;
                vma.AnonymousName = mid.AnonymousName;
                vma.VmMapping = mid.VmMapping;
                vma.VmAnonVma = mid.VmAnonVma;
                vma.SyntheticZeroStart = mid.SyntheticZeroStart;
                vma.SyntheticZeroEnd = mid.SyntheticZeroEnd;
                mid.VmAnonVma = null;
                mid.FileMapping = null;
                mid.VmMapping?.Release();
                oldPrivate?.Release();

                replacements.Add(vma);
                if (right != null)
                {
                    replacements.Add(right);
                    (addedVmas ??= []).Add(right);
                }
            }
            else
            {
                vma.Start = oldStart;
                vma.End = overlapStart;
                vma.TrimSyntheticZeroRangeToBounds();
                replacements.Add(vma);
                replacements.Add(mid);
                (addedVmas ??= []).Add(mid);
                if (right != null)
                {
                    replacements.Add(right);
                    addedVmas.Add(right);
                }
            }

            if (hasLeft)
                RebindRmapRefsForVmaRange(vma, mid, overlapStart, overlapEnd, vma.Perms, vma.Perms);

            if (right != null)
                RebindRmapRefsForVmaRange(vma, right, overlapEnd, oldEnd, vma.Perms, vma.Perms);

            ResetVmAreaAttachmentsForSplit(vma, hasLeft ? mid : right, hasLeft ? right : null);
        }

        ReplaceVmaWindow(startIndex, endIndexExclusive - startIndex, replacements);

        if (addedVmas != null)
            foreach (var vma in addedVmas)
                TrackMappedInodeOnVmaAdded(vma);

        return 0;
    }

#endif
    public int MadviseDontNeed(ulong addr, ulong len, Engine engine, out bool resetCodeCacheRange)
    {
        resetCodeCacheRange = false;
        if (len == 0) return 0;

        ulong end;
        try
        {
            end = checked(addr + len);
        }
        catch (OverflowException)
        {
            return -(int)Errno.ENOMEM;
        }

        if (!TryGetContiguousVmaWindow(addr, end, out var startIndex, out var endIndexExclusive))
            return -(int)Errno.ENOMEM;

        for (var i = startIndex; i < endIndexExclusive; i++)
        {
#if FIBER_NATIVE_KERNEL
            if (NativeBackingPolicy.fk_area_dontneed(_vmas[i].Range, addr, end, 0, out _) == -2)
#else
            if ((_vmas[i].Flags & MapFlags.Locked) != 0)
#endif
                return -(int)Errno.EINVAL;
        }

        List<(AnonVma AnonVma, uint StartPageIndex, uint EndPageIndexExclusive)>? pendingObjectPageReleases = null;
        HashSet<IntPtr>? tbCohHostPages = null;

        for (var i = startIndex; i < endIndexExclusive; i++)
        {
            var vma = _vmas[i];
#if FIBER_NATIVE_KERNEL
            var anonVma = vma.VmAnonVma;
            var status = NativeBackingPolicy.fk_area_dontneed(vma.Range, addr, end, anonVma != null ? 1 : 0, out var plan);
            if (status < 0) throw new OverflowException("Invalid MADV_DONTNEED page range.");
            if (status == 0) continue;
            if (plan.ResetCode != 0) resetCodeCacheRange = true;
            if (plan.ReleasePrivate == 0) continue;
            var startPageIndex = plan.First;
            var endPageIndexExclusive = plan.After;
#else
            var overlapStart = Math.Max(vma.Start, addr);
            var overlapEnd = Math.Min(vma.End, end);
            if (overlapStart >= overlapEnd)
                continue;

            if ((vma.Perms & Protection.Exec) != 0)
                resetCodeCacheRange = true;

            var anonVma = vma.VmAnonVma;
            if ((vma.Flags & MapFlags.Private) == 0 || anonVma == null)
                continue;

            var (startPageIndex, endPageIndexExclusive) = GetObjectPageRange(vma, overlapStart, overlapEnd);
            if (startPageIndex >= endPageIndexExclusive)
                continue;
#endif

            for (var pageIndex = startPageIndex; pageIndex < endPageIndexExclusive; pageIndex++)
            {
                var privatePagePtr = anonVma!.PeekPage(pageIndex);
                if (privatePagePtr == IntPtr.Zero)
                    continue;

                (tbCohHostPages ??= new HashSet<IntPtr>()).Add(privatePagePtr);
                var sharedPagePtr = vma.VmMapping?.PeekPage(pageIndex) ?? IntPtr.Zero;
                if (sharedPagePtr != IntPtr.Zero)
                    tbCohHostPages.Add(sharedPagePtr);
            }

            anonVma!.AddRef();
            (pendingObjectPageReleases ??= []).Add((anonVma!, startPageIndex, endPageIndexExclusive));
        }

        var nativeMappingsTornDown = false;
        try
        {
            TearDownNativeMappings(
                engine,
                addr,
                len,
                false,
                resetCodeCacheRange,
                preserveOwnerBinding: pendingObjectPageReleases != null);
            nativeMappingsTornDown = true;
        }
        finally
        {
            ReleasePendingObjectPages(pendingObjectPageReleases, nativeMappingsTornDown);
        }

        ClearTbWpRange(addr, len);
        if (tbCohHostPages != null)
            foreach (var hostPagePtr in tbCohHostPages)
                TbCoh.ApplyWx(MemoryContext, hostPagePtr);

        return 0;
    }

    /// <summary>
    ///     Add a pre-constructed VmArea directly. Used by SysV SHM subsystem.
    /// </summary>
    internal void AddVmaInternal(VmArea vma)
    {
        InsertVmaSorted(vma);
        RegisterVmAreaAttachments(vma);
    }

    public int Munmap(ulong addr, ulong length, Engine engine)
    {
        if (length == 0) return 0;
        HashSet<IntPtr>? unmappedHostPages = null;
        List<(AnonVma AnonVma, uint StartPageIndex, uint EndPageIndexExclusive)>? pendingObjectPageReleases = null;
        ulong end;
        try
        {
            end = checked(addr + length);
        }
        catch (OverflowException)
        {
            return -(int)Errno.EINVAL;
        }

#if FIBER_NATIVE_KERNEL
        var rc = EditWindow(addr, end, EditKind.Remove, out _, engine: engine,
            unmapped: unmappedHostPages = [], pending: pendingObjectPageReleases = []);
        if (rc != 0) return rc;
#else
        if (TryGetVmAreaWindow(addr, end, out var startIndex, out var endIndexExclusive))
        {
            var singleFullRemoval = endIndexExclusive - startIndex == 1 &&
                                    addr <= _vmas[startIndex].Start &&
                                    end >= _vmas[startIndex].End;
            if (singleFullRemoval)
            {
                var vma = _vmas[startIndex];
                SyncVmArea(vma, engine, vma.Start, vma.End, PageWritebackMode.WritebackOnly);
                CollectHostPagesForVmaRange(vma, vma.Start, vma.End, unmappedHostPages ??= []);
                QueueUnmappedObjectPages(vma, vma.Start, vma.End, pendingObjectPageReleases ??= []);
                UnregisterVmAreaAttachments(vma);
                if (ReferenceEquals(_lastFaultVma, vma)) _lastFaultVma = null;
                _vmas.RemoveRange(startIndex, 1);
                TrackMappedInodeOnVmaRemoved(vma);
                vma.VmMapping?.Release();
                vma.VmAnonVma?.Release();
                vma.FileMapping?.Release();
            }
            else
            {
                var additionalVmas = 0;
                for (var i = startIndex; i < endIndexExclusive; i++)
                {
                    var v = _vmas[i];
                    if (addr > v.Start && end < v.End)
                        additionalVmas++;
                }
                if (additionalVmas > 0 && !CanAllocateVmas(additionalVmas))
                    return -(int)Errno.ENOMEM;

                var replacements = new List<VmArea>(endIndexExclusive - startIndex + 1);
                List<VmArea>? removedVmas = null;
                List<VmArea>? addedVmas = null;
                List<VmArea>? registerAfter = null;
                List<VmArea>? releaseAfter = null;

                for (var i = startIndex; i < endIndexExclusive; i++)
                {
                    var vma = _vmas[i];
                    DebugAssert(end > vma.Start && addr < vma.End,
                        $"TryGetVmAreaWindow returned non-overlapping VMA start=0x{vma.Start:X8} end=0x{vma.End:X8}.");

                    // Full removal
                    if (addr <= vma.Start && end >= vma.End)
                    {
                        SyncVmArea(vma, engine, vma.Start, vma.End, PageWritebackMode.WritebackOnly);
                        CollectHostPagesForVmaRange(vma, vma.Start, vma.End, unmappedHostPages ??= []);
                        QueueUnmappedObjectPages(vma, vma.Start, vma.End, pendingObjectPageReleases ??= []);
                        UnregisterVmAreaAttachments(vma);
                        if (ReferenceEquals(_lastFaultVma, vma)) _lastFaultVma = null;
                        (removedVmas ??= []).Add(vma);
                        (releaseAfter ??= []).Add(vma);
                        continue;
                    }

                    // Split (Middle removal)
                    if (addr > vma.Start && end < vma.End)
                    {
                        SyncVmArea(vma, engine, addr, end, PageWritebackMode.WritebackOnly);
                        CollectHostPagesForVmaRange(vma, addr, end, unmappedHostPages ??= []);
                        QueueUnmappedObjectPages(vma, addr, end, pendingObjectPageReleases ??= []);
                        UnregisterVmAreaAttachments(vma);
                        var tailStart = end;
                        var tailEnd = vma.End;
                        long tailOffset = 0;
                        if (vma.File != null)
                        {
                            var diff = (long)(tailStart - vma.Start);
                            tailOffset = vma.Offset + diff;
                        }

                        var tailVmArea = new VmArea
                        {
                            Start = tailStart,
                            End = tailEnd,
                            Perms = vma.Perms,
                            Flags = vma.Flags,
                            FileMapping = vma.FileMapping?.AddRef(),
                            Offset = tailOffset,
                            Name = vma.Name,
                            AnonymousName = vma.AnonymousName,
                            VmMapping = vma.VmMapping,
                            VmAnonVma = ShareVmAnonVmaForSplit(vma),
                            VmPgoff = vma.GetPageIndex(tailStart),
                            DontFork = vma.DontFork,
                            IsDeviceStaging = vma.IsDeviceStaging,
                            WipeOnFork = vma.WipeOnFork,
                            LockOnFault = vma.LockOnFault,
                            GrowDownLimit = vma.GrowDownLimit,
                            GrowDownGuardGap = vma.GrowDownGuardGap,
                            SyntheticZeroStart = vma.SyntheticZeroStart,
                            SyntheticZeroEnd = vma.SyntheticZeroEnd
                        };
                        vma.VmMapping?.AddRef();
                        tailVmArea.TrimSyntheticZeroRangeToBounds();

                        vma.End = addr;
                        vma.TrimSyntheticZeroRangeToBounds();
                        replacements.Add(vma);
                        replacements.Add(tailVmArea);
                        (addedVmas ??= []).Add(tailVmArea);
                        (registerAfter ??= []).Add(vma);
                        registerAfter.Add(tailVmArea);
                        continue;
                    }

                    // Head removal
                    if (addr <= vma.Start && end < vma.End)
                    {
                        SyncVmArea(vma, engine, vma.Start, end, PageWritebackMode.WritebackOnly);
                        CollectHostPagesForVmaRange(vma, vma.Start, end, unmappedHostPages ??= []);
                        QueueUnmappedObjectPages(vma, vma.Start, end, pendingObjectPageReleases ??= []);
                        UnregisterVmAreaAttachments(vma);
                        var diff = end - vma.Start;
                        var newVmPgoff = vma.GetPageIndex(end);
                        vma.Start = end;
                        vma.VmPgoff = newVmPgoff;
                        if (vma.File != null)
                            vma.Offset += (long)diff;
                        vma.TrimSyntheticZeroRangeToBounds();
                        replacements.Add(vma);
                        (registerAfter ??= []).Add(vma);
                        continue;
                    }

                    // Tail removal
                    if (addr > vma.Start && end >= vma.End)
                    {
                        SyncVmArea(vma, engine, addr, vma.End, PageWritebackMode.WritebackOnly);
                        CollectHostPagesForVmaRange(vma, addr, vma.End, unmappedHostPages ??= []);
                        QueueUnmappedObjectPages(vma, addr, vma.End, pendingObjectPageReleases ??= []);
                        UnregisterVmAreaAttachments(vma);
                        vma.End = addr;
                        vma.TrimSyntheticZeroRangeToBounds();
                        replacements.Add(vma);
                        (registerAfter ??= []).Add(vma);
                    }
                }

                ReplaceVmaWindow(startIndex, endIndexExclusive - startIndex, replacements);

                if (removedVmas != null)
                    foreach (var vma in removedVmas)
                        TrackMappedInodeOnVmaRemoved(vma);

                if (addedVmas != null)
                    foreach (var vma in addedVmas)
                        TrackMappedInodeOnVmaAdded(vma);

                if (registerAfter != null)
                    foreach (var vma in registerAfter)
                        RegisterVmAreaAttachments(vma);

                if (releaseAfter != null)
                    foreach (var vma in releaseAfter)
                    {
                        vma.VmMapping?.Release();
                        vma.VmAnonVma?.Release();
                        vma.FileMapping?.Release();
                    }
            }
        }

#endif
        ReleaseGuestPageLocksInRange(addr, end);

        var nativeMappingsTornDown = false;
        try
        {
            TearDownNativeMappings(
                engine,
                addr,
                length,
                false,
                true,
                preserveOwnerBinding: pendingObjectPageReleases != null);
            nativeMappingsTornDown = true;
        }
        finally
        {
            ReleasePendingObjectPages(pendingObjectPageReleases, nativeMappingsTornDown);
        }

        ClearTbWpRange(addr, length);
        if (unmappedHostPages != null)
            foreach (var hostPagePtr in unmappedHostPages)
                TbCoh.ApplyWx(MemoryContext, hostPagePtr);

        return 0;
    }

    public int Mprotect(ulong addr, ulong len, Protection prot, Engine engine, out bool resetCodeCacheRange)
    {
        return Mprotect(addr, len, prot, engine, out resetCodeCacheRange, null);
    }

    internal int Mprotect(ulong addr, ulong len, Protection prot, Engine engine, out bool resetCodeCacheRange,
        TbCohWorkSet? tbCohWorkSet)
    {
        resetCodeCacheRange = false;
        if (len == 0) return 0;

        ulong end;
        try
        {
            end = checked(addr + len);
        }
        catch (OverflowException)
        {
            return -(int)Errno.ENOMEM;
        }

#if FIBER_NATIVE_KERNEL
        var rc = EditWindow(addr, end, EditKind.Protect, out resetCodeCacheRange, (uint)prot, work: tbCohWorkSet);
        if (rc != 0) return rc;
#else
        if (!TryGetContiguousVmaWindow(addr, end, out var startIndex, out var endIndexExclusive))
            return -(int)Errno.ENOMEM;

        {
            var additionalVmas = 0;
            for (var i = startIndex; i < endIndexExclusive; i++)
            {
                var v = _vmas[i];
                var overlapStart = Math.Max(v.Start, addr);
                var overlapEnd = Math.Min(v.End, end);
                if (overlapStart >= overlapEnd) continue;
                if (overlapStart > v.Start && overlapEnd < v.End)
                    additionalVmas += 2;
                else if (overlapStart > v.Start || overlapEnd < v.End)
                    additionalVmas += 1;
            }
            if (additionalVmas > 0 && !CanAllocateVmas(additionalVmas))
                return -(int)Errno.ENOMEM;

            var replacements = new List<VmArea>(endIndexExclusive - startIndex + 2);
            List<VmArea>? addedVmas = null;

            for (var i = startIndex; i < endIndexExclusive; i++)
            {
                var vma = _vmas[i];
                var overlapStart = Math.Max(vma.Start, addr);
                var overlapEnd = Math.Min(vma.End, end);
                if (overlapStart >= overlapEnd)
                    continue;

                var oldStart = vma.Start;
                var oldEnd = vma.End;
                var oldPerms = vma.Perms;
                var oldOffset = vma.Offset;
                resetCodeCacheRange |= ((oldPerms ^ prot) & Protection.Exec) != 0;

                // Fully covered: just flip perms.
                if (overlapStart == oldStart && overlapEnd == oldEnd)
                {
                    UpdateTbCohRolesForVmaRange(vma, overlapStart, overlapEnd, oldPerms, prot, tbCohWorkSet);
                    vma.Perms = prot;
                    replacements.Add(vma);
                    continue;
                }

                // Prepare middle (the protected slice).
                var originalFileMapping = vma.FileMapping;
                var midDiff = (long)(overlapStart - oldStart);
                var mid = new VmArea
                {
                    Start = overlapStart,
                    End = overlapEnd,
                    Perms = prot,
                    Flags = vma.Flags,
                    FileMapping = null,
                    Offset = vma.File != null ? oldOffset + midDiff : 0,
                    DontFork = vma.DontFork,
                    IsDeviceStaging = vma.IsDeviceStaging,
                    WipeOnFork = vma.WipeOnFork,
                    LockOnFault = vma.LockOnFault,
                    GrowDownLimit = vma.GrowDownLimit,
                    GrowDownGuardGap = vma.GrowDownGuardGap,
                    Name = vma.Name,
                    AnonymousName = vma.AnonymousName,
                    VmMapping = vma.VmMapping,
                    VmAnonVma = ShareVmAnonVmaForSplit(vma),
                    VmPgoff = vma.GetPageIndex(overlapStart),
                    SyntheticZeroStart = vma.SyntheticZeroStart,
                    SyntheticZeroEnd = vma.SyntheticZeroEnd
                };
                vma.VmMapping?.AddRef();
                mid.TrimSyntheticZeroRangeToBounds();

                // Left tail stays in the existing VmArea.
                var hasLeft = overlapStart > oldStart;
                var hasRight = overlapEnd < oldEnd;
                mid.FileMapping = hasLeft ? originalFileMapping?.AddRef() : originalFileMapping;

                // Copy both siblings before clamping the original synthetic-zero range.
                // Right tail (if any) keeps old perms.
                VmArea? right = null;
                if (hasRight)
                {
                    var rightDiff = (long)(overlapEnd - oldStart);
                    right = new VmArea
                    {
                        Start = overlapEnd,
                        End = oldEnd,
                        Perms = oldPerms,
                        Flags = vma.Flags,
                        FileMapping = originalFileMapping?.AddRef(),
                        Offset = vma.File != null ? oldOffset + rightDiff : 0,
                        DontFork = vma.DontFork,
                        IsDeviceStaging = vma.IsDeviceStaging,
                        WipeOnFork = vma.WipeOnFork,
                        LockOnFault = vma.LockOnFault,
                        GrowDownLimit = vma.GrowDownLimit,
                        GrowDownGuardGap = vma.GrowDownGuardGap,
                        Name = vma.Name,
                        AnonymousName = vma.AnonymousName,
                        VmMapping = vma.VmMapping,
                        VmAnonVma = ShareVmAnonVmaForSplit(vma),
                        VmPgoff = vma.GetPageIndex(overlapEnd),
                        SyntheticZeroStart = vma.SyntheticZeroStart,
                        SyntheticZeroEnd = vma.SyntheticZeroEnd
                    };
                    vma.VmMapping?.AddRef();
                    right.TrimSyntheticZeroRangeToBounds();
                }

                if (!hasLeft)
                {
                    // Reuse current slot for middle when there is no left tail.
                    // Move VmAnonVma ownership to reused VmArea slot; otherwise mid.VmAnonVma is leaked.
                    var oldPrivate = vma.VmAnonVma;
                    vma.Start = mid.Start;
                    vma.End = mid.End;
                    vma.Perms = mid.Perms;
                    vma.FileMapping = mid.FileMapping;
                    vma.Offset = mid.Offset;
                    vma.DontFork = mid.DontFork;
                    vma.IsDeviceStaging = mid.IsDeviceStaging;
                    vma.WipeOnFork = mid.WipeOnFork;
                    vma.LockOnFault = mid.LockOnFault;
                    vma.GrowDownLimit = mid.GrowDownLimit;
                    vma.GrowDownGuardGap = mid.GrowDownGuardGap;
                    vma.Name = mid.Name;
                    vma.AnonymousName = mid.AnonymousName;
                    vma.VmPgoff = mid.VmPgoff;
                    vma.VmMapping = mid.VmMapping;
                    vma.VmAnonVma = mid.VmAnonVma;
                    vma.SyntheticZeroStart = mid.SyntheticZeroStart;
                    vma.SyntheticZeroEnd = mid.SyntheticZeroEnd;
                    mid.VmAnonVma = null;
                    mid.FileMapping = null;
                    // Drop the temporary extra ref held by mid.
                    mid.VmMapping?.Release();
                    oldPrivate?.Release();

                    replacements.Add(vma);
                    if (right != null)
                    {
                        replacements.Add(right);
                        (addedVmas ??= []).Add(right);
                    }
                }
                else
                {
                    vma.Start = oldStart;
                    vma.End = overlapStart;
                    vma.Perms = oldPerms;
                    vma.TrimSyntheticZeroRangeToBounds();
                    // Keep left in current slot; insert middle and optional right.
                    replacements.Add(vma);
                    replacements.Add(mid);
                    (addedVmas ??= []).Add(mid);
                    if (right != null)
                    {
                        replacements.Add(right);
                        addedVmas.Add(right);
                    }
                }

                if (hasLeft)
                    RebindRmapRefsForVmaRange(vma, mid, overlapStart, overlapEnd, oldPerms, prot, tbCohWorkSet);
                else
                    UpdateTbCohRolesForVmaRange(vma, overlapStart, overlapEnd, oldPerms, prot, tbCohWorkSet);

                if (right != null)
                    RebindRmapRefsForVmaRange(vma, right, overlapEnd, oldEnd, oldPerms, oldPerms, tbCohWorkSet);

                ResetVmAreaAttachmentsForSplit(vma, hasLeft ? mid : right, hasLeft ? right : null);
            }

            ReplaceVmaWindow(startIndex, endIndexExclusive - startIndex, replacements);

            if (addedVmas != null)
                foreach (var vma in addedVmas)
                    TrackMappedInodeOnVmaAdded(vma);
        }

#endif
        if (prot == Protection.None)
            TearDownNativeMappings(
                engine,
                addr,
                len,
                true,
                resetCodeCacheRange,
                true);
        else
            ReprotectNativeMappings(engine, addr, len, prot, resetCodeCacheRange);

        return 0;
    }

    public void Clear(Engine engine)
    {
        ReleaseAllGuestPageLocks();
        foreach (var vma in _vmas)
        {
            SyncVmArea(vma, engine);
            // Clear native mappings through unified teardown path.
            TearDownNativeMappings(
                engine,
                vma.Start,
                vma.End - vma.Start,
                false,
                true);
            UnregisterVmAreaAttachments(vma);
            vma.VmMapping?.Release();
            vma.VmAnonVma?.Release();
            vma.FileMapping?.Release();
        }

#if !FIBER_NATIVE_KERNEL
        _lastFaultVma = null;
#endif
        foreach (var vma in _vmas)
            TrackMappedInodeOnVmaRemoved(vma);

#if !FIBER_NATIVE_KERNEL
        _mappedInodeRefCounts.Clear();
#endif
#if FIBER_NATIVE_KERNEL
        _coherence.ClearRemaps();
#else
        _pendingMetadataOnlyNativeRemaps.Clear();
#endif
        _vmas.Clear();
    }

    private bool CheckOverlap(ulong start, ulong end)
    {
        var count = _vmas.Count;
        if (count == 0) return false;

        var left = 0;
        var right = count - 1;
        var candidateIndex = -1;

        while (left <= right)
        {
            var mid = left + (right - left) / 2;
            if (_vmas[mid].End > start)
            {
                candidateIndex = mid;
                right = mid - 1;
            }
            else
            {
                left = mid + 1;
            }
        }

        if (candidateIndex < 0) return false;
        return _vmas[candidateIndex].Start < end;
    }

    public void EagerMap(ulong addr, ulong len, Engine engine)
    {
        var startPage = addr & LinuxConstants.PageMask64;
        var endAddr = addr + len;
        for (var p = startPage; p < endAddr; p += LinuxConstants.PageSize) HandleFault(p, true, engine);
    }

#if FIBER_NATIVE_KERNEL
    private NativeVmaIndex.Layout GetNativeLayout(ulong defaultTaskSize)
    {
        var size = Layout?.TaskSize ?? defaultTaskSize;
        return new NativeVmaIndex.Layout
        {
            TaskSize = size, LowBase = Layout?.MmapBase ?? Math.Min(size, LinuxConstants.TaskSize32),
            Android = MemoryContext.UseAndroidAddressLayout ? 1 : 0, MaxMaps = MemoryContext.MaxMapCount
        };
    }

    internal ulong FindFreeRegion(ulong size, ulong defaultTaskSize = LinuxConstants.TaskSize32) =>
        NativeVmaIndex.fk_vm_choose(_vmas.Index, GetNativeLayout(defaultTaskSize), size);
#else
    internal ulong FindFreeRegion(ulong size, ulong defaultTaskSize = LinuxConstants.TaskSize32)
    {
        if (size == 0)
            return 0;

        var taskSize = Layout?.TaskSize ?? defaultTaskSize;
        var lowBase = Layout?.MmapBase ?? Math.Min(taskSize, LinuxConstants.TaskSize32);
        const ulong highStart = 1UL << 32;
        if (taskSize > highStart && MemoryContext.UseAndroidAddressLayout)
        {
            // Keep ordinary mappings away from Android 13's ART boot image at 0x70000000
            // and the adjacent heap reservation. Large mappings that don't fit on
            // either side can use AArch64's high address space.
            const ulong artStart = 0x6f000000;
            const ulong artEnd = 0x80000000;
            var outsideArt = FindFreeRegionBelow(lowBase, artEnd, size);
            if (outsideArt != 0) return outsideArt;

            outsideArt = FindFreeRegionBelow(Math.Min(lowBase, artStart), LinuxConstants.MinMmapAddr, size);
            if (outsideArt != 0) return outsideArt;

            outsideArt = FindFreeRegionBelow(taskSize, highStart, size);
            if (outsideArt != 0) return outsideArt;

            return FindFreeRegionBelow(lowBase, LinuxConstants.MinMmapAddr, size);
        }

        // The ordinary guest layout prefers low addresses.
        var candidate = FindFreeRegionBelow(lowBase, LinuxConstants.MinMmapAddr, size);
        return candidate != 0 || taskSize <= highStart
            ? candidate
            : FindFreeRegionBelow(taskSize, highStart, size);
    }

    private ulong FindFreeRegionBelow(ulong gapEnd, ulong minimum, ulong size)
    {
        for (var i = _vmas.Count - 1; i >= 0; i--)
        {
            var vma = _vmas[i];
            if (vma.Start >= gapEnd)
                continue;
            if (vma.End <= minimum)
                break;

            if (TryFitRegionBelow(gapEnd, vma.End, size, out var candidate))
                return candidate;

            gapEnd = Math.Max(vma.Start, minimum);
        }

        return TryFitRegionBelow(gapEnd, minimum, size, out var lowestCandidate) ? lowestCandidate : 0;
    }

    private static bool TryFitRegionBelow(ulong gapEnd, ulong gapStart, ulong size, out ulong candidateStart)
    {
        candidateStart = 0;
        if (gapEnd <= gapStart)
            return false;

        var available = (ulong)gapEnd - gapStart;
        if (available < size)
            return false;

        var candidate = gapEnd - size;
        candidate &= LinuxConstants.PageMask64;
        if (candidate < gapStart)
            return false;

        candidateStart = candidate;
        return true;
    }

#endif

    internal int DropMappedCleanRecoverablePagesForPressure(Engine engine, int maxPages)
    {
        if (maxPages <= 0) return 0;

        var sorted = PageMapping.SnapshotMappedPages();
        if (sorted.Length == 0) return 0;

        Array.Sort(sorted);

        var dropped = 0;
        foreach (var pageAddr in sorted)
        {
            if (dropped >= maxPages) break;
#if FIBER_NATIVE_KERNEL
            if (!PageMapping.TryGetBinding(pageAddr, out var entry) || entry == null) continue;
            var area = FindVmArea(pageAddr);
            if (area == null) continue;
            var index = area.GetPageIndex(pageAddr);
            var backing = area.VmMapping;
            if (fk_area_reclaim(area.Range, pageAddr, engine.IsDirty(pageAddr) ? 1 : 0,
                    area.VmAnonVma is { } anon && anon.PeekPage(index) != IntPtr.Zero ? 1 : 0,
                    IsAnonymousPrivateZeroSource(area) ? 1 : 0,
                    entry.Value.OwnerKind == MappedPageOwnerKind.AddressSpace && ReferenceEquals(entry.Value.Mapping, backing) ? 1 : 0,
                    backing?.IsRecoverableWithoutSwap == true ? 1 : 0, backing?.IsDirty(index) == true ? 1 : 0) == 0) continue;
#else
            if (!PageMapping.TryGet(pageAddr, out _)) continue;

            var vma = FindVmArea(pageAddr);
            if (vma == null || (vma.Flags & MapFlags.Locked) != 0) continue;

            var pageIndex = vma.GetPageIndex(pageAddr);
            if (engine.IsDirty(pageAddr)) continue;
            if (vma.VmAnonVma != null && vma.VmAnonVma.PeekPage(pageIndex) != IntPtr.Zero) continue;
            if (IsAnonymousPrivateZeroSource(vma))
            {
                if (!PageMapping.TryGetBinding(pageAddr, out var binding) ||
                    binding == null ||
                    binding.Value.OwnerKind != MappedPageOwnerKind.AddressSpace ||
                    !ReferenceEquals(binding.Value.Mapping, vma.VmMapping))
                    continue;
            }
            else
            {
                var mapping = vma.VmMapping;
                if (mapping == null || !mapping.IsRecoverableWithoutSwap) continue;
                if (mapping.IsDirty(pageIndex)) continue;
            }

#endif
            TearDownNativeMappings(
                engine,
                pageAddr,
                LinuxConstants.PageSize,
                false,
                true);
            dropped++;
        }

        return dropped;
    }

    private bool TryRelieveFaultMemoryPressure(Engine engine, ulong faultAddr, string source)
    {
        const int TargetPages = 1024; // 4 MiB
        var result = MemoryContext.MemoryPressure.TryRelieveFault(
            this,
            engine,
            (long)LinuxConstants.PageSize * TargetPages,
            TargetPages);
        if (result.MadeProgress)
        {
            Logger.LogDebugDeferred(
                "[FaultPressure] source={Source} fault=0x{FaultAddr:x} unmappedPages={UnmappedPages} reclaimedBytes={ReclaimedBytes}",
                $"{source}{faultAddr}{result.UnmappedPages}{result.ReclaimedBytes}");
            return true;
        }

        return false;
    }

    private static bool IsPrivateVma(VmArea vma)
    {
        return (vma.Flags & MapFlags.Private) != 0;
    }

    private static bool IsAnonymousPrivateZeroSource(VmArea vma)
    {
        return !vma.IsFileBacked && vma.VmMapping is { IsZeroBacking: true };
    }

    private static bool TryGetVmMapping(VmArea vma, out AddressSpace mapping)
    {
        mapping = vma.VmMapping!;
        return mapping != null;
    }

    private static AddressSpace RequireVmMapping(VmArea vma)
    {
        return vma.VmMapping ?? throw new InvalidOperationException("VmArea requires an address_space mapping.");
    }

    public void CaptureDirtyPrivatePages(Engine engine)
    {
        foreach (var vma in _vmas)
            CaptureDirtyPrivatePages(engine, vma.Start, vma.End);
    }

    public void CaptureDirtyPrivatePages(Engine engine, ulong rangeStart, ulong rangeEnd)
    {
        if (rangeStart >= rangeEnd) return;
        VisitVmAreasInRange(rangeStart, rangeEnd, vma =>
        {
            if (!IsPrivateVma(vma)) return;
            var captureStart = Math.Max(vma.Start, rangeStart) & LinuxConstants.PageMask64;
            var captureEnd = (Math.Min(vma.End, rangeEnd) + LinuxConstants.PageOffsetMask) & LinuxConstants.PageMask64;
            PageMapping.VisitMappedPages(captureStart, captureEnd, (page, binding) =>
            {
                if (!engine.IsDirty(page)) return;
                var pageIndex = vma.GetPageIndex(page);
                var privatePtr = vma.VmAnonVma!.PeekPage(pageIndex);
                if (privatePtr == IntPtr.Zero || privatePtr != binding.Ptr) return;
                vma.VmAnonVma.MarkDirty(pageIndex);
            });
        });
    }

#if !FIBER_NATIVE_KERNEL
    private bool TryAllocatePrivateCopyFromSource(
        Engine engine,
        ulong pageStart,
        HostPageRef sourceRef,
        string pressureSource,
        out BackingPageHandle privatePage,
        AllocationSource allocationSource = AllocationSource.CowFirstPrivate)
    {
        privatePage = default;
        if (!sourceRef.TryPin()) return false;
        try
        {
            if (!MemoryContext.BackingPagePool.TryAllocAnonPageMayFail(out privatePage, AllocationClass.Cow,
                    allocationSource))
                if (!TryRelieveFaultMemoryPressure(engine, pageStart, pressureSource) ||
                    !MemoryContext.BackingPagePool.TryAllocAnonPageMayFail(out privatePage, AllocationClass.Cow,
                        allocationSource))
                    return false;

            var privatePagePtr = privatePage.Pointer;
            unsafe
            {
                Buffer.MemoryCopy((void*)sourceRef.Ptr, (void*)privatePagePtr,
                    LinuxConstants.PageSize, LinuxConstants.PageSize);
            }

            return true;
        }
        finally
        {
            sourceRef.Unpin();
        }
    }

#endif
    private static int GetPageReadLength(VmArea vma, long vmaRelativeOffset)
    {
        return vma.GetReadLengthForRelativeOffset(vmaRelativeOffset);
    }

    private static bool WantsWritableMappedFilePage(VmArea vma)
    {
        return vma.IsFileBacked &&
               (vma.Flags & MapFlags.Shared) != 0 &&
               (vma.Perms & Protection.Write) != 0;
    }

    private static void ApplySyntheticZeroFill(VmArea vma, ulong pageStart, IntPtr pagePtr)
    {
        if (!vma.TryGetSyntheticZeroPageSlice(pageStart, out var zeroOffset, out var zeroLength))
            return;

        unsafe
        {
            new Span<byte>((byte*)pagePtr + zeroOffset, zeroLength).Clear();
        }
    }

    internal AnonVma EnsurePrivateObject(VmArea vma, AnonVma? parent = null)
    {
        var privateObject = vma.VmAnonVma;
        if (privateObject != null)
            return privateObject;

        privateObject = new AnonVma(MemoryContext, parent);
        vma.VmAnonVma = privateObject;
        RegisterVmAreaAnonAttachment(vma);
        return privateObject;
    }

    internal bool TryExtendHeapVma(ulong start, ulong end, MapFlags expectedFlags, bool lockOnFault)
    {
#if FIBER_NATIVE_KERNEL
        var leftVma = start == 0 ? null : FindVmArea(start - 1);
        if (leftVma == null || leftVma.IsFileBacked ||
            fk_vm_extend_heap(_vmas.Index, leftVma.Range, start, end, LinuxConstants.MinMmapAddr,
                (ulong)expectedFlags, lockOnFault ? 1 : 0) == 0)
            return false;
#else
        if (start >= end || start <= LinuxConstants.MinMmapAddr)
            return false;

        if (CheckOverlap(start, end))
            return false;

        var leftVma = FindVmArea(start - 1);
        if (leftVma == null || leftVma.End != start)
            return false;

        const MapFlags ignoredFlags = MapFlags.Fixed | MapFlags.FixedNoReplace;
        if (leftVma.IsFileBacked ||
            !string.Equals(leftVma.Name, "HEAP", StringComparison.Ordinal) ||
            leftVma.Perms != (Protection.Read | Protection.Write) ||
            (leftVma.Flags & ~ignoredFlags) != (expectedFlags & ~ignoredFlags) ||
            leftVma.DontFork ||
            leftVma.WipeOnFork ||
            leftVma.LockOnFault != lockOnFault ||
            leftVma.GrowDownLimit != 0)
            return false;

        leftVma.End = end;
#endif
        ResetVmAreaAttachmentsForSplit(leftVma);
        return true;
    }

    internal void ResetVmAreaAttachmentsAfterResize(VmArea vma)
    {
        ResetVmAreaAttachmentsForSplit(vma);
    }

    internal void MigrateVmaPages(VmArea sourceVma, ulong sourceStart, VmArea targetVma, ulong targetStart, ulong length, Engine engine)
    {
#if FIBER_NATIVE_KERNEL
        TransferPages(sourceVma, sourceStart, targetVma, targetStart, length, engine);
#else
        var sourceEnd = sourceStart + length;
        var residentPages = new SortedSet<ulong>();
        PageMapping.VisitMappedPages(sourceStart, sourceEnd, (page, _) => residentPages.Add(page));
        if (sourceVma.VmAnonVma is { } anonVma)
        {
            var (first, last) = GetObjectPageRange(sourceVma, sourceStart, sourceEnd);
            anonVma.Pages.VisitResidentPagesInRange(first, last,
                (pageIndex, _) => residentPages.Add(sourceVma.GetGuestPageStart(pageIndex)));
        }

        foreach (var sourcePageAddr in residentPages)
        {
            var targetPageAddr = targetStart + (sourcePageAddr - sourceStart);
            var sourcePageIndex = sourceVma.GetPageIndex(sourcePageAddr);
            var targetPageIndex = targetVma.GetPageIndex(targetPageAddr);

            var hasSourceBinding = PageMapping.TryGetBinding(sourcePageAddr, out var binding) && binding != null;
            var wasDirty = hasSourceBinding && engine.IsDirty(sourcePageAddr);

            // 1. Move private page if one exists
            if (sourceVma.VmAnonVma != null && sourceVma.VmAnonVma.PeekPage(sourcePageIndex) != IntPtr.Zero)
            {
                if (wasDirty)
                    sourceVma.VmAnonVma.MarkDirty(sourcePageIndex);
                var targetAnon = EnsurePrivateObject(targetVma, sourceVma.VmAnonVma);
                sourceVma.VmAnonVma.TryMovePage(sourcePageIndex, targetAnon, targetPageIndex);
            }

            // 2. Retarget installed binding in PageMapping if one exists
            if (hasSourceBinding)
            {
                var originalBinding = binding!.Value;
                var targetMapping = targetVma.VmMapping;
                var targetSharedPage = originalBinding.OwnerKind == MappedPageOwnerKind.AddressSpace &&
                                       targetVma.Perms != Protection.None
                    ? targetMapping?.PeekVmPage(targetPageIndex) : null;
                var needsFallbackPin = originalBinding.OwnerKind == MappedPageOwnerKind.AddressSpace &&
                                       targetVma.Perms != Protection.None && targetSharedPage == null;
                // A detached fallback has no target resident record to keep the
                // old backing alive between dropping the source mapping and
                // installing the destination mapping. Pin its exact generation
                // before the source mapping reference is released.
                if (needsFallbackPin && !originalBinding.HostPage.TryPin())
                    throw new InvalidOperationException("mremap source mapping lost its backing.");
                try
                {
                    engine.MemUnmap(sourcePageAddr, LinuxConstants.PageSize);
                    PageMapping.Release(sourcePageAddr, preserveOwnerBinding: true);

                    if (targetVma.Perms == Protection.None)
                        continue;

                    MappedPageBinding newBinding;
                    if (originalBinding.OwnerKind == MappedPageOwnerKind.AnonVma)
                    {
                        if (targetVma.VmAnonVma?.PeekVmPage(targetPageIndex) is not { } movedAnonPage)
                            continue;
                        if (wasDirty)
                            targetVma.VmAnonVma.MarkDirty(targetPageIndex);
                        newBinding = MappedPageBinding.FromAnonVmaPage(targetVma.VmAnonVma, targetPageIndex, movedAnonPage);
                    }
                    else
                    {
                        if (wasDirty)
                            targetMapping?.MarkDirty(targetPageIndex);
                        newBinding = targetMapping != null && targetSharedPage is { } sharedPage
                            ? MappedPageBinding.FromAddressSpacePage(targetMapping, targetPageIndex, sharedPage)
                            : originalBinding.RebindAddressSpace(targetMapping, targetPageIndex);
                    }

                    var mappedPerms = targetVma.Perms;
                    if (IsPrivateVma(targetVma))
                    {
                        if (newBinding.OwnerKind == MappedPageOwnerKind.AddressSpace ||
                            newBinding.HostPage.Kind == HostPageKind.Zero || newBinding.HostPage.OwnerResidentCount > 1)
                            mappedPerms &= ~Protection.Write;
                    }

                    EnsureNativeMapping(targetPageAddr, newBinding, (byte)mappedPerms, engine);
                    if ((targetVma.Perms & Protection.Exec) != 0)
                        TbCoh.ApplyWx(MemoryContext, newBinding.Ptr);
                }
                finally
                {
                    if (needsFallbackPin) originalBinding.HostPage.Unpin();
                }
            }

            if ((targetVma.Flags & MapFlags.Locked) != 0)
                _ = EnsureGuestPageLocked(targetVma, targetPageAddr);
        }
#endif
    }

    internal int RemapFileRange(ulong addr, ulong size, long newOffset, ulong newPgoff, Engine engine)
    {
#if FIBER_NATIVE_KERNEL
        if (size > ulong.MaxValue - addr) return -(int)Errno.ENOMEM;
        var end = addr + size;
        var rc = EditWindow(addr, end, EditKind.Remap, out _, engine: engine, offset: newOffset, pgoff: newPgoff);
        if (rc != 0) return rc;
        for (var page = addr; page < end; page += LinuxConstants.PageSize)
        {
            var vma = FindVmArea(page);
            if (vma != null && (vma.Flags & MapFlags.Locked) != 0 && !vma.LockOnFault &&
                HandleFaultDetailed(page, false, engine) == FaultResult.Handled)
                _ = EnsureGuestPageLocked(vma, page);
        }
        return 0;
    }

#else
        var end = addr + size;
        if (TryGetVmAreaWindow(addr, end, out var startIndex, out var endIndexExclusive))
        {
            var additionalVmas = 0;
            for (var i = startIndex; i < endIndexExclusive; i++)
            {
                var v = _vmas[i];
                if (addr > v.Start && end < v.End) additionalVmas += 2;
                else if (addr > v.Start || end < v.End) additionalVmas += 1;
            }
            if (additionalVmas > 0 && !CanAllocateVmas(additionalVmas))
                return -(int)Errno.ENOMEM;

            TearDownNativeMappings(engine, addr, size, false, true);
            ReleaseGuestPageLocksInRange(addr, end);

            var replacements = new List<VmArea>();
            List<VmArea>? registerAfter = null;
            List<VmArea>? addedVmas = null;
            for (var i = startIndex; i < endIndexExclusive; i++)
            {
                var vma = _vmas[i];
                UnregisterVmAreaAttachments(vma);
                if (addr <= vma.Start && end >= vma.End)
                {
                    vma.Offset = newOffset + (long)(vma.Start - addr);
                    vma.VmPgoff = newPgoff + (vma.Start - addr) / LinuxConstants.PageSize;
                    replacements.Add(vma);
                    (registerAfter ??= []).Add(vma);
                }
                else if (addr > vma.Start && end < vma.End)
                {
                    vma.VmMapping?.AddRef();
                    vma.VmMapping?.AddRef();
                    var head = vma;
                    var mid = new VmArea
                    {
                        Start = addr,
                        End = end,
                        Perms = vma.Perms,
                        Flags = vma.Flags,
                        FileMapping = vma.FileMapping?.AddRef(),
                        Offset = newOffset,
                        VmPgoff = newPgoff,
                        Name = vma.Name,
                        AnonymousName = vma.AnonymousName,
                        VmMapping = vma.VmMapping,
                        DontFork = vma.DontFork,
                        IsDeviceStaging = vma.IsDeviceStaging,
                        WipeOnFork = vma.WipeOnFork,
                        LockOnFault = vma.LockOnFault,
                        GrowDownLimit = vma.GrowDownLimit,
                        GrowDownGuardGap = vma.GrowDownGuardGap
                    };
                    var tail = new VmArea
                    {
                        Start = end,
                        End = vma.End,
                        Perms = vma.Perms,
                        Flags = vma.Flags,
                        FileMapping = vma.FileMapping?.AddRef(),
                        Offset = vma.Offset + (long)(end - vma.Start),
                        VmPgoff = vma.GetPageIndex(end),
                        Name = vma.Name,
                        AnonymousName = vma.AnonymousName,
                        VmMapping = vma.VmMapping,
                        DontFork = vma.DontFork,
                        IsDeviceStaging = vma.IsDeviceStaging,
                        WipeOnFork = vma.WipeOnFork,
                        LockOnFault = vma.LockOnFault,
                        GrowDownLimit = vma.GrowDownLimit,
                        GrowDownGuardGap = vma.GrowDownGuardGap
                    };
                    head.End = addr;
                    replacements.Add(head);
                    replacements.Add(mid);
                    replacements.Add(tail);
                    (addedVmas ??= []).Add(mid);
                    addedVmas.Add(tail);
                    (registerAfter ??= []).Add(head);
                    registerAfter.Add(mid);
                    registerAfter.Add(tail);
                }
                else if (addr > vma.Start && end >= vma.End)
                {
                    vma.VmMapping?.AddRef();
                    var head = vma;
                    var mid = new VmArea
                    {
                        Start = addr,
                        End = vma.End,
                        Perms = vma.Perms,
                        Flags = vma.Flags,
                        FileMapping = vma.FileMapping?.AddRef(),
                        Offset = newOffset,
                        VmPgoff = newPgoff,
                        Name = vma.Name,
                        AnonymousName = vma.AnonymousName,
                        VmMapping = vma.VmMapping,
                        DontFork = vma.DontFork,
                        IsDeviceStaging = vma.IsDeviceStaging,
                        WipeOnFork = vma.WipeOnFork,
                        LockOnFault = vma.LockOnFault,
                        GrowDownLimit = vma.GrowDownLimit,
                        GrowDownGuardGap = vma.GrowDownGuardGap
                    };
                    head.End = addr;
                    replacements.Add(head);
                    replacements.Add(mid);
                    (addedVmas ??= []).Add(mid);
                    (registerAfter ??= []).Add(head);
                    registerAfter.Add(mid);
                }
                else if (addr <= vma.Start && end < vma.End)
                {
                    vma.VmMapping?.AddRef();
                    var mid = new VmArea
                    {
                        Start = vma.Start,
                        End = end,
                        Perms = vma.Perms,
                        Flags = vma.Flags,
                        FileMapping = vma.FileMapping?.AddRef(),
                        Offset = newOffset + (long)(vma.Start - addr),
                        VmPgoff = newPgoff + (vma.Start - addr) / LinuxConstants.PageSize,
                        Name = vma.Name,
                        AnonymousName = vma.AnonymousName,
                        VmMapping = vma.VmMapping,
                        DontFork = vma.DontFork,
                        IsDeviceStaging = vma.IsDeviceStaging,
                        WipeOnFork = vma.WipeOnFork,
                        LockOnFault = vma.LockOnFault,
                        GrowDownLimit = vma.GrowDownLimit,
                        GrowDownGuardGap = vma.GrowDownGuardGap
                    };
                    vma.Offset += (long)(end - vma.Start);
                    vma.VmPgoff = vma.GetPageIndex(end);
                    vma.Start = end;
                    replacements.Add(mid);
                    replacements.Add(vma);
                    (addedVmas ??= []).Add(mid);
                    (registerAfter ??= []).Add(mid);
                    registerAfter.Add(vma);
                }
            }

            ReplaceVmaWindow(startIndex, endIndexExclusive - startIndex, replacements);
            if (addedVmas != null)
                foreach (var vma in addedVmas)
                    TrackMappedInodeOnVmaAdded(vma);
            if (registerAfter != null)
                foreach (var vma in registerAfter)
                    RegisterVmAreaAttachments(vma);

            for (var p = addr; p < end; p += LinuxConstants.PageSize)
            {
                var vma = FindVmArea(p);
                if (vma != null && (vma.Flags & MapFlags.Locked) != 0 && !vma.LockOnFault)
                {
                    if (HandleFaultDetailed(p, false, engine) == FaultResult.Handled)
                        _ = EnsureGuestPageLocked(vma, p);
                }
            }

            return 0;
        }

        return -(int)Errno.ENOMEM;
    }

#endif
    private static bool TryPopulateAnonymousAddressSpacePage(IntPtr ptr)
    {
        unsafe
        {
            new Span<byte>((void*)ptr, LinuxConstants.PageSize).Clear();
        }

        return true;
    }

#if !FIBER_NATIVE_KERNEL
    private FaultResult ResolveAnonymousSharedAddressSpacePage(
        VmArea vma,
        uint pageIndex,
        long vmaRelativeOffset,
        Engine engine,
        out IntPtr pagePtr)
    {
        pagePtr = IntPtr.Zero;
        if (!TryGetVmMapping(vma, out var mapping))
            return FaultResult.Segv;

        pagePtr = mapping.GetOrCreatePage(pageIndex, static ptr => TryPopulateAnonymousAddressSpacePage(ptr), out _,
            true, AllocationClass.Anonymous, AllocationSource.AnonFault);
        if (pagePtr != IntPtr.Zero)
            return FaultResult.Handled;

        if (!TryRelieveFaultMemoryPressure(engine, vma.Start + (ulong)vmaRelativeOffset, "SharedBackingFault"))
            return FaultResult.Oom;

        pagePtr = mapping.GetOrCreatePage(pageIndex, static ptr => TryPopulateAnonymousAddressSpacePage(ptr), out _,
            true, AllocationClass.Anonymous, AllocationSource.AnonFault);
        return pagePtr != IntPtr.Zero ? FaultResult.Handled : FaultResult.Oom;
    }

    private FaultResult ResolveFileBackedSharedPage(
        VmArea vma,
        uint pageIndex,
        long vmaRelativeOffset,
        long absoluteFileOffset,
        bool preferWritableMappedPage,
#if FIBER_I386_SMP
        Engine engine,
#endif
        out IntPtr pagePtr)
    {
        pagePtr = IntPtr.Zero;
        if (vmaRelativeOffset >= vma.GetFileBackingLength())
            return FaultResult.BusError;

        if (preferWritableMappedPage && vma.LogicalInode is OverlayInode overlayInode)
        {
            var copyRc = overlayInode.CopyUp(null);
            if (copyRc < 0)
                return FaultResult.Segv;
        }

        var inode = ResolveCurrentFileMappingBacking(vma.FileMapping);
        if (inode == null)
            return FaultResult.Segv;
        // The restartable fault path first fills the page asynchronously.
        // A non-restartable cold fallback may not block on a guest daemon.
        if (inode.RequiresAsyncMappingRead && !inode.HasResidentMappingPage(pageIndex))
            return FaultResult.BusError;

        if (!TryGetVmMapping(vma, out var mapping))
            return FaultResult.Segv;

        var readLen = (int)Math.Min(LinuxConstants.PageSize, vma.GetFileBackingLength() - vmaRelativeOffset);
        var accessMode = preferWritableMappedPage ? PageCacheAccessMode.Write : PageCacheAccessMode.Read;
#if FIBER_I386_SMP
        if (!preferWritableMappedPage && inode is HostInode hostInode && IsPrivateVma(vma) &&
            (vma.Perms & Protection.Write) == 0 &&
            absoluteFileOffset == (long)pageIndex * LinuxConstants.PageSize &&
            !engine.IsAArch64 && (CheckpointI386SmpPrefault || engine.Owner is FiberTask { CommonKernel.I386VirtualCpuCount: > 1 }) &&
            ((vma.Perms & Protection.Exec) != 0 || HasExecutableVmaForBacking(hostInode)))
        {
            // Use the inode's canonical page cache so file writes, shrink, and
            // reopen still update or invalidate every alias. An existing host
            // view stays in place. Fall back to the usual backend if needed.
            pagePtr = inode.AcquireMappingPage(vma.File, pageIndex, absoluteFileOffset, accessMode, readLen,
                allowHostMapped: false);
            if (pagePtr != IntPtr.Zero) return FaultResult.Handled;
        }
#endif
        pagePtr = inode.AcquireMappingPage(vma.File, pageIndex, absoluteFileOffset, accessMode, readLen);
        return pagePtr != IntPtr.Zero ? FaultResult.Handled : FaultResult.Segv;
    }

#endif
#if FIBER_I386_SMP
    private bool HasExecutableVmaForBacking(HostInode inode)
    {
        foreach (var vma in _vmas)
            if ((vma.Perms & Protection.Exec) != 0 && ReferenceEquals(vma.BackingInode, inode))
                return true;
        return false;
    }
#endif

#if !FIBER_NATIVE_KERNEL
    private FaultResult ResolveSharedBackingPage(
        VmArea vma,
        uint pageIndex,
        long vmaRelativeOffset,
        long absoluteFileOffset,
        bool preferWritableMappedPage,
        Engine engine,
        out IntPtr pagePtr)
    {
        pagePtr = IntPtr.Zero;
        if (IsAnonymousPrivateZeroSource(vma))
        {
            var mapping = RequireVmMapping(vma);
            if (!ReferenceEquals(engine.MemoryContext, MemoryContext))
                throw new InvalidOperationException("Engine memory context does not match VMAManager memory context.");
            if (!MemoryContext.IsZeroAddressSpace(mapping))
                return FaultResult.Segv;

            pagePtr = MemoryContext.AcquireZeroMappingPage(pageIndex);
            return pagePtr != IntPtr.Zero ? FaultResult.Handled : FaultResult.Oom;
        }

        if (vma.IsFileBacked)
            return ResolveFileBackedSharedPage(vma, pageIndex, vmaRelativeOffset, absoluteFileOffset,
                preferWritableMappedPage,
#if FIBER_I386_SMP
                engine,
#endif
                out pagePtr);

        return ResolveAnonymousSharedAddressSpacePage(vma, pageIndex, vmaRelativeOffset, engine, out pagePtr);
    }

#endif
    private FaultResult MapResolvedBackingPage(
        VmArea vma,
        ulong pageStart,
        uint pageIndex,
        IntPtr pagePtr,
        byte perms,
        Engine engine)
    {
        var binding = CreateResolvedPageBinding(vma, pageIndex, pagePtr);
        var result = EnsureNativeMapping(pageStart, binding, perms, engine);
        if (result == FaultResult.Handled && (vma.Perms & Protection.Exec) != 0)
            TbCoh.ApplyWx(MemoryContext, binding.Ptr);
        return result;
    }

#if !FIBER_NATIVE_KERNEL
    private FaultResult ResolveAndMapSharedBackingPage(
        VmArea vma,
        ulong pageStart,
        uint pageIndex,
        long vmaRelativeOffset,
        long absoluteFileOffset,
        bool preferWritableMappedPage,
        byte perms,
        Engine engine)
    {
        var sharedSourceResult = ResolveSharedBackingPage(vma, pageIndex, vmaRelativeOffset, absoluteFileOffset,
            preferWritableMappedPage, engine, out var pagePtr);
        if (sharedSourceResult != FaultResult.Handled)
            return sharedSourceResult;

        return MapResolvedBackingPage(vma, pageStart, pageIndex, pagePtr, perms, engine);
    }

#endif
    private FaultResult InstallPrivatePageAndMap(
        AnonVma anonVma,
        ulong pageStart,
        uint pageIndex,
        ref BackingPageHandle backingHandle,
        byte perms,
        Engine engine,
        bool markDirty)
    {
        anonVma.SetPage(pageIndex, ref backingHandle);
        if (markDirty)
            anonVma.MarkDirty(pageIndex);
        UnmarkTbWp(pageStart);
        var pageRecord = anonVma.PeekVmPage(pageIndex) ?? throw new InvalidOperationException("Page must exist after SetPage.");
        return EnsureNativeMapping(pageStart,
            MappedPageBinding.FromAnonVmaPage(anonVma, pageIndex, pageRecord),
            perms, engine);
    }

#if FIBER_I386_SMP
    internal bool CanClaimI386PrivateBacking(uint address)
    {
        var page = (ulong)address & LinuxConstants.PageMask64;
        var area = FindVmArea(page);
        return area != null && area.Perms == (Protection.Read | Protection.Write) &&
               IsPrivateVma(area) && IsAnonymousPrivateZeroSource(area) &&
               PageMapping.TryGetBinding(page, out var binding) &&
               binding is { OwnerKind: MappedPageOwnerKind.AnonVma, HostPage: var hostPage } &&
               ReferenceEquals(binding.Value.AnonVma, area.VmAnonVma) &&
               hostPage.HasStableBacking && hostPage.OwnerResidentCount == 1;
    }
#endif

    private FaultResult EnsureNativeMapping(ulong pageStart, MappedPageBinding binding, byte perms, Engine engine)
    {
        var pagePtr = binding.Ptr;
#if FIBER_NATIVE_KERNEL
        var action = PageMapping.CheckBinding(pageStart, binding, true);
        if (action == NativePageIndex.Install.Invalid) return FaultResult.Segv;
        var hasCurrent = action == NativePageIndex.Install.Replace;
        if (action == NativePageIndex.Install.Protect)
#else
        if (pagePtr == IntPtr.Zero || binding.HostPage.Ptr != pagePtr) return FaultResult.Segv;
        var hasCurrent = PageMapping.TryGet(pageStart, out var mappedPtr);
        if (hasCurrent && mappedPtr == pagePtr)
#endif
        {
            engine.MemProtect(pageStart, LinuxConstants.PageSize, perms);
            return FaultResult.Handled;
        }

        // Replace the native translation while the old managed binding still retains its backing.
#if FIBER_I386_SMP
        var stableBacking = binding.HostPage.HasStableBacking;
#else
        var stableBacking = engine.IsAArch64 && binding.HostPage.HasStableBacking;
#endif
#if FIBER_I386_SMP
        var anonymousBacking = !engine.IsAArch64 && stableBacking &&
                               binding.OwnerKind == MappedPageOwnerKind.AnonVma &&
                               binding.HostPage.Kind == HostPageKind.Anon;
        if (!engine.MemMapHostPage(pageStart, pagePtr, perms, stableBacking, anonymousBacking)) return FaultResult.Segv;
#else
        if (!engine.MemMapHostPage(pageStart, pagePtr, perms, stableBacking)) return FaultResult.Segv;
#endif
        if (hasCurrent) PageMapping.Release(pageStart);
        if (PageMapping.AddBinding(pageStart, binding, out _)) return FaultResult.Handled;

        engine.MemUnmap(pageStart, LinuxConstants.PageSize);
        return FaultResult.Segv;
    }

#if !FIBER_NATIVE_KERNEL
    private FaultResult EnsureWritableExistingPrivatePage(
        AnonVma privateObject,
        ulong pageStart,
        uint pageIndex,
        byte perms,
        Engine engine)
    {
        var pageRecord = privateObject.PeekVmPage(pageIndex) ?? throw new InvalidOperationException("Page must exist.");
        var ownerResidentCount = pageRecord.HostPage.OwnerResidentCount;
        if (pageRecord.HostPage.Kind != HostPageKind.Zero && ownerResidentCount <= 1)
        {
            privateObject.MarkDirty(pageIndex);
            TbCoh.OnWriteFault(this, pageStart, pageRecord.Ptr);
            return EnsureNativeMapping(pageStart,
                MappedPageBinding.FromAnonVmaPage(privateObject, pageIndex, pageRecord),
                perms, engine);
        }

        if (!TryAllocatePrivateCopyFromSource(engine, pageStart, pageRecord.HostPage, "CowReplacePrivate",
                out var replacementPage, AllocationSource.CowReplacePrivate))
            return FaultResult.Oom;

        Interlocked.Increment(ref _cowAllocReplaceCount);

        return InstallPrivatePageAndMap(privateObject, pageStart, pageIndex, ref replacementPage, perms, engine,
            true);
    }

    private FaultResult ResolveSharedMappingFault(
        VmArea vma,
        ulong addr,
        ulong pageStart,
        uint pageIndex,
        bool isWrite,
        Engine engine)
    {
        if (isWrite && (vma.Perms & Protection.Write) == 0)
        {
            Logger.LogTraceDeferred("Write fault on read-only VMA: {VmaName} at 0x{Addr:x}", $"{vma.Name}{addr}");
            return FaultResult.Segv;
        }

        var vmaRelativeOffset = vma.GetRelativeOffsetForPageIndex(pageIndex);
        var absoluteFileOffset = vma.GetAbsoluteFileOffsetForPageIndex(pageIndex);
        var tempPerms = vma.Perms | Protection.Write;
        if (isWrite)
        {
            var writeSourceResult = ResolveSharedBackingPage(vma, pageIndex, vmaRelativeOffset, absoluteFileOffset,
                WantsWritableMappedFilePage(vma), engine, out var writePagePtr);
            if (writeSourceResult != FaultResult.Handled)
                return writeSourceResult;

            TbCoh.OnWriteFault(this, pageStart, CreateResolvedPageBinding(vma, pageIndex, writePagePtr).Ptr);
            var writeMapResult = MapResolvedBackingPage(vma, pageStart, pageIndex, writePagePtr, (byte)tempPerms,
                engine);
            if (writeMapResult != FaultResult.Handled)
                return writeMapResult;

            if (tempPerms != vma.Perms)
                engine.MemProtect(pageStart, LinuxConstants.PageSize, (byte)vma.Perms);

            return FaultResult.Handled;
        }

        var mappingResult = ResolveAndMapSharedBackingPage(vma, pageStart, pageIndex, vmaRelativeOffset,
            absoluteFileOffset, WantsWritableMappedFilePage(vma), (byte)tempPerms, engine);
        if (mappingResult != FaultResult.Handled)
            return mappingResult;

        if (tempPerms != vma.Perms)
            engine.MemProtect(pageStart, LinuxConstants.PageSize, (byte)vma.Perms);

        return FaultResult.Handled;
    }

    private FaultResult ResolvePrivateFault(VmArea vma, ulong pageStart, uint pageIndex, bool isWrite, Engine engine,
        bool force = false)
    {
        if (isWrite && !force && (vma.Perms & Protection.Write) == 0)
        {
            // A write fault on a populated private page must terminate, not be
            // "handled" by reinstalling the same read-only permissions (which
            // makes the instruction fault again forever).
            Logger.LogTraceDeferred("Write fault on read-only private VMA: {VmaName} at 0x{Addr:x}", $"{vma.Name}{pageStart}");
            return FaultResult.Segv;
        }

        var privateObject = vma.VmAnonVma;
        var vmaRelativeOffset = vma.GetRelativeOffsetForPageIndex(pageIndex);
        var absoluteFileOffset = vma.GetAbsoluteFileOffsetForPageIndex(pageIndex);
        var readPerms = (byte)(vma.Perms & ~Protection.Write);

        var existingPrivate = privateObject?.GetPage(pageIndex) ?? IntPtr.Zero;
        if (!isWrite)
        {
            if (existingPrivate != IntPtr.Zero && privateObject?.PeekVmPage(pageIndex) is { } privatePage)
            {
                var binding = MappedPageBinding.FromAnonVmaPage(privateObject, pageIndex, privatePage);
                var result = EnsureNativeMapping(pageStart, binding, readPerms, engine);
                if (result == FaultResult.Handled && (vma.Perms & Protection.Exec) != 0)
                    TbCoh.ApplyWx(MemoryContext, binding.Ptr);
                return result;
            }

            if (vma.TryGetSyntheticZeroPageSlice(pageStart, out _, out _))
            {
                var syntheticSourceResult = ResolveSharedBackingPage(vma, pageIndex, vmaRelativeOffset,
                    absoluteFileOffset, false, engine, out var syntheticSourcePage);
                if (syntheticSourceResult != FaultResult.Handled)
                    return syntheticSourceResult;

                var syntheticSourceRef = CreateResolvedPageBinding(vma, pageIndex, syntheticSourcePage).HostPage;
                if (!TryAllocatePrivateCopyFromSource(engine, pageStart, syntheticSourceRef,
                        "ElfSyntheticZeroPrivateRead", out var syntheticPrivatePageHandle))
                    return FaultResult.Oom;

                ApplySyntheticZeroFill(vma, pageStart, syntheticPrivatePageHandle.Pointer);
                privateObject = EnsurePrivateObject(vma);
                var installResult = InstallPrivatePageAndMap(privateObject, pageStart, pageIndex,
                    ref syntheticPrivatePageHandle, readPerms, engine, false);
                if (installResult == FaultResult.Handled && (vma.Perms & Protection.Exec) != 0 &&
                    privateObject.PeekVmPage(pageIndex) is { } syntheticPrivatePage)
                    TbCoh.ApplyWx(MemoryContext, syntheticPrivatePage.Ptr);
                return installResult;
            }

            return ResolveAndMapSharedBackingPage(vma, pageStart, pageIndex, vmaRelativeOffset, absoluteFileOffset,
                false, readPerms, engine);
        }

        if (existingPrivate != IntPtr.Zero)
            return EnsureWritableExistingPrivatePage(privateObject!, pageStart, pageIndex,
                (byte)vma.Perms, engine);

#if FIBER_AARCH64_SMP
        if (!force && engine.IsAArch64 && TryTakePreparedDemandZeroPage(vma, pageStart, pageIndex, out var prepared))
            return InstallDemandZeroPage(vma, pageStart, pageIndex, ref prepared, engine);
#endif

        var sharedSourceResult = ResolveSharedBackingPage(vma, pageIndex, vmaRelativeOffset, absoluteFileOffset,
            false, engine, out var sourcePage);
        if (sharedSourceResult != FaultResult.Handled)
            return sharedSourceResult;

        var sourceRef = CreateResolvedPageBinding(vma, pageIndex, sourcePage).HostPage;
        if (!TryAllocatePrivateCopyFromSource(engine, pageStart, sourceRef, "CowFirstPrivate",
                out var privatePageHandle))
            return FaultResult.Oom;

        Interlocked.Increment(ref _cowAllocFirstCount);
        ApplySyntheticZeroFill(vma, pageStart, privatePageHandle.Pointer);
        privateObject = EnsurePrivateObject(vma);

        return InstallPrivatePageAndMap(privateObject, pageStart, pageIndex, ref privatePageHandle, (byte)vma.Perms,
            engine,
            true);
    }

#endif
    internal unsafe bool AccessPtraceWord(Engine engine, ulong address, Span<byte> word, bool write)
    {
        if (!engine.IsUserRange(address, (ulong)word.Length)) return false;
        engine.EnsureAddressSpaceSynchronized();
        while (!word.IsEmpty)
        {
            var vma = FindVmArea(address);
            if (vma == null) return false;
            var page = address & LinuxConstants.PageMask64;
            var offset = (int)(address - page);
            var count = Math.Min(word.Length, (int)LinuxConstants.PageSize - offset);
#if FIBER_NATIVE_KERNEL
            if (RunNativeFault(vma, address, write, engine, false, true) != FaultResult.Handled)
                return false;
#else
            var privateMapping = IsPrivateVma(vma);
            if (write && !privateMapping && (vma.Perms & Protection.Write) == 0) return false;
            var index = GetVmaPageIndex(vma, page);
            var staleBacking = vma.LogicalInode is StaleSnapshotInode || vma.File?.OpenedInode is StaleSnapshotInode;
            if (staleBacking && (!privateMapping || vma.VmAnonVma?.PeekVmPage(index) == null)) return false;
            if (vma.IsFileBacked && !staleBacking) SyncFileBackedVmaMapping(vma, engine);
            ApplyPendingMetadataOnlyNativeRemap(page, engine);

            if (write || !PageMapping.TryGet(page, out _))
            {
                var result = privateMapping
                    ? ResolvePrivateFault(vma, page, index, write, engine, force: true)
                    : ResolveSharedMappingFault(vma, address, page, index, write, engine);
                if (result != FaultResult.Handled) return false;
            }
#endif
            if (!PageMapping.TryGet(page, out var pointer)) return false;
            var pageBytes = new Span<byte>((byte*)pointer + offset, count);
            if (write)
            {
                TbCoh.OnWriteFault(this, page, pointer);
                word[..count].CopyTo(pageBytes);
                engine.ResetCodeCacheByRange(address, (ulong)count);
            }
            else
                pageBytes.CopyTo(word);

            word = word[count..];
            address += (ulong)count;
        }
        return true;
    }

    internal readonly record struct FilePageRead(MappingBackedInode Inode, VmaFileMapping Mapping,
        uint PageIndex, long Offset, int Length, long Version, ulong Generation = 0);

    internal bool TryGetFilePageRead(ulong addr, NativeFaultAccess access, out FilePageRead read)
    {
        read = default;
        var vma = FindVmArea(addr);
#if FIBER_NATIVE_KERNEL
        if (vma is not { IsFileBacked: true, FileMapping: { } mapping } ||
            ResolveCurrentFileMappingBacking(mapping) is not { SupportsAsyncMappingRead: true } inode ||
            NativeRangeHandle.fk_area_file_read(vma.Range, addr, vma.LogicalInode?.Size ?? 0,
                access, 0, out var plan) == 0 ||
            IsPageResident(vma, addr & LinuxConstants.PageMask64) || inode.HasResidentMappingPage(plan.Index))
            return false;
        read = new FilePageRead(inode, mapping, plan.Index, plan.Offset, plan.Length, inode.MappingReadVersion, MappingGeneration);
#else
        if (vma is not { IsFileBacked: true, FileMapping: { } mapping } ||
            ResolveCurrentFileMappingBacking(mapping) is not { SupportsAsyncMappingRead: true } inode ||
            WantsWritableMappedFilePage(vma))
            return false;

        var required = (access & NativeFaultAccess.Execute) != 0 ? Protection.Exec :
            (access & NativeFaultAccess.Write) != 0 ? Protection.Write : Protection.Read;
        if ((vma.Perms & required) == 0 ||
            IsPageResident(vma, addr & LinuxConstants.PageMask64))
            return false;

        var pageIndex = GetVmaPageIndex(vma, addr & LinuxConstants.PageMask64);
        if (inode.HasResidentMappingPage(pageIndex))
            return false;

        var relativeOffset = vma.GetRelativeOffsetForPageIndex(pageIndex);
        var bytesLeft = vma.GetFileBackingLength() - relativeOffset;
        if (bytesLeft <= 0)
            return false;

        read = new FilePageRead(inode, mapping, pageIndex, vma.GetAbsoluteFileOffsetForPageIndex(pageIndex),
            (int)Math.Min(LinuxConstants.PageSize, bytesLeft), inode.MappingReadVersion);
#endif
        return true;
    }

    // Retain only the file mapping reference, not guest pointers or native
    // mappings. Read into caller-owned managed memory, then replan on resume.
    // A suspended backend continuation may be discarded during task retirement,
    // so register its mapping hold in the same cancellation scope as other I/O.
    internal async ValueTask<int> ReadFilePageDataAsync(FiberTask task, ulong address, NativeFaultAccess access,
        FilePageRead request, Memory<byte> data, bool noWait = false)
    {
        if (task.IsRetiring || task.Exited || !ReferenceEquals(task.Process.Mem, this))
            return -(int)Errno.EFAULT;
        if (!TryGetFilePageRead(address, access, out var current) || current != request)
            return -(int)Errno.EAGAIN;

        var mapping = request.Mapping.AddRef();
        var ownsMapping = true;
        try
        {
            var operation = request.Inode.ReadMappingPageAsync(task, mapping.File, data, request.Offset, noWait);
            if (operation.IsCompleted)
                return await operation;

            var pending = new PendingMappingRead(mapping);
            ownsMapping = false;
            TaskAsyncOperationHandle? cleanup = null;
            try
            {
                if (!task.TryEnterAsyncOperation(null, out cleanup) || cleanup == null ||
                    !cleanup.TryAddRegistration(pending))
                    return -(int)Errno.EFAULT;
                return await operation;
            }
            finally
            {
                cleanup?.TryCompleteWithoutScheduling();
                pending.Dispose();
            }
        }
        finally
        {
            if (ownsMapping) mapping.Release();
        }
    }

    private sealed class PendingMappingRead(VmaFileMapping mapping) : ITaskAsyncRegistration
    {
        private VmaFileMapping? _mapping = mapping;
        public bool IsActive => _mapping != null;
        public void Cancel() => Dispose();
        public void Dispose() => Interlocked.Exchange(ref _mapping, null)?.Release();
    }

    // Prepare one cache page without retaining a guest pointer across the wait.
    // The caller still resolves permissions and CoW.
    internal async ValueTask<int> PrepareFilePageAsync(FiberTask task, ulong address, NativeFaultAccess access,
        bool noWait = false)
    {
        while (TryGetFilePageRead(address, access, out var request))
        {
            var data = new byte[request.Length];
            var result = await ReadFilePageDataAsync(task, address, access, request, data, noWait);
#if FIBER_NATIVE_KERNEL
            var decision = FinishFileRead(task, address, access, request, ReadPurpose.Prepare, result, data);
            if (decision == ReadDecision.Retry) continue;
            return (int)decision;
#else
            if (task.IsRetiring || task.Exited || !ReferenceEquals(task.Process.Mem, this))
                return -(int)Errno.EFAULT;
            if (result == -(int)Errno.ERESTARTSYS) return result;
            if (!TryGetFilePageRead(address, access, out var current)) return 0;
            if (current != request) continue;
            if (result == -(int)Errno.EAGAIN) return result;
            if (result != data.Length || !current.Inode.InstallReadMappingPage(current.PageIndex, data))
                return -(int)Errno.EFAULT;
            return 0;
#endif
        }

        return 0;
    }

    private static NativeFaultAccess GetLockPageAccess(VmArea vma)
    {
#if FIBER_NATIVE_KERNEL
        return fk_area_populate_access(vma.Range);
#else
        return (vma.Perms & Protection.Read) != 0 ? NativeFaultAccess.Read :
            (vma.Perms & Protection.Exec) != 0 ? NativeFaultAccess.Execute : NativeFaultAccess.Write;
#endif
    }

    internal bool HasColdLockPages(ulong start, ulong end)
    {
        if (!TryGetVmAreaWindow(start, end, out var first, out var last)) return false;
        for (var i = first; i < last; i++)
        {
            var vma = _vmas[i];
            if (!vma.IsFileBacked) continue;
            var access = GetLockPageAccess(vma);
            var endOfRange = Math.Min(end, vma.End);
            for (var address = Math.Max(start, vma.Start); address < endOfRange; address += LinuxConstants.PageSize)
                if (TryGetFilePageRead(address, access, out _))
                    return true;
        }
        return false;
    }

    internal async ValueTask<int> PrepareLockRangeAsync(FiberTask task, ulong start, ulong end, bool skipUnmapped = false)
    {
        for (var address = start; address < end; address += LinuxConstants.PageSize)
        {
            var vma = FindVmArea(address);
            if (vma == null)
            {
                if (skipUnmapped) continue;
                return -(int)Errno.ENOMEM;
            }
            var rc = await PrepareFilePageAsync(task, address, GetLockPageAccess(vma));
            if (rc < 0) return rc;
        }
        return 0;
    }

    internal async ValueTask PopulateMappingAsync(FiberTask task, VmArea? mappedArea, ulong start, ulong end)
    {
        if (mappedArea == null) return;
        var access = GetLockPageAccess(mappedArea);

        for (var address = start; address < end; address += LinuxConstants.PageSize)
        {
            if (task.IsRetiring || task.Exited || !ReferenceEquals(FindVmArea(address), mappedArea))
                return;

            if (TryGetFilePageRead(address, access, out var read))
            {
                var bytes = new byte[read.Length];
                var count = await ReadFilePageDataAsync(task, address, access, read, bytes);
#if FIBER_NATIVE_KERNEL
                var decision = FinishFileRead(task, address, access, read, ReadPurpose.Populate, count, bytes, mappedArea);
                if (decision == ReadDecision.Stop) return;
                if (decision == ReadDecision.Skip) continue;
#else
                if (task.IsRetiring || task.Exited || !ReferenceEquals(FindVmArea(address), mappedArea))
                    return;
                if (count == -(int)Errno.ERESTARTSYS)
                    return;

                if (TryGetFilePageRead(address, access, out var current) &&
                    (current != read || count != bytes.Length || !current.Inode.InstallReadMappingPage(current.PageIndex, bytes)))
                    continue;
#endif
            }

            HandleFault(address, false, task.CPU);
        }
    }

    /// <summary>Restore an independently saved private COW page without reading its file backing.</summary>
    internal unsafe void RestoreSnapshotPrivatePage(VmArea vma, ulong page, ReadOnlySpan<byte> data)
    {
        if (!IsPrivateVma(vma) || page < vma.Start || page >= vma.End ||
            (page & LinuxConstants.PageOffsetMask) != 0 || data.Length != LinuxConstants.PageSize)
            throw new ArgumentException("Invalid private snapshot page.");
        var index = GetVmaPageIndex(vma, page);
        var anon = EnsurePrivateObject(vma);
        if (anon.PeekVmPage(index) != null)
            throw new InvalidDataException("Duplicate private snapshot page.");
        if (!MemoryContext.BackingPagePool.TryAllocAnonPageMayFail(out var handle, AllocationClass.Cow,
                AllocationSource.CowFirstPrivate))
            throw new OutOfMemoryException("Cannot restore private snapshot page.");
        try
        {
            data.CopyTo(new Span<byte>((void*)handle.Pointer, LinuxConstants.PageSize));
            anon.SetPage(index, ref handle);
            anon.MarkDirty(index);
        }
        finally
        {
            BackingPageHandle.Release(ref handle);
        }
    }

    // Install another owner of the same backing. Normal anonymous fault handling
    // detects multiple owners and breaks CoW on the first write.
    internal IntPtr RestoreSnapshotSharedPrivatePage(VmArea vma, ulong page, ReadOnlySpan<byte> data, IntPtr existing)
    {
        if (existing == IntPtr.Zero)
        {
            RestoreSnapshotPrivatePage(vma, page, data);
            return vma.VmAnonVma!.PeekPage(GetVmaPageIndex(vma, page));
        }
        if (!IsPrivateVma(vma) || page < vma.Start || page >= vma.End ||
            (page & LinuxConstants.PageOffsetMask) != 0)
            throw new ArgumentException("Invalid private snapshot page.");
        var index = GetVmaPageIndex(vma, page);
        var anon = EnsurePrivateObject(vma);
        if (anon.PeekVmPage(index) != null) throw new InvalidDataException("Duplicate private snapshot page.");
        anon.Pages.InstallExistingHostPage(index, existing, HostPageKind.Anon);
        anon.MarkDirty(index);
        return existing;
    }

    internal void RestoreSnapshotZeroPage(VmArea vma, ulong page)
    {
        if (!IsPrivateVma(vma) || page < vma.Start || page >= vma.End ||
            (page & LinuxConstants.PageOffsetMask) != 0)
            throw new ArgumentException("Invalid private snapshot page.");
        var index = GetVmaPageIndex(vma, page);
        var anon = EnsurePrivateObject(vma);
        if (anon.PeekVmPage(index) != null) throw new InvalidDataException("Duplicate private snapshot page.");
        var zero = MemoryContext.AcquireZeroMappingPage(0);
        if (zero == IntPtr.Zero) throw new OutOfMemoryException("Cannot restore zero snapshot page.");
        anon.Pages.InstallExistingHostPage(index, zero, HostPageKind.Zero);
        anon.MarkDirty(index);
    }

    public FaultResult HandleFaultDetailed(ulong addr, bool isWrite, Engine engine)
    {
        return HandleFaultDetailedCore(addr, isWrite, engine, autoLock: true);
    }

    private FaultResult HandleFaultDetailedCore(ulong addr, bool isWrite, Engine engine, bool autoLock)
    {
        var vma = FindVmArea(addr) ?? TryExpandGrowDownVma(addr);
        if (vma == null)
        {
            Logger.LogWarningDeferred("No VmArea found for address 0x{Addr:x}", $"{addr}");
            return FaultResult.Segv;
        }

#if FIBER_NATIVE_KERNEL
        return RunNativeFault(vma, addr, isWrite, engine, autoLock, false);
#else
        // Do not resolve a protection fault by reinstalling an inaccessible
        // page and reporting success: the guest would retry it indefinitely.
        if (vma.Perms == Protection.None)
            return FaultResult.Segv;

        var pageStart = addr & LinuxConstants.PageMask64;
        var staleBacking = vma.LogicalInode is StaleSnapshotInode || vma.File?.OpenedInode is StaleSnapshotInode;
        if (staleBacking)
        {
            if (isWrite && (vma.Perms & Protection.Write) == 0)
                return FaultResult.Segv;
            // Private COW pages have their own backing and survive the loss of the file.
            var index = GetVmaPageIndex(vma, pageStart);
            if (!IsPrivateVma(vma) || vma.VmAnonVma?.PeekVmPage(index) == null)
                return FaultResult.BusError;
        }
        else if (vma.IsFileBacked)
            SyncFileBackedVmaMapping(vma, engine);

        ApplyPendingMetadataOnlyNativeRemap(pageStart, engine);
        var pageIndex = GetVmaPageIndex(vma, pageStart);

        var result = IsPrivateVma(vma)
            ? ResolvePrivateFault(vma, pageStart, pageIndex, isWrite, engine)
            : ResolveSharedMappingFault(vma, addr, pageStart, pageIndex, isWrite, engine);

        if (autoLock && result == FaultResult.Handled && (vma.Flags & MapFlags.Locked) != 0 &&
            !EnsureGuestPageLocked(vma, pageStart))
        {
            TearDownNativeMappings(engine, pageStart, LinuxConstants.PageSize, false, false);
            return FaultResult.Oom;
        }

        return result;
#endif
    }

    private VmArea? TryExpandGrowDownVma(ulong addr)
    {
#if FIBER_NATIVE_KERNEL
        var slot = fk_vm_expand_stack(_vmas.Index, addr, LinuxConstants.MinMmapAddr);
        if (slot < 0) return null;
        var area = _vmas[slot];
        ResetVmAreaAttachmentsForSplit(area);
        return area;
#else
        var pageStart = addr & LinuxConstants.PageMask64;
        for (var i = 0; i < _vmas.Count; i++)
        {
            var candidate = _vmas[i];
            if (pageStart >= candidate.Start)
                continue;

            if ((candidate.Flags & MapFlags.GrowDown) == 0)
                return null;

            if (candidate.GrowDownLimit != 0 && pageStart < candidate.GrowDownLimit)
                return null;

            ulong guardStart = LinuxConstants.MinMmapAddr;
            if (i > 0)
                guardStart = _vmas[i - 1].End + LinuxConstants.PageSize;

            if (pageStart < guardStart)
                return null;

            var growPages = (candidate.Start - pageStart) / LinuxConstants.PageSize;
            if (growPages > candidate.VmPgoff)
                return null;

            candidate.Start = pageStart;
            candidate.VmPgoff -= growPages;
            ResetVmAreaAttachmentsForSplit(candidate);
            _lastFaultVma = candidate;
            return candidate;
        }

        return null;
#endif
    }

    public bool HandleFault(ulong addr, bool isWrite, Engine engine)
    {
        return HandleFaultDetailed(addr, isWrite, engine) == FaultResult.Handled;
    }

    internal void MigrateOverlayMappings(OverlayInode overlayInode, Inode newBackingInode,
        IReadOnlyList<Engine> engines)
    {
        var invalidatedRanges = new List<NativeRange>();
        var replacementInode = newBackingInode as MappingBackedInode;
        if (replacementInode == null)
            return;

        foreach (var vma in _vmas)
        {
            if (!ReferenceEquals(vma.LogicalInode, overlayInode))
                continue;

            var previousBacking = vma.BackingInode;
            var replacementMapping = replacementInode.AcquireMappingRef();
            if (ReferenceEquals(vma.VmMapping, replacementMapping))
            {
                vma.FileMapping?.SetBackingInode(replacementInode);
                UpdateTrackedMappedBackingInode(vma, previousBacking, replacementInode);
                replacementMapping.Release();
                continue;
            }

            vma.VmMapping?.RemoveRmapAttachments(vma);
            vma.VmMapping?.Release();
            vma.VmMapping = replacementMapping;
            vma.FileMapping?.SetBackingInode(replacementInode);
            UpdateTrackedMappedBackingInode(vma, previousBacking, replacementInode);
            RegisterVmAreaMappingAttachment(vma);
            invalidatedRanges.Add(new NativeRange(vma.Start, vma.Length));
        }

        if (invalidatedRanges.Count == 0)
            return;

        MergeRangesInPlace(invalidatedRanges);
        var sequence = BumpCodeCacheSequence();
        foreach (var range in invalidatedRanges)
            RecordCodeCacheResetRange(sequence, range.Start, range.Length);

        if (engines.Count == 0)
        {
            RecordPendingMetadataOnlyNativeRemaps(invalidatedRanges);
            return;
        }

        var primary = GetPrimarySharedMmuEngine(engines, nameof(MigrateOverlayMappings))!;
        foreach (var range in invalidatedRanges)
            TearDownNativeMappings(primary, range.Start, range.Length, false, true, preserveOwnerBinding: true);
        primary.AddressSpaceCodeCacheSequenceSeen = sequence;
    }

    internal bool PrefaultRange(ulong addr, ulong len, Engine engine, bool writeIntent)
    {
        if (len == 0) return true;
        var (start, endExclusive) = ComputePageAlignedRange(addr, len);
        for (var page = start; page < endExclusive; page += LinuxConstants.PageSize)
            if (HandleFaultDetailed(page, writeIntent, engine) != FaultResult.Handled)
                return false;

        return true;
    }

    public void ShareAnonymousSharedPagesTo(VMAManager dest, Engine destEngine)
    {
        // No-op: shared anonymous memory is represented by shared address_space and materialized lazily.
    }

    private static bool IsSharedFileVmArea(VmArea vma)
    {
        return (vma.Flags & MapFlags.Shared) != 0 && vma.LogicalInode != null;
    }

    private static bool TryGetSharedFileVmAreaState(VmArea vma, out LinuxFile file, out MappingBackedInode inode,
        out AddressSpace mapping)
    {
        file = null!;
        inode = null!;
        mapping = null!;
        if (!IsSharedFileVmArea(vma))
            return false;

        file = vma.File!;
        var mappedInode = ResolveCurrentFileMappingBacking(vma.FileMapping);
        if (mappedInode == null)
            return false;
        inode = mappedInode;

        return TryGetVmMapping(vma, out mapping);
    }

    private IEnumerable<VmArea> EnumerateSharedFileVmAreas(Inode? inode = null)
    {
        var snapshot = _vmas.ToArray();
        foreach (var vma in snapshot)
        {
            if (!TryGetSharedFileVmAreaState(vma, out _, out _, out _))
                continue;
            if (inode != null && !VmaReferencesInode(vma, inode))
                continue;
            yield return vma;
        }
    }

    private static bool TryGetVmAreaOverlap(VmArea vma, ulong rangeStart, ulong rangeEnd, out ulong overlapStart,
        out ulong overlapEnd)
    {
        overlapStart = Math.Max(vma.Start, rangeStart);
        overlapEnd = Math.Min(vma.End, rangeEnd);
        return overlapStart < overlapEnd;
    }

    private static void CaptureDirtySharedFilePages(VmArea vma, Engine engine, ulong rangeStart, ulong rangeEnd)
    {
        if (!TryGetSharedFileVmAreaState(vma, out _, out var inode, out var mapping))
            return;
#if FIBER_NATIVE_KERNEL
        if (!WritebackRange(vma, rangeStart, rangeEnd, out var window)) return;
        var startPage = window.Start;
        var endPageExclusive = window.End;
#else
        if (!TryGetVmAreaOverlap(vma, rangeStart, rangeEnd, out var captureStart, out var captureEnd))
            return;

        var startPage = captureStart & LinuxConstants.PageMask64;
        var endPageExclusive = (captureEnd + LinuxConstants.PageOffsetMask) & LinuxConstants.PageMask64;
#endif
        VisitNativeMappedPages(engine, startPage, endPageExclusive, (vma, mapping, inode),
            static (page, state) =>
            {
                // CollectMappedPages captures the same dirty bit while walking
                // the mappings. Avoid a second native lookup per page.
                if ((page.Flags & X86Native.PageMappingFlags.Dirty) == 0) return;
                var pageIndex = state.vma.GetPageIndex(page.GuestPage);
                state.mapping.MarkDirty(pageIndex);
                state.inode.SetPageDirty(pageIndex);
            });
    }

    public static void SyncVmArea(VmArea vma, Engine engine)
    {
        SyncVmArea(vma, engine, vma.Start, vma.End, PageWritebackMode.Durable);
    }

    public static void SyncVmArea(VmArea vma, IReadOnlyList<Engine> engines)
    {
        SyncVmArea(vma, engines, vma.Start, vma.End, PageWritebackMode.Durable);
    }

    public void SyncMappedFile(LinuxFile file, IReadOnlyList<Engine> engines)
    {
        if (file.OpenedInode == null) return;
        var inode = file.OpenedInode;
        if (engines.Count == 0) return;
        foreach (var vma in EnumerateSharedFileVmAreas(inode))
            SyncVmArea(vma, engines);
    }

    public void SyncAllMappedSharedFiles(Engine engine)
    {
        SyncAllMappedSharedFiles([engine]);
    }

    public void SyncAllMappedSharedFiles(IReadOnlyList<Engine> engines)
    {
        if (engines.Count == 0) return;
        foreach (var vma in EnumerateSharedFileVmAreas())
            SyncVmArea(vma, engines);
    }

    public void CaptureDirtySharedPages(Engine engine)
    {
        CaptureDirtySharedPages(engine, 0, ulong.MaxValue);
    }

    public void CaptureDirtySharedPages(Engine engine, ulong rangeStart, ulong rangeEnd)
    {
        if (!TryGetVmAreaWindow(rangeStart, rangeEnd, out var startIndex, out var endIndex)) return;

        // The dirty scan only marks pages; it does not modify VMA topology.
        // Traverse the existing window directly rather than allocating closures.
        for (var i = startIndex; i < endIndex; i++)
            CaptureDirtySharedFilePages(_vmas[i], engine, rangeStart, rangeEnd);
    }

    public static void SyncVmArea(VmArea vma, Engine engine, ulong rangeStart, ulong rangeEnd)
    {
        SyncVmArea(vma, [engine], rangeStart, rangeEnd, PageWritebackMode.Durable);
    }

    public static void SyncVmArea(VmArea vma, IReadOnlyList<Engine> engines, ulong rangeStart, ulong rangeEnd)
    {
        SyncVmArea(vma, engines, rangeStart, rangeEnd, PageWritebackMode.Durable);
    }

    public static void SyncVmArea(VmArea vma, Engine engine, ulong rangeStart, ulong rangeEnd,
        PageWritebackMode mode)
    {
        SyncVmArea(vma, [engine], rangeStart, rangeEnd, mode);
    }

    public static void SyncVmArea(VmArea vma, IReadOnlyList<Engine> engines, ulong rangeStart, ulong rangeEnd,
        PageWritebackMode mode)
    {
        if (!TryGetSharedFileVmAreaState(vma, out _, out var inode, out var mapping))
            return;
        if (engines.Count == 0) return;
#if FIBER_NATIVE_KERNEL
        if (!WritebackRange(vma, rangeStart, rangeEnd, out var window)) return;
        var (syncStart, syncEnd) = (window.Start, window.End);
        var (startPageIndex, endPageIndex) = (window.First, window.Last);
#else
        if (!TryGetVmAreaOverlap(vma, rangeStart, rangeEnd, out var syncStart, out var syncEnd))
            return;

        var startPage = syncStart & LinuxConstants.PageMask64;
        var endPage = (syncEnd + LinuxConstants.PageOffsetMask) & LinuxConstants.PageMask64;
        if (endPage < startPage) return;
        var startPageIndex = vma.GetPageIndex(startPage);
        var endPageIndex = endPage <= startPage
            ? startPageIndex
            : vma.GetPageIndex(endPage) - 1;

#endif
        foreach (var engine in engines)
            CaptureDirtySharedFilePages(vma, engine, syncStart, syncEnd);

        _ = inode.SyncCachedPages(vma.File, mapping, new WritePagesRequest(startPageIndex, endPageIndex, mode));
    }

#if !FIBER_NATIVE_KERNEL
    public long GetTotalVmBytes()
    {
        long total = 0;
        foreach (var vma in _vmas)
            total += (long)vma.Length;
        return total;
    }

    public long GetTotalLockedVmBytes()
    {
        long total = 0;
        foreach (var vma in _vmas)
            if ((vma.Flags & MapFlags.Locked) != 0)
                total += (long)vma.Length;
        return total;
    }

    public long GetAdditionalLockBytes(ulong start, ulong end)
    {
        if (!TryGetVmAreaWindow(start, end, out var startIndex, out var endIndexExclusive))
            return 0;

        long additional = 0;
        for (var i = startIndex; i < endIndexExclusive; i++)
        {
            var vma = _vmas[i];
            if ((vma.Flags & MapFlags.Locked) != 0)
                continue;

            var overlapStart = Math.Max(vma.Start, start);
            var overlapEnd = Math.Min(vma.End, end);
            if (overlapEnd > overlapStart)
                additional += (long)(overlapEnd - overlapStart);
        }
        return additional;
    }

    public int LockRange(ulong start, ulong len, bool onFault, Engine engine)
    {
        if (len == 0) return 0;
        ulong end;
        try
        {
            end = checked(start + len);
        }
        catch (OverflowException)
        {
            return -(int)Errno.ENOMEM;
        }

        if (!TryGetContiguousVmaWindow(start, end, out _, out _))
            return -(int)Errno.ENOMEM;

        var splitRc = ApplyVmaFlagRange(start, len, static _ => { });
        if (splitRc < 0)
            return splitRc;

        if (!TryGetVmAreaWindow(start, end, out var startIndex, out var endIndexExclusive))
            return 0;

        List<ulong>? newlyLockedKeys = null;
        for (var i = startIndex; i < endIndexExclusive; i++)
        {
            var vma = _vmas[i];
            var overlapStart = Math.Max(vma.Start, start);
            var overlapEnd = Math.Min(vma.End, end);
            for (var p = overlapStart; p < overlapEnd; p += LinuxConstants.PageSize)
            {
                if (!onFault)
                {
                    if (HandleFaultDetailedCore(p, false, engine, autoLock: false) != FaultResult.Handled ||
                        !EnsureGuestPageLocked(vma, p, newlyLockedKeys ??= []))
                    {
                        RollbackNewlyLockedPages(newlyLockedKeys);
                        return -(int)Errno.ENOMEM;
                    }
                }
                else if (IsPageResident(vma, p))
                {
                    if (!EnsureGuestPageLocked(vma, p, newlyLockedKeys ??= []))
                    {
                        RollbackNewlyLockedPages(newlyLockedKeys);
                        return -(int)Errno.ENOMEM;
                    }
                }
            }
        }

        for (var i = startIndex; i < endIndexExclusive; i++)
        {
            var vma = _vmas[i];
            vma.Flags |= MapFlags.Locked;
            vma.LockOnFault = onFault;
        }

        return 0;
    }

#endif
    public int UnlockRange(ulong start, ulong len)
    {
        if (len == 0) return 0;
        ulong end;
        try
        {
            end = checked(start + len);
        }
        catch (OverflowException)
        {
            return -(int)Errno.ENOMEM;
        }

        if (!TryGetContiguousVmaWindow(start, end, out _, out _))
            return -(int)Errno.ENOMEM;

#if FIBER_NATIVE_KERNEL
        var rc = NativeFlags(start, len, EditKind.Unlock);
#else
        var rc = ApplyVmaFlagRange(start, len, static vma =>
        {
            vma.Flags &= ~MapFlags.Locked;
            vma.LockOnFault = false;
        });
#endif
        if (rc < 0)
            return rc;

        ReleaseGuestPageLocksInRange(start, end);
        return 0;
    }

#if !FIBER_NATIVE_KERNEL
    public int MlockAll(bool current, bool future, bool onFault, Engine engine)
    {
        if (current)
        {
            List<ulong>? newlyLockedKeys = null;
            for (var i = 0; i < _vmas.Count; i++)
            {
                var vma = _vmas[i];
                if (vma.Perms == Protection.None)
                    continue;

                for (var p = vma.Start; p < vma.End; p += LinuxConstants.PageSize)
                {
                    if (!onFault)
                    {
                        var faultResult = HandleFaultDetailedCore(p, false, engine, autoLock: false);
                        if (faultResult == FaultResult.Oom ||
                            (faultResult == FaultResult.Handled &&
                             !EnsureGuestPageLocked(vma, p, newlyLockedKeys ??= [])))
                        {
                            RollbackNewlyLockedPages(newlyLockedKeys);
                            return -(int)Errno.ENOMEM;
                        }
                    }
                    else if (IsPageResident(vma, p) &&
                             !EnsureGuestPageLocked(vma, p, newlyLockedKeys ??= []))
                    {
                        RollbackNewlyLockedPages(newlyLockedKeys);
                        return -(int)Errno.ENOMEM;
                    }
                }
            }

            foreach (var vma in _vmas)
            {
                if (vma.Perms == Protection.None)
                    continue;
                vma.Flags |= MapFlags.Locked;
                vma.LockOnFault = onFault;
            }
        }

        LockFutureMappings = future;
        LockFutureOnFault = future && onFault;

        return 0;
    }

    public void MunlockAll()
    {
        LockFutureMappings = false;
        LockFutureOnFault = false;
        foreach (var vma in _vmas)
        {
            vma.Flags &= ~MapFlags.Locked;
            vma.LockOnFault = false;
        }
        ReleaseAllGuestPageLocks();
    }

#endif
    internal void LockExistingMappedPagesInRange(ulong start, ulong end)
    {
        if (!TryGetVmAreaWindow(start, end, out var startIndex, out var endIndexExclusive))
            return;

        for (var i = startIndex; i < endIndexExclusive; i++)
        {
            var vma = _vmas[i];
            var overlapStart = Math.Max(vma.Start, start);
            var overlapEnd = Math.Min(vma.End, end);
            for (var p = overlapStart; p < overlapEnd; p += LinuxConstants.PageSize)
            {
                if (IsPageResident(vma, p))
                    _ = EnsureGuestPageLocked(vma, p);
            }
        }
    }

#if !FIBER_NATIVE_KERNEL
    private bool IsPageResident(VmArea vma, ulong pageAddr)
    {
        if (PageMapping.TryGet(pageAddr, out _))
            return true;
        var pageIndex = vma.GetPageIndex(pageAddr);
        if (vma.VmAnonVma is { } anon && anon.PeekPage(pageIndex) != IntPtr.Zero)
            return true;
        return vma.IsFileBacked && vma.VmMapping is { } mapping && mapping.PeekPage(pageIndex) != IntPtr.Zero;
    }

    private bool EnsureGuestPageLocked(VmArea vma, ulong guestPageAddr, List<ulong>? newlyLockedKeys = null)
    {
        if (!TryResolveLockedPageEntry(vma, guestPageAddr, out var nextEntry))
            return true;

        var hadExisting = _lockedGuestPages.TryGetValue(guestPageAddr, out var prevEntry);
        if (hadExisting && prevEntry.Equals(nextEntry))
            return true;

        if (nextEntry.HasPinnedHostPage && !nextEntry.PinnedHostPage.TryPin())
            return false;

        var acquired = nextEntry.IsHostMappedWindow
            ? ((IHostMappedCacheDropper)nextEntry.FileBackingInode!).TryLockPageRange(nextEntry.FilePageIndex, 1, out _)
            : MemoryContext.HostLocks.TryAcquireRange(nextEntry.HostPtr, LinuxConstants.PageSize);
        if (!acquired)
        {
            if (nextEntry.HasPinnedHostPage)
                nextEntry.PinnedHostPage.Unpin();
            return false;
        }

        if (hadExisting)
            ReleaseLockEntry(prevEntry);
        else
            newlyLockedKeys?.Add(guestPageAddr);

        _lockedGuestPages[guestPageAddr] = nextEntry;
        return true;
    }

    private bool TryResolveLockedPageEntry(VmArea vma, ulong guestPageAddr, out LockedGuestPageEntry entry)
    {
        entry = default;
        var pageIndex = vma.GetPageIndex(guestPageAddr);
        if (vma.VmAnonVma?.PeekVmPage(pageIndex) is { } anonPage && anonPage.Ptr != IntPtr.Zero)
        {
            entry = new LockedGuestPageEntry(anonPage.Ptr, null, 0, false, anonPage.HostPage);
            return true;
        }

        if (vma.IsFileBacked)
        {
            var backingInode = ResolveCurrentFileMappingBacking(vma.FileMapping);
            if (backingInode != null &&
                backingInode.TryGetMappingPageRecord(pageIndex, out var record) &&
                record.BackingKind == FilePageBackingKind.HostMappedWindow)
            {
                var hostPage = vma.VmMapping?.PeekVmPage(pageIndex)?.HostPage ??
                               (MemoryContext.HostPages.TryLookup(record.Ptr, out var resolved) ? resolved : default);
                entry = new LockedGuestPageEntry(record.Ptr, backingInode, pageIndex, true, hostPage);
                return true;
            }

            if (vma.VmMapping?.PeekVmPage(pageIndex) is { } filePage && filePage.Ptr != IntPtr.Zero)
            {
                entry = new LockedGuestPageEntry(filePage.Ptr, null, 0, false, filePage.HostPage);
                return true;
            }
        }

        if (PageMapping.TryGetBinding(guestPageAddr, out var mappedBindingNullable) &&
            mappedBindingNullable is { } mappedBinding &&
            mappedBinding.Ptr != IntPtr.Zero)
        {
            var hostPage = mappedBinding.HostPage;
            entry = new LockedGuestPageEntry(mappedBinding.Ptr, null, 0, false, hostPage);
            return true;
        }

        if (vma.VmMapping?.PeekVmPage(pageIndex) is { } sharedPage && sharedPage.Ptr != IntPtr.Zero)
        {
            entry = new LockedGuestPageEntry(sharedPage.Ptr, null, 0, false, sharedPage.HostPage);
            return true;
        }

        return false;
    }

    private void ReleaseHostMappedGuestLocksForInode(MappingBackedInode inode)
    {
        if (_lockedGuestPages.Count == 0)
            return;

        List<ulong>? toRemove = null;
        foreach (var (pageAddr, entry) in _lockedGuestPages)
        {
            if (entry.IsHostMappedWindow && ReferenceEquals(entry.FileBackingInode, inode))
                (toRemove ??= []).Add(pageAddr);
        }

        if (toRemove == null)
            return;

        foreach (var pageAddr in toRemove)
            ReleaseGuestPageLock(pageAddr);
    }

    private void RollbackNewlyLockedPages(List<ulong>? keys)
    {
        if (keys == null) return;
        foreach (var key in keys)
            ReleaseGuestPageLock(key);
    }

    private void ReleaseGuestPageLock(ulong guestPageAddr)
    {
        if (_lockedGuestPages.Remove(guestPageAddr, out var entry))
            ReleaseLockEntry(entry);
    }

    private void ReleaseGuestPageLocksInRange(ulong start, ulong end)
    {
        if (_lockedGuestPages.Count == 0 || start >= end)
            return;

        var startPage = start & LinuxConstants.PageMask64;
        var endPage = (end + LinuxConstants.PageOffsetMask) & LinuxConstants.PageMask64;
        var pageCount = (ulong)(endPage - startPage) / LinuxConstants.PageSize;
        if (pageCount <= (ulong)_lockedGuestPages.Count)
        {
            for (var p = startPage; p < endPage; p += LinuxConstants.PageSize)
                ReleaseGuestPageLock(p);
            return;
        }

        List<ulong>? toRemove = null;
        foreach (var pageAddr in _lockedGuestPages.Keys)
        {
            if (pageAddr >= startPage && pageAddr < endPage)
                (toRemove ??= []).Add(pageAddr);
        }

        if (toRemove == null) return;
        foreach (var p in toRemove)
            ReleaseGuestPageLock(p);
    }

    private void ReleaseAllGuestPageLocks()
    {
        if (_lockedGuestPages.Count == 0)
            return;

        foreach (var entry in _lockedGuestPages.Values)
            ReleaseLockEntry(entry);
        _lockedGuestPages.Clear();
    }

#endif
    private void ReleaseLockEntry(in LockedGuestPageEntry entry)
    {
        if (entry.IsHostMappedWindow)
            ((IHostMappedCacheDropper)entry.FileBackingInode!).TryUnlockPageRange(entry.FilePageIndex, 1);
        else
            MemoryContext.HostLocks.ReleaseRange(entry.HostPtr, LinuxConstants.PageSize);

        if (entry.HasPinnedHostPage)
            entry.PinnedHostPage.Unpin();
    }

    public void LogVmAreas()
    {
        Logger.LogInformation("Memory Map:");
        foreach (var vma in _vmas)
            Logger.LogInformationDeferred("0x{Start:x8}-0x{End:x8} {Perms} {Flags} {Name}", $"{vma.Start}{vma.End}{vma.Perms}{vma.Flags}{vma.Name}");
    }

    private readonly struct LockedGuestPageEntry : IEquatable<LockedGuestPageEntry>
    {
        public LockedGuestPageEntry(IntPtr hostPtr, MappingBackedInode? fileBackingInode, uint filePageIndex,
            bool isHostMappedWindow, HostPageRef pinnedHostPage)
        {
            HostPtr = hostPtr;
            FileBackingInode = fileBackingInode;
            FilePageIndex = filePageIndex;
            IsHostMappedWindow = isHostMappedWindow;
            PinnedHostPage = pinnedHostPage;
        }

        public readonly IntPtr HostPtr;
        public readonly MappingBackedInode? FileBackingInode;
        public readonly uint FilePageIndex;
        public readonly bool IsHostMappedWindow;
        public readonly HostPageRef PinnedHostPage;

        public bool HasPinnedHostPage => PinnedHostPage.Owner != null;

        public bool Equals(LockedGuestPageEntry other)
        {
            return HostPtr == other.HostPtr &&
                   ReferenceEquals(FileBackingInode, other.FileBackingInode) &&
                   FilePageIndex == other.FilePageIndex &&
                   IsHostMappedWindow == other.IsHostMappedWindow &&
                   PinnedHostPage.SameSlot(other.PinnedHostPage);
        }

        public override bool Equals(object? obj) => obj is LockedGuestPageEntry other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(HostPtr, FileBackingInode, FilePageIndex, IsHostMappedWindow);
    }

    internal readonly record struct NativeRange(ulong Start, ulong Length);

    private readonly record struct CodeCacheResetEntry(long Sequence, NativeRange Range);
    internal readonly record struct WindowsHostMappedResizePlan(ulong[] GuestPages)
    {
        public static WindowsHostMappedResizePlan Empty => new([]);
    }

    private sealed class VmaList : IReadOnlyList<VmArea>
    {
#if FIBER_NATIVE_KERNEL
        // Managed roots carry the file/driver references. Their order follows
        // Rust's range index; mutations run under the existing address-space owner.
        internal NativeVmaIndex Index { get; } = new();
#endif
        private VmArea[] _items = new VmArea[16];
        private int _head;
        private int _count;

        public int Count => _count;

        public void EnsureCapacity(int count)
        {
            if (count > _count)
                EnsureCapacityForInsert(_count, count - _count);
        }

        public VmArea this[int index]
        {
            get
            {
                if ((uint)index >= (uint)_count)
                    throw new ArgumentOutOfRangeException(nameof(index));
                return _items[_head + index];
            }
            set
            {
                if ((uint)index >= (uint)_count)
                    throw new ArgumentOutOfRangeException(nameof(index));
#if FIBER_NATIVE_KERNEL
                NativeVmaIndex.fk_vm_put(Index, (nuint)index, value.Range, 1);
#endif
                _items[_head + index] = value;
            }
        }

        public void Add(VmArea vma)
        {
            EnsureCapacityForInsert(_count, 1);
#if FIBER_NATIVE_KERNEL
            NativeVmaIndex.fk_vm_put(Index, (nuint)_count, vma.Range, 0);
#endif
            _items[_head + _count] = vma;
            _count++;
        }

#if FIBER_NATIVE_KERNEL
        public void ReplaceRoots(int first, int removeCount, VmArea[] roots)
        {
            var delta = roots.Length - removeCount;
            var tail = _count - first - removeCount;
            if (tail != 0 && delta != 0)
                Array.Copy(_items, _head + first + removeCount, _items, _head + first + roots.Length, tail);
            Array.Copy(roots, 0, _items, _head + first, roots.Length);
            _count += delta;
            if (delta < 0) Array.Clear(_items, _head + _count, -delta);
        }

        public void Publish(in NativeVmaIndex.Plan plan, VmArea vma)
        {
            EnsureCapacityForInsert(plan.Slot, 1);
            if (NativeVmaIndex.fk_vm_publish_map(Index, in plan, vma.Range) == 0)
                throw new InvalidOperationException("Address space changed during mapping preparation.");
            if (plan.Slot < _count)
                Array.Copy(_items, _head + plan.Slot, _items, _head + plan.Slot + 1, _count - plan.Slot);
            _items[_head + plan.Slot] = vma;
            _count++;
        }
#endif

        public void Insert(int index, VmArea vma)
        {
            if ((uint)index > (uint)_count)
                throw new ArgumentOutOfRangeException(nameof(index));

            EnsureCapacityForInsert(index, 1);
            if (index < _count)
                Array.Copy(_items, _head + index, _items, _head + index + 1, _count - index);

#if FIBER_NATIVE_KERNEL
            NativeVmaIndex.fk_vm_put(Index, (nuint)index, vma.Range, 0);
#endif
            _items[_head + index] = vma;
            _count++;
        }

        public void InsertRange(int index, IReadOnlyList<VmArea> items)
        {
            InsertRange(index, items, 0, items.Count);
        }

        public void InsertRange(int index, IReadOnlyList<VmArea> items, int sourceIndex, int addCount)
        {
            if (addCount == 0) return;
            EnsureCapacityForInsert(index, addCount);
            if (index < _count)
                Array.Copy(_items, _head + index, _items, _head + index + addCount, _count - index);

            for (var i = 0; i < addCount; i++)
                _items[_head + index + i] = items[sourceIndex + i];

#if FIBER_NATIVE_KERNEL
            for (int i = 0; i < addCount; i++)
                NativeVmaIndex.fk_vm_put(Index, (nuint)(index + i), _items[_head + index + i].Range, 0);
#endif
            _count += addCount;
        }

        public void RemoveRange(int index, int removeCount)
        {
            if (removeCount == 0) return;
#if FIBER_NATIVE_KERNEL
            if ((uint)index > (uint)_count || (uint)removeCount > (uint)(_count - index))
                throw new ArgumentOutOfRangeException(nameof(removeCount));
            NativeVmaIndex.fk_vm_remove(Index, (nuint)index, (nuint)removeCount);
#endif
            if (index == 0)
            {
                Array.Clear(_items, _head, removeCount);
                _head += removeCount;
                _count -= removeCount;
                if (_count == 0)
                    _head = 0;
                return;
            }

            var tailCount = _count - (index + removeCount);
            if (tailCount > 0)
                Array.Copy(_items, _head + index + removeCount, _items, _head + index, tailCount);

            Array.Clear(_items, _head + _count - removeCount, removeCount);
            _count -= removeCount;
        }

        public void Clear()
        {
#if FIBER_NATIVE_KERNEL
            NativeVmaIndex.fk_vm_remove(Index, 0, (nuint)_count);
#endif
            Array.Clear(_items, _head, _count);
            _head = 0;
            _count = 0;
        }

        private void EnsureCapacityForInsert(int insertIndex, int addCount)
        {
            var required = _head + _count + addCount;
            if (required <= _items.Length)
                return;

            if (_head > 0 && _count + addCount <= _items.Length)
            {
                Array.Copy(_items, _head, _items, 0, _count);
                Array.Clear(_items, _count, _head);
                _head = 0;
                return;
            }

            var newCapacity = Math.Max(_items.Length * 2, _count + addCount + 16);
            var newItems = new VmArea[newCapacity];
            if (_count > 0)
                Array.Copy(_items, _head, newItems, 0, _count);
            _items = newItems;
            _head = 0;
        }

        public Enumerator GetEnumerator() => new(this);

        IEnumerator<VmArea> IEnumerable<VmArea>.GetEnumerator() => new Enumerator(this);

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => new Enumerator(this);

        public struct Enumerator : IEnumerator<VmArea>
        {
            private readonly VmaList _list;
            private int _index;

            internal Enumerator(VmaList list)
            {
                _list = list;
                _index = -1;
            }

            public VmArea Current => _list[_index];

            object System.Collections.IEnumerator.Current => Current;

            public bool MoveNext()
            {
                var next = _index + 1;
                if (next >= _list._count)
                    return false;
                _index = next;
                return true;
            }

            public void Reset() => _index = -1;

            public void Dispose()
            {
            }
        }
    }
}
