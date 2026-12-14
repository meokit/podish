using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;

namespace Fiberish.VFS;

public class Tmpfs : FileSystem
{
    public Tmpfs(DeviceNumberManager? devManager = null, MemoryRuntimeContext? memoryContext = null)
        : base(devManager, memoryContext)
    {
        Name = "tmpfs";
    }

    public override SuperBlock ReadSuper(FileSystemType fsType, int flags, string devName, object? data)
    {
        var sizeLimitBytes = ParseSizeLimitBytes(data);
        var sb = new TmpfsSuperBlock(fsType, DevManager, sizeLimitBytes, MemoryContext);
        var rootInode = sb.AllocInode();
        rootInode.Type = InodeType.Directory;
        rootInode.Mode = 0x1FF;
        rootInode.SetInitialLinkCount(2, "Tmpfs.ReadSuper.root");

        sb.Root = new Dentry(FsName.Empty, rootInode, null, sb);
        sb.Root.Parent = sb.Root;

        return sb;
    }

    private static long ParseSizeLimitBytes(object? data)
    {
        if (data is not string options || string.IsNullOrWhiteSpace(options))
            return 0;

        var limit = 0L;
        var tokens = options.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var token in tokens)
        {
            if (!token.StartsWith("size=", StringComparison.OrdinalIgnoreCase))
                continue;

            var value = token[5..].Trim();
            limit = ParseSizeValue(value);
        }

        return limit;
    }

    private static long ParseSizeValue(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            throw new FormatException("tmpfs size= option is empty");

        var s = raw.Trim().ToLowerInvariant();
        long multiplier = 1;

        char? unit = null;
        if (s.EndsWith("ib", StringComparison.Ordinal) && s.Length > 2)
        {
            unit = s[^3];
            s = s[..^2];
        }
        else if (s.EndsWith('b') && s.Length > 1 && char.IsLetter(s[^2]))
        {
            unit = s[^2];
            s = s[..^1];
        }
        else if (char.IsLetter(s[^1]))
        {
            unit = s[^1];
            s = s[..^1];
        }

        if (unit.HasValue)
        {
            multiplier = unit.Value switch
            {
                'k' => 1024L,
                'm' => 1024L * 1024L,
                'g' => 1024L * 1024L * 1024L,
                't' => 1024L * 1024L * 1024L * 1024L,
                _ => throw new FormatException($"Unsupported tmpfs size suffix: {unit.Value}")
            };

            if (s.EndsWith("i", StringComparison.Ordinal))
                s = s[..^1];
        }

        if (!long.TryParse(s, out var value) || value < 0)
            throw new FormatException($"Invalid tmpfs size value: {raw}");

        return checked(value * multiplier);
    }
}

public class TmpfsSuperBlock : IndexedMemorySuperBlock
{
    public TmpfsSuperBlock(FileSystemType type, DeviceNumberManager devManager, long sizeLimitBytes = 0,
        MemoryRuntimeContext? memoryContext = null) : base(type, devManager, memoryContext ?? new MemoryRuntimeContext(), sizeLimitBytes)
    {
        SizeLimitBytes = sizeLimitBytes;
    }

    public long SizeLimitBytes { get; }

    public long UsedDataBytes => NativeShmem.Used(DataBudget);

    public override FileSystemCapacity GetCapacity()
    {
        var memoryQuota = MemoryContext.MemoryQuotaBytes;
        // The mount's actual size= limit and the runtime's actual shared
        // memory quota both constrain tmpfs writes. Neither is removed.
        var total = SizeLimitBytes > 0 ? SizeLimitBytes : memoryQuota;
        if (memoryQuota > 0) total = Math.Min(total, memoryQuota);
        if (total <= 0) return default;

        var free = SizeLimitBytes > 0 ? Math.Max(0, SizeLimitBytes - UsedDataBytes) : total;
        if (memoryQuota > 0)
            free = Math.Min(free, Math.Max(0, memoryQuota - MemoryContext.GetTotalTrackedBytes()));
        return FileSystemCapacity.FromBytes((ulong)total, (ulong)free, (ulong)free);
    }

    public bool TryReserveDataBytes(long bytes) => bytes <= 0 || NativeShmem.Adjust(DataBudget, bytes) == 0;

    public void ReleaseDataBytes(long bytes)
    {
        if (bytes > 0) NativeShmem.Adjust(DataBudget, -bytes);
    }

    protected override IndexedMemoryInode CreateIndexedInode(ulong ino)
    {
        return new TmpfsInode(ino, this);
    }
}

