using Fiberish.Native;
using Fiberish.VFS;

namespace Fiberish.Memory;

[Flags]
public enum Protection
{
    None = 0,
    Read = 1,
    Write = 2,
    Exec = 4
}

[Flags]
public enum MapFlags
{
    Shared = 0x01,
    Private = 0x02,
    Fixed = 0x10,
    Anonymous = 0x20,
    GrowDown = 0x0100,
    Locked = 0x2000,
    Stack = 0x20000,
    FixedNoReplace = 0x100000
}

public class VmArea
{
#if FIBER_NATIVE_KERNEL
    internal NativeRangeHandle Range { get; }
    public VmArea() => Range = new();
    internal VmArea(nint range, VmArea source)
    {
        if (range == 0) throw new InvalidOperationException("Missing native VMA fragment.");
        Range = new NativeRangeHandle(range);
        VmMapping = source.VmMapping;
        VmAnonVma = source.VmAnonVma;
        VmMapping?.AddRef();
        try
        {
            VmAnonVma?.AddRef();
            try { FileMapping = source.FileMapping?.AddRef(); }
            catch { VmAnonVma?.Release(); throw; }
        }
        catch
        {
            VmMapping?.Release();
            throw;
        }
    }
    public ulong Start
    {
        get => NativeRangeHandle.fk_area_start(Range);
        set => NativeRangeHandle.fk_area_set_start(Range, value);
    }
    public ulong End
    {
        get => NativeRangeHandle.fk_area_end(Range);
        set => NativeRangeHandle.fk_area_set_end(Range, value);
    }
#else
    public ulong Start { get; set; }
    public ulong End { get; set; } // Exclusive
    // Owner-only. A clone or split fragment must not inherit a suspended read.
    internal ulong FileReadGeneration { get; set; }
#endif
#if FIBER_NATIVE_KERNEL
    // Values match the native Range metadata slots in vma.rs.
    private enum Metadata : uint
    {
        Perms, Flags, Offset, VmPgoff, DontFork, IsDeviceStaging, WipeOnFork,
        LockOnFault, GrowDownLimit, GrowDownGuardGap, SyntheticZeroStart, SyntheticZeroEnd
    }
    private ulong GetMetadata(Metadata field) => NativeRangeHandle.fk_area_get(Range, (uint)field);
    private void SetMetadata(Metadata field, ulong value) => NativeRangeHandle.fk_area_set(Range, (uint)field, value);
    public Protection Perms { get => (Protection)GetMetadata(Metadata.Perms); set => SetMetadata(Metadata.Perms, (ulong)value); }
    public MapFlags Flags { get => (MapFlags)GetMetadata(Metadata.Flags); set => SetMetadata(Metadata.Flags, (ulong)value); }
#else
    public Protection Perms { get; set; }
    public MapFlags Flags { get; set; }
#endif
    public VmaFileMapping? FileMapping { get; set; }
    public LinuxFile? File => FileMapping?.File;
    public Inode? LogicalInode => FileMapping?.LogicalInode;
    public MappingBackedInode? BackingInode => FileMapping?.BackingInode;
#if FIBER_NATIVE_KERNEL
    public long Offset { get => unchecked((long)GetMetadata(Metadata.Offset)); set => SetMetadata(Metadata.Offset, unchecked((ulong)value)); }
    public ulong VmPgoff { get => GetMetadata(Metadata.VmPgoff); set => SetMetadata(Metadata.VmPgoff, value); }
    public bool DontFork { get => GetMetadata(Metadata.DontFork) != 0; set => SetMetadata(Metadata.DontFork, value ? 1UL : 0UL); }
    public bool IsDeviceStaging { get => GetMetadata(Metadata.IsDeviceStaging) != 0; set => SetMetadata(Metadata.IsDeviceStaging, value ? 1UL : 0UL); }
    public bool WipeOnFork { get => GetMetadata(Metadata.WipeOnFork) != 0; set => SetMetadata(Metadata.WipeOnFork, value ? 1UL : 0UL); }
    public bool LockOnFault { get => GetMetadata(Metadata.LockOnFault) != 0; set => SetMetadata(Metadata.LockOnFault, value ? 1UL : 0UL); }
    public ulong GrowDownLimit { get => GetMetadata(Metadata.GrowDownLimit); set => SetMetadata(Metadata.GrowDownLimit, value); }
    public ulong GrowDownGuardGap { get => GetMetadata(Metadata.GrowDownGuardGap); set => SetMetadata(Metadata.GrowDownGuardGap, value); }
#else
    public long Offset { get; set; }
    public ulong VmPgoff { get; set; }
    public bool DontFork { get; set; }
    public bool IsDeviceStaging { get; set; }
    public bool WipeOnFork { get; set; }
    public bool LockOnFault { get; set; }
    public ulong GrowDownLimit { get; set; }
    public ulong GrowDownGuardGap { get; set; }
#endif

#if FIBER_NATIVE_KERNEL
    public string Name { get => Range.Label(0) ?? string.Empty; set => Range.SetLabel(0, value); }
    public string? AnonymousName { get => Range.Label(1); set => Range.SetLabel(1, value); }
#else
    public string Name { get; set; } = string.Empty;
    // User-assigned anonymous mapping label; separate from internal mapping names.
    public string? AnonymousName { get; set; }
#endif
    public AddressSpace? VmMapping { get; set; }

