using System.Security.Cryptography;
using Fiberish.Memory;
using Fiberish.Native;

namespace Fiberish.VFS;

/// <summary>Runtime-local launch baseline; capture before the guest mutates the tree.</summary>
public sealed class BootstrapTmpfsBaseline
{
    internal TmpfsSuperBlock SuperBlock { get; init; } = null!;
    internal Dictionary<string, BootstrapTmpfsDelta.Node> Nodes { get; init; } = null!;
    internal byte[] Digest { get; init; } = null!;
}

public sealed class BootstrapTmpfsBaselineInode
{
    public ulong Id { get; set; }
    public List<byte[]> Path { get; set; } = [];
}

public sealed class BootstrapTmpfsMetadataChange
{
    public List<byte[]> Path { get; set; } = [];
    public int Mode { get; set; }
    public int Uid { get; set; }
    public int Gid { get; set; }
    public DateTime ATime { get; set; }
    public DateTime MTime { get; set; }
    public DateTime CTime { get; set; }
}

public sealed class BootstrapTmpfsDeltaSnapshot
{
    public byte[] BaselineDigest { get; set; } = [];
    public TmpfsCheckpoint Tree { get; set; } = new();
    public List<BootstrapTmpfsBaselineInode> BaselineInodes { get; set; } = [];
    public List<BootstrapTmpfsMetadataChange> MetadataChanges { get; set; } = [];
}

/// <summary>Owns an applied delta until committed. Dispose rolls back new
/// entries; detach dependent mounts and close staged files before rollback.</summary>
public sealed class BootstrapTmpfsDeltaRestore : IDisposable
{
    private readonly List<(TmpfsInode Parent, byte[] Name, bool Directory)> _installed;
    private readonly Dictionary<Inode, (int Mode, int Uid, int Gid, DateTime ATime, DateTime MTime, DateTime CTime)> _metadata;
    private bool _finished;
    internal BootstrapTmpfsDeltaRestore(Dictionary<ulong, TmpfsInode> inodes,
        List<(TmpfsInode Parent, byte[] Name, bool Directory)> installed,
        Dictionary<Inode, (int Mode, int Uid, int Gid, DateTime ATime, DateTime MTime, DateTime CTime)> metadata)
    { Inodes = inodes; _installed = installed; _metadata = metadata; }
    public IReadOnlyDictionary<ulong, TmpfsInode> Inodes { get; }
    public void Commit() { _finished = true; }
    public void Dispose()
    {
        if (_finished) return;
        _finished = true;
        for (int i = _installed.Count - 1; i >= 0; i--)
        {
            var item = _installed[i];
            int rc = item.Directory ? item.Parent.Rmdir(item.Name) : item.Parent.Unlink(item.Name);
            if (rc != 0) throw new InvalidOperationException("Cannot roll back bootstrap tmpfs additions.");
        }
        foreach (var (inode, old) in _metadata) { inode.Mode = old.Mode; inode.Uid = old.Uid; inode.Gid = old.Gid;
            inode.ATime = old.ATime; inode.MTime = old.MTime; inode.CTime = old.CTime; }
    }
}

/// <summary>Delta for additions to a bootstrap tmpfs. Existing device inodes,
/// mountpoints and other baseline objects remain attached and untouched.</summary>
public static class BootstrapTmpfsDelta
{
    internal sealed record Node(List<byte[]> Path, Dentry Dentry, Inode Inode, ulong Ino,
        byte[] Signature, byte[] StructuralSignature, byte[] ContentSignature,
        int Mode, int Uid, int Gid, DateTime ATime, DateTime MTime, DateTime CTime);

    public static BootstrapTmpfsBaseline CaptureBaseline(TmpfsSuperBlock sb)
    {
        ArgumentNullException.ThrowIfNull(sb);
        var nodes = Enumerate(sb);
        return new BootstrapTmpfsBaseline { SuperBlock = sb, Nodes = nodes, Digest = Digest(nodes) };
    }

