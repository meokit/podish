using Fiberish.Native;

namespace Fiberish.VFS;

/// <summary>
///     Represents an instance of a filesystem attached at a specific location
///     or stored as a detached tree (for open_tree/move_mount support).
/// </summary>
public class Mount
{
#if FIBER_NATIVE_KERNEL
    private readonly NativeMountState _nativeState = new();
#else
    private static long _nextId;
    private int _refCount;
    private uint _flags;
#endif

    public Mount(SuperBlock sb, Dentry root, Dentry? mountPoint = null, Mount? parent = null)
    {
#if !FIBER_NATIVE_KERNEL
        Id = Interlocked.Increment(ref _nextId);
#endif
        SB = sb;
        Root = root;
        sb.Get();
        root.Get("Mount.ctor");
        try
        {
            if (mountPoint != null)
                Attach(mountPoint, parent);
        }
        catch
        {
            root.Put("Mount.ctor.rollback");
            sb.Put();
            throw;
        }
    }

    /// <summary>
    ///     Unique identifier for this mount instance.
    /// </summary>
#if FIBER_NATIVE_KERNEL
    public long Id => _nativeState.Id;
#else
    public long Id { get; }
#endif

    /// <summary>
    ///     The mounted filesystem's superblock.
    /// </summary>
    public SuperBlock SB { get; }

    /// <summary>
    ///     The root dentry of this mount (usually SB.Root, but can be a subtree for bind mounts).
    /// </summary>
    public Dentry Root { get; }

    /// <summary>
    ///     The dentry in the parent filesystem where this mount is attached.
    ///     Null if this is a detached mount (created by open_tree with OPEN_TREE_CLONE).
    /// </summary>
    public Dentry? MountPoint { get; private set; }

    /// <summary>
    ///     The parent mount (for path resolution traversal).
    ///     Null for the root mount.
    /// </summary>
    public Mount? Parent { get; private set; }

    /// <summary>
    ///     Mount-specific flags (e.g., MS_RDONLY).
    /// </summary>
    public uint Flags
    {
#if FIBER_NATIVE_KERNEL
        get => _nativeState.Flags | (SB is LayerSuperBlock ? LinuxConstants.MS_RDONLY : 0u);
        set => _nativeState.Flags = value;
#else
        get => _flags | (SB is LayerSuperBlock ? LinuxConstants.MS_RDONLY : 0u);
        set => _flags = value;
#endif
    }

    /// <summary>
    ///     Source path for this mount (e.g., device name or "none").
    /// </summary>
    public string Source { get; set; } = "none";

    /// <summary>
    ///     Filesystem type name.
    /// </summary>
    public string FsType { get; set; } = "none";

    /// <summary>
    ///     Mount options string.
    /// </summary>
    public string Options { get; set; } = "";

    /// <summary>
    ///     Whether this mount is currently attached to the directory tree.
    /// </summary>
#if FIBER_NATIVE_KERNEL
    public bool IsAttached => _nativeState.IsAttached;
#else
    public bool IsAttached => MountPoint != null;
#endif

#if FIBER_NATIVE_KERNEL
    public int RefCount => _nativeState.Refs;
#else
    public int RefCount => Volatile.Read(ref _refCount);
#endif

    /// <summary>
    ///     Whether this mount is read-only.
    /// </summary>
    public bool IsReadOnly => (Flags & LinuxConstants.MS_RDONLY) != 0;

    /// <summary>
    ///     Check if write operation is allowed on this mount.
    ///     Similar to Linux kernel's mnt_want_write().
    /// </summary>
    /// <returns>0 if allowed, -EROFS if read-only</returns>
    public int WantWrite()
    {
        if (IsReadOnly)
            return -(int)Errno.EROFS;
        return 0;
    }

    /// <summary>
    ///     Attach this mount to a dentry in the parent filesystem.
    /// </summary>
    public void Attach(Dentry mountPoint, Mount? parent)
    {
        if (!TryAttach(mountPoint, parent))
            throw new InvalidOperationException("Mount is already attached or the mount point is busy");
    }

