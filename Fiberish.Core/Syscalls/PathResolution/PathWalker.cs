using Fiberish.Auth.Permission;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.VFS;

namespace Fiberish.Syscalls;

/// <summary>
///     Path resolution implementation using the NameData pattern.
///     Equivalent to Linux kernel's path_lookup() family of functions.
/// </summary>
public partial class PathWalker
{
    private static readonly byte[] DotPathBytes = "."u8.ToArray();
    private static readonly byte SlashByte = (byte)'/';
    private readonly SyscallManager _sm;

    /// <summary>
    ///     Creates a new PathWalker instance.
    /// </summary>
    /// <param name="syscallManager">The syscall manager providing VFS context.</param>
    public PathWalker(SyscallManager syscallManager)
    {
        _sm = syscallManager;
    }

    /// <summary>
    ///     Main path resolution entry point. Equivalent to Linux path_lookup().
    /// </summary>
    /// <param name="path">Path to resolve.</param>
    /// <param name="flags">Lookup flags.</param>
    /// <returns>Resolved path location.</returns>
    public PathLocation PathWalk(string path, LookupFlags flags = LookupFlags.FollowSymlink)
    {
        var bytes = FsEncoding.EncodeUtf8(path);
        return PathWalk(bytes, bytes.Length, _sm.CurrentWorkingDirectory, flags);
    }

    /// <summary>
    ///     Path resolution with explicit starting point.
    /// </summary>
    /// <param name="path">Path to resolve.</param>
    /// <param name="startAt">Starting location.</param>
    /// <param name="flags">Lookup flags.</param>
    /// <returns>Resolved path location.</returns>
    public PathLocation PathWalk(string path, PathLocation startAt, LookupFlags flags = LookupFlags.FollowSymlink)
    {
        var bytes = FsEncoding.EncodeUtf8(path);
        return PathWalk(bytes, bytes.Length, startAt, flags);
    }

    /// <summary>
    ///     Resolves a raw byte path relative to the current working directory.
    /// </summary>
    public PathLocation PathWalk(byte[] pathBytes, int pathLength, LookupFlags flags = LookupFlags.FollowSymlink)
    {
        return PathWalk(pathBytes, pathLength, _sm.CurrentWorkingDirectory, flags);
    }

    /// <summary>
    ///     Resolves a raw byte path relative to an explicit starting location.
    /// </summary>
    public PathLocation PathWalk(byte[] pathBytes, int pathLength, PathLocation startAt,
        LookupFlags flags = LookupFlags.FollowSymlink)
    {
        var nd = new NameDataState(startAt, flags);
        if (!PathInit(ref nd, pathBytes, pathLength))
            return PathLocation.None;
        if (!LinkPathWalk(ref nd))
            return PathLocation.None;
        return nd.Path;
    }

    /// <summary>
    ///     Path resolution with optional starting point.
    /// </summary>
    /// <param name="path">Path to resolve.</param>
    /// <param name="startAt">Starting location, or null for cwd.</param>
    /// <param name="followLink">Whether to follow symlinks on the final component.</param>
    /// <returns>Resolved path location.</returns>
    public PathLocation PathWalk(string path, PathLocation? startAt = null, bool followLink = true)
    {
        var flags = followLink ? LookupFlags.FollowSymlink : LookupFlags.None;
        var start = startAt ?? _sm.CurrentWorkingDirectory;
        var bytes = FsEncoding.EncodeUtf8(path);
        return PathWalk(bytes, bytes.Length, start, flags);
    }

    /// <summary>
    ///     Full path resolution with NameData for advanced use cases.
    ///     Returns the NameData with full resolution state including the last component.
    /// </summary>
    public NameData PathWalkWithData(string path, LookupFlags flags = LookupFlags.FollowSymlink)
    {
        var bytes = FsEncoding.EncodeUtf8(path);
        return PathWalkWithData(bytes, bytes.Length, null, flags);
    }

    /// <summary>
    ///     Full path resolution with NameData and explicit starting point.
    /// </summary>
    public NameData PathWalkWithData(string path, PathLocation? startAt, LookupFlags flags = LookupFlags.FollowSymlink)
    {
        var bytes = FsEncoding.EncodeUtf8(path);
        return PathWalkWithData(bytes, bytes.Length, startAt, flags);
    }

    /// <summary>
    ///     Full path resolution using a raw byte path buffer.
    /// </summary>
    public NameData PathWalkWithData(byte[] pathBytes, int pathLength, PathLocation? startAt,
        LookupFlags flags = LookupFlags.FollowSymlink)
    {
        return new NameData(PathWalkState(pathBytes, pathLength, startAt, flags));
    }

