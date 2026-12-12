using Fiberish.Native;

namespace Fiberish.VFS;

/// <summary>Metadata for one DMA-heap inode. The backing description ID is
/// shared with guest VMAs and other references in the surrounding file graph.</summary>
public sealed class DmaHeapBufferCheckpoint
{
    public int BackingFileId { get; set; } = -1;
    public ulong Size { get; set; }
    public int Mode { get; set; }
    public int Uid { get; set; }
    public int Gid { get; set; }
    public DateTime ATime { get; set; }
    public DateTime MTime { get; set; }
    public DateTime CTime { get; set; }
}

public static class DmaHeapCheckpoint
{
    public static bool IsBuffer(Inode? inode) => inode is DmaHeapDeviceInode.DmaHeapBufferInode;

    /// <summary>Obtains the existing shared tmpfs backing description; the
    /// caller must not close it without acquiring its own reference.</summary>
    public static bool TryGetBacking(Inode? inode, out LinuxFile? backing)
    {
        backing = (inode as DmaHeapDeviceInode.DmaHeapBufferInode)?.CheckpointBacking;
        return backing != null;
    }

    /// <summary>Caller must quiesce guest and host writers, establish that no
    /// external consumer retains a live import, and capture the backing once
    /// in the same graph used by every shared VMA. Unknown host ownership must
    /// be passed as false and is rejected, never silently reconstructed.</summary>
    public static DmaHeapBufferCheckpoint Capture(Inode inode, Func<LinuxFile, int> captureBacking,
        bool externalConsumersAbsent)
    {
        ArgumentNullException.ThrowIfNull(captureBacking);
        if (!externalConsumersAbsent) throw new NotSupportedException("DMA buffer has an unverified external consumer.");
        if (inode is not DmaHeapDeviceInode.DmaHeapBufferInode buffer ||
            !IsValidBacking(buffer.CheckpointBacking, buffer.Size) || buffer.Mode < 0 || (buffer.Mode & ~0xfff) != 0 ||
            buffer.HasSnapshotUnsupportedLocks())
            throw new NotSupportedException("DMA buffer backing or metadata is unsupported.");
        int backingId = captureBacking(buffer.CheckpointBacking);
        if (backingId < 0) throw new InvalidOperationException("Invalid DMA backing graph ID.");
        return new DmaHeapBufferCheckpoint { BackingFileId = backingId, Size = buffer.Size, Mode = buffer.Mode,
            Uid = buffer.Uid, Gid = buffer.Gid, ATime = buffer.ATime, MTime = buffer.MTime, CTime = buffer.CTime };
    }

    /// <summary>Reconstruct an unexposed DMA inode from the already-restored
    /// backing description. Open descriptions acquire the backing on Open.</summary>
    public static Inode Restore(DmaHeapBufferCheckpoint record, Func<int, LinuxFile> resolveBacking)
    {
        ArgumentNullException.ThrowIfNull(resolveBacking);
        if (record == null || record.BackingFileId < 0 || record.Mode < 0 || (record.Mode & ~0xfff) != 0)
            throw new InvalidDataException("Invalid DMA buffer checkpoint.");
        var backing = resolveBacking(record.BackingFileId);
        if (!IsValidBacking(backing, record.Size)) throw new InvalidDataException("Invalid DMA buffer backing.");
        return new DmaHeapDeviceInode.DmaHeapBufferInode(backing) {
            Mode = record.Mode, Uid = record.Uid, Gid = record.Gid,
            ATime = record.ATime, MTime = record.MTime, CTime = record.CTime
        };
    }

    private static bool IsValidBacking(LinuxFile? file, ulong size) =>
        size > 0 && size <= long.MaxValue && (size & LinuxConstants.PageOffsetMask) == 0 && file != null &&
        !file.IsPathOnly && file.OpenedInode is TmpfsInode { Type: InodeType.File, IsMemfd: false, LinkCount: 0 } inode &&
        inode.Size == size && inode.SuperBlock is TmpfsSuperBlock && !inode.HasSnapshotUnsupportedLocks();
}