    /// <summary>Guest producers and shared mappings must remain quiescent.</summary>
    public static BootstrapTmpfsDeltaSnapshot Capture(BootstrapTmpfsBaseline baseline)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ValidateBaselineObjects(baseline);
        var tree = TmpfsCheckpoint.CaptureMixed(baseline.SuperBlock, (parent, name, inode) =>
        {
            bool knownEntry = baseline.Nodes.Values.Any(node => node.Path.Count != 0 && ReferenceEquals(node.Inode, inode) &&
                node.Path[^1].AsSpan().SequenceEqual(name.Bytes) &&
                ReferenceEquals(baseline.Nodes[PathKey(node.Path.Take(node.Path.Count - 1).ToList())].Inode, parent));
            if (!knownEntry) throw new NotSupportedException("New virtual devices or aliases in bootstrap tmpfs are unsupported.");
        });
        var baselinePure = baseline.Nodes.Values.Where(n => n.Inode is TmpfsInode).ToArray();
        var mappings = baselinePure.GroupBy(n => n.Inode, ReferenceEqualityComparer.Instance).Select(g =>
            new BootstrapTmpfsBaselineInode { Id = g.First().Inode.Ino, Path = ClonePath(g.First().Path) }).ToList();
        var baselineIds = mappings.Select(m => m.Id).ToHashSet();
        var originalEntries = BaselinePureEntryKeys(baseline.Nodes, baselineIds);
        foreach (var entry in tree.Entries)
        {
            if (!baselineIds.Contains(entry.InodeId)) continue;
            if (!originalEntries.Remove(EntryKey(entry.ParentId, entry.InodeId, entry.Name)))
                throw new NotSupportedException("New alias to a bootstrap tmpfs inode is unsupported.");
        }
        if (originalEntries.Count != 0) throw new NotSupportedException("Bootstrap tmpfs entry was removed.");
        var metadata = baseline.Nodes.Values.GroupBy(n => n.Inode, ReferenceEqualityComparer.Instance).Select(g => g.First())
            .Where(n => n.Mode != n.Inode.Mode || n.Uid != n.Inode.Uid || n.Gid != n.Inode.Gid ||
                (n.Inode.Type != InodeType.Directory &&
                    (n.ATime != n.Inode.ATime || n.MTime != n.Inode.MTime || n.CTime != n.Inode.CTime)))
            .Select(n => new BootstrapTmpfsMetadataChange { Path = ClonePath(n.Path), Mode = n.Inode.Mode,
                Uid = n.Inode.Uid, Gid = n.Inode.Gid, ATime = n.Inode.ATime, MTime = n.Inode.MTime, CTime = n.Inode.CTime }).ToList();
        return new BootstrapTmpfsDeltaSnapshot { BaselineDigest = baseline.Digest.ToArray(), Tree = tree,
            BaselineInodes = mappings, MetadataChanges = metadata };
    }

    /// <summary>Prevalidates in a detached tmpfs, then installs only new entries.
    /// On failure removes newly created entries and restores baseline directory times.</summary>
    public static BootstrapTmpfsDeltaRestore Restore(BootstrapTmpfsBaseline baseline,
        BootstrapTmpfsDeltaSnapshot snapshot, FileSystemType type, DeviceNumberManager devices, MemoryRuntimeContext memory)
    {
        ArgumentNullException.ThrowIfNull(baseline); ArgumentNullException.ThrowIfNull(snapshot);
        ValidateBaselineObjects(baseline, requirePristine: true);
        if (snapshot.BaselineDigest?.Length != 32 || !CryptographicOperations.FixedTimeEquals(snapshot.BaselineDigest, baseline.Digest) ||
            snapshot.Tree == null || snapshot.MetadataChanges == null || snapshot.MetadataChanges.Count > baseline.Nodes.Count ||
            snapshot.BaselineInodes == null || snapshot.BaselineInodes.Any(x => x == null) ||
            snapshot.BaselineInodes.Select(x => x.Id).Distinct().Count() != snapshot.BaselineInodes.Count)
            throw new InvalidDataException("Invalid bootstrap tmpfs baseline.");
        var staging = snapshot.Tree.Restore(type, devices, memory);
        try
        {
            var mapped = new Dictionary<ulong, TmpfsInode>();
            var used = new HashSet<Inode>(ReferenceEqualityComparer.Instance);
            foreach (var record in snapshot.BaselineInodes)
            {
                if (!ValidPath(record.Path) || !baseline.Nodes.TryGetValue(PathKey(record.Path), out var existing) ||
                    existing.Inode is not TmpfsInode inode || !used.Add(inode) ||
                    !staging.Inodes.TryGetValue(record.Id, out var stagedInode) ||
                    !Signature(inode, includeOwnership: false).AsSpan().SequenceEqual(Signature(stagedInode, includeOwnership: false)))
                    throw new InvalidDataException("Bootstrap tmpfs inode identity differs.");
                mapped.Add(record.Id, inode);
            }
            var expected = baseline.Nodes.Values.Select(n => n.Inode).OfType<TmpfsInode>().Distinct(ReferenceEqualityComparer.Instance).Count();
            if (mapped.Count != expected || !mapped.TryGetValue(snapshot.Tree.RootId, out var root) || !ReferenceEquals(root, baseline.SuperBlock.Root.Inode))
                throw new InvalidDataException("Incomplete bootstrap tmpfs baseline mapping.");
            var expectedEntries = BaselinePureEntryKeys(baseline.Nodes, mapped.Keys.ToHashSet(), mapped);
            foreach (var entry in snapshot.Tree.Entries)
            {
                if (!mapped.ContainsKey(entry.InodeId)) continue;
                if (!expectedEntries.Remove(EntryKey(entry.ParentId, entry.InodeId, entry.Name)))
                    throw new InvalidDataException("Unexpected bootstrap inode alias.");
            }
            if (expectedEntries.Count != 0) throw new InvalidDataException("Missing bootstrap inode entry.");
            var changes = new Dictionary<Inode, BootstrapTmpfsMetadataChange>(ReferenceEqualityComparer.Instance);
            foreach (var change in snapshot.MetadataChanges)
            {
                if (change == null || !ValidPath(change.Path) || change.Mode < 0 || (change.Mode & ~0xfff) != 0 ||
                    change.Uid < 0 || change.Gid < 0 || !baseline.Nodes.TryGetValue(PathKey(change.Path), out var original) ||
                    !changes.TryAdd(original.Inode, change))
                    throw new InvalidDataException("Invalid bootstrap tmpfs metadata change.");
            }
            foreach (var (id, inode) in mapped)
            {
                var stagedInode = staging.Inodes[id];
                bool ownershipChanged = inode.Mode != stagedInode.Mode || inode.Uid != stagedInode.Uid || inode.Gid != stagedInode.Gid;
                bool hasChange = changes.TryGetValue(inode, out var change);
                if ((ownershipChanged && !hasChange) ||
                    (hasChange && (change!.Mode != stagedInode.Mode || change.Uid != stagedInode.Uid || change.Gid != stagedInode.Gid ||
                        change.ATime != stagedInode.ATime || change.MTime != stagedInode.MTime || change.CTime != stagedInode.CTime)))
                    throw new InvalidDataException("Bootstrap tmpfs metadata does not match staged inode.");
            }
            var records = snapshot.Tree.Inodes.ToDictionary(r => r.Id);
            var pending = snapshot.Tree.Entries.Where(e => !mapped.ContainsKey(e.InodeId)).ToList();
            var installed = new List<(TmpfsInode Parent, byte[] Name, bool Directory)>();
            var prior = new Dictionary<Inode, (int Mode, int Uid, int Gid, DateTime ATime, DateTime MTime, DateTime CTime)>(ReferenceEqualityComparer.Instance);
            foreach (var inode in mapped.Values.Cast<Inode>().Concat(changes.Keys))
                prior.TryAdd(inode, (inode.Mode, inode.Uid, inode.Gid, inode.ATime, inode.MTime, inode.CTime));
            try
            {
                while (pending.Count != 0)
                {
                    int before = pending.Count;
                    for (int i = pending.Count - 1; i >= 0; i--)
                    {
                        var e = pending[i];
                        if (!mapped.TryGetValue(e.ParentId, out var parent)) continue;
                        if (parent.Type != InodeType.Directory || parent.Dentries.Count != 1 || parent.Lookup(e.Name) != null ||
                            !records.TryGetValue(e.InodeId, out var item)) throw new InvalidDataException("Invalid added tmpfs entry.");
                        var dentry = new Dentry(FsName.FromBytes(e.Name), null, parent.Dentries[0], baseline.SuperBlock);
                        int rc;
                        if (mapped.TryGetValue(e.InodeId, out var existing))
                        {
                            if (existing.Type == InodeType.Directory) throw new InvalidDataException("Directory alias in delta.");
                            rc = parent.Link(dentry, existing);
                        }
                        else
                        {
                            rc = item.Type switch {
                                InodeType.File => parent.Create(dentry, item.Mode, item.Uid, item.Gid),
                                InodeType.Directory => parent.Mkdir(dentry, item.Mode, item.Uid, item.Gid),
                                InodeType.Symlink when item.Symlink != null => parent.Symlink(dentry, item.Symlink, item.Uid, item.Gid),
                                InodeType.Socket or InodeType.CharDev => parent.Mknod(dentry, item.Mode, item.Uid, item.Gid, item.Type, 0),
                                _ => throw new InvalidDataException("Unsupported added tmpfs inode.") };
                            if (rc == 0) mapped.Add(e.InodeId, (TmpfsInode)dentry.Inode!);
                        }
                        if (rc != 0) throw new InvalidDataException("Cannot install bootstrap tmpfs entry.");
                        installed.Add((parent, e.Name.ToArray(), item.Type == InodeType.Directory)); pending.RemoveAt(i);
                    }
                    if (pending.Count == before) throw new InvalidDataException("Unreachable bootstrap tmpfs entry.");
                }
                foreach (var record in snapshot.Tree.Inodes)
                {
                    if (!mapped.TryGetValue(record.Id, out var inode)) throw new InvalidDataException("Unreachable tmpfs inode.");
                    if (!used.Contains(inode)) TmpfsCheckpoint.RestoreInodeData(inode, record);
                    else { inode.ATime = record.ATime; inode.MTime = record.MTime; inode.CTime = record.CTime; }
                }
                foreach (var (inode, change) in changes)
                {
                    inode.Mode = change.Mode; inode.Uid = change.Uid; inode.Gid = change.Gid;
                    inode.ATime = change.ATime; inode.MTime = change.MTime; inode.CTime = change.CTime;
                }
                return new BootstrapTmpfsDeltaRestore(mapped, installed, prior);
            }
            catch
            {
                for (int i = installed.Count - 1; i >= 0; i--)
                {
                    var item = installed[i];
                    int rc = item.Directory ? item.Parent.Rmdir(item.Name) : item.Parent.Unlink(item.Name);
                    if (rc != 0) throw new InvalidOperationException("Cannot roll back bootstrap tmpfs additions.");
                }
                foreach (var (inode, old) in prior) { inode.Mode = old.Mode; inode.Uid = old.Uid; inode.Gid = old.Gid;
                    inode.ATime = old.ATime; inode.MTime = old.MTime; inode.CTime = old.CTime; }
                throw;
            }
        }
        finally { staging.SuperBlock.Put(); staging.Dispose(); }
    }

    private static void ValidateBaselineObjects(BootstrapTmpfsBaseline baseline, bool requirePristine = false)
    {
        var current = Enumerate(baseline.SuperBlock);
        if (requirePristine && current.Count != baseline.Nodes.Count)
            throw new NotSupportedException("Restore target bootstrap tmpfs is not pristine.");
        foreach (var (key, old) in baseline.Nodes)
        {
            var path = DisplayPath(old.Path);
            if (!current.TryGetValue(key, out var node))
                throw new NotSupportedException($"Bootstrap tmpfs baseline path {path}: entry disappeared.");
            if (!ReferenceEquals(old.Dentry, node.Dentry))
                throw new NotSupportedException($"Bootstrap tmpfs baseline path {path}: dentry was replaced.");
            if (!ReferenceEquals(old.Inode, node.Inode) || old.Ino != node.Ino)
                throw new NotSupportedException($"Bootstrap tmpfs baseline path {path}: inode identity changed.");
            if (!old.StructuralSignature.AsSpan().SequenceEqual(node.StructuralSignature))
                throw new NotSupportedException($"Bootstrap tmpfs baseline path {path}: unsupported metadata or xattrs changed.");
            if (!old.ContentSignature.AsSpan().SequenceEqual(node.ContentSignature))
                throw new NotSupportedException($"Bootstrap tmpfs baseline path {path}: file contents changed.");
            bool ownershipChanged = old.Mode != node.Mode || old.Uid != node.Uid || old.Gid != node.Gid;
            if (requirePristine && (ownershipChanged || old.ATime != node.ATime || old.MTime != node.MTime || old.CTime != node.CTime))
                throw new NotSupportedException($"Bootstrap tmpfs baseline path {path}: restore target metadata changed.");
        }
    }

    private static Dictionary<string, Node> Enumerate(TmpfsSuperBlock sb)
    {
        var result = new Dictionary<string, Node>(StringComparer.Ordinal);
        var queue = new Stack<(Dentry Entry, List<byte[]> Path)>(); queue.Push((sb.Root, []));
        while (queue.TryPop(out var current))
        {
            if (result.Count >= 100000 || current.Path.Count > 256) throw new NotSupportedException("Bootstrap tmpfs tree exceeds checkpoint limits.");
            var inode = current.Entry.Inode ?? throw new NotSupportedException($"Bootstrap tmpfs path {DisplayPath(current.Path)}: unresolved inode.");
            try
            {
                result.Add(PathKey(current.Path), new Node(current.Path, current.Entry, inode, inode.Ino, Signature(inode),
                    Signature(inode, includeOwnership: false, includeContent: false), Signature(inode, includeOwnership: false),
                    inode.Mode, inode.Uid, inode.Gid, inode.ATime, inode.MTime, inode.CTime));
            }
            catch (NotSupportedException ex)
            {
                throw new NotSupportedException($"Bootstrap tmpfs path {DisplayPath(current.Path)}: {ex.Message}", ex);
            }
            if (inode.Type != InodeType.Directory) continue;
            foreach (var child in inode.GetEntries().Where(e => !e.Name.IsDotOrDotDot).OrderByDescending(e => e.Name, FsName.BytewiseComparer))
            {
                var dentry = inode.Lookup(child.Name.Bytes) ?? throw new NotSupportedException($"Bootstrap tmpfs path {DisplayPath([.. current.Path, child.Name.Bytes.ToArray()])}: entry is missing.");
                queue.Push((dentry, [.. current.Path, child.Name.Bytes.ToArray()]));
            }
        }
        return result;
    }

    private static byte[] Signature(Inode inode, bool includeOwnership = true, bool includeContent = true)
    {
        if (inode.HasSnapshotUnsupportedLocks()) throw new NotSupportedException("Bootstrap tmpfs inode has unsupported locks.");
        using var stream = new MemoryStream(); using var w = new BinaryWriter(stream);
        w.Write(inode.GetType().FullName ?? ""); w.Write((int)inode.Type);
        if (includeOwnership) { w.Write(inode.Mode); w.Write(inode.Uid); w.Write(inode.Gid); }
        w.Write(inode.Rdev);
        if (inode.Type != InodeType.Directory) { w.Write(inode.Size); w.Write(inode.GetLinkCountForStat()); }
        int xlen = inode.ListXAttr(Span<byte>.Empty);
        if (xlen < 0 && xlen != -(int)Errno.EOPNOTSUPP || xlen > 1024 * 1024) throw new NotSupportedException("Unsupported bootstrap xattrs.");
        if (xlen > 0)
        {
            var names = new byte[xlen]; if (inode.ListXAttr(names) != xlen) throw new NotSupportedException("Cannot read bootstrap xattrs.");
            w.Write(names.Length); w.Write(names);
            for (int i = 0; i < names.Length;)
            {
                int end = Array.IndexOf(names, (byte)0, i); if (end < 0) throw new NotSupportedException("Invalid bootstrap xattr.");
                var name = names.AsSpan(i, end - i); int len = inode.GetXAttr(name, Span<byte>.Empty);
                if (len < 0 || len > 1024 * 1024) throw new NotSupportedException("Unsupported bootstrap xattr.");
                var value = new byte[len]; if (inode.GetXAttr(name, value) != len) throw new NotSupportedException("Cannot read bootstrap xattr.");
                w.Write(value.Length); w.Write(value); i = end + 1;
            }
        }
        else w.Write(0);
        if (includeContent && inode is TmpfsInode && inode.Type == InodeType.File)
        {
            if (inode.Size > 64 * 1024 * 1024) throw new NotSupportedException("Bootstrap tmpfs file exceeds checkpoint limit.");
            var buf = new byte[65536]; using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            for (long offset = 0; (ulong)offset < inode.Size;)
            {
                int len = (int)Math.Min((ulong)buf.Length, inode.Size - (ulong)offset);
                if (inode.ReadToHost(null, null!, buf.AsSpan(0, len), offset) != len) throw new NotSupportedException("Cannot read bootstrap file.");
                hash.AppendData(buf.AsSpan(0, len)); offset += len;
            }
            w.Write(hash.GetHashAndReset());
        }
        else if (includeContent && inode is TmpfsInode && inode.Type == InodeType.Symlink)
        {
            if (inode.Readlink(out byte[]? target) != 0 || target == null) throw new NotSupportedException("Cannot read bootstrap symlink.");
            w.Write(target.Length); w.Write(target);
        }
        w.Flush(); return SHA256.HashData(stream.GetBuffer().AsSpan(0, checked((int)stream.Length)));
    }

    private static byte[] Digest(Dictionary<string, Node> nodes)
    {
        using var stream = new MemoryStream(); using var writer = new BinaryWriter(stream);
        var ids = new Dictionary<Inode, int>(ReferenceEqualityComparer.Instance);
        foreach (var (path, node) in nodes.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (!ids.TryGetValue(node.Inode, out int id)) ids.Add(node.Inode, id = ids.Count);
            writer.Write(path); writer.Write(id); writer.Write(node.Signature);
        }
        writer.Flush(); return SHA256.HashData(stream.GetBuffer().AsSpan(0, checked((int)stream.Length)));
    }

    private static HashSet<string> BaselinePureEntryKeys(Dictionary<string, Node> nodes, HashSet<ulong> ids,
        Dictionary<ulong, TmpfsInode>? restored = null)
    {
        var inverse = restored?.ToDictionary(x => (Inode)x.Value, x => x.Key, (IEqualityComparer<Inode>)ReferenceEqualityComparer.Instance);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in nodes.Values.Where(n => n.Path.Count > 0 && n.Inode is TmpfsInode))
        {
            var parent = nodes[PathKey(node.Path.Take(node.Path.Count - 1).ToList())].Inode;
            if (parent is not TmpfsInode) throw new InvalidDataException("Invalid baseline parent.");
            ulong parentId = inverse == null ? parent.Ino : inverse[parent];
            ulong childId = inverse == null ? node.Inode.Ino : inverse[node.Inode];
            if (!ids.Contains(parentId) || !ids.Contains(childId) || !keys.Add(EntryKey(parentId, childId, node.Path[^1])))
                throw new InvalidDataException("Invalid baseline namespace.");
        }
        return keys;
    }
    private static string DisplayPath(IReadOnlyList<byte[]> path) => path.Count == 0 ? "/" :
        "/" + string.Join("/", path.Select(p => FsName.FromBytes(p).ToDebugString()));
    private static bool ValidPath(List<byte[]>? path) => path != null && path.Count <= 256 && path.All(name =>
        name != null && name.Length is > 0 and <= 255 && name.AsSpan().IndexOf((byte)0) < 0 &&
        name.AsSpan().IndexOf((byte)'/') < 0 && !FsName.FromBytes(name).IsDotOrDotDot);
    private static string EntryKey(ulong parent, ulong child, byte[] name) => $"{parent}:{child}:{Convert.ToBase64String(name)}";
    private static string PathKey(IReadOnlyList<byte[]> path) => string.Join('.', path.Select(Convert.ToBase64String));
    private static List<byte[]> ClonePath(IEnumerable<byte[]> path) => path.Select(p => p.ToArray()).ToList();
}
