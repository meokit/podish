using System.Runtime.InteropServices;
using Fiberish.Memory;
using Fiberish.Native;

namespace Fiberish.VFS;

// The caller must stop all writers, including writable shared mappings, during capture.
// Inodes held only by open files or VMAs must be supplied explicitly.
public sealed class TmpfsCheckpoint
{
    public long SizeLimitBytes { get; set; }
    public ulong RootId { get; set; }
    public List<TmpfsCheckpointInode> Inodes { get; set; } = [];
    public List<TmpfsCheckpointEntry> Entries { get; set; } = [];

    public static TmpfsCheckpoint Capture(TmpfsSuperBlock sb, IEnumerable<TmpfsInode>? additionalInodes = null)
    {
        return CaptureCore(sb, additionalInodes, includeRoot: true);
    }

    internal static TmpfsCheckpoint CaptureMixed(TmpfsSuperBlock sb, Action<TmpfsInode, FsName, Inode> captureDevice) =>
        CaptureCore(sb, null, includeRoot: true, captureDevice: captureDevice);

    internal const long DefaultDetachedMaximumBytes = 64L * 1024 * 1024;

    // Bounds copied page data, xattr names and values, and the display name.
    internal static TmpfsCheckpointInode CaptureDetached(TmpfsInode inode, long maximumBytes = DefaultDetachedMaximumBytes)
    {
        if (inode.Type != InodeType.File || inode.LinkCount != 0)
            throw new NotSupportedException("Expected a detached tmpfs regular file.");
        if (maximumBytes < 0) throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        var record = CaptureCore((TmpfsSuperBlock)inode.SuperBlock, [inode], includeRoot: false, maximumBytes).Inodes.Single();
        ValidateDetached(record, maximumBytes);
        return record;
    }

