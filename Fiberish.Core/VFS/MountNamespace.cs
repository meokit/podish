using System.Runtime.CompilerServices;
using Fiberish.Syscalls;

namespace Fiberish.VFS;

/// <summary>
///     Represents a mount namespace containing all mounts and their lookup hash.
///     This class encapsulates both the list of mounts and the hash table for efficient lookup,
///     making it easy to share or clone the entire mount namespace.
/// </summary>
public class MountNamespace
{
    /// <summary>
    ///     Hash-based lookup for child mounts: (parent_mount, mount_point_dentry) -> child_mount.
    ///     Equivalent to Linux's mount hash table.
    /// </summary>
    private readonly NativeMountIndex _index = new();
    private readonly Lock _gate = new();
    private readonly PollNotificationQueue _pollNotifications = new();
    internal long Event { get { lock (_gate) return _index.Event; } }

    internal IDisposable SubscribePoll(IReadyDispatcher dispatcher, Func<short, bool> notify, short interests,
        bool exclusive) => _pollNotifications.Subscribe(dispatcher, notify, interests, exclusive);

    internal void NotifyChanged()
    {
        lock (_gate) IncrementEvent();
        _pollNotifications.Signal(PollEvents.POLLPRI | PollEvents.POLLERR);
    }

    private void IncrementEvent()
    {
        _index.Notify();
    }
    private Mount? _rootMount;

    /// <summary>
    ///     The root mount (for the filesystem namespace).
    /// </summary>
    public Mount? RootMount
    {
        get
        {
            using (EnterNamespaceScope())
            {
                return _rootMount?.Id == _index.Root ? _rootMount : null;
            }
        }
        set
        {
            using (EnterNamespaceScope())
            {
                _rootMount = value;
                _index.Root = value?.Id ?? 0;
            }
        }
    }

    /// <summary>
    ///     Gets read-only view of all mounts in this namespace.
    /// </summary>
    public IReadOnlyList<Mount> Mounts
    {
        get
        {
            using (EnterNamespaceScope())
            {
                return MountSnapshot();
            }
        }
    }

    public int RefCount { get { lock (_gate) return _index.Refs; } }

    /// <summary>
    ///     Gets the number of mounts in this namespace.
    /// </summary>
    public int Count
    {
        get
        {
            using (EnterNamespaceScope())
            {
                return MountCount;
            }
        }
    }

    private int MountCount => _index.Count;
    private Mount[] MountSnapshot() => _index.Snapshot();
    private bool ContainsMount(Mount mount) => _index.Contains(mount);
    private Mount? FindMountCore(Mount? parent, Dentry dentry) => _index.Find(parent, dentry);
    private bool HasMountAtCore(Mount? parent, Dentry dentry) => FindMountCore(parent, dentry) != null;
    private void AddMount(Mount mount, Mount? parent, Dentry point) => _index.Add(mount, parent, point);
    private void RemoveMount(Mount mount, Mount? parent, Dentry? point) => _index.Remove(mount);

    private Lock.Scope EnterNamespaceScope([CallerMemberName] string? caller = null)
    {
        return _gate.EnterScope();
    }

    /// <summary>
    ///     Registers a mount in the namespace and attaches it to a mount point.
    /// </summary>
    public void RegisterMount(Mount mount, Mount? parent, Dentry mountPoint)
    {
        if (!TryRegisterMount(mount, parent, mountPoint))
            throw new InvalidOperationException("Mount location or mount instance is already registered");
    }

    internal bool TryRegisterMount(Mount mount, Mount? parent, Dentry mountPoint)
    {
        using (EnterNamespaceScope())
        {
            var action = _index.PrepareRegister(mount, parent, mountPoint);
            if (action == 0) return false;
            if (action == 2 && !mount.TryAttach(mountPoint, parent)) return false;

            // Mount namespace owns one reference while attached.
            mount.Get();

            AddMount(mount, parent, mountPoint);
        }
        _pollNotifications.Signal(PollEvents.POLLPRI | PollEvents.POLLERR);
        return true;
    }

    /// <summary>
    ///     Unregisters a mount from the namespace and detaches it.
    /// </summary>
    public void UnregisterMount(Mount mount)
    {
        using (EnterNamespaceScope())
        {
            if (!ContainsMount(mount)) return;
            var parent = mount.Parent;
            var mountPoint = mount.MountPoint;

            mount.Detach();
            RemoveMount(mount, parent, mountPoint);

            // Drop mount namespace ownership.
            mount.Put();
            IncrementEvent();
        }
        _pollNotifications.Signal(PollEvents.POLLPRI | PollEvents.POLLERR);
    }

    /// <summary>
    ///     Find a child mount at the given dentry in the parent mount.
    /// </summary>
    public Mount? FindMount(Mount? parent, Dentry dentry)
    {
        using (EnterNamespaceScope())
        {
            return FindMountCore(parent, dentry);
        }
    }

    /// <summary>
    ///     Checks if a mount exists at the given location.
    /// </summary>
    public bool HasMountAt(Mount? parent, Dentry dentry)
    {
        using (EnterNamespaceScope())
        {
            return HasMountAtCore(parent, dentry);
        }
    }

    /// <summary>
    ///     Creates a shallow copy of this namespace for sharing between processes.
    ///     The mounts themselves are shared (not cloned).
    /// </summary>
    public MountNamespace Share()
    {
        Get();
        return this;
    }