    internal NameDataState PathWalkState(byte[] pathBytes, int pathLength, PathLocation? startAt,
        LookupFlags flags = LookupFlags.FollowSymlink)
    {
        var nd = new NameDataState(startAt ?? _sm.CurrentWorkingDirectory, flags);
        if (!PathInit(ref nd, pathBytes, pathLength))
            return nd;
        LinkPathWalk(ref nd);
        return nd;
    }

#if FIBER_AARCH64_SMP
    internal NameDataState WalkCachedReadlink(byte[] pathBytes, int pathLength, PathLocation startAt)
    {
        var nd = new NameDataState(startAt, LookupFlags.None) { CachedOnly = true };
        if (PathInit(ref nd, pathBytes, pathLength)) LinkPathWalk(ref nd);
        return nd;
    }

    internal static bool IsStableCachedPathInode(Inode? inode)
    {
        if (IsLocalCachedBacking(inode)) return true;
        if (inode is not OverlayInode overlay || overlay.GetType() != typeof(OverlayInode) ||
            overlay.SuperBlock is not OverlaySuperBlock { SupportsCachedPathReads: true })
            return false;

        // These filesystems inherit the inert cached-child revalidator. For an
        // overlay, check its live node also in case supplied roots differ.
        var upper = overlay.UpperInode;
        if (upper != null && !IsLocalCachedBacking(upper)) return false;
        var lowers = overlay.LowerDentries;
        for (var index = 0; index < lowers.Count; ++index)
            if (!IsLocalCachedBacking(lowers[index].Inode)) return false;
        return upper != null || lowers.Count != 0;
    }

    private static bool IsLocalCachedBacking(Inode? inode) =>
        inode?.GetType() is { } type && (type == typeof(LayerInode) || type == typeof(TmpfsInode));
#endif

    /// <summary>
    ///     Lookup for create operations using a raw byte path.
    /// </summary>
    public (PathLocation parent, FsName name, int error) PathWalkForCreate(byte[] pathBytes, int pathLength)
    {
        return PathWalkForCreate(pathBytes, pathLength, null);
    }

    /// <summary>
    ///     Lookup for create operations using a raw byte path and explicit starting point.
    /// </summary>
    public (PathLocation parent, FsName name, int error) PathWalkForCreate(byte[] pathBytes, int pathLength,
        PathLocation? startAt, LookupFlags extraFlags = LookupFlags.None)
    {
        return PrepareCreate(pathBytes, pathLength, startAt, extraFlags);
    }

    /// <summary>
    ///     Lookup for create operations - returns parent directory and final name.
    /// </summary>
    /// <param name="path">Path to resolve.</param>
    /// <returns>Tuple of (parent location, final name, error code).</returns>
    public (PathLocation parent, FsName name, int error) PathWalkForCreate(string path)
    {
        return PathWalkForCreate(path, null);
    }

    /// <summary>
    ///     Lookup for create operations with explicit starting point.
    /// </summary>
    public (PathLocation parent, FsName name, int error) PathWalkForCreate(string path, PathLocation? startAt)
    {
        var bytes = FsEncoding.EncodeUtf8(path);
        return PrepareCreate(bytes, bytes.Length, startAt);
    }

    /// <summary>
    ///     Initialize path resolution. Equivalent to Linux path_init().
    ///     Sets up the starting point based on path type (absolute or relative).
    /// </summary>
    public bool PathInit(NameData nd, byte[] pathBytes, int pathLength) =>
        PathInit(ref nd.State, pathBytes, pathLength);

    private bool PathInit(ref NameDataState nd, byte[] pathBytes, int pathLength)
    {
        if (pathBytes == null || pathLength <= 0)
            return nd.SetError(-(int)Errno.ENOENT);

        var validationError = ValidatePath(pathBytes, pathLength);
        if (validationError != 0)
            return nd.SetError(validationError);

        nd.PathBytes = pathBytes;
        nd.PathLength = pathLength;
        nd.PathPosition = 0;
        nd.LastName = null;
        nd.LastType = LastType.None;

        if (pathBytes[0] == SlashByte)
        {
            nd.Path = _sm.ProcessRoot;
            nd.PathPosition = 1;
        }
        else if (!nd.IsValid)
        {
            return nd.SetError(-(int)Errno.ENOENT);
        }

        return nd.IsValid;
    }