    private static TmpfsCheckpoint CaptureCore(TmpfsSuperBlock sb, IEnumerable<TmpfsInode>? additionalInodes, bool includeRoot,
        long maximumBytes = long.MaxValue, Action<TmpfsInode, FsName, Inode>? captureDevice = null)
    {
        long remainingBytes = maximumBytes;
        void ReserveBytes(long count)
        {
            if (count < 0 || count > remainingBytes)
                throw new NotSupportedException("Tmpfs checkpoint exceeds its byte budget.");
            remainingBytes -= count;
        }
        var snapshot = new TmpfsCheckpoint { SizeLimitBytes = sb.SizeLimitBytes, RootId = sb.Root.Inode!.Ino };
        var seen = new Dictionary<ulong, TmpfsInode>();
        void CaptureInode(TmpfsInode inode)
        {
            if (!ReferenceEquals(inode.SuperBlock, sb)) throw new InvalidOperationException("Inode belongs to another superblock.");
            if (seen.TryGetValue(inode.Ino, out var existing))
            {
                if (!ReferenceEquals(existing, inode)) throw new InvalidOperationException("Duplicate tmpfs inode number.");
                return;
            }
            seen.Add(inode.Ino, inode);
            if (inode.Type is not (InodeType.File or InodeType.Directory or InodeType.Symlink) &&
                !(inode.Type == InodeType.CharDev && inode.Rdev == 0) &&
                !(inode.Type == InodeType.Socket && inode.Rdev == 0))
                throw new NotSupportedException($"Unsupported tmpfs inode type: {inode.Type}.");
            var item = new TmpfsCheckpointInode { Id = inode.Ino, Type = inode.Type, Mode = inode.Mode, Uid = inode.Uid, Gid = inode.Gid, Size = inode.Size, ATime = inode.ATime, MTime = inode.MTime, CTime = inode.CTime,
                IsMemfd = inode.IsMemfd, AllowSealing = inode.AllowSealing, SealFlags = inode.SealFlags, IsMemfdExecutable = inode.IsMemfdExecutable, IsMemfdNoExecSealed = inode.IsMemfdNoExecSealed, MemfdDisplayName = inode.MemfdDisplayName };
            if (inode.Size > long.MaxValue) throw new NotSupportedException("Tmpfs inode is too large.");
            ReserveBytes(checked((long)item.MemfdDisplayName.Length * sizeof(char)));
            if (inode.Type == InodeType.Symlink)
            {
                if (inode.Readlink(out byte[]? target) != 0 || target == null) throw new InvalidOperationException("Invalid symlink.");
                item.Symlink = target.ToArray();
            }
            var xlen = inode.ListXAttr(Span<byte>.Empty);
            if (xlen < 0) throw new InvalidOperationException("Cannot list tmpfs xattrs.");
            ReserveBytes(xlen);
            var names = new byte[xlen];
            if (inode.ListXAttr(names) != xlen) throw new InvalidOperationException("Cannot read tmpfs xattrs.");
            for (int start = 0; start < names.Length;)
            {
                int end = Array.IndexOf(names, (byte)0, start);
                if (end < 0) throw new InvalidOperationException("Invalid xattr list.");
                var name = names.AsSpan(start, end - start).ToArray();
                int len = inode.GetXAttr(name, Span<byte>.Empty);
                if (len < 0) throw new InvalidOperationException("Cannot size tmpfs xattr.");
                ReserveBytes(len);
                var value = new byte[len];
                if (inode.GetXAttr(name, value) != len) throw new InvalidOperationException("Cannot read tmpfs xattr.");
                item.Xattrs.Add(new TmpfsCheckpointXattr { Name = name, Value = value });
                start = end + 1;
            }
            if (inode.Type == InodeType.File && inode.Mapping is { } mapping)
            {
                var pages = mapping.SnapshotPageStates();
                // Reject the entire page set before allocating or copying any page bytes.
                foreach (var page in pages)
                {
                    long offset = (long)page.PageIndex * LinuxConstants.PageSize;
                    if (offset >= (long)inode.Size) continue;
                    if (page.Ptr == IntPtr.Zero) throw new InvalidOperationException("Nonresident tmpfs page cannot be captured.");
                    ReserveBytes(Math.Min(LinuxConstants.PageSize, (long)inode.Size - offset));
                }
                foreach (var page in pages)
                {
                    long offset = (long)page.PageIndex * LinuxConstants.PageSize;
                    if (offset >= (long)inode.Size) continue;
                    var data = new byte[(int)Math.Min(LinuxConstants.PageSize, (long)inode.Size - offset)];
                    Marshal.Copy(page.Ptr, data, 0, data.Length);
                    item.Pages.Add(new TmpfsCheckpointPage { Index = page.PageIndex, Data = data });
                }
            }
            snapshot.Inodes.Add(item);
            if (inode.Type != InodeType.Directory) return;
            foreach (var entry in inode.GetEntries())
            {
                if (entry.Name.IsDotOrDotDot) continue;
                var dentry = inode.Lookup(entry.Name.Bytes) ?? throw new InvalidOperationException("Missing tmpfs entry.");
                if (dentry.Inode is not TmpfsInode child)
                {
                    if (dentry.Inode == null || captureDevice == null) throw new NotSupportedException("Unsupported tmpfs entry.");
                    captureDevice(inode, entry.Name, dentry.Inode);
                    continue;
                }
                snapshot.Entries.Add(new TmpfsCheckpointEntry { ParentId = inode.Ino, InodeId = child.Ino, Name = entry.Name.Bytes.ToArray() });
                CaptureInode(child);
            }
        }
        if (includeRoot) CaptureInode((TmpfsInode)sb.Root.Inode!);
        if (additionalInodes != null) foreach (var inode in additionalInodes) CaptureInode(inode);
        // A linked inode missing an alias from the namespace cannot be faithfully restored.
        foreach (var inode in seen.Values)
        {
            var names = snapshot.Entries.Count(e => e.InodeId == inode.Ino);
            var expectedLinks = inode.Type == InodeType.Directory
                ? 2 + snapshot.Entries.Count(e => e.ParentId == inode.Ino && seen[e.InodeId].Type == InodeType.Directory)
                : names;
            if (inode.LinkCount != expectedLinks || (inode.Type == InodeType.Directory && inode.Ino != snapshot.RootId && names != 1))
                throw new NotSupportedException("Tmpfs namespace does not contain all inode links.");
        }
        return snapshot;
    }

    // The returned inode carries one KernelInternal reference. The caller must
    // release it after restored files and mappings acquire their own references.
    internal static TmpfsInode RestoreDetached(TmpfsSuperBlock sb, TmpfsCheckpointInode record,
        long maximumBytes = DefaultDetachedMaximumBytes)
    {
        ValidateDetached(record, maximumBytes);
        if (sb.SizeLimitBytes > 0 && ((long)record.Size > sb.SizeLimitBytes - sb.UsedDataBytes))
            throw new InvalidDataException("Detached tmpfs file exceeds destination capacity.");
        var inode = (TmpfsInode)sb.AllocInode();
        inode.Type = InodeType.File;
        inode.AcquireRef(InodeRefKind.KernelInternal, "TmpfsCheckpoint.restore");
        inode.SetInitialLinkCount(0, "TmpfsCheckpoint.restore");
        try { RestoreInodeData(inode, record); return inode; }
        catch { inode.ReleaseRef(InodeRefKind.KernelInternal, "TmpfsCheckpoint.restore"); throw; }
    }

