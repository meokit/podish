using Fiberish.Syscalls;
using System.Security.Cryptography;
using Fiberish.Memory;

namespace Fiberish.VFS;

// Capture requires all guest writers and writable shared mappings to be quiescent.
// Restore constructs a new, unpublished superblock; callers must publish it only
// after the complete mount and file graph have been restored successfully.
public sealed class OverlayCheckpoint
{
    public List<byte[]> LowerDigests { get; set; } = [];
    public TmpfsCheckpoint Upper { get; set; } = new();
    public ulong UpperRootId { get; set; }
    public List<OverlayCheckpointDirectory> Directories { get; set; } = [];
    [System.Text.Json.Serialization.JsonIgnore]
    private OverlaySuperBlock? SourceOverlay { get; set; }
    internal OverlaySuperBlock SourceSuperBlock => SourceOverlay ?? throw new InvalidOperationException("Missing source overlay.");

    internal Dictionary<LayerSuperBlock, byte[]> CreateLayerDigestCache(OverlaySuperBlock? restoredOverlay = null)
    {
        var digests = new Dictionary<LayerSuperBlock, byte[]>(ReferenceEqualityComparer.Instance);
        var overlay = restoredOverlay ?? SourceOverlay;
        if (overlay != null)
            for (int i = 0; i < overlay.LowerSBs.Count; i++)
                digests.TryAdd((LayerSuperBlock)overlay.LowerSBs[i], LowerDigests[i]);
        return digests;
    }

    public static OverlayCheckpoint Capture(OverlaySuperBlock overlay, IEnumerable<TmpfsInode>? additionalInodes = null)
    {
        if (overlay.UpperSB is not TmpfsSuperBlock upper || overlay.LowerSBs.Any(x => x is not LayerSuperBlock))
            throw new NotSupportedException("Checkpoint requires layerfs lowers and a tmpfs upper.");
        if (overlay.Root.Inode is not OverlayInode root || root.UpperDentry?.Inode is not TmpfsInode upperRoot ||
            !ReferenceEquals(upperRoot.SuperBlock, upper) || upperRoot.Type != InodeType.Directory ||
            root.LowerDentries.Count != overlay.LowerSBs.Count ||
            root.LowerDentries.Where((d, i) => !ReferenceEquals(d, overlay.LowerSBs[i].Root)).Any())
            throw new NotSupportedException("Checkpoint requires overlay filesystem roots, not subdirectories.");
        var result = new OverlayCheckpoint { Upper = TmpfsCheckpoint.Capture(upper, additionalInodes),
            LowerDigests = overlay.LowerSBs.Cast<LayerSuperBlock>().Select(LayerDigest).ToList(), UpperRootId = upperRoot.Ino, SourceOverlay = overlay };
        if (!result.Upper.Inodes.Any(i => i.Id == result.UpperRootId))
            throw new NotSupportedException("Overlay upper root is outside its tmpfs namespace.");
        var seenKeys = new HashSet<InodeKey>();
        void Visit(Dentry dir, List<byte[]> path)
        {
            var inode = dir.Inode!;
            var key = new InodeKey(inode.Dev, inode.Ino);
            if (!seenKeys.Add(key)) throw new NotSupportedException("Overlay directory alias or cycle.");
            var entries = inode.GetEntries();
            var whiteouts = overlay.GetWhiteouts(key).Select(n => n.Bytes.ToArray()).ToList();
            bool opaque = overlay.IsOpaque(key);
            if (opaque || whiteouts.Count != 0)
                result.Directories.Add(new OverlayCheckpointDirectory { Path = path.ToList(), Whiteouts = whiteouts, Opaque = opaque });
            foreach (var entry in entries)
            {
                if (entry.Name.IsDotOrDotDot || entry.Type != InodeType.Directory) continue;
                var child = inode.Lookup(entry.Name.Bytes) ?? throw new InvalidOperationException("Missing overlay directory.");
                Visit(child, [.. path, entry.Name.Bytes.ToArray()]);
            }
        }
        Visit(overlay.Root, []);
        overlay.AssertCheckpointDirectoryStateCovered(seenKeys);
        return result;
    }

    /// <summary>Legacy root-mount overload. New callers should provide the
    /// actual absolute guest path, especially for bind mounts.</summary>
    public OverlayCheckpointFileIdentity CaptureOpenFile(LinuxFile file, Func<byte[], PathLocation> resolveVisiblePath)
    {
        ArgumentNullException.ThrowIfNull(file);
        var overlay = SourceOverlay ?? throw new InvalidOperationException("This checkpoint is not attached to its source overlay.");
        if (!ReferenceEquals(file.Mount?.Root, overlay.Root))
            throw new NotSupportedException("A bind alias needs its explicit guest path.");
        var components = GetOverlayPath(file.Dentry, overlay.Root);
        using var bytes = new MemoryStream();
        foreach (var component in components) { bytes.WriteByte((byte)'/'); bytes.Write(component); }
        return CaptureOpenFile(file, bytes.ToArray(), resolveVisiblePath);
    }