    /// <summary>
    ///     Holds per-process private pages for MAP_PRIVATE mappings.
    ///     Null for MAP_SHARED and other non-private mappings.
    /// </summary>
    public AnonVma? VmAnonVma { get; set; }
#if FIBER_NATIVE_KERNEL
    public ulong SyntheticZeroStart { get => GetMetadata(Metadata.SyntheticZeroStart); set => SetMetadata(Metadata.SyntheticZeroStart, value); }
    public ulong SyntheticZeroEnd { get => GetMetadata(Metadata.SyntheticZeroEnd); set => SetMetadata(Metadata.SyntheticZeroEnd, value); }
#else
    public ulong SyntheticZeroStart { get; set; }
    public ulong SyntheticZeroEnd { get; set; }
#endif

    public ulong Length => End - Start;
    public bool HasSyntheticZeroRange => SyntheticZeroStart < SyntheticZeroEnd;

    public bool IsFileBacked => File != null;

    public uint GetPageIndex(ulong guestPageStart)
    {
        return checked((uint)(VmPgoff + (guestPageStart - Start) / LinuxConstants.PageSize));
    }

    public long GetRelativeOffsetForAddress(ulong guestAddr)
    {
        return (long)guestAddr - (long)Start;
    }

    public long GetRelativeOffsetForPageIndex(uint pageIndex)
    {
        return (long)(pageIndex - checked((uint)VmPgoff)) * LinuxConstants.PageSize;
    }

    public ulong GetGuestPageStart(uint pageIndex)
    {
        return Start + (ulong)GetRelativeOffsetForPageIndex(pageIndex);
    }

    public long GetAbsoluteFileOffsetForPageIndex(uint pageIndex)
    {
        return Offset + GetRelativeOffsetForPageIndex(pageIndex);
    }

    public long GetFileBackingLength()
    {
        if (!IsFileBacked) return 0;

#if FIBER_NATIVE_KERNEL
        return checked((long)NativeRangeHandle.fk_area_file_bytes(Range, LogicalInode?.Size ?? 0));
#else
        var inodeSize = (long)(LogicalInode?.Size ?? 0);
        var remaining = inodeSize - Offset;
        if (remaining <= 0) return 0;
        return Math.Min(remaining, (long)Length);
#endif
    }

    public long GetRemainingBackingBytes(long relativeOffset)
    {
        return GetFileBackingLength() - relativeOffset;
    }

    public int GetReadLengthForRelativeOffset(long relativeOffset)
    {
        if (GetFileBackingLength() <= 0)
            return LinuxConstants.PageSize;

        var remainingBackingBytes = GetRemainingBackingBytes(relativeOffset);
        if (remainingBackingBytes <= 0)
            return 0;
        if (remainingBackingBytes < LinuxConstants.PageSize)
            return (int)remainingBackingBytes;
        return LinuxConstants.PageSize;
    }

    public void SetSyntheticZeroRange(ulong start, ulong end)
    {
        SyntheticZeroStart = start;
        SyntheticZeroEnd = end;
        TrimSyntheticZeroRangeToBounds();
    }

    public void TrimSyntheticZeroRangeToBounds()
    {
#if FIBER_NATIVE_KERNEL
        NativeRangeHandle.fk_area_trim_zero(Range);
#else
        if (!HasSyntheticZeroRange || End <= Start)
        {
            SyntheticZeroStart = 0;
            SyntheticZeroEnd = 0;
            return;
        }

        var clampedStart = SyntheticZeroStart < Start ? Start : SyntheticZeroStart;
        var clampedEnd = SyntheticZeroEnd > End ? End : SyntheticZeroEnd;
        if (clampedStart >= clampedEnd)
        {
            SyntheticZeroStart = 0;
            SyntheticZeroEnd = 0;
            return;
        }

        SyntheticZeroStart = clampedStart;
        SyntheticZeroEnd = clampedEnd;
#endif
    }