    internal static void ValidateDetached(TmpfsCheckpointInode record, long maximumBytes = DefaultDetachedMaximumBytes)
    {
        if (maximumBytes < 0) throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        if (record == null || record.Type != InodeType.File || record.Size > long.MaxValue ||
            record.Mode < 0 || (record.Mode & ~0xfff) != 0 || record.Symlink != null ||
            record.Pages == null || record.Xattrs == null || string.IsNullOrEmpty(record.MemfdDisplayName) ||
            record.MemfdDisplayName.Length > LinuxConstants.NameMax || record.MemfdDisplayName.Contains('\0'))
            throw new InvalidDataException("Invalid detached tmpfs inode metadata.");
        TmpfsInode.ValidateMemfdCheckpoint(record);
        long remaining = maximumBytes;
        void Charge(long count)
        {
            if (count < 0 || count > remaining) throw new InvalidDataException("Detached tmpfs checkpoint exceeds its byte budget.");
            remaining -= count;
        }
        Charge((long)record.MemfdDisplayName.Length * sizeof(char));
        if (record.Pages.Count > maximumBytes / LinuxConstants.PageSize + 1 || record.Xattrs.Count > maximumBytes / 2)
            throw new InvalidDataException("Detached tmpfs checkpoint has too many records.");
        var pages = new HashSet<uint>();
        foreach (var page in record.Pages)
        {
            if (page?.Data == null) throw new InvalidDataException("Invalid tmpfs page.");
            long offset = (long)page.Index * LinuxConstants.PageSize;
            if (!pages.Add(page.Index) || offset >= (long)record.Size ||
                page.Data.Length != Math.Min(LinuxConstants.PageSize, (long)record.Size - offset))
                throw new InvalidDataException("Invalid tmpfs page.");
            Charge(page.Data.Length);
        }
        var names = new FsNameSet();
        foreach (var xattr in record.Xattrs)
        {
            if (xattr?.Name == null || xattr.Value == null || xattr.Name.Length == 0 ||
                xattr.Name.AsSpan().IndexOf((byte)0) >= 0 || !names.Add(FsName.FromBytes(xattr.Name)))
                throw new InvalidDataException("Invalid tmpfs xattr.");
            Charge((long)xattr.Name.Length + 1 + xattr.Value.Length);
        }
    }

    internal static void RestoreInodeData(TmpfsInode inode, TmpfsCheckpointInode record)
    {
        if (record.Size > long.MaxValue) throw new InvalidDataException("Invalid tmpfs size.");
        if (record.Type == InodeType.File)
        {
            if (inode.Truncate((long)record.Size) != 0) throw new InvalidDataException("Cannot restore tmpfs size.");
            var seenPages = new HashSet<uint>();
            foreach (var page in record.Pages)
            {
                long offset = (long)page.Index * LinuxConstants.PageSize;
                if (!seenPages.Add(page.Index) || offset >= (long)record.Size || page.Data.Length != Math.Min(LinuxConstants.PageSize, (long)record.Size - offset)) throw new InvalidDataException("Invalid tmpfs page.");
                if (inode.BackendWrite(null, page.Data, offset) != page.Data.Length) throw new InvalidDataException("Cannot restore tmpfs page.");
            }
        }
        else if (record.Pages.Count != 0 || (record.Type == InodeType.Symlink && (record.Symlink == null || record.Size != (ulong)record.Symlink.Length))) throw new InvalidDataException("Invalid tmpfs inode payload.");
        foreach (var xattr in record.Xattrs)
            if (inode.SetXAttr(xattr.Name, xattr.Value, 1) != 0) throw new InvalidDataException("Invalid tmpfs xattr.");
        inode.Mode = record.Mode; inode.Uid = record.Uid; inode.Gid = record.Gid;
        inode.ATime = record.ATime; inode.MTime = record.MTime; inode.CTime = record.CTime;
        inode.RestoreMemfdCheckpoint(record);
    }