    /// <summary>Identify a live open upper file by its captured inode, actual
    /// absolute guest alias, and overlay-relative path.</summary>
    public OverlayCheckpointFileIdentity CaptureOpenFile(LinuxFile file, byte[] guestPath,
        Func<byte[], PathLocation> resolveVisiblePath)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(resolveVisiblePath);
        var overlay = SourceOverlay ?? throw new InvalidOperationException("This checkpoint is not attached to its source overlay.");
        if (guestPath == null || guestPath.Length == 0 || guestPath[0] != (byte)'/' || guestPath.AsSpan().IndexOf((byte)0) >= 0 ||
            file.IsPathOnly || !ReferenceEquals(file.Mount?.SB, overlay) ||
            file.OpenedInode is not OverlayInode opened || !ReferenceEquals(file.Dentry.Inode, opened) ||
            !opened.TryGetCheckpointUpperBacking(file, out var upper) || upper!.Type != InodeType.File ||
            upper.LinkCount <= 0 || !ReferenceEquals(upper.SuperBlock, overlay.UpperSB) ||
            !Upper.Inodes.Any(i => i.Id == upper.Ino && i.Type == InodeType.File))
            throw new NotSupportedException("Overlay open file has an unsupported or detached upper backing.");
        var components = GetOverlayPath(file.Dentry, overlay.Root);
        if (components.Count == 0) throw new NotSupportedException("Overlay root is not a regular file.");
        var visible = ResolveFile(overlay, components);
        var namespacePath = resolveVisiblePath(guestPath);
        var openPath = GetAbsoluteOpenPath(file);
        var namespaceInode = namespacePath.Dentry?.Inode as OverlayInode;
        var visibleInode = visible.Inode as OverlayInode;
        if (!namespacePath.IsValid || !ReferenceEquals(namespacePath.Mount, file.Mount) ||
            !openPath.AsSpan().SequenceEqual(guestPath) ||
            namespaceInode == null || !ReferenceEquals(namespaceInode.UpperInode, upper) ||
            visibleInode == null || !ReferenceEquals(visibleInode.UpperInode, upper))
            throw new NotSupportedException($"Overlay open file backing diverges from its visible path: " +
                $"open-upper={upper.Ino} links={upper.LinkCount}, visible-upper={DescribeUpper(visibleInode)}, " +
                $"namespace-upper={DescribeUpper(namespaceInode)}, namespace-valid={namespacePath.IsValid}, " +
                $"same-mount={ReferenceEquals(namespacePath.Mount, file.Mount)}, " +
                $"same-guest-path={openPath.AsSpan().SequenceEqual(guestPath)}.");
        return new OverlayCheckpointFileIdentity { UpperInodeId = upper.Ino, Path = components, GuestPath = guestPath.ToArray() };
    }

    private static string DescribeUpper(OverlayInode? inode) => inode == null ? "no-overlay-inode" :
        inode.UpperInode is TmpfsInode upper ? $"{upper.Ino} links={upper.LinkCount}" :
        inode.LowerInode is LayerInode lower ? $"lower:{lower.CheckpointPath}" : "none";

    /// <summary>Identify a pathname socket only when its root-mounted visible
    /// overlay inode is the exact captured, linked tmpfs upper socket.</summary>
    internal OverlayCheckpointSocketIdentity CaptureSocketBinding(PathLocation location, byte[] guestPath, Mount rootMount)
    {
        var overlay = SourceSuperBlock;
        if (!location.IsValid || !ReferenceEquals(location.Mount, rootMount) || !ReferenceEquals(rootMount.SB, overlay) ||
            !ReferenceEquals(rootMount.Root, overlay.Root) || location.Dentry?.Inode is not OverlayInode { Type: InodeType.Socket } inode ||
            inode.UpperInode is not TmpfsInode { Type: InodeType.Socket, LinkCount: > 0 } upper ||
            !ReferenceEquals(upper.SuperBlock, overlay.UpperSB) ||
            !Upper.Inodes.Any(record => record.Id == upper.Ino && record.Type == InodeType.Socket) ||
            !AbsoluteComponents(GetOverlayPath(location.Dentry, overlay.Root)).AsSpan().SequenceEqual(guestPath))
            throw new NotSupportedException("Unix overlay pathname is not an exact linked, root-visible upper socket.");
        return new OverlayCheckpointSocketIdentity { UpperInodeId = upper.Ino, GuestPath = guestPath.ToArray() };
    }

    /// <summary>Return a pinned upper inode for collection before capturing the
    /// upper tree. The graph must preserve shared open and mapping identity.</summary>
    public static TmpfsInode GetPinnedUpperForCheckpoint(LinuxFile file, OverlaySuperBlock overlay)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(overlay);
        if (file.IsClosed || file.IsPathOnly || !ReferenceEquals(file.Mount?.SB, overlay) ||
            file.OpenedInode is not OverlayInode opened || opened.GetCheckpointPinnedUpperBacking(file) is not { Type: InodeType.File } upper ||
            !ReferenceEquals(upper.SuperBlock, overlay.UpperSB) ||
            (opened.UpperInode != null && !ReferenceEquals(opened.UpperInode, upper)) || opened.HasSnapshotUnsupportedLocks())
            throw new NotSupportedException("Overlay file has no checkpointable pinned upper backing.");
        return upper;
    }

    /// <summary>Capture an upper inode independently from its current path. A caller
    /// must retain the old dentry/mount identity and include detached upper inodes
    /// when capturing the filesystem; no current pathname is trusted.</summary>
    public OverlayPinnedUpperIdentity CapturePinnedUpper(LinuxFile file)
    {
        var overlay = SourceOverlay ?? throw new InvalidOperationException("Checkpoint has no source overlay.");
        var upper = GetPinnedUpperForCheckpoint(file, overlay);
        if (!Upper.Inodes.Any(i => i.Id == upper.Ino && i.Type == InodeType.File))
            throw new NotSupportedException("Pinned overlay upper inode was not included in the checkpoint.");
        return new OverlayPinnedUpperIdentity { UpperInodeId = upper.Ino };
    }

    internal static byte[] GetAbsoluteOpenPath(LinuxFile file)
    {
        var mount = file.Mount ?? throw new NotSupportedException("Overlay file has no mount.");
        var entry = file.Dentry;
        var parts = new List<byte[]>();
        var visited = new HashSet<(Mount, Dentry)>();
        while (true)
        {
            if (!visited.Add((mount, entry)) || visited.Count > 4096)
                throw new NotSupportedException("Overlay file mount path is cyclic.");
            if (ReferenceEquals(entry, mount.Root))
            {
                if (mount.Parent == null) break;
                entry = mount.MountPoint ?? throw new NotSupportedException("Overlay mount is detached.");
                mount = mount.Parent;
                continue;
            }
            if (entry.Parent == null || ReferenceEquals(entry.Parent, entry) || parts.Count >= 256)
                throw new NotSupportedException("Overlay file mount path is unreachable.");
            var name = entry.Name.Bytes.ToArray(); ValidateName(name); parts.Add(name); entry = entry.Parent;
        }
        parts.Reverse();
        using var path = new MemoryStream();
        foreach (var part in parts) { path.WriteByte((byte)'/'); path.Write(part); }
        return parts.Count == 0 ? [(byte)'/'] : path.ToArray();
    }

    private static List<byte[]> GetOverlayPath(Dentry entry, Dentry root)
    {
        var components = new List<byte[]>();
        var visited = new HashSet<Dentry>(ReferenceEqualityComparer.Instance);
        var current = entry;
        while (!ReferenceEquals(current, root))
        {
            if (!visited.Add(current) || components.Count >= 256 || current.Parent == null || ReferenceEquals(current.Parent, current))
                throw new NotSupportedException("Overlay file path is unreachable.");
            var component = current.Name.Bytes.ToArray();
            ValidateName(component); components.Add(component); current = current.Parent;
        }
        components.Reverse(); return components;
    }

    /// <summary>Find a currently reachable directory with exactly the old merged
    /// backing. The upper-tree index bounds search independently of OCI image size.</summary>
    internal (Dentry Dentry, byte[] GuestPath) FindCanonicalHistoricalDirectory(Dentry historical)
    {
        var overlay = SourceOverlay ?? throw new InvalidOperationException("Missing source overlay.");
        if (historical.Inode is not OverlayInode old || old.Type != InodeType.Directory)
            throw new NotSupportedException("Historical overlay parent is not a directory.");
        var oldPath = GetOverlayPath(historical, overlay.Root);
        var saved = CaptureDirectoryBackings(overlay, old, oldPath, []);
        var valid = Upper.Inodes.Select(x => x.Id).ToHashSet();
        try
        {
            var visible = ResolveDirectoryPath(overlay, oldPath);
            if (visible.Inode is OverlayInode match && DirectoryBackingsMatch(saved, overlay, match, valid))
                return (visible, AbsoluteComponents(oldPath));
        }
        catch (InvalidDataException) { }
        if (saved.UpperInodeId is not ulong upperId || old.UpperInode?.LinkCount <= 0)
            throw new NotSupportedException($"Historical overlay parent unreachable: old-path={System.Text.Encoding.UTF8.GetString(AbsoluteComponents(oldPath))}, upper={saved.UpperInodeId?.ToString() ?? "none"}, lower-count={saved.Lowers.Count}.");
        if (Upper.Entries.Count > 200000 || Upper.Inodes.Count > 200000)
            throw new NotSupportedException("Overlay historical-parent search exceeds its inode limit.");
        var directoryIds = Upper.Inodes.Where(x => x.Type == InodeType.Directory).Select(x => x.Id).ToHashSet();
        var byParent = Upper.Entries.Where(e => directoryIds.Contains(e.InodeId)).GroupBy(e => e.ParentId)
            .ToDictionary(g => g.Key, g => g.ToArray());
        var pending = new Queue<(ulong Id, List<byte[]> Path)>();
        pending.Enqueue((UpperRootId, [])); var seen = new HashSet<ulong>(); Dentry? found = null; List<byte[]>? foundPath = null;
        while (pending.Count != 0)
        {
            var (id, path) = pending.Dequeue();
            if (!seen.Add(id)) throw new NotSupportedException("Overlay upper directory alias or cycle during historical-parent search.");
            if (id == upperId)
            {
                try
                {
                    var candidate = ResolveDirectoryPath(overlay, path);
                    if (candidate.Inode is OverlayInode inode && DirectoryBackingsMatch(saved, overlay, inode, valid))
                    { found = candidate; foundPath = path; }
                }
                catch (InvalidDataException) { }
            }
            if (!byParent.TryGetValue(id, out var children)) continue;
            if (path.Count >= 256) throw new NotSupportedException("Overlay historical-parent path is too deep.");
            foreach (var child in children)
            {
                ValidateName(child.Name);
                pending.Enqueue((child.InodeId, [.. path, child.Name.ToArray()]));
            }
        }
        if (found == null || foundPath == null)
            throw new NotSupportedException($"Historical overlay parent unreachable or backing changed: old-path={System.Text.Encoding.UTF8.GetString(AbsoluteComponents(oldPath))}, upper={upperId}, lower-count={saved.Lowers.Count}.");
        return (found, AbsoluteComponents(foundPath));
    }

    private static byte[] AbsoluteComponents(List<byte[]> path)
    {
        if (path.Count == 0) return "/"u8.ToArray();
        using var bytes = new MemoryStream();
        foreach (var component in path) { bytes.WriteByte((byte)'/'); bytes.Write(component); }
        return bytes.ToArray();
    }

    /// <summary>Capture a visible overlay directory at cursor zero, including
    /// its full merged lower identity and the actual namespace alias.</summary>
    public OverlayCheckpointDirectoryIdentity CaptureOpenDirectory(LinuxFile file, byte[] guestPath,
        Func<byte[], PathLocation> resolve)
    {
        DirectoryCheckpointValidation.CheckOpen(file, guestPath, resolve);
        var overlay = SourceOverlay ?? throw new InvalidOperationException("This checkpoint is not attached to its source overlay.");
        if (!ReferenceEquals(file.Mount?.SB, overlay) || file.OpenedInode is not OverlayInode opened ||
            (!file.IsPathOnly && !opened.TryGetCheckpointDirectoryBacking(file, out _)))
            throw new NotSupportedException("Unsupported overlay directory backing.");
        var path = new List<byte[]>(); var visited = new HashSet<Dentry>(ReferenceEqualityComparer.Instance);
        var current = file.Dentry;
        while (!ReferenceEquals(current, overlay.Root))
        {
            if (!visited.Add(current) || path.Count >= 256 || current.Parent == null || ReferenceEquals(current.Parent, current))
                throw new NotSupportedException("Overlay directory is unreachable.");
            var name = current.Name.Bytes.ToArray(); ValidateName(name); path.Add(name); current = current.Parent;
        }
        path.Reverse();
        var identity = CaptureDirectoryBackings(overlay, opened, path, guestPath);
        var actual = ResolveDirectoryPath(overlay, path);
        var visible = resolve(guestPath);
        if (actual.Inode is not OverlayInode overlayInode || visible.Dentry?.Inode is not OverlayInode visibleInode ||
            !DirectoryBackingsMatch(identity, overlay, overlayInode, Upper.Inodes.Select(i => i.Id).ToHashSet()) ||
            !DirectoryBackingsMatch(identity, overlay, visibleInode, Upper.Inodes.Select(i => i.Id).ToHashSet()))
            throw new NotSupportedException($"Overlay directory path and opened backing diverged: old-upper={identity.UpperInodeId?.ToString() ?? "none"}, old-lowers={identity.Lowers.Count}, visible-upper={(visible.Dentry?.Inode as OverlayInode)?.UpperInode?.Ino.ToString() ?? "none"}, path={System.Text.Encoding.UTF8.GetString(guestPath)}.");
        return identity;
    }

    private OverlayCheckpointDirectoryIdentity CaptureDirectoryBackings(OverlaySuperBlock overlay, OverlayInode inode,
        List<byte[]> path, byte[] guestPath)
    {
        var identity = new OverlayCheckpointDirectoryIdentity { GuestPath = guestPath.ToArray(), OverlayPath = path };
        if (inode.UpperInode is { } upper)
        {
            if (upper is not TmpfsInode { Type: InodeType.Directory } tmp || !ReferenceEquals(tmp.SuperBlock, overlay.UpperSB) ||
                !Upper.Inodes.Any(i => i.Id == tmp.Ino && i.Type == InodeType.Directory))
                throw new NotSupportedException("Overlay upper directory was not captured.");
            identity.UpperInodeId = tmp.Ino;
        }
        foreach (var lower in inode.LowerDentries)
        {
            if (lower.Inode is not LayerInode { Type: InodeType.Directory, SuperBlock: LayerSuperBlock layer } layerInode)
                throw new NotSupportedException("Unsupported overlay lower directory.");
            int index = -1;
            for (int i = 0; i < overlay.LowerSBs.Count; i++) if (ReferenceEquals(overlay.LowerSBs[i], layer)) { index = i; break; }
            if (index < 0) throw new NotSupportedException("Overlay lower directory is outside the captured image.");
            identity.Lowers.Add(new CheckpointLayerDirectoryIdentity { LayerIndex = index, Path = layerInode.CheckpointPath });
        }
        if (identity.UpperInodeId == null && identity.Lowers.Count == 0)
            throw new NotSupportedException("Overlay directory has no backing.");
        return identity;
    }

    internal static Dentry ResolveDirectoryPath(OverlaySuperBlock overlay, List<byte[]>? path)
    {
        if (path == null || path.Count > 256) throw new InvalidDataException("Invalid overlay directory path.");
        var current = overlay.Root;
        foreach (var name in path)
        {
            ValidateName(name);
            current = current.Inode?.Lookup(name) ?? throw new InvalidDataException("Overlay directory path is missing.");
            if (current.Inode?.Type != InodeType.Directory) throw new InvalidDataException("Overlay path is not a directory.");
        }
        return current;
    }

    internal static bool DirectoryBackingsMatch(OverlayCheckpointDirectoryIdentity identity, OverlaySuperBlock overlay,
        OverlayInode inode, IReadOnlySet<ulong> validUpperIds, IReadOnlyDictionary<ulong, TmpfsInode>? restored = null)
    {
        if (identity.Lowers == null || identity.Lowers.Count != inode.LowerDentries.Count || inode.Type != InodeType.Directory) return false;
        if (identity.UpperInodeId is ulong id)
        {
            if (!validUpperIds.Contains(id) || inode.UpperInode is not TmpfsInode upper || upper.Type != InodeType.Directory ||
                !ReferenceEquals(upper.SuperBlock, overlay.UpperSB) ||
                (restored == null ? upper.Ino != id : !restored.TryGetValue(id, out var target) || !ReferenceEquals(upper, target))) return false;
        }
        else if (inode.UpperInode != null) return false;
        for (int i = 0; i < identity.Lowers.Count; i++)
        {
            var item = identity.Lowers[i];
            if (item == null || item.LayerIndex < 0 || item.LayerIndex >= overlay.LowerSBs.Count || string.IsNullOrEmpty(item.Path) ||
                inode.LowerDentries[i].Inode is not LayerInode lower || lower.Type != InodeType.Directory ||
                !ReferenceEquals(lower.SuperBlock, overlay.LowerSBs[item.LayerIndex]) || lower.CheckpointPath != item.Path) return false;
        }
        return identity.UpperInodeId != null || identity.Lowers.Count != 0;
    }

    internal static Dentry ResolveFile(OverlaySuperBlock overlay, List<byte[]>? path)
    {
        if (path == null || path.Count is 0 or > 256) throw new InvalidDataException("Invalid overlay file path.");
        var entry = overlay.Root;
        foreach (var name in path)
        {
            ValidateName(name);
            if (entry.Inode?.Type != InodeType.Directory) throw new InvalidDataException("Invalid overlay file parent.");
            entry = entry.Inode.Lookup(name) ?? throw new InvalidDataException("Overlay file path is missing.");
        }
        return entry;
    }

    public OverlayCheckpointRestore Restore(IReadOnlyList<LayerSuperBlock> lowers, FileSystemType overlayType,
        FileSystemType tmpfsType, DeviceNumberManager devices, MemoryRuntimeContext? memory = null)
    {
        if (LowerDigests == null || Upper == null || Directories == null || lowers == null || lowers.Count == 0 ||
            lowers.Count != LowerDigests.Count || lowers.Any(x => x == null))
            throw new InvalidDataException("Invalid overlay checkpoint.");
        for (int i = 0; i < lowers.Count; i++)
            if (LowerDigests[i] == null || LowerDigests[i].Length != 32 ||
                !CryptographicOperations.FixedTimeEquals(LowerDigests[i], LayerDigest(lowers[i])))
                throw new InvalidDataException("Overlay lower image differs from checkpoint.");
        memory ??= lowers[0].MemoryContext;
        if (lowers.Any(lower => !ReferenceEquals(lower.MemoryContext, memory)))
            throw new InvalidDataException("Overlay lowers must belong to the destination memory context.");
        var upper = Upper.Restore(tmpfsType, devices, memory);
        OverlaySuperBlock? overlay = null;
        try
        {
            if (!upper.Inodes.TryGetValue(UpperRootId, out var upperRoot) || upperRoot.Type != InodeType.Directory ||
                upperRoot.Dentries.Count != 1)
                throw new InvalidDataException("Invalid overlay upper root.");
            overlay = (OverlaySuperBlock)overlayType.CreateFileSystem(devices, memory).ReadSuper(overlayType, 0, "checkpoint",
                new OverlayMountOptions { Lowers = lowers.Cast<SuperBlock>().ToArray(), Upper = upper.SuperBlock, UpperRoot = upperRoot.Dentries[0] });
            var paths = new HashSet<string>(StringComparer.Ordinal);
            foreach (var record in Directories)
            {
                if (record?.Path == null || record.Whiteouts == null) throw new InvalidDataException("Invalid overlay directory state.");
                var dir = overlay.Root;
                var encodedPath = new System.Text.StringBuilder();
                foreach (var name in record.Path)
                {
                    ValidateName(name);
                    encodedPath.Append('/').Append(Convert.ToBase64String(name));
                    dir = dir.Inode?.Lookup(name) ?? throw new InvalidDataException("Overlay state directory is missing.");
                    if (dir.Inode?.Type != InodeType.Directory) throw new InvalidDataException("Overlay state path is not a directory.");
                }
                if (!paths.Add(encodedPath.ToString())) throw new InvalidDataException("Duplicate overlay directory state.");
                var key = new InodeKey(dir.Inode!.Dev, dir.Inode.Ino);
                var names = new FsNameSet();
                foreach (var name in record.Whiteouts)
                {
                    ValidateName(name);
                    if (!names.Add(FsName.FromBytes(name))) throw new InvalidDataException("Duplicate overlay whiteout.");
                    overlay.AddWhiteout(key, name);
                }
                if (record.Opaque) overlay.MarkOpaque(key);
            }
            return new OverlayCheckpointRestore(this, overlay, upper);
        }
        catch { if (overlay != null) overlay.Put(); else upper.SuperBlock.Put(); upper.Dispose(); throw; }
    }

    internal static void ValidateName(byte[]? name)
    {
        if (name == null || name.Length == 0 || name.Length > 255 || name.AsSpan().IndexOf((byte)0) >= 0 ||
            name.AsSpan().IndexOf((byte)'/') >= 0 || FsName.FromBytes(name).IsDotOrDotDot)
            throw new InvalidDataException("Invalid overlay path or whiteout name.");
    }

    // Hash actual readable bytes as well as metadata; a digest label alone does
    // not prove that a provider still serves the same bytes.
    public static byte[] LayerDigest(LayerSuperBlock layer)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var metadata = new MemoryStream();
        using var writer = new BinaryWriter(metadata, System.Text.Encoding.UTF8, leaveOpen: true);
        var buffer = new byte[128 * 1024];
        foreach (var entry in layer.Index.Entries.Values.OrderBy(e => e.Path, StringComparer.Ordinal))
        {
            metadata.SetLength(0); metadata.Position = 0;
            writer.Write(entry.Path); writer.Write((int)entry.Type); writer.Write(entry.Mode); writer.Write(entry.Uid); writer.Write(entry.Gid);
            writer.Write(entry.Size); writer.Write(entry.SymlinkTarget); writer.Write(entry.MTime?.ToBinary() ?? 0);
            writer.Write(entry.ATime?.ToBinary() ?? 0); writer.Write(entry.CTime?.ToBinary() ?? 0);
            writer.Write(entry.Name.Bytes.Length);
            writer.Write(entry.Name.Bytes);
            writer.Write(entry.EncodedSymlinkTarget?.Length ?? -1);
            if (entry.EncodedSymlinkTarget != null) writer.Write(entry.EncodedSymlinkTarget);
            writer.Flush(); hash.AppendData(metadata.GetBuffer().AsSpan(0, checked((int)metadata.Length)));
            if (entry.Type != InodeType.File) continue;
            if (entry.Size > long.MaxValue) throw new NotSupportedException("Layer file is too large.");
            for (long offset = 0; offset < (long)entry.Size;)
            {
                int count = (int)Math.Min(buffer.Length, (long)entry.Size - offset);
                if (!layer.ContentProvider.TryRead(entry, offset, buffer.AsSpan(0, count), out int read) || read != count)
                    throw new InvalidDataException("Cannot verify immutable layer content.");
                hash.AppendData(buffer.AsSpan(0, count)); offset += count;
            }
        }
        return hash.GetHashAndReset();
    }
}