    /// <summary>
    ///     Walk through path components. Equivalent to Linux link_path_walk().
    /// </summary>
    public bool LinkPathWalk(NameData nd) =>
        LinkPathWalk(ref nd.State);

    private bool EnsureFuseInodeReady(ref NameDataState nd, Inode? inode)
    {
        if (inode is not FuseInode fuse || _sm.CurrentTask is not { } task)
            return true;
        if (!fuse.Allows(task))
            return nd.SetError(-(int)Errno.EACCES);
#if FIBER_AARCH64_SMP
        if (nd.CachedOnly)
            return nd.DeferToOwner();
#endif
        if (FuseQueryScope.Current != null)
        {
            var rc = fuse.RefreshPath(task);
            if (rc != 0)
                return nd.SetError(rc);
        }

        return true;
    }


    /// <summary>
    ///     Walk a single path component. Equivalent to Linux walk_component().
    /// </summary>
    public bool WalkComponent(NameData nd, ReadOnlySpan<byte> name, bool isLast) =>
        WalkComponent(ref nd.State, name, isLast);


    /// <summary>
    ///     Handle <c>..</c> traversal. Equivalent to Linux handle_dots().
    /// </summary>
    public bool HandleDotDot(NameData nd) =>
        HandleDotDot(ref nd.State);


    /// <summary>
    ///     Follow a symbolic link. Equivalent to Linux follow_symlink().
    /// </summary>
    public bool FollowSymlink(NameData nd, Dentry symlink, Mount? currentMount, FiberTask? task = null,
        bool forceFollowFinal = false) =>
        FollowSymlink(ref nd.State, symlink, currentMount, task, forceFollowFinal);


    /// <summary>
    ///     Handle the final component for create operations.
    ///     Returns the parent directory and the raw name to create.
    /// </summary>
    public (PathLocation parent, FsName name, int error) PrepareCreate(byte[] pathBytes, int pathLength,
        PathLocation? startAt = null, LookupFlags extraFlags = LookupFlags.None)
    {
        if (pathBytes == null || pathLength <= 0)
            return (PathLocation.None, FsName.Empty, -(int)Errno.ENOENT);

        if (pathLength >= LinuxConstants.PathMax) return (PathLocation.None, FsName.Empty, -(int)Errno.ENAMETOOLONG);
        var error = NativePathParts.Split(pathBytes, pathLength, out var lastSlash, out var end);
        if (error != 0) return (PathLocation.None, FsName.Empty, error);
        var nameSpan = pathBytes.AsSpan(lastSlash + 1, end - lastSlash - 1);
        var parentBytes = lastSlash switch
        {
            -1 => (DotPathBytes, DotPathBytes.Length),
            0 => (pathBytes, 1),
            _ => (pathBytes, lastSlash)
        };

        var parentLookup = PathWalkState(parentBytes.Item1, parentBytes.Item2, startAt,
            LookupFlags.FollowSymlink | LookupFlags.Directory | extraFlags);

        if (parentLookup.HasError)
            return (PathLocation.None, FsName.FromBytes(nameSpan), parentLookup.ErrorCode);

        var parentLoc = parentLookup.Path;
        if (!parentLoc.IsValid)
            return (PathLocation.None, FsName.FromBytes(nameSpan), -(int)Errno.ENOENT);
        if (parentLoc.Dentry?.Inode?.Type != InodeType.Directory)
            return (PathLocation.None, FsName.FromBytes(nameSpan), -(int)Errno.ENOTDIR);

        var currentTask = _sm.CurrentTask;
        if (currentTask != null)
        {
            if (parentLoc.Dentry.Inode is HostInode hostInode)
                hostInode.RefreshProjectedMetadata(currentTask.Process.EUID, currentTask.Process.EGID);

            var accessRc = DacPolicy.CheckPathAccess(
                currentTask.Process,
                parentLoc.Dentry.Inode,
                AccessMode.MayWrite | AccessMode.MayExec,
                true);
            if (accessRc != 0)
                return (PathLocation.None, FsName.FromBytes(nameSpan), accessRc);
        }

        return (parentLoc, FsName.FromBytes(nameSpan), 0);
    }

    /// <summary>
    ///     Validate a raw path buffer for pathname and component length limits.
    /// </summary>
    private static int ValidatePath(byte[] pathBytes, int pathLength)
    {
        if (pathLength >= LinuxConstants.PathMax)
            return -(int)Errno.ENAMETOOLONG;

        return NativePathParts.Validate(pathBytes, pathLength);
    }
}
