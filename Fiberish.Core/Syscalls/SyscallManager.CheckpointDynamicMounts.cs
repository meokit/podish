using System.Security.Cryptography;
using Fiberish.Core.VFS.TTY;
using Fiberish.VFS;

namespace Fiberish.Syscalls;

public sealed class CheckpointDynamicMount
{
    public string? Kind { get; set; }
    public string? ProcOwner { get; set; }
    public int Id { get; set; }
    public int ParentId { get; set; }
    public byte[]? ParentBaselinePath { get; set; }
    public List<byte[]> MountPoint { get; set; } = [];
    public uint Flags { get; set; }
    public string Source { get; set; } = "";
    public string Options { get; set; } = "";
    public TmpfsCheckpoint? Filesystem { get; set; } = new();
    public int? BindSourceId { get; set; }
    public byte[]? BindSourceBaselinePath { get; set; }
    public List<byte[]>? BindRoot { get; set; }
    public string? BindFsType { get; set; }
}

public sealed class CheckpointDynamicMounts
{
    public byte[] BaselineDigest { get; set; } = [];
    public List<CheckpointDynamicMount> Mounts { get; set; } = [];
    public List<CheckpointBootstrapMount> BootstrapMounts { get; set; } = [];
    public PtyAllocatorCheckpoint? PtyAllocator { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    private Dictionary<Mount, int> SourceMountIds { get; } = new(ReferenceEqualityComparer.Instance);
    [System.Text.Json.Serialization.JsonIgnore]
    private Dictionary<Mount, TmpfsCheckpoint> SourceFilesystems { get; } = new(ReferenceEqualityComparer.Instance);
    public bool TryGetCheckpointMountId(Mount mount, out int id) => SourceMountIds.TryGetValue(mount, out id);
    internal void RememberSourceMount(Mount mount, int id) => SourceMountIds.Add(mount, id);
    internal void RememberSourceFilesystem(Mount mount, TmpfsCheckpoint filesystem) => SourceFilesystems.Add(mount, filesystem);
    internal bool TryGetCapturedFilesystem(Mount mount, out TmpfsCheckpoint filesystem) => SourceFilesystems.TryGetValue(mount, out filesystem!);
}

public sealed class CheckpointBootstrapMount
{
    public int Id { get; set; }
    public byte[] Path { get; set; } = [];
    public BootstrapTmpfsDeltaSnapshot Delta { get; set; } = new();
}

// Keeps restored detached inodes alive until descriptions and VMAs acquire them.
// Attached mount ownership remains with the mount namespace.
public sealed class CheckpointDynamicMountRestore : IDisposable
{
    internal readonly List<TmpfsCheckpointRestore> Filesystems = [];
    internal readonly List<BootstrapTmpfsDeltaRestore> BootstrapChanges = [];
    internal readonly Dictionary<int, IReadOnlyDictionary<ulong, TmpfsInode>> BootstrapInodes = [];
    internal Action? RollbackMounts { get; set; }
    internal Action? CommitPtyAllocator { get; set; }
    public Dictionary<int, Mount> Mounts { get; } = [];
    public Dictionary<int, TmpfsCheckpointRestore> FilesystemByMountId { get; } = [];
    public IReadOnlyList<TmpfsCheckpointRestore> RestoredFilesystems => Filesystems;
    internal void Commit()
    {
        CommitPtyAllocator?.Invoke();
        CommitPtyAllocator = null;
        foreach (var change in BootstrapChanges) change.Commit();
        RollbackMounts = null;
    }