public class TmpfsInode : IndexedMemoryInode
{
    private const uint F_SEAL_SEAL = 0x0001;
    private const uint F_SEAL_GROW = 0x0004;
    private const uint F_SEAL_WRITE = 0x0008;
    private const uint F_SEAL_FUTURE_WRITE = 0x0010;

    public TmpfsInode(ulong ino, SuperBlock sb) : base(ino, (IndexedMemorySuperBlock)sb)
    {
    }

    protected override bool PinNamespaceDentries => true;

    public bool IsMemfd => (NativeShmem.Attributes(Storage) & 1) != 0;
    internal bool IsDmaHeapBacking { get; set; }
    public bool AllowSealing => (NativeShmem.Attributes(Storage) & 2) != 0;
    public uint SealFlags => GetSeals() switch { < 0 => F_SEAL_SEAL, var seals => (uint)seals };
    public bool IsMemfdExecutable => (NativeShmem.Attributes(Storage) & 4) != 0;
    public bool IsMemfdNoExecSealed => (NativeShmem.Attributes(Storage) & 8) != 0;
    public string MemfdDisplayName { get; private set; } = "anon";

    private TmpfsSuperBlock TmpfsSb => (TmpfsSuperBlock)SuperBlock;

    public void InitializeMemfd(string displayName, bool allowSealing, bool executable = false, bool noExecSeal = false)
    {
        ConfigureMemfd(displayName, allowSealing, allowSealing ? 0u : F_SEAL_SEAL, executable, noExecSeal);
    }

    private void ConfigureMemfd(string displayName, bool allowSealing, uint seals, bool executable, bool noExecSeal)
    {
        if (NativeShmem.InitMemfd(Storage, allowSealing ? 1 : 0, seals, executable ? 1 : 0, noExecSeal ? 1 : 0) != 0)
            throw new InvalidDataException("Invalid or duplicate memfd initialization.");
        MemfdDisplayName = string.IsNullOrEmpty(displayName) ? "anon" : displayName;
    }

    internal static void ValidateMemfdCheckpoint(TmpfsCheckpointInode record)
    {
        if ((record.IsMemfd && record.Type != InodeType.File) ||
            NativeShmem.Validate(record.IsMemfd ? 1 : 0, record.AllowSealing ? 1 : 0, record.SealFlags,
                record.IsMemfdExecutable ? 1 : 0, record.IsMemfdNoExecSealed ? 1 : 0) != 0)
            throw new InvalidDataException("Invalid memfd state.");
    }

    internal void RestoreMemfdCheckpoint(TmpfsCheckpointInode record)
    {
        ValidateMemfdCheckpoint(record);
        if (!record.IsMemfd) return;
        ConfigureMemfd(record.MemfdDisplayName, record.AllowSealing, record.SealFlags,
            record.IsMemfdExecutable, record.IsMemfdNoExecSealed);
    }

    public int AddSeals(uint seals)
    {
        lock (Lock)
        {
            var busy = (seals & F_SEAL_WRITE) != 0 && HasWritableSharedMapping();
            return NativeShmem.AddSeals(Storage, seals, busy ? 1 : 0);
        }
    }

    private bool HasWritableSharedMapping()
    {
        foreach (var mm in SnapshotMappedAddressSpaces())
            foreach (var vma in mm.VMAs)
                if (ReferenceEquals(vma.LogicalInode, this) && (vma.Flags & MapFlags.Shared) != 0 &&
                    vma.File != null && (vma.File.Flags & FileFlags.O_RDWR) != 0 &&
                    vma.FileMapping is { SharedWriteSealed: false })
                    return true;
        return false;
    }

    public int GetSeals() => NativeShmem.Seals(Storage);

    internal bool HasWriteSeal => (SealFlags & F_SEAL_WRITE) != 0;
    internal bool HasFutureWriteSeal => (SealFlags & F_SEAL_FUTURE_WRITE) != 0;
    internal bool BlocksNewWrites => (SealFlags & (F_SEAL_WRITE | F_SEAL_FUTURE_WRITE)) != 0;
    internal bool HasGrowSeal => (SealFlags & F_SEAL_GROW) != 0;
    internal bool HasSizeLimit => TmpfsSb.SizeLimitBytes > 0;

    // A size-limited tmpfs must take the write path that reserves actual
    // file growth. Keep the direct mapped path for unbounded tmpfs.
    protected override bool UseHostMappedWriteV => !HasSizeLimit;

    protected override int PrepareHostMappedWrite(LinuxFile? linuxFile, long bufferLength, long offset) =>
        NativeShmem.CheckWrite(Storage, offset, bufferLength);

    protected override void OnFinalizeDelete()
    {
        lock (Lock) NativeShmem.UnlinkFinal(Storage);
        base.OnFinalizeDelete();
    }
}
