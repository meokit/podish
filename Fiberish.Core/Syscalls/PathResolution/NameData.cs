using Fiberish.Native;
using Fiberish.VFS;

namespace Fiberish.Syscalls;

/// <summary>
///     Path resolution state container, equivalent to Linux kernel's struct nameidata.
///     Maintains state during path walking including current location,
///     symlink recursion tracking, and lookup intent.
/// </summary>
public class NameData
{
    /// <summary>
    ///     Maximum symlink recursion depth (Linux default is 40).
    /// </summary>
    public const int MaxSymlinkDepth = LinuxConstants.MaxSymlinkDepth;

    internal NameDataState State;

    /// <summary>
    ///     Creates a new NameData with the specified starting location.
    /// </summary>
    /// <param name="start">Starting path location.</param>
    /// <param name="flags">Lookup flags.</param>
    public NameData(PathLocation start, LookupFlags flags = LookupFlags.FollowSymlink)
    {
        State = new NameDataState(start, flags);
    }

    internal NameData(NameDataState state)
    {
        State = state;
    }

    /// <summary>
    ///     Current path location (dentry + mount).
    /// </summary>
    public PathLocation Path
    {
        get => State.Path;
        set => State.Path = value;
    }

    /// <summary>
    ///     The last component name encountered during path resolution.
    ///     Used for create operations to expose the raw filename component.
    /// </summary>
    public FsName? LastName
    {
        get => State.LastName;
        set => State.LastName = value;
    }

    /// <summary>
    ///     Type of the last path component.
    /// </summary>
    public LastType LastType
    {
        get => State.LastType;
        set => State.LastType = value;
    }

    /// <summary>
    ///     Flags controlling lookup behavior.
    /// </summary>
    public LookupFlags Flags
    {
        get => State.Flags;
        set => State.Flags = value;
    }

    /// <summary>
    ///     Current symlink recursion depth.
    /// </summary>
    public int Depth
    {
        get => State.Depth;
        set => State.Depth = value;
    }

    /// <summary>
    ///     Total number of symlinks traversed.
    /// </summary>
    public int TotalLinkCount
    {
        get => State.TotalLinkCount;
        set => State.TotalLinkCount = value;
    }

    /// <summary>
    ///     Raw path bytes currently being resolved.
    /// </summary>
    public byte[] PathBytes
    {
        get => State.PathBytes;
        set => State.PathBytes = value;
    }

    /// <summary>
    ///     Effective length within <see cref="PathBytes" /> to consider during lookup.
    /// </summary>
    public int PathLength
    {
        get => State.PathLength;
        set => State.PathLength = value;
    }

    /// <summary>
    ///     Current byte position in the active path buffer.
    /// </summary>
    public int PathPosition
    {
        get => State.PathPosition;
        set => State.PathPosition = value;
    }

    /// <summary>
    ///     Error code if resolution failed (negative errno).
    /// </summary>
    public int ErrorCode
    {
        get => State.ErrorCode;
        set => State.ErrorCode = value;
    }

    /// <summary>
    ///     Whether resolution encountered an error.
    /// </summary>
    public bool HasError => ErrorCode != 0;

#if FIBER_AARCH64_SMP
    internal bool CachedOnly { get => State.CachedOnly; init => State.CachedOnly = value; }
    internal bool NeedsOwner => State.NeedsOwner;

    internal bool DeferToOwner()
    {
        return State.DeferToOwner();
    }
#endif

    /// <summary>
    ///     Current dentry in path resolution.
    /// </summary>
    public Dentry? Dentry => Path.Dentry;

    /// <summary>
    ///     Current mount in path resolution.
    /// </summary>
    public Mount? Mount => Path.Mount;

    /// <summary>
    ///     Whether the current path location is valid.
    /// </summary>
    public bool IsValid => Path.IsValid;

    /// <summary>
    ///     Whether resolution has reached the end of the active path buffer.
    /// </summary>
    public bool IsAtEnd => PathPosition >= PathLength;

    /// <summary>
    ///     Creates a NameData for create operations.
    /// </summary>
    public static NameData ForCreate(PathLocation start)
    {
        return new NameData(start, LookupFlags.FollowSymlink | LookupFlags.Create | LookupFlags.Parent);
    }

    /// <summary>
    ///     Creates a NameData for directory lookup.
    /// </summary>
    public static NameData ForDirectory(PathLocation start)
    {
        return new NameData(start, LookupFlags.FollowSymlink | LookupFlags.Directory);
    }

    /// <summary>
    ///     Creates a NameData that doesn't follow symlinks on the final component.
    /// </summary>
    public static NameData ForNoFollow(PathLocation start)
    {
        return new NameData(start, LookupFlags.None);
    }

    /// <summary>
    ///     Sets an error and returns false for convenient error handling.
    /// </summary>
    public bool SetError(int errno)
    {
        return State.SetError(errno);
    }

    /// <summary>
    ///     Resets the state for a new path resolution.
    /// </summary>
    public void Reset()
    {
        State.Reset();
    }
}

// A synchronous walk needs no separately allocated state object. Public
// NameData keeps its original reference semantics and wraps this same state.
internal struct NameDataState(PathLocation start, LookupFlags flags)
{
    public PathLocation Path = start;
    public LookupFlags Flags = flags;
    public FsName? LastName;
    public LastType LastType = LastType.None;
    public int Depth;
    public int TotalLinkCount;
    public byte[] PathBytes = Array.Empty<byte>();
    public int PathLength;
    public int PathPosition;
    public int ErrorCode;
#if FIBER_NATIVE_KERNEL
    public bool MissingFinal;
#endif

    public readonly bool HasError => ErrorCode != 0;
    public readonly Dentry? Dentry => Path.Dentry;
    public readonly Mount? Mount => Path.Mount;
    public readonly bool IsValid => Path.IsValid;

#if FIBER_AARCH64_SMP
    internal bool CachedOnly;
    internal bool NeedsOwner;

    internal bool DeferToOwner()
    {
        NeedsOwner = true;
        return false;
    }
#endif

    public bool SetError(int errno)
    {
        ErrorCode = errno;
        return false;
    }

    public void Reset()
    {
        LastName = null;
        LastType = LastType.None;
        Depth = 0;
        TotalLinkCount = 0;
        PathBytes = Array.Empty<byte>();
        PathLength = 0;
        PathPosition = 0;
        ErrorCode = 0;
#if FIBER_NATIVE_KERNEL
        MissingFinal = false;
#endif
#if FIBER_AARCH64_SMP
        NeedsOwner = false;
#endif
    }
}