    public void Dispose()
    {
        var rollback = RollbackMounts;
        RollbackMounts = null;
        rollback?.Invoke();
        for (int i = BootstrapChanges.Count - 1; i >= 0; i--) BootstrapChanges[i].Dispose();
        BootstrapChanges.Clear();
        foreach (var filesystem in Filesystems) filesystem.Dispose();
        Filesystems.Clear();
    }
}

public partial class SyscallManager
{
    /// <summary>Capture guest-created mounts and supported additions to bootstrap devtmpfs.
    /// Quiesce guest filesystem and mount mutations throughout capture.</summary>
    public CheckpointDynamicMounts CaptureCheckpointDynamicMounts(CheckpointMountBaseline baseline)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        if (!ReferenceEquals(baseline.Owner, this)) throw new InvalidOperationException("Mount baseline belongs to a different runtime.");
        ValidateDynamicCheckpointRoot(baseline);
        var pty = PtyManager.CaptureEmptyCheckpoint();
        var states = CaptureMountStates(allowUsedPtyAllocator: true);
        var current = states.ToDictionary(s => s.Mount, (IEqualityComparer<Mount>)ReferenceEqualityComparer.Instance);
        var changedBootstrap = new List<CheckpointMountBaseline.MountState>();
        foreach (var initial in baseline.Mounts)
        {
            if (!current.TryGetValue(initial.Mount, out var now) || !ReferenceEquals(initial.Parent, now.Parent) ||
                !ReferenceEquals(initial.MountPoint, now.MountPoint) || !ReferenceEquals(initial.Root, now.Root) ||
                !ReferenceEquals(initial.SuperBlock, now.SuperBlock) || initial.Flags != now.Flags || initial.Source != now.Source ||
                initial.FsType != now.FsType || initial.Options != now.Options)
                throw new NotSupportedException("A baseline mount changed.");
            if ((initial.ContentDigest == null ? now.ContentDigest != null : now.ContentDigest == null ||
                    !CryptographicOperations.FixedTimeEquals(initial.ContentDigest, now.ContentDigest)) ||
                initial.ContentInodes.Length != now.ContentInodes.Length ||
                !initial.ContentInodes.Zip(now.ContentInodes).All(p => ReferenceEquals(p.First, p.Second)))
            {
                if (initial.Bootstrap == null) throw new NotSupportedException($"Baseline filesystem {initial.FsType} changed.");
                changedBootstrap.Add(initial);
            }
        }
        var baselineSet = baseline.Mounts.Select(s => s.Mount).ToHashSet(ReferenceEqualityComparer.Instance);
        var dynamic = states.Where(s => !baselineSet.Contains(s.Mount)).ToArray();
        if (dynamic.Length > 65536) throw new NotSupportedException("Too many dynamic mounts.");
        var ids = dynamic.Select((s, i) => (s.Mount, Id: i + 1)).ToDictionary(x => x.Mount, x => x.Id, (IEqualityComparer<Mount>)ReferenceEqualityComparer.Instance);
        var baselinePaths = GetCheckpointBaselinePaths(baseline);
        var snapshot = new CheckpointDynamicMounts { BaselineDigest = GetPortableCheckpointMountDigest(baseline),
            PtyAllocator = pty.NextIndex == 0 ? null : pty };
        // Each dynamic superblock needs one independently captured mount. Aliases
        // refer to that anchor or to a baseline mount, never to a copied tree.
        var anchors = new Dictionary<SuperBlock, Mount>(ReferenceEqualityComparer.Instance);
        foreach (var state in dynamic)
        {
            if (baseline.Mounts.Any(b => ReferenceEquals(b.SuperBlock, state.SuperBlock))) continue;
            if (state.SuperBlock is TmpfsSuperBlock tmpfs && state.FsType == "tmpfs" &&
                ReferenceEquals(state.Root, tmpfs.Root) && state.Parent != null &&
                !ReferenceEquals(state.Parent.SB, state.SuperBlock))
                anchors.TryAdd(state.SuperBlock, state.Mount);
        }
        var capturedFilesystems = new Dictionary<SuperBlock, TmpfsCheckpoint>(ReferenceEqualityComparer.Instance);
        foreach (var changed in changedBootstrap)
        {
            int id = dynamic.Length + snapshot.BootstrapMounts.Count + 1;
            var delta = BootstrapTmpfsDelta.Capture(changed.Bootstrap!);
            snapshot.BootstrapMounts.Add(new CheckpointBootstrapMount { Id = id, Path = baselinePaths[changed.Mount], Delta = delta });
            snapshot.RememberSourceMount(changed.Mount, id);
            snapshot.RememberSourceFilesystem(changed.Mount, delta.Tree);
            capturedFilesystems.Add(changed.SuperBlock, delta.Tree);
        }
        foreach (var state in dynamic)
        {
            snapshot.RememberSourceMount(state.Mount, ids[state.Mount]);
            if (state.Parent == null || state.MountPoint?.Inode?.Type != InodeType.Directory || state.Root.Inode == null)
                throw new NotSupportedException("Detached or invalid dynamic mount.");
            var parent = state.Parent;
            var path = CaptureMountRelativePath(parent, state.MountPoint);
            var proc = state.SuperBlock as ProcSuperBlock;
            if (path.Count == 0 && (proc == null || ReferenceEquals(parent, RootMount)))
                throw new NotSupportedException("Only proc over a non-namespace mount root is supported.");
            var item = new CheckpointDynamicMount { Id = ids[state.Mount], MountPoint = path,
                Flags = state.Flags, Source = state.Source, Options = state.Options };
            if (ids.TryGetValue(parent, out int parentId)) item.ParentId = parentId;
            else if (baselinePaths.TryGetValue(parent, out var baselinePath)) item.ParentBaselinePath = baselinePath;
            else throw new NotSupportedException("Dynamic mount parent is outside the namespace.");

            if (proc != null)
            {
                if (state.FsType != "proc" || !ReferenceEquals(state.Root, proc.Root) ||
                    (proc.SyscallManager != null && !ReferenceEquals(proc.SyscallManager, this)) ||
                    baseline.Mounts.Any(b => ReferenceEquals(b.SuperBlock, proc)) ||
                    dynamic.Count(other => ReferenceEquals(other.SuperBlock, proc)) != 1)
                    throw new NotSupportedException("Unsupported proc mount identity or owner.");
                item.Kind = "proc.v1";
                item.ProcOwner = proc.SyscallManager == null ? "none" : "root";
                item.Filesystem = null;
            }
            else if (anchors.TryGetValue(state.SuperBlock, out var anchor) && ReferenceEquals(anchor, state.Mount))
            {
                item.Kind = "tmpfs.v1";
                item.Filesystem = TmpfsCheckpoint.Capture((TmpfsSuperBlock)state.SuperBlock);
                capturedFilesystems.Add(state.SuperBlock, item.Filesystem);
            }
            else
            {
                // Prefer a baseline mount; for a guest-created superblock use its
                // independent filesystem anchor. Both remain identity-bearing.
                var candidates = baseline.Mounts.Where(b => ReferenceEquals(b.SuperBlock, state.SuperBlock))
                    .Select(b => b.Mount).ToList();
                if (anchors.TryGetValue(state.SuperBlock, out var dynamicAnchor)) candidates.Add(dynamicAnchor);
                Mount? source = null;
                List<byte[]>? sourcePath = null;
                foreach (var candidate in candidates)
                {
                    try
                    {
                        if (_mountNamespace.HasMountAt(candidate, state.Root)) continue;
                        var candidatePath = CaptureMountRelativePath(candidate, state.Root);
                        if (source == null || candidatePath.Count < sourcePath!.Count)
                        { source = candidate; sourcePath = candidatePath; }
                    }
                    catch (NotSupportedException) { }
                }
                if (source == null || sourcePath == null)
                    throw new NotSupportedException("Bind source is detached, hidden or outside the captured mount graph.");
                if (ids.TryGetValue(source, out var sourceId)) item.BindSourceId = sourceId;
                else item.BindSourceBaselinePath = baselinePaths[source];
                item.Kind = "bind.v1";
                item.Filesystem = null;
                item.BindRoot = sourcePath;
                item.BindFsType = state.FsType;
            }
            snapshot.Mounts.Add(item);
        }
        // Reject dependency cycles at capture, rather than publishing an image
        // that can only fail after partially restoring its mount namespace.
        if (snapshot.Mounts.Any(item => item.Kind == "proc.v1"))
        {
            var earlier = new HashSet<int>();
            foreach (var item in snapshot.Mounts)
            {
                if ((item.ParentId != 0 && !earlier.Contains(item.ParentId)) ||
                    (item.BindSourceId is int sourceId && !earlier.Contains(sourceId)))
                    throw new NotSupportedException("Proc mount checkpoint cannot preserve mount order.");
                earlier.Add(item.Id);
            }
        }
        var remaining = snapshot.Mounts.ToDictionary(item => item.Id);
        var ready = new HashSet<int>();
        while (remaining.Count != 0)
        {
            var available = remaining.Values.Where(item => (item.ParentId == 0 || ready.Contains(item.ParentId)) &&
                (item.BindSourceId == null || ready.Contains(item.BindSourceId.Value))).Select(item => item.Id).ToArray();
            if (available.Length == 0) throw new NotSupportedException("Cyclic bind mount dependencies.");
            foreach (var id in available) { remaining.Remove(id); ready.Add(id); }
        }
        // Populate only mounts backed by a captured guest tmpfs. Baseline-backed
        // binds are handled by their ordinary immutable/overlay file codec.
        foreach (var state in dynamic)
            if (capturedFilesystems.TryGetValue(state.SuperBlock, out var filesystem))
                snapshot.RememberSourceFilesystem(state.Mount, filesystem);
        if (PtyManager.CaptureEmptyCheckpoint() != pty)
            throw new NotSupportedException("The PTY allocator changed during checkpoint capture.");
        return snapshot;
    }