public sealed class OverlayCheckpointDirectory
{
    public List<byte[]> Path { get; set; } = [];
    public List<byte[]> Whiteouts { get; set; } = [];
    public bool Opaque { get; set; }
}

/// <summary>Reference to an upper inode captured with the overlay, independent of path visibility.</summary>
public sealed class OverlayPinnedUpperIdentity
{
    public ulong UpperInodeId { get; set; }
}

public sealed class OverlayCheckpointSocketIdentity
{
    public ulong UpperInodeId { get; set; }
    public byte[] GuestPath { get; set; } = [];
}

public sealed class OverlayCheckpointFileIdentity
{
    public ulong UpperInodeId { get; set; }
    public List<byte[]> Path { get; set; } = [];
    public byte[] GuestPath { get; set; } = [];
}

/// <summary>Owns a reference to an unpublished overlay and its detached tmpfs
/// inodes. Mounting acquires its own reference. The caller must also keep the
/// layer content providers alive until the mounted filesystem is retired.</summary>
public sealed class OverlayCheckpointRestore : IDisposable
{
    private bool _disposed;
    internal OverlayCheckpointRestore(OverlayCheckpoint checkpoint, OverlaySuperBlock superBlock, TmpfsCheckpointRestore upper)
    {
        Checkpoint = checkpoint; SuperBlock = superBlock; Upper = upper; SuperBlock.Get();
    }
    internal OverlayCheckpoint Checkpoint { get; }
    public OverlaySuperBlock SuperBlock { get; }
    public TmpfsCheckpointRestore Upper { get; }