    /// <summary>
    ///     Gets an enumerator for iterating over all mounts.
    /// </summary>
    public List<Mount>.Enumerator GetEnumerator()
    {
        using (EnterNamespaceScope())
        {
            return MountSnapshot().ToList().GetEnumerator();
        }
    }

    /// <summary>
    ///     Builds the absolute path for a mount by traversing the mount hierarchy.
    /// </summary>
    private static string BuildMountPath(Mount mount)
    {
        using var path = new NativeMountPath();
        var current = mount;
        while (current != null)
        {
            var mountPoint = current.MountPoint;
            if (mountPoint == null) { path.Push(""); break; }
            if (mountPoint.Name != "/") path.Push(mountPoint.Name.ToString());
            current = current.Parent;
        }
        return path.Finish();
    }

    /// <summary>
    ///     Generates mount info list for /proc/mounts.
    ///     This is dynamically generated from the current mount state.
    /// </summary>
    public IEnumerable<(string Source, string Target, string FsType, string Options)> GetMountInfos()
    {
        List<Mount> mountsSnapshot;
        using (EnterNamespaceScope())
        {
            mountsSnapshot = MountSnapshot().ToList();
        }

        foreach (var mount in mountsSnapshot)
        {
            var target = BuildMountPath(mount);
            yield return (mount.Source ?? "none", target, mount.FsType ?? "unknown", mount.Options ?? "rw");
        }
    }

    public IEnumerable<MountInfoEntry> GetMountInfoEntries()
    {
        List<Mount> mountsSnapshot;
        using (EnterNamespaceScope())
        {
            mountsSnapshot = MountSnapshot().ToList();
        }

        foreach (var mount in mountsSnapshot)
        {
            var target = BuildMountPath(mount);
            var parentId = mount.Parent?.Id ?? 0;
            var dev = mount.Root?.Inode?.Dev ?? mount.Root?.SuperBlock?.Dev ?? 0;
            yield return new MountInfoEntry(
                mount.Id,
                parentId,
                dev,
                mount.Source ?? "none",
                target,
                mount.FsType ?? "unknown",
                mount.Options ?? "rw");
        }
    }

    internal IEnumerable<MountInfoEntry> GetMountInfoEntries(PathLocation root)
    {
        lock (_gate)
        {
            var entries = new List<MountInfoEntry>();
            foreach (var mount in MountSnapshot())
            {
                var containsRoot = ReferenceEquals(mount, root.Mount);
                var target = "/";
                if (!containsRoot && !TryBuildPath(new PathLocation(mount.Root, mount), root, out target)) continue;
                entries.Add(new MountInfoEntry(mount.Id, mount.Parent?.Id ?? 0,
                    mount.Root.Inode?.Dev ?? mount.SB.Dev,
                    mount.Source ?? "none", target, mount.FsType ?? "unknown", mount.Options ?? "rw",
                    BuildFileSystemRoot(containsRoot ? root.Dentry! : mount.Root, mount.SB.Root)));
            }
            return entries;
        }
    }

    private static string BuildFileSystemRoot(Dentry dentry, Dentry fsRoot)
    {
        using var path = new NativeMountPath();
        while (NativeMountPath.Step(false, true, ReferenceEquals(dentry, fsRoot), false, false,
                   dentry.Parent != null, ReferenceEquals(dentry.Parent, dentry)) == 1)
        {
            path.Push(dentry.Name.ToString());
            dentry = dentry.Parent!;
        }
        return path.Finish();
    }

    private static bool TryBuildPath(PathLocation location, PathLocation root, out string path)
    {
        using var builder = new NativeMountPath();
        var dentry = location.Dentry;
        var mount = location.Mount;
        while (true)
        {
            var action = NativeMountPath.Step(true, dentry != null,
                ReferenceEquals(dentry, root.Dentry) && ReferenceEquals(mount, root.Mount),
                dentry != null && mount != null && ReferenceEquals(dentry, mount.Root), mount?.Parent != null,
                dentry?.Parent != null, dentry != null && ReferenceEquals(dentry.Parent, dentry));
            if (action == 0) { path = builder.Finish(); return true; }
            if (action < 0) { path = string.Empty; return false; }
            if (action == 2) { dentry = mount!.MountPoint; mount = mount.Parent; continue; }
            builder.Push(dentry!.Name.ToString());
            dentry = dentry.Parent;
        }
    }

    public void Get()
    {
        lock (_gate)
            if (_index.Ref(1) < 0) throw new InvalidOperationException("Mount namespace cannot be retained");
    }

    public void Put()
    {
        lock (_gate)
        {
            var remaining = _index.Ref(-1);
            if (remaining < 0) throw new InvalidOperationException("Mount namespace reference underflow");
            if (remaining > 0) return;
        }

        List<Mount> mountsToRelease;
        using (EnterNamespaceScope())
        {
            mountsToRelease = MountSnapshot().ToList();
        }

        foreach (var mount in mountsToRelease)
            UnregisterMount(mount);

        using (EnterNamespaceScope())
        {
            _rootMount = null;
            _index.Root = 0;
        }
    }

    public readonly record struct MountInfoEntry(
        long Id,
        long ParentId,
        uint Dev,
        string Source,
        string Target,
        string FsType,
        string Options,
        string Root = "/");

}