    /// <summary>Restore into an unchanged, freshly prepared baseline before guest visibility.
    /// If any step fails, attached mounts are removed in reverse order.</summary>
    public CheckpointDynamicMountRestore RestoreCheckpointDynamicMounts(CheckpointMountBaseline baseline, CheckpointDynamicMounts snapshot) =>
        RestoreCheckpointDynamicMounts(baseline, snapshot, deferCommit: false);

    internal CheckpointDynamicMountRestore RestoreCheckpointDynamicMounts(CheckpointMountBaseline baseline,
        CheckpointDynamicMounts snapshot, bool deferCommit)
    {
        ArgumentNullException.ThrowIfNull(baseline); ArgumentNullException.ThrowIfNull(snapshot);
        ValidateDynamicCheckpointRoot(baseline);
        ValidateCheckpointMountBaseline(baseline);
        if (snapshot.BaselineDigest?.Length != 32 || !CryptographicOperations.FixedTimeEquals(snapshot.BaselineDigest, GetPortableCheckpointMountDigest(baseline)) ||
            snapshot.Mounts == null || snapshot.Mounts.Count > 65536 || snapshot.Mounts.Any(m => m == null || m.Id <= 0) ||
            snapshot.Mounts.Select(m => m.Id).Distinct().Count() != snapshot.Mounts.Count ||
            snapshot.BootstrapMounts == null || snapshot.BootstrapMounts.Count > baseline.Mounts.Length ||
            snapshot.PtyAllocator is { NextIndex: <= 0 or > Fiberish.Core.VFS.TTY.PtyManager.MAX_PTYS })
            throw new InvalidDataException("Incompatible or invalid dynamic mount checkpoint.");
        var baselinePaths = GetCheckpointBaselinePaths(baseline).ToDictionary(x => Convert.ToBase64String(x.Value), x => x.Key, StringComparer.Ordinal);
        var pending = snapshot.Mounts.ToList();
        var result = new CheckpointDynamicMountRestore();
        var attached = new List<Mount>();
        try
        {
            var ids = snapshot.Mounts.Select(record => record.Id).ToHashSet();
            if (snapshot.Mounts.Any(record => record.Kind == "proc.v1"))
            {
                var earlier = new HashSet<int>();
                foreach (var record in snapshot.Mounts)
                {
                    if ((record.ParentId != 0 && !earlier.Contains(record.ParentId)) ||
                        (record.BindSourceId is int sourceId && !earlier.Contains(sourceId)))
                        throw new InvalidDataException("Invalid proc mount order.");
                    earlier.Add(record.Id);
                }
            }
            var bootstrapMaps = new Dictionary<SuperBlock, IReadOnlyDictionary<ulong, TmpfsInode>>(ReferenceEqualityComparer.Instance);
            foreach (var bootstrap in snapshot.BootstrapMounts)
            {
                if (bootstrap?.Path is not { Length: > 0 } || bootstrap.Id <= 0 || !ids.Add(bootstrap.Id) || bootstrap.Delta == null ||
                    !baselinePaths.TryGetValue(Convert.ToBase64String(bootstrap.Path), out var mount) ||
                    baseline.Mounts.Single(record => ReferenceEquals(record.Mount, mount)).Bootstrap is not { } before ||
                    bootstrapMaps.ContainsKey(mount.SB))
                    throw new InvalidDataException("Invalid bootstrap devtmpfs checkpoint.");
                var type = FileSystemRegistry.Get("tmpfs") ?? throw new InvalidOperationException("Tmpfs is unavailable.");
                var change = BootstrapTmpfsDelta.Restore(before, bootstrap.Delta, type, DeviceNumbers, MemoryContext);
                result.BootstrapChanges.Add(change);
                result.Mounts.Add(bootstrap.Id, mount);
                result.BootstrapInodes.Add(bootstrap.Id, change.Inodes);
                bootstrapMaps.Add(mount.SB, change.Inodes);
            }
            while (pending.Count != 0)
            {
                int before = pending.Count;
                for (int i = 0; i < pending.Count; i++)
                {
                    var record = pending[i];
                    if (record.ParentId < 0 || (record.ParentId == 0) == (record.ParentBaselinePath == null) ||
                        record.MountPoint == null || record.MountPoint.Count > 256 ||
                        record.Source == null || record.Options == null)
                        throw new InvalidDataException("Invalid dynamic mount state.");
                    if (record.Kind is not ("tmpfs.v1" or "bind.v1" or "proc.v1"))
                        throw new InvalidDataException("Unknown dynamic mount kind.");
                    var isProc = record.Kind == "proc.v1";
                    var isBind = record.Kind == "bind.v1";
                    if (isProc ? (record.Filesystem != null || record.BindRoot != null || record.BindFsType != null ||
                            record.BindSourceId != null || record.BindSourceBaselinePath != null || record.ProcOwner is not ("root" or "none")) :
                        record.ProcOwner != null || (isBind ? (record.Filesystem != null || record.BindFsType == null || (record.BindSourceId == null) == (record.BindSourceBaselinePath == null) ||
                            record.BindSourceId is <= 0 || record.BindRoot!.Count > 256) :
                        record.Filesystem == null || record.BindRoot != null || record.BindFsType != null || record.BindSourceId != null || record.BindSourceBaselinePath != null))
                        throw new InvalidDataException("Invalid dynamic mount identity.");
                    Mount? bindSource = null;
                    if (isBind)
                    {
                        if (record.BindSourceId is int sourceId)
                        {
                            if (!result.Mounts.TryGetValue(sourceId, out bindSource)) continue;
                        }
                        else if (!baselinePaths.TryGetValue(Convert.ToBase64String(record.BindSourceBaselinePath!), out bindSource))
                            throw new InvalidDataException("Missing baseline bind source.");
                    }
                    Mount parent;
                    if (record.ParentId != 0)
                    {
                        if (!result.Mounts.TryGetValue(record.ParentId, out parent!)) continue;
                    }
                    else if (!baselinePaths.TryGetValue(Convert.ToBase64String(record.ParentBaselinePath!), out parent!))
                        throw new InvalidDataException("Missing baseline parent mount.");
                    if (record.MountPoint.Count == 0 && (!isProc || ReferenceEquals(parent, RootMount)))
                        throw new InvalidDataException("Invalid mount over namespace root.");
                    var point = parent.Root;
                    for (int component = 0; component < record.MountPoint.Count; component++)
                    {
                        var name = record.MountPoint[component];
                        ValidateMountComponent(name);
                        point = LookupCheckpointChild(point, name);
                        if (point.Inode?.Type != InodeType.Directory ||
                            (component + 1 < record.MountPoint.Count && _mountNamespace.HasMountAt(parent, point)))
                            throw new InvalidDataException("Invalid or hidden dynamic mountpoint.");
                    }
                    if (_mountNamespace.HasMountAt(parent, point)) throw new InvalidDataException("Duplicate dynamic mountpoint.");
                    Mount mount;
                    TmpfsCheckpointRestore? fs = null;
                    if (isProc)
                    {
                        var type = FileSystemRegistry.Get("proc") ?? throw new InvalidOperationException("Procfs is unavailable.");
                        var sb = new ProcSuperBlock(type, DeviceNumbers, MemoryContext, record.ProcOwner == "root" ? this : null);
                        mount = new Mount(sb, sb.Root) { Flags = record.Flags, Source = record.Source, FsType = "proc", Options = record.Options };
                    }
                    else if (bindSource != null)
                    {
                        var bindRoot = bindSource.Root;
                        for (var component = 0; component < record.BindRoot!.Count; component++)
                        {
                            var name = record.BindRoot[component];
                            ValidateMountComponent(name);
                            if (_mountNamespace.HasMountAt(bindSource, bindRoot))
                                throw new InvalidDataException("Hidden bind source path.");
                            bindRoot = LookupCheckpointChild(bindRoot, name);
                        }
                        if (bindRoot.Inode?.Type != InodeType.Directory || _mountNamespace.HasMountAt(bindSource, bindRoot))
                            throw new InvalidDataException("Invalid or hidden bind source root.");
                        mount = new Mount(bindSource.SB, bindRoot) { Flags = record.Flags, Source = record.Source,
                            FsType = record.BindFsType!, Options = record.Options };
                        if (record.BindSourceId is int dynamicSource)
                            result.FilesystemByMountId.TryGetValue(dynamicSource, out fs);
                    }
                    else
                    {
                        var type = FileSystemRegistry.Get("tmpfs") ?? throw new InvalidOperationException("Tmpfs is unavailable.");
                        fs = record.Filesystem!.Restore(type, DeviceNumbers, MemoryContext);
                        result.Filesystems.Add(fs);
                        mount = new Mount(fs.SuperBlock, fs.SuperBlock.Root) { Flags = record.Flags, Source = record.Source, FsType = "tmpfs", Options = record.Options };
                    }
                    try { RegisterMount(mount, parent, point); }
                    catch { mount.Put(); throw; }
                    attached.Add(mount); result.Mounts.Add(record.Id, mount);
                    if (fs != null) result.FilesystemByMountId.Add(record.Id, fs);
                    else if (bootstrapMaps.TryGetValue(mount.SB, out var bootstrapInodes))
                        result.BootstrapInodes.Add(record.Id, bootstrapInodes);
                    pending.RemoveAt(i);
                    i--;
                }
                if (pending.Count == before) throw new InvalidDataException("Cyclic or missing dynamic mount parent.");
            }
            if (snapshot.PtyAllocator is { } pty)
                result.CommitPtyAllocator = () => PtyManager.RestoreEmptyCheckpoint(pty);
            if (deferCommit) result.RollbackMounts = () =>
            {
                for (int i = attached.Count - 1; i >= 0; i--) UnregisterMount(attached[i]);
            };
            else result.Commit();
            return result;
        }
        catch
        {
            for (int i = attached.Count - 1; i >= 0; i--) UnregisterMount(attached[i]);
            result.Dispose(); throw;
        }
    }