    private readonly Dictionary<ulong, OverlayInode> _pinnedUpperInodes = [];

    /// <summary>Create an unhashed dentry for the old open identity. The caller
    /// supplies its restored mount and parent, verifies historical dentry identity,
    /// and must not insert the dentry into the live namespace. Shared descriptions
    /// and VMAs must reuse this upper inode through Upper.Inodes.</summary>
    public Dentry CreatePinnedUpperDentry(OverlayPinnedUpperIdentity identity, FsName name, Dentry parent)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (identity == null || parent == null || !ReferenceEquals(parent.SuperBlock, SuperBlock) ||
            !Upper.Inodes.TryGetValue(identity.UpperInodeId, out var upper) || upper.Type != InodeType.File)
            throw new InvalidDataException("Invalid pinned overlay upper inode.");
        OverlayCheckpoint.ValidateName(name.Bytes.ToArray());
        if (!_pinnedUpperInodes.TryGetValue(identity.UpperInodeId, out var inode))
        {
            var upperDentry = new Dentry(name, upper, Upper.SuperBlock.Root, Upper.SuperBlock);
            inode = OverlayInode.CreateCheckpointPinned(SuperBlock, upperDentry);
            _pinnedUpperInodes.Add(identity.UpperInodeId, inode);
        }
        return new Dentry(name, inode, parent, SuperBlock);
    }

    internal Inode ResolveSocketBinding(OverlayCheckpointSocketIdentity identity, SyscallManager syscalls)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (identity == null || identity.GuestPath is not { Length: > 1 } path || path[0] != (byte)'/' ||
            path.AsSpan().IndexOf((byte)0) >= 0 || !Upper.Inodes.TryGetValue(identity.UpperInodeId, out var upper) ||
            upper.Type != InodeType.Socket || upper.LinkCount <= 0 || syscalls.RootMount is not { } root ||
            !ReferenceEquals(root.SB, SuperBlock) || !ReferenceEquals(root.Root, SuperBlock.Root))
            throw new InvalidDataException("Invalid overlay Unix socket identity.");
        var location = syscalls.PathWalker.PathWalk(path, path.Length);
        if (!location.IsValid || !ReferenceEquals(location.Mount, root) || location.Dentry?.Inode is not OverlayInode inode ||
            inode.Type != InodeType.Socket || !ReferenceEquals(inode.UpperInode, upper))
            throw new InvalidDataException("Restored overlay Unix socket path or upper inode changed.");
        return inode;
    }

    public Dentry ResolveOpenFile(OverlayCheckpointFileIdentity identity)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (identity == null || !Upper.Inodes.TryGetValue(identity.UpperInodeId, out var upper) ||
            upper.Type != InodeType.File || upper.LinkCount <= 0)
            throw new InvalidDataException("Invalid overlay upper inode identity.");
        var entry = OverlayCheckpoint.ResolveFile(SuperBlock, identity.Path);
        if (entry.Inode is not OverlayInode visible || !ReferenceEquals(visible.UpperInode, upper))
            throw new InvalidDataException("Restored overlay path and upper inode do not match.");
        return entry;
    }

    public void VerifyOpenFile(LinuxFile file, OverlayCheckpointFileIdentity identity)
    {
        var entry = ResolveOpenFile(identity);
        if (file.IsPathOnly || !ReferenceEquals(file.Mount?.SB, SuperBlock) ||
            file.OpenedInode is not OverlayInode opened || !opened.TryGetCheckpointUpperBacking(file, out var upper) ||
            !ReferenceEquals(upper, Upper.Inodes[identity.UpperInodeId]) ||
            entry.Inode is not OverlayInode visible || !ReferenceEquals(visible.UpperInode, upper))
            throw new InvalidDataException("Restored overlay open file backing does not match.");
    }

    public void VerifyOpenFile(LinuxFile file, OverlayCheckpointFileIdentity identity, Func<byte[], PathLocation> resolveVisiblePath)
    {
        ArgumentNullException.ThrowIfNull(resolveVisiblePath);
        VerifyOpenFile(file, identity);
        if (identity.GuestPath == null || identity.GuestPath.Length == 0 || identity.GuestPath[0] != (byte)'/' ||
            identity.GuestPath.AsSpan().IndexOf((byte)0) >= 0)
            throw new InvalidDataException("Invalid overlay file guest path.");
        var location = resolveVisiblePath(identity.GuestPath);
        byte[] openPath;
        try { openPath = OverlayCheckpoint.GetAbsoluteOpenPath(file); }
        catch (NotSupportedException ex) { throw new InvalidDataException("Restored overlay file path is unreachable.", ex); }
        if (!location.IsValid || !ReferenceEquals(location.Mount, file.Mount) || !openPath.AsSpan().SequenceEqual(identity.GuestPath) ||
            location.Dentry?.Inode is not OverlayInode actual ||
            !ReferenceEquals(actual.UpperInode, Upper.Inodes[identity.UpperInodeId]))
            throw new InvalidDataException("Restored overlay guest alias does not match the open backing.");
    }

    public Dentry ResolveOpenDirectory(OverlayCheckpointDirectoryIdentity identity)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (identity == null) throw new InvalidDataException("Missing overlay directory identity.");
        var entry = OverlayCheckpoint.ResolveDirectoryPath(SuperBlock, identity.OverlayPath);
        if (entry.Inode is not OverlayInode inode ||
            !OverlayCheckpoint.DirectoryBackingsMatch(identity, SuperBlock, inode, Upper.Inodes.Keys.ToHashSet(), Upper.Inodes))
            throw new InvalidDataException("Restored overlay directory backing changed.");
        return entry;
    }

    public void VerifyOpenDirectory(LinuxFile file, OverlayCheckpointDirectoryIdentity identity, Func<byte[], PathLocation> resolve)
    {
        if (identity == null) throw new InvalidDataException("Missing overlay directory identity.");
        try { DirectoryCheckpointValidation.CheckOpen(file, identity.GuestPath, resolve); }
        catch (NotSupportedException ex) { throw new InvalidDataException("Invalid restored overlay directory.", ex); }
        _ = ResolveOpenDirectory(identity);
        var visible = resolve(identity.GuestPath);
        if (!ReferenceEquals(file.Mount?.SB, SuperBlock) || file.OpenedInode is not OverlayInode opened ||
            (!file.IsPathOnly && !opened.TryGetCheckpointDirectoryBacking(file, out _)) ||
            visible.Dentry?.Inode is not OverlayInode actual ||
            !OverlayCheckpoint.DirectoryBackingsMatch(identity, SuperBlock, opened, Upper.Inodes.Keys.ToHashSet(), Upper.Inodes) ||
            !OverlayCheckpoint.DirectoryBackingsMatch(identity, SuperBlock, actual, Upper.Inodes.Keys.ToHashSet(), Upper.Inodes))
            throw new InvalidDataException("Restored overlay directory path or backing changed.");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var inode in _pinnedUpperInodes.Values) inode.ReleaseRef(InodeRefKind.KernelInternal, "OverlayCheckpoint.pinned");
        _pinnedUpperInodes.Clear();
        Upper.Dispose(); SuperBlock.Put();
    }
}