    // Dispose the result only after restored open files and VMAs have taken their own references.
    public TmpfsCheckpointRestore Restore(FileSystemType type, DeviceNumberManager devices, MemoryRuntimeContext? memory = null)
    {
        if (SizeLimitBytes < 0) throw new InvalidDataException("Invalid tmpfs size limit.");
        var records = Inodes.ToDictionary(i => i.Id);
        if (!records.TryGetValue(RootId, out var root) || root.Type != InodeType.Directory) throw new InvalidDataException("Invalid tmpfs root.");
        var sb = new TmpfsSuperBlock(type, devices, SizeLimitBytes, memory);
        var rootInode = (TmpfsInode)sb.AllocInode();
        rootInode.Type = InodeType.Directory;
        rootInode.SetInitialLinkCount(2, "TmpfsCheckpoint.restore.root");
        sb.Root = new Dentry(FsName.Empty, rootInode, null, sb);
        sb.Root.Parent = sb.Root;
        var restored = new TmpfsCheckpointRestore(sb);
        restored.Inodes.Add(RootId, rootInode);
        var dentries = new Dictionary<ulong, Dentry> { [RootId] = sb.Root };
        var pending = Entries.ToList();
        try
        {
            while (pending.Count != 0)
            {
                int before = pending.Count;
                for (int i = pending.Count - 1; i >= 0; i--)
                {
                    var entry = pending[i];
                    if (!dentries.TryGetValue(entry.ParentId, out var parent)) continue;
                    if (!records.TryGetValue(entry.InodeId, out var record) || parent.Inode?.Type != InodeType.Directory || entry.Name.Length == 0 || entry.Name.AsSpan().IndexOf((byte)0) >= 0 || entry.Name.AsSpan().IndexOf((byte)'/') >= 0 || FsName.FromBytes(entry.Name).IsDotOrDotDot)
                        throw new InvalidDataException("Invalid tmpfs entry.");
                    var dentry = new Dentry(FsName.FromBytes(entry.Name), null, parent, sb);
                    int rc;
                    if (restored.Inodes.TryGetValue(entry.InodeId, out var existing))
                    {
                        if (existing.Type == InodeType.Directory) throw new InvalidDataException("Directory alias or cycle.");
                        rc = parent.Inode.Link(dentry, existing);
                    }
                    else
                    {
                        rc = record.Type switch {
                            InodeType.File => parent.Inode.Create(dentry, record.Mode, record.Uid, record.Gid),
                            InodeType.Directory => parent.Inode.Mkdir(dentry, record.Mode, record.Uid, record.Gid),
                            InodeType.Symlink when record.Symlink != null => parent.Inode.Symlink(dentry, record.Symlink, record.Uid, record.Gid),
                            InodeType.CharDev or InodeType.Socket when record.Size == 0 && record.Symlink == null => parent.Inode.Mknod(dentry, record.Mode, record.Uid, record.Gid, record.Type, 0),
                            _ => throw new InvalidDataException("Unsupported tmpfs inode type.") };
                        if (rc == 0) { restored.Inodes.Add(entry.InodeId, (TmpfsInode)dentry.Inode!); dentries.Add(entry.InodeId, dentry); }
                    }
                    if (rc != 0) throw new InvalidDataException($"Cannot restore tmpfs entry: {rc}.");
                    pending.RemoveAt(i);
                }
                if (before == pending.Count) throw new InvalidDataException("Unreachable tmpfs entry.");
            }
            foreach (var record in Inodes)
            {
                if (!restored.Inodes.TryGetValue(record.Id, out var inode))
                {
                    if (record.Type != InodeType.File) throw new InvalidDataException("Detached tmpfs inode is not a regular file.");
                    inode = (TmpfsInode)sb.AllocInode();
                    inode.Type = InodeType.File;
                    inode.AcquireRef(InodeRefKind.KernelInternal, "TmpfsCheckpoint.restore");
                    inode.SetInitialLinkCount(0, "TmpfsCheckpoint.restore");
                    restored.Detached.Add(inode);
                    restored.Inodes.Add(record.Id, inode);
                }
                RestoreInodeData(inode, record);
            }
            return restored;
        }
        catch { restored.Dispose(); throw; }
    }
}

public sealed class TmpfsCheckpointRestore : IDisposable
{
    internal TmpfsCheckpointRestore(TmpfsSuperBlock superBlock) => SuperBlock = superBlock;
    public TmpfsSuperBlock SuperBlock { get; }
    public Dictionary<ulong, TmpfsInode> Inodes { get; } = [];
    internal List<TmpfsInode> Detached { get; } = [];
    public void Dispose() { foreach (var inode in Detached) inode.ReleaseRef(InodeRefKind.KernelInternal, "TmpfsCheckpoint.restore"); Detached.Clear(); }
}
public sealed class TmpfsCheckpointInode
{
    public ulong Id { get; set; } public InodeType Type { get; set; } public int Mode { get; set; } public int Uid { get; set; } public int Gid { get; set; } public ulong Size { get; set; }
    public DateTime ATime { get; set; } public DateTime MTime { get; set; } public DateTime CTime { get; set; }
    public bool IsMemfd { get; set; } public bool AllowSealing { get; set; } public uint SealFlags { get; set; } public bool IsMemfdExecutable { get; set; } public bool IsMemfdNoExecSealed { get; set; } public string MemfdDisplayName { get; set; } = "anon";
    public byte[]? Symlink { get; set; } public List<TmpfsCheckpointPage> Pages { get; set; } = []; public List<TmpfsCheckpointXattr> Xattrs { get; set; } = [];
}
public sealed class TmpfsCheckpointEntry { public ulong ParentId { get; set; } public ulong InodeId { get; set; } public byte[] Name { get; set; } = []; }
public sealed class TmpfsCheckpointPage { public uint Index { get; set; } public byte[] Data { get; set; } = []; }
public sealed class TmpfsCheckpointXattr { public byte[] Name { get; set; } = []; public byte[] Value { get; set; } = []; }