    private void ValidateDynamicCheckpointRoot(CheckpointMountBaseline baseline)
    {
        var roots = baseline.Mounts.Where(s => s.Parent == null).ToArray();
        if (roots.Length != 1 || !ReferenceEquals(RootMount, roots[0].Mount) ||
            !ReferenceEquals(ProcessRoot.Mount, RootMount) || !ReferenceEquals(ProcessRoot.Dentry, RootMount?.Root))
            throw new NotSupportedException("Changed mount namespace root is unsupported.");
    }

    private Dictionary<Mount, byte[]> GetCheckpointBaselinePaths(CheckpointMountBaseline baseline)
    {
        var result = new Dictionary<Mount, byte[]>(ReferenceEqualityComparer.Instance);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var state in baseline.Mounts)
        {
            var bytes = GetAbsolutePathBytes(new PathLocation(state.Root, state.Mount));
            if (bytes.Length == 0 || bytes[0] != (byte)'/' || !seen.Add(Convert.ToBase64String(bytes)))
                throw new NotSupportedException("Baseline mount paths are ambiguous.");
            result.Add(state.Mount, bytes);
        }
        return result;
    }

    private List<byte[]> CaptureMountRelativePath(Mount parent, Dentry point)
    {
        var path = new List<byte[]>();
        var current = point;
        var seen = new HashSet<Dentry>(ReferenceEqualityComparer.Instance);
        while (!ReferenceEquals(current, parent.Root))
        {
            if ((!ReferenceEquals(current, point) && _mountNamespace.HasMountAt(parent, current)) ||
                !seen.Add(current) || path.Count >= 256 || current.Parent == null || ReferenceEquals(current.Parent, current))
                throw new NotSupportedException("Mountpoint is not reachable from its parent root.");
            var name = current.Name.Bytes.ToArray(); ValidateMountComponent(name);
            var found = current.Parent.Inode?.Lookup(name);
            if (found?.Inode == null || !SameMountPathInode(found.Inode, current.Inode))
                throw new NotSupportedException("Mountpoint has been unlinked or replaced.");
            path.Add(name); current = current.Parent;
        }
        path.Reverse(); return path;
    }

    private static Dentry LookupCheckpointChild(Dentry parent, byte[] name)
    {
        var inode = parent.Inode ?? throw new InvalidDataException("Missing mount path directory.");
        if (parent.TryGetCachedChild(name, out var cached))
        {
            if (inode.RevalidateCachedChild(parent, name, cached)) return cached;
            _ = parent.TryUncacheChild(name, "CheckpointMount.revalidate", out _);
        }
        var child = inode.Lookup(name) ?? throw new InvalidDataException("Missing mount path component.");
        parent.CacheChild(child, "CheckpointMount.lookup");
        return child;
    }

    private static bool SameMountPathInode(Inode? left, Inode? right)
    {
        if (ReferenceEquals(left, right)) return left != null;
        return left is OverlayInode a && right is OverlayInode b &&
            ReferenceEquals(a.SuperBlock, b.SuperBlock) && (a.UpperInode != null || a.LowerInode != null) &&
            ReferenceEquals(a.UpperInode, b.UpperInode) && ReferenceEquals(a.LowerInode, b.LowerInode);
    }

    private static void ValidateMountComponent(byte[]? name)
    {
        if (name == null || name.Length is 0 or > 255 || name.AsSpan().IndexOf((byte)0) >= 0 ||
            name.AsSpan().IndexOf((byte)'/') >= 0 || FsName.FromBytes(name).IsDotOrDotDot)
            throw new InvalidDataException("Invalid mountpoint component.");
    }
}