    internal bool TryAttach(Dentry mountPoint, Mount? parent)
    {
#if FIBER_NATIVE_KERNEL
        if (!_nativeState.BeginAttach()) return false;
        var attached = false;
        try
        {
            using var cacheScope = mountPoint.SuperBlock.Lock.EnterScope();
            if (mountPoint.IsRenaming) return false;
#else
        if (IsAttached) return false;
#endif
            if (mountPoint.Parent != null && !ReferenceEquals(mountPoint.Parent, mountPoint))
                mountPoint.Parent.CacheChild(mountPoint, "Mount.Attach.ensure-hashed");
            mountPoint.Get("Mount.Attach.mount-pin");
            try { mountPoint.AddMountPin(); }
            catch
            {
                mountPoint.Put("Mount.Attach.rollback");
                throw;
            }
            MountPoint = mountPoint;
            Parent = parent;
#if FIBER_NATIVE_KERNEL
            attached = true;
#endif
            return true;
#if FIBER_NATIVE_KERNEL
        }
        finally { _nativeState.FinishAttach(attached); }
#endif
    }

    /// <summary>
    ///     Detach this mount from the directory tree.
    /// </summary>
    public void Detach()
    {
        var mountPoint = MountPoint;
        if (mountPoint == null) return;
#if FIBER_NATIVE_KERNEL
        if (!_nativeState.BeginDetach()) return;
        try
        {
            using var cacheScope = mountPoint.SuperBlock.Lock.EnterScope();
#endif
            MountPoint = null;
            Parent = null;
            mountPoint.RemoveMountPin();
            mountPoint.Put("Mount.Detach.mount-unpin");
#if FIBER_NATIVE_KERNEL
        }
        finally { _nativeState.FinishDetach(); }
#endif
    }

    /// <summary>
    ///     Increment reference count.
    /// </summary>
    public void Get()
    {
#if FIBER_NATIVE_KERNEL
        if (_nativeState.Ref(1) < 0) throw new InvalidOperationException("Mount cannot be retained");
#else
        Interlocked.Increment(ref _refCount);
#endif
    }

    /// <summary>
    ///     Decrement reference count and release resources if zero.
    /// </summary>
    public void Put()
    {
#if FIBER_NATIVE_KERNEL
        var remaining = _nativeState.Ref(-1);
        if (remaining < 0) throw new InvalidOperationException("Mount reference underflow");
        if (remaining > 0) return;
#else
        if (Interlocked.Decrement(ref _refCount) > 0) return;
#endif

        // Release resources
        Detach();
        SB.Put();
        Root.Put("Mount.Put");
    }

#if FIBER_NATIVE_KERNEL
    internal void PinFile()
    {
        if (_nativeState.FileRef(1) < 0) throw new InvalidOperationException("Mount cannot be retained");
    }
    internal void UnpinFile()
    {
        var remaining = _nativeState.FileRef(-1);
        if (remaining < 0) throw new InvalidOperationException("Mount file reference underflow");
        if (remaining > 0) return;
        Detach();
        SB.Put();
        Root.Put("Mount.UnpinFile");
    }
#endif

    /// <summary>
    ///     Create a clone of this mount for OPEN_TREE_CLONE.
    ///     If subtree is provided, creates a bind mount with that subtree as root.
    /// </summary>
    public Mount Clone(Dentry? subtree = null)
    {
        var root = subtree ?? Root;
        var clone = new Mount(SB, root)
        {
            Flags = Flags,
            Source = Source,
            FsType = FsType,
            Options = Options
        };
        return clone;
    }

    public override string ToString()
    {
        var target = MountPoint != null ? $" at {MountPoint.Name}" : " (detached)";
        return $"Mount[{Id}]: {Source} on {FsType}{target}";
    }
}