    public bool TryGetSyntheticZeroPageSlice(ulong guestPageStart, out int zeroOffset, out int zeroLength)
    {
        zeroOffset = 0;
        zeroLength = 0;
        if (!HasSyntheticZeroRange)
            return false;

        var pageEnd = checked(guestPageStart + LinuxConstants.PageSize);
        var overlapStart = SyntheticZeroStart > guestPageStart ? SyntheticZeroStart : guestPageStart;
        var overlapEnd = SyntheticZeroEnd < pageEnd ? SyntheticZeroEnd : pageEnd;
        if (overlapStart >= overlapEnd)
            return false;

        zeroOffset = checked((int)(overlapStart - guestPageStart));
        zeroLength = checked((int)(overlapEnd - overlapStart));
        return true;
    }

#if FIBER_NATIVE_KERNEL
    public VmArea Clone() => CopyRange(null, out _)!;

    // A null context requests an exact copy. Fork normalizes the child flags
    // and can omit a mapping or acquire zero backing without cloning its pages.
    internal VmArea? CopyRange(MemoryRuntimeContext? fork, out bool skipPages)
    {
        var child = new VmArea();
        var action = NativeRangeHandle.fk_area_copy(Range, child.Range, fork == null ? 0 : 1);
        skipPages = action != 1;
        if (action == 0) return null;
        if (action == 2)
            child.VmMapping = fork!.AcquireZeroMappingRef();
        else
        {
            VmMapping?.AddRef();
            child.VmMapping = VmMapping;
            child.VmAnonVma = VmAnonVma?.CloneForFork();
        }
        child.FileMapping = FileMapping?.AddRef();
        return child;
    }
#else
    public VmArea Clone()
    {
        VmMapping?.AddRef();
        // Private pages are shared page-for-page across fork and split lazily on the next write.
        var privateObj = VmAnonVma?.CloneForFork();
        var clonedFileMapping = FileMapping?.AddRef();

        return new VmArea
        {
            Start = Start,
            End = End,
            Perms = Perms,
            Flags = Flags,
            FileMapping = clonedFileMapping,
            Offset = Offset,
            VmPgoff = VmPgoff,
            DontFork = DontFork,
            IsDeviceStaging = IsDeviceStaging,
            WipeOnFork = WipeOnFork,
            LockOnFault = LockOnFault,
            GrowDownLimit = GrowDownLimit,
            GrowDownGuardGap = GrowDownGuardGap,
            Name = Name,
            AnonymousName = AnonymousName,
            VmMapping = VmMapping,
            VmAnonVma = privateObj,
            SyntheticZeroStart = SyntheticZeroStart,
            SyntheticZeroEnd = SyntheticZeroEnd
        };
    }
#endif
}

public sealed class VmaFileMapping
{
#if FIBER_NATIVE_KERNEL
    private readonly NativeMappingHold _hold = new();
#else
    private int _refCount = 1;
#endif

    public VmaFileMapping(LinuxFile file, Inode? logicalInode = null, MappingBackedInode? backingInode = null)
    {
        File = file;
        LogicalInode = logicalInode ?? file.OpenedInode;
        SharedWriteSealed = LogicalInode is TmpfsInode { HasFutureWriteSeal: true };
        BackingInode = backingInode ?? ResolveInitialBackingInode(file);
    }

    public LinuxFile File { get; }
    public Inode? LogicalInode { get; }
    public MappingBackedInode? BackingInode { get; private set; }
    // A future-write seal removes the ability to add PROT_WRITE to new MAP_SHARED mappings.
#if FIBER_NATIVE_KERNEL
    internal bool SharedWriteSealed { get => _hold.Sealed; set => _hold.Sealed = value; }
#else
    internal bool SharedWriteSealed { get; set; }
#endif

    public void SetBackingInode(MappingBackedInode? backingInode)
    {
        BackingInode = backingInode;
    }

    public VmaFileMapping AddRef()
    {
#if FIBER_NATIVE_KERNEL
        _hold.Retain();
#else
        Interlocked.Increment(ref _refCount);
#endif
        return this;
    }

    public void Release()
    {
#if FIBER_NATIVE_KERNEL
        var remaining = _hold.Release();
#else
        var remaining = Interlocked.Decrement(ref _refCount);
#endif
        if (remaining > 0) return;
        if (remaining == 0)
        {
#if !FIBER_NATIVE_KERNEL
            // Emit IN_CLOSE before releasing the last FileMmap inode reference; otherwise
            // the inode could be finalized (DELETE_SELF) ahead of the close event.
            File.CloseBarrier?.OnMappingReleased();
#endif
            File.Close();
            return;
        }

        VfsDebugTrace.FailInvariant($"VmaFileMapping refcount underflow file={File.Dentry.Name}");
    }

    private static MappingBackedInode? ResolveInitialBackingInode(LinuxFile file)
    {
        if (file.OpenedInode is OverlayInode overlayInode)
            return overlayInode.ResolveMmapSource(file) as MappingBackedInode ?? file.OpenedInode as MappingBackedInode;

        return file.OpenedInode as MappingBackedInode;
    }
}
