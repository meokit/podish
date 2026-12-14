using System.Runtime.CompilerServices;
using Fiberish.Core;
using Fiberish.Diagnostics;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.SilkFS;

// needed for SyscallManager Access if required, but maybe not directly here yet

namespace Fiberish.VFS;

public class OverlayFileSystem : FileSystem
{
    public OverlayFileSystem(DeviceNumberManager? devManager = null, MemoryRuntimeContext? memoryContext = null)
        : base(devManager, memoryContext)
    {
        Name = "overlay";
    }

    public override SuperBlock ReadSuper(FileSystemType fsType, int flags, string devName, object? data)
    {
        // data should contain "lowerdir=...,upperdir=...,workdir=..."
        // but for our initial implementation we might simplify or expect pre-resolved dentries passed via data if possible,
        // OR we rely on string paths and use a helper to resolve them.
        // However, standard mount passes a string.
        // To resolve paths, we need a context. But FileSystem.ReadSuper is generic.
        // Typically in Linux mount(2) happens in kernel context.
        // Here we might need to cheat and assume 'data' contains resolved dentries or we parse strings using a global context?
        // Actually, SyscallHandlers.SysMount resolves the dentries. But standard mount(2) passes string options.
        // Let's assume for now we receive a special configuration object or string.

        // BETTER APPROACH: SyscallHandlers.SysMount parses the options and looks up the paths using the current process context,
        // then passes the resolved Dentries to ReadSuper via the `data` object.

        if (data is not OverlayMountOptions options)
            throw new ArgumentException("OverlayFS requires OverlayMountOptions in data");

        var lowers = options.Lowers?.Where(l => l != null).ToList() ?? [];
        if (lowers.Count == 0 && options.Lower != null) lowers.Add(options.Lower);
        if (lowers.Count == 0 && options.LowerRoots != null)
            lowers.AddRange(options.LowerRoots.Select(r => r.SuperBlock).Where(sb => sb != null).Distinct());
        if (lowers.Count == 0)
            throw new ArgumentException("OverlayFS requires at least one lower superblock");
        var upper = options.Upper ?? options.UpperRoot?.SuperBlock;
        if (upper == null)
            throw new ArgumentException("OverlayFS requires an upper layer");

        var sb = new OverlaySuperBlock(fsType, lowers, upper, DevManager, MemoryContext);
        var lowerRoots = options.LowerRoots?.Where(r => r != null).ToList() ??
                         lowers.Select(l => l.Root).Where(r => r != null).ToList();
        var upperRoot = options.UpperRoot ?? upper.Root;
        sb.Root = new Dentry(FsName.Empty, new OverlayInode(sb, lowerRoots!, upperRoot), null, sb);
        sb.Root.Parent = sb.Root;

        return sb;
    }
}

public class OverlayMountOptions
{
    public SuperBlock? Lower { get; set; }
    public IReadOnlyList<SuperBlock>? Lowers { get; set; }
    public SuperBlock? Upper { get; set; }
    public IReadOnlyList<Dentry>? LowerRoots { get; set; }
    public Dentry? UpperRoot { get; set; }
}

public readonly record struct InodeKey(uint Dev, ulong Ino);

public class OverlaySuperBlock : SuperBlock
{
    // Readers see the old namespace until a synchronous upper edit commits.
    // Async lower reads always run outside this gate.
    internal object NamespaceGate { get; } = new();

    private readonly Dictionary<InodeKey, OverlayFileLockState> _flocks = new();
    private readonly object _flockSync = new();
    private readonly Dictionary<OverlayNodeStateKey, OverlayNodeState> _nodeStates = new();
    private readonly Dictionary<InodeKey, FileLockState> _fileLocks = new();
    private readonly Lock _fileLocksGate = new();
    private Dictionary<InodeKey, OverlayFifoState>? _fifoStates;
    private readonly List<SuperBlock> _ownedBackings = [];
    private readonly NativeOverlayWhiteouts _whiteouts = new();

    public OverlaySuperBlock(FileSystemType type, IReadOnlyList<SuperBlock> lowers, SuperBlock upper,
        DeviceNumberManager? devManager = null, MemoryRuntimeContext? memoryContext = null)
        : base(devManager, memoryContext ?? new MemoryRuntimeContext())
    {
        if (lowers.Count == 0)
            throw new ArgumentException("OverlayFS requires at least one lower layer", nameof(lowers));
        Type = type;
        LowerSBs = lowers;
        LowerSB = lowers[0];
        UpperSB = upper;
#if FIBER_AARCH64_SMP
        SupportsCachedPathReads = upper.GetType() == typeof(TmpfsSuperBlock) && lowers.All(static lower =>
            lower.GetType() == typeof(LayerSuperBlock) || lower.GetType() == typeof(TmpfsSuperBlock));
#endif
        WhiteoutCodec = new HybridWhiteoutCodec();
        TrackBacking(upper);
        foreach (var lower in lowers)
            TrackBacking(lower);
    }

    public IReadOnlyList<SuperBlock> LowerSBs { get; }
    public SuperBlock LowerSB { get; }
    public SuperBlock UpperSB { get; }

    // New files and copy-up consume the writable upper, not the read-only
    // image layers. The upper's actual quota and backing govern statfs.
    public override FileSystemCapacity GetCapacity() => UpperSB.GetCapacity();
    public IOverlayWhiteoutCodec WhiteoutCodec { get; }
#if FIBER_AARCH64_SMP
    internal bool SupportsCachedPathReads { get; }
#endif

    internal OverlayFifoState? GetFifoState(OverlayNodeState state, bool create)
    {
        lock (Lock)
        {
            var lower = state.LowerDentries.FirstOrDefault()?.Inode;
            var upper = state.UpperDentry?.Inode;
            // Prefer an active identity to a cached, closed state on an old alias.
            OverlayFifoState? fifo = null;
            if (lower != null) _fifoStates?.TryGetValue(new InodeKey(lower.Dev, lower.Ino), out fifo);
            if (fifo == null && upper != null) _fifoStates?.TryGetValue(new InodeKey(upper.Dev, upper.Ino), out fifo);
            fifo ??= state.FifoState;
            if (fifo == null && !create) return null;
            fifo ??= new OverlayFifoState();
            state.FifoState = fifo;
            // Remember copy-up identities for later reopen, but keep only live
            // transports in the superblock registry. No lookup on ready I/O.
            if (lower != null) fifo.AddIdentity(new InodeKey(lower.Dev, lower.Ino));
            if (upper != null) fifo.AddIdentity(new InodeKey(upper.Dev, upper.Ino));
            if (fifo.Pipe != null) RegisterFifoState(fifo);
            return fifo;
        }
    }

    internal void SetFifoPipe(OverlayNodeState state, PipeInode? pipe)
    {
        lock (Lock)
        {
            var fifo = GetFifoState(state, pipe != null);
            if (fifo == null) return;
            fifo.Pipe = pipe;
            if (pipe != null)
                RegisterFifoState(fifo);
            else if (_fifoStates != null)
                foreach (var key in fifo.Identities)
                    if (_fifoStates.TryGetValue(key, out var current) && ReferenceEquals(current, fifo))
                        _fifoStates.Remove(key);
        }
    }

    private void RegisterFifoState(OverlayFifoState fifo)
    {
        var states = _fifoStates ??= [];
        foreach (var key in fifo.Identities) states[key] = fifo;
    }

    internal FileLockState? GetFileLockState(OverlayNodeState state, bool create)
    {
        lock (_fileLocksGate)
        {
            var lower = state.LowerDentries.FirstOrDefault()?.Inode;
            var upper = state.UpperDentry?.Inode;
            var locks = state.FileLocks;
            if (locks == null && lower != null)
                _fileLocks.TryGetValue(new InodeKey(lower.Dev, lower.Ino), out locks);
            if (locks == null && upper != null)
                _fileLocks.TryGetValue(new InodeKey(upper.Dev, upper.Ino), out locks);
            if (locks == null && !create) return null;
            locks ??= new FileLockState();
            state.FileLocks = locks;
            // Register both identities after copy-up, so a new upper-only alias
            // (e.g. a hardlink after dentry eviction) finds the original locks.
            if (lower != null) _fileLocks[new InodeKey(lower.Dev, lower.Ino)] = locks;
            if (upper != null) _fileLocks[new InodeKey(upper.Dev, upper.Ino)] = locks;
            return locks;
        }
    }

    public OverlayNodeState GetOrCreateNodeState(IReadOnlyList<Dentry>? lowers, Dentry? upper)
    {
        if ((lowers == null || lowers.Count == 0) && upper == null)
            throw new InvalidOperationException("Overlay node state requires at least one backing dentry");

        var key = OverlayNodeStateKey.Create(lowers, upper);
        lock (Lock)
        {
            if (!_nodeStates.TryGetValue(key, out var state))
            {
                state = new OverlayNodeState(lowers, upper);
                _nodeStates[key] = state;
                return state;
            }

            state.UpdateBackings(lowers, upper);
            return state;
        }
    }

    internal void AssertCheckpointDirectoryStateCovered(HashSet<InodeKey> seen)
    {
        lock (NamespaceGate) _whiteouts.AssertCovered(seen);
    }

    public void AddWhiteout(InodeKey dirKey, ReadOnlySpan<byte> name)
    {
        lock (NamespaceGate) _whiteouts.Set(dirKey, name, true);
    }

    public void RemoveWhiteout(InodeKey dirKey, ReadOnlySpan<byte> name)
    {
        lock (NamespaceGate) _whiteouts.Set(dirKey, name, false);
    }

    internal NativeOverlayWhiteouts.Visibility ResolveVisibility(InodeKey dirKey, ReadOnlySpan<byte> name,
        bool encodedWhiteout = false, bool encodedOpaque = false)
    {
        lock (NamespaceGate) return _whiteouts.Resolve(dirKey, name, encodedWhiteout, encodedOpaque);
    }

    public bool HasWhiteout(InodeKey dirKey, ReadOnlySpan<byte> name) =>
        (ResolveVisibility(dirKey, name) & NativeOverlayWhiteouts.Visibility.Hidden) != 0;

    public IReadOnlyCollection<FsName> GetWhiteouts(InodeKey dirKey)
    {
        lock (NamespaceGate) return _whiteouts.Names(dirKey);
    }

    public void MarkOpaque(InodeKey dirKey)
    {
        lock (NamespaceGate) _whiteouts.MarkOpaque(dirKey);
    }

    internal void ForgetDirectory(InodeKey dirKey)
    {
        lock (NamespaceGate) _whiteouts.ForgetDirectory(dirKey);
    }

    public bool IsOpaque(InodeKey dirKey) =>
        (ResolveVisibility(dirKey, default) & NativeOverlayWhiteouts.Visibility.Opaque) != 0;

    public override Inode AllocInode()
    {
        // Only called if we need a pure virtual inode? 
        // Overlay inodes are always bonded to underlying inodes.
        // But we might need to allocate a new OverlayInode wrapper.
        return new OverlayInode(this, (Dentry?)null, null);
    }

    public int Flock(InodeKey fileKey, LinuxFile linuxFile, int operation)
    {
        var nonBlock = (operation & LinuxConstants.LOCK_NB) != 0;
        var op = operation & ~LinuxConstants.LOCK_NB;

        lock (_flockSync)
        {
            while (true)
            {
                _flocks.TryGetValue(fileKey, out var state);

                if (op == LinuxConstants.LOCK_UN)
                {
                    if (state == null) return 0;
                    if (state.ExclusiveHolder == linuxFile) state.ExclusiveHolder = null;
                    state.SharedHolders.Remove(linuxFile);
                    if (state.ExclusiveHolder == null && state.SharedHolders.Count == 0)
                    {
                        state.LockType = 0;
                        _flocks.Remove(fileKey);
                    }

                    Monitor.PulseAll(_flockSync);
                    return 0;
                }

                state ??= CreateLockState(fileKey);

                var canAcquire = false;
                if (op == LinuxConstants.LOCK_SH)
                {
                    if (state.ExclusiveHolder == null || state.ExclusiveHolder == linuxFile) canAcquire = true;
                }
                else if (op == LinuxConstants.LOCK_EX)
                {
                    if (state.LockType == 0) canAcquire = true;
                    else if (state.ExclusiveHolder == linuxFile) canAcquire = true;
                    else if (state.SharedHolders.Count == 1 &&
                             state.SharedHolders.Contains(linuxFile) &&
                             state.ExclusiveHolder == null)
                        canAcquire = true;
                }
                else
                {
                    return -(int)Errno.EINVAL;
                }

                if (canAcquire)
                {
                    if (op == LinuxConstants.LOCK_SH)
                    {
                        if (state.ExclusiveHolder == linuxFile) state.ExclusiveHolder = null;
                        state.SharedHolders.Add(linuxFile);
                        state.LockType = 1;
                    }
                    else
                    {
                        state.SharedHolders.Remove(linuxFile);
                        state.ExclusiveHolder = linuxFile;
                        state.LockType = 2;
                    }

                    return 0;
                }

                if (nonBlock) return -(int)Errno.EAGAIN;
                Monitor.Wait(_flockSync);
            }
        }
    }

    private OverlayFileLockState CreateLockState(InodeKey fileKey)
    {
        var state = new OverlayFileLockState();
        _flocks[fileKey] = state;
        return state;
    }

    protected override void Shutdown()
    {
        try
        {
            base.Shutdown();
        }
        finally
        {
            _whiteouts.Dispose();
            foreach (var backing in _ownedBackings)
                backing.Put();
            _ownedBackings.Clear();
        }
    }

    private void TrackBacking(SuperBlock backing)
    {
        if (_ownedBackings.Contains(backing))
            return;

        backing.Get();
        _ownedBackings.Add(backing);
    }

    private sealed class OverlayFileLockState
    {
        public int LockType { get; set; }
        public HashSet<LinuxFile> SharedHolders { get; } = [];
        public LinuxFile? ExclusiveHolder { get; set; }
    }
}

public readonly record struct OverlayNodeStateKey(int Identity)
{
    public static OverlayNodeStateKey Create(IReadOnlyList<Dentry>? lowers, Dentry? upper)
    {
        var identity = lowers is { Count: > 0 }
            ? RuntimeHelpers.GetHashCode(lowers[0])
            : RuntimeHelpers.GetHashCode(upper!);
        return new OverlayNodeStateKey(identity);
    }
}

internal sealed class OverlayFifoState
{
    internal PipeInode? Pipe;
    internal readonly List<InodeKey> Identities = new(2);
    internal void AddIdentity(InodeKey key)
    {
        if (!Identities.Contains(key)) Identities.Add(key);
    }
}

public sealed class OverlayNodeState
{
    internal FileLockState? FileLocks { get; set; }
    internal OverlayFifoState? FifoState { get; set; }
    private readonly HashSet<OverlayInode> _aliases = [];
    private readonly FsNameMap<OverlayNodeState> _children = new();
    private List<DirectoryEntry>? _cachedEntries;
    private List<Dentry> _lowerDentries;

    public OverlayNodeState(IReadOnlyList<Dentry>? lowers, Dentry? upper)
    {
        _lowerDentries = lowers?.Where(d => d != null).ToList() ?? [];
        UpperDentry = upper;
    }

    public object SyncRoot { get; } = new();
    public IReadOnlyList<Dentry> LowerDentries => _lowerDentries;
    public Dentry? UpperDentry { get; private set; }

    public void UpdateBackings(IReadOnlyList<Dentry>? lowers, Dentry? upper)
    {
        lock (SyncRoot)
        {
            var shouldReplaceUpper = upper != null &&
                                     UpperDentry != null &&
                                     !ReferenceEquals(UpperDentry, upper) &&
                                     IsStaleUpperDentry(UpperDentry);

            if (shouldReplaceUpper)
            {
                UpperDentry = upper;
                _cachedEntries = null;
            }

            if (_lowerDentries.Count == 0 && lowers is { Count: > 0 })
            {
                _lowerDentries = lowers.Where(d => d != null).ToList();
                _cachedEntries = null;
            }
            if (UpperDentry == null && upper != null)
            {
                UpperDentry = upper;
                _cachedEntries = null;
            }
        }
    }

    public void SetUpperDentry(Dentry upper)
    {
        lock (SyncRoot)
        {
            UpperDentry = upper;
            _cachedEntries = null;
        }
    }

    public void RegisterAlias(OverlayInode inode)
    {
        lock (SyncRoot)
        {
            _aliases.Add(inode);
        }
    }

    public void UnregisterAlias(OverlayInode inode)
    {
        lock (SyncRoot)
        {
            _aliases.Remove(inode);
        }
    }

    public OverlayInode[] SnapshotAliases()
    {
        lock (SyncRoot)
        {
            return [.. _aliases];
        }
    }

    public OverlayNodeState GetOrCreateChildState(FsName name, IReadOnlyList<Dentry>? lowers, Dentry? upper)
    {
        lock (SyncRoot)
        {
            if (!_children.TryGetValue(name, out var state))
            {
                state = new OverlayNodeState(lowers, upper);
                _children.Set(name, state);
                _cachedEntries = null;
                return state;
            }

            state.UpdateBackings(lowers, upper);
            return state;
        }
    }

    public bool TryRemoveChildState(FsName name, OverlayNodeState expected)
    {
        lock (SyncRoot)
        {
            var removed = _children.TryGetValue(name, out var state) &&
                          ReferenceEquals(state, expected) &&
                          _children.Remove(name);
            if (removed)
                _cachedEntries = null;
            return removed;
        }
    }

    internal bool HasChildState(FsName name, OverlayNodeState expected)
    {
        lock (SyncRoot)
            return _children.TryGetValue(name, out var state) && ReferenceEquals(state, expected);
    }

    public void AttachChildState(FsName name, OverlayNodeState state, IReadOnlyList<Dentry>? lowers, Dentry? upper)
    {
        lock (SyncRoot)
        {
            state.UpdateBackings(lowers, upper);
            _children.Set(name, state);
            _cachedEntries = null;
        }
    }

    public bool TryGetCachedEntries(out List<DirectoryEntry> entries)
    {
        lock (SyncRoot)
        {
            if (_cachedEntries == null)
            {
                entries = null!;
                return false;
            }

            entries = _cachedEntries;
            return true;
        }
    }

    public void SetCachedEntries(List<DirectoryEntry> entries)
    {
        lock (SyncRoot)
        {
            _cachedEntries = entries;
        }
    }

    public void InvalidateEntriesCache()
    {
        lock (SyncRoot)
        {
            _cachedEntries = null;
        }
    }

    private static bool IsStaleUpperDentry(Dentry upper)
    {
        return upper.Inode == null;
    }
}

public class OverlayInode : MappingBackedInode
{
    private readonly Dictionary<LinuxFile, Inode> _openBackingByFile = [];

    // A file opened before copy-up may still refer to immutable lower data.
    internal bool TryGetCheckpointLowerBacking(LinuxFile file, out LayerInode? lower)
    {
        lower = _openBackingByFile.TryGetValue(file, out var backing) ? backing as LayerInode : null;
        return lower != null;
    }

    // Unlike the visible-path codec, this returns the actual open backing even
    // when a rename/unlink has detached the overlay node from the namespace.
    internal TmpfsInode? GetCheckpointPinnedUpperBacking(LinuxFile file) =>
        _openBackingByFile.TryGetValue(file, out var backing) ? backing as TmpfsInode : null;

    internal bool TryGetCheckpointUpperBacking(LinuxFile file, out TmpfsInode? upper)
    {
        upper = _openBackingByFile.TryGetValue(file, out var backing) ? backing as TmpfsInode : null;
        return upper != null && ReferenceEquals(UpperInode, upper);
    }

    internal bool TryGetCheckpointDirectoryBacking(LinuxFile file, out Inode? backing)
    {
        backing = _openBackingByFile.TryGetValue(file, out var current) ? current : null;
        return backing != null && ReferenceEquals(backing, UpperInode ?? LowerInode);
    }

    private readonly OverlayNodeState _state;

    internal override PipeInode? NamedPipe
    {
        get => ((OverlaySuperBlock)SuperBlock).GetFifoState(_state, false)?.Pipe;
        set => ((OverlaySuperBlock)SuperBlock).SetFifoPipe(_state, value);
    }
    internal override Lock NamedPipeGate => SuperBlock.Lock;

    public OverlayInode(SuperBlock sb, Dentry? lower, Dentry? upper)
        : this(sb, lower != null ? [lower] : null, upper, null)
    {
    }

    public OverlayInode(SuperBlock sb, IReadOnlyList<Dentry>? lowers, Dentry? upper)
        : this(sb, lowers, upper, null)
    {
    }

    private OverlayInode(SuperBlock sb, IReadOnlyList<Dentry>? lowers, Dentry? upper, OverlayNodeState? state, bool checkpointPin = false)
    {
        SuperBlock = sb;
        _state = state ?? ((lowers == null || lowers.Count == 0) && upper == null
            ? new OverlayNodeState(null, null)
            : ((OverlaySuperBlock)sb).GetOrCreateNodeState(lowers, upper));
        _state.RegisterAlias(this);
        if (checkpointPin) AcquireRef(InodeRefKind.KernelInternal, "OverlayCheckpoint.pinned");
        InitializeOverlayLinkCount("OverlayInode.ctor");
    }

    internal static OverlayInode CreateCheckpointPinned(SuperBlock sb, Dentry upper) =>
        new(sb, null, upper, null, checkpointPin: true);

    private Inode? SourceInode => UpperInode ?? LowerInode ?? GetAnyOpenBackingInode();
    public override bool SupportsMmap => Type == InodeType.File && (SourceInode?.SupportsMmap ?? false);

    private void InvalidateEntriesCache()
    {
        _state.InvalidateEntriesCache();
    }

    public override ulong Ino
    {
        get => SourceInode?.Ino ?? 0;
        set
        {
            if (SourceInode != null) SourceInode.Ino = value;
        }
    }

    public override uint Dev => SourceInode?.Dev ?? base.Dev;

    public override InodeType Type
    {
        get => SourceInode?.Type ?? InodeType.File;
        set
        {
            if (SourceInode != null) SourceInode.Type = value;
        }
    }

    public override int Mode
    {
        get => SourceInode?.Mode ?? 0;
        set
        {
            if (SourceInode != null) SourceInode.Mode = value;
        }
    }

    public override uint Rdev
    {
        get => SourceInode?.Rdev ?? 0;
        set
        {
            if (SourceInode != null) SourceInode.Rdev = value;
        }
    }

    public override int Uid
    {
        get => SourceInode?.Uid ?? 0;
        set
        {
            if (SourceInode != null) SourceInode.Uid = value;
        }
    }

    public override int Gid
    {
        get => SourceInode?.Gid ?? 0;
        set
        {
            if (SourceInode != null) SourceInode.Gid = value;
        }
    }

    public override ulong Size
    {
        get => SourceInode?.Size ?? 0;
        set
        {
            if (SourceInode != null) SourceInode.Size = value;
        }
    }

    public override DateTime MTime
    {
        get => SourceInode?.MTime ?? DateTime.UnixEpoch;
        set
        {
            if (SourceInode != null) SourceInode.MTime = value;
        }
    }

    public override DateTime ATime
    {
        get => SourceInode?.ATime ?? DateTime.UnixEpoch;
        set
        {
            if (SourceInode != null) SourceInode.ATime = value;
        }
    }

    public override DateTime CTime
    {
        get => SourceInode?.CTime ?? DateTime.UnixEpoch;
        set
        {
            if (SourceInode != null) SourceInode.CTime = value;
        }
    }

    /// <summary>
    ///     Lower dentries ordered from top-most lower layer to bottom-most lower layer.
    ///     Lookup resolves in this order.
    /// </summary>
    public IReadOnlyList<Dentry> LowerDentries => _state.LowerDentries;

    public Dentry? LowerDentry => LowerDentries.Count > 0 ? LowerDentries[0] : null;
    public Dentry? UpperDentry => _state.UpperDentry;

    public Inode? LowerInode => LowerDentry?.Inode;
    public Inode? UpperInode => UpperDentry?.Inode;

    public override uint GetLinkCountForStat()
    {
        if (Type == InodeType.Directory)
            return (uint)Math.Max(0, HasExplicitLinkCount ? LinkCount : ComputeMergedDirectoryLinkCount());

        return SourceInode?.GetLinkCountForStat() ?? base.GetLinkCountForStat();
    }

    private static InodeRefKind GetBackingRefKind(LinuxFile linuxFile)
    {
        return linuxFile.Kind == LinuxFile.ReferenceKind.MmapHold
            ? InodeRefKind.FileMmap
            : InodeRefKind.FileOpen;
    }

    private Inode? GetAnyOpenBackingInode()
    {
        return _openBackingByFile.Count == 0 ? null : _openBackingByFile.Values.FirstOrDefault();
    }

    private Inode? ResolveSourceForFile(LinuxFile? linuxFile)
    {
        if (UpperInode != null)
            return UpperInode;
        if (linuxFile != null && _openBackingByFile.TryGetValue(linuxFile, out var bound))
            return bound;
        if (LowerInode != null)
            return LowerInode;
        return GetAnyOpenBackingInode();
    }

    private Inode? ResolvePagingSource(LinuxFile? linuxFile)
    {
        return ResolveSourceForFile(linuxFile);
    }

    internal Inode? ResolveMmapSource(LinuxFile? linuxFile)
    {
        return ResolvePagingSource(linuxFile);
    }

    private int EnsureWritableBacking(LinuxFile? linuxFile)
    {
        if (UpperInode == null && LowerInode != null)
            return CopyUp(linuxFile);
        return 0;
    }

    internal int ResolveMetadataMutationTarget(out Inode? target)
    {
        var copyRc = EnsureWritableBacking(null);
        if (copyRc < 0)
        {
            target = null;
            return copyRc;
        }

        target = UpperInode ?? LowerInode ?? GetAnyOpenBackingInode();
        return target != null ? 0 : -(int)Errno.EROFS;
    }

    private enum FileBackingTraceOperation
    {
        Open,
        CopyUp,
        Release
    }

    private enum FileBackingTracePhase
    {
        None,
        Replace,
        Failed,
        Old,
        New
    }

    private static string GetFileBackingReason(FileBackingTraceOperation operation,
        FileBackingTracePhase phase = FileBackingTracePhase.None)
    {
        return (operation, phase) switch
        {
            (FileBackingTraceOperation.Open, FileBackingTracePhase.None) => "OverlayInode.Open",
            (FileBackingTraceOperation.Open, FileBackingTracePhase.Replace) => "OverlayInode.Open.replace",
            (FileBackingTraceOperation.Open, FileBackingTracePhase.Failed) => "OverlayInode.Open.failed",
            (FileBackingTraceOperation.CopyUp, FileBackingTracePhase.None) => "OverlayInode.CopyUp",
            (FileBackingTraceOperation.CopyUp, FileBackingTracePhase.Replace) => "OverlayInode.CopyUp.replace",
            (FileBackingTraceOperation.CopyUp, FileBackingTracePhase.Failed) => "OverlayInode.CopyUp.failed",
            (FileBackingTraceOperation.CopyUp, FileBackingTracePhase.Old) => "OverlayInode.CopyUp.old",
            (FileBackingTraceOperation.CopyUp, FileBackingTracePhase.New) => "OverlayInode.CopyUp.new",
            (FileBackingTraceOperation.Release, FileBackingTracePhase.None) => "OverlayInode.Release",
            _ => throw new ArgumentOutOfRangeException(nameof(phase), phase, null)
        };
    }

    private void BindFileBacking(LinuxFile linuxFile, Inode backing, FileBackingTraceOperation operation,
        FileBackingTracePhase phase = FileBackingTracePhase.None)
    {
        var reason = GetFileBackingReason(operation, phase);
        if (_openBackingByFile.TryGetValue(linuxFile, out var existing))
        {
            if (ReferenceEquals(existing, backing))
                return;
            UnbindFileBacking(linuxFile, operation, FileBackingTracePhase.Replace);
            linuxFile.PrivateData = null;
        }

        var refKind = GetBackingRefKind(linuxFile);
        backing.AcquireRef(refKind, reason);
        var holderRegistered = false;
        try
        {
            VfsFileHolderTracking.Register(backing, linuxFile, reason);
            holderRegistered = true;
            backing.Open(linuxFile);
            _openBackingByFile[linuxFile] = backing;
        }
        catch
        {
            try
            {
                backing.Release(linuxFile);
            }
            catch
            {
                // Preserve the original bind failure; cleanup is best-effort.
            }

            linuxFile.PrivateData = null;
            if (holderRegistered)
                VfsFileHolderTracking.Unregister(backing, linuxFile);
            backing.ReleaseRef(refKind, GetFileBackingReason(operation, FileBackingTracePhase.Failed));
            throw;
        }
    }

    private void UnbindFileBacking(LinuxFile linuxFile, FileBackingTraceOperation operation,
        FileBackingTracePhase phase = FileBackingTracePhase.None)
    {
        if (!_openBackingByFile.Remove(linuxFile, out var backing))
            return;

        var reason = GetFileBackingReason(operation, phase);
        backing.Release(linuxFile);
        VfsFileHolderTracking.Unregister(backing, linuxFile);
        backing.ReleaseRef(GetBackingRefKind(linuxFile), reason);
    }

    private void RebindFileBacking(LinuxFile linuxFile, Inode backing, FileBackingTraceOperation operation)
    {
        if (_openBackingByFile.TryGetValue(linuxFile, out var existing) && ReferenceEquals(existing, backing))
            return;

        UnbindFileBacking(linuxFile, operation, FileBackingTracePhase.Old);
        linuxFile.PrivateData = null;
        BindFileBacking(linuxFile, backing, operation, FileBackingTracePhase.New);
    }

    private void RebindAllFileBackings(Inode backing, FileBackingTraceOperation operation)
    {
        if (_openBackingByFile.Count == 0)
            return;

        foreach (var linuxFile in _openBackingByFile.Keys.ToArray())
            RebindFileBacking(linuxFile, backing, operation);
    }

    private void InvalidateAliasMappings()
    {
        foreach (var alias in _state.SnapshotAliases())
        {
            alias.UnmapMappingRange(0, long.MaxValue, true);
            alias.InvalidateInodePages2Range(0, uint.MaxValue);
        }
    }

    private void RefreshOverlayLinkCountFromSource(string reason)
    {
        var refreshedLinkCount = ComputeOverlayLinkCount();
        foreach (var alias in _state.SnapshotAliases())
            alias.SetInitialLinkCount(refreshedLinkCount, reason);
    }

    public int CopyUp(LinuxFile? linuxFile) => CopyUp(linuxFile, false);

    private int CopyUp(LinuxFile? file, bool truncate, NativeOverlayCopy? staged = null, byte[]? buffer = null)
    {
        lock (((OverlaySuperBlock)SuperBlock).NamespaceGate)
        {
            if (UpperInode != null) return 0;
            if (LowerDentry == null) return -(int)Errno.ENOENT;
            // After an ancestor rename the lower path still names the original
            // directory. Publish beneath the live overlay parent instead.
            var entry = file?.Dentry ?? (Dentries.Count > 0 ? Dentries[0] : null);
            if (entry?.Parent?.Inode is OverlayInode parent && !ReferenceEquals(parent._state, _state))
            {
                if (!parent._state.HasChildState(entry.Name, _state)) return -(int)Errno.ENOENT;
                var parentRc = parent.CopyUpDirectory();
                if (parentRc < 0) return parentRc;
                if (parent.UpperInode is not { } upper || !parent.IsCurrentUpperParent(upper))
                    return -(int)Errno.ENOENT;
                return CopyUpToUpper(parent.UpperDentry!, entry.Name, file, truncate, staged, buffer);
            }
            var rc = EnsureParentUpper(LowerDentry, out var upperParent);
            return rc < 0 ? rc : CopyUpToUpper(upperParent, LowerDentry.Name, file, truncate, staged, buffer);
        }
    }

    // Rename already resolved both parents under the namespace gate.
    private int CopyUpToCurrentParent(FsName currentName, OverlayInode currentParent, LinuxFile? linuxFile)
    {
        if (UpperInode != null) return 0;
        var rc = currentParent.CopyUpDirectory();
        if (rc < 0) return rc;
        return currentParent.UpperDentry is { } parent
            ? CopyUpToUpper(parent, currentName, linuxFile)
            : -(int)Errno.EIO;
    }

    private int CopyUpToUpper(Dentry upperParent, FsName upperName, LinuxFile? file,
        bool truncate = false, NativeOverlayCopy? staged = null, byte[]? buffer = null)
    {
        if (LowerInode is not { } lower) return -(int)Errno.ENOENT;
        if (upperParent.Inode is not { Type: InodeType.Directory } parent) return -(int)Errno.ENOTDIR;
        var existing = parent.Lookup(upperName.Bytes);
        var action = NativeOverlayCopy.Plan(lower.Type, existing?.Inode?.Type ?? InodeType.Unknown,
            staged != null ? 1 : 0);
        if ((int)action < 0) return (int)action;

        var upper = existing ?? new Dentry(upperName, null, upperParent, upperParent.SuperBlock);
        int rc;
        switch (action)
        {
            case NativeOverlayCopy.Action.Reuse:
                rc = 0;
                break;
            case NativeOverlayCopy.Action.Mkdir:
                rc = parent.Mkdir(upper, Mode, Uid, Gid);
                break;
            case NativeOverlayCopy.Action.Symlink:
                rc = lower.Readlink(out byte[]? target);
                if (rc >= 0) rc = parent.Symlink(upper, target!, Uid, Gid);
                break;
            case NativeOverlayCopy.Action.Mknod:
                rc = parent.Mknod(upper, Mode, Uid, Gid, Type, Rdev);
                break;
            case NativeOverlayCopy.Action.Create:
                rc = parent.Create(upper, Mode, Uid, Gid);
                if (rc < 0 || truncate) break;
                // Only a successful create transfers rollback ownership to us.
                // Never unlink an existing upper entry on a failed create.
                if (upper.Inode is not { } created) return -(int)Errno.EIO;
                var complete = false;
                try
                {
                    rc = CopyFileData(lower, created, file, staged, buffer);
                    complete = rc == 0;
                }
                finally
                {
                    // A backend callback can replace this name even under
                    // the reentrant gate. Never remove or adopt its new file.
                    var owned = NativeOverlayRename.SameBacking(created, parent.Lookup(upperName.Bytes)?.Inode);
                    if (!owned && complete) rc = -(int)Errno.EAGAIN;
                    if (owned && !complete) _ = parent.Unlink(upperName.Bytes);
                }
                break;
            default:
                return -(int)Errno.EIO;
        }

        if (rc < 0) return rc;
        _state.SetUpperDentry(upper);
        _ = GetFileLockState(false);
        PromoteStateBackings(upper.Inode, file);
        return 0;
    }

    private int CopyFileData(Inode lower, Inode upper, LinuxFile? file, NativeOverlayCopy? staged, byte[]? buffer)
    {
        using var opened = staged == null && file == null
            ? new LinuxFile(LowerDentry!, FileFlags.O_RDONLY, null!) : null;
        buffer ??= new byte[4096];
        long offset = 0;
        while (true)
        {
            var count = staged != null
                ? staged.Take(buffer, out offset)
                : lower.ReadToHost(null, opened ?? file!, buffer, offset);
            if (count <= 0) return count;
            if (count > buffer.Length) return -(int)Errno.EIO;
            var written = upper.WriteFromHost(null, null!, buffer.AsSpan(0, count), offset);
            var rc = NativeOverlayCopy.Written(count, written);
            if (rc < 0) return rc;
            offset += count;
        }
    }

    private void PromoteStateBackings(Inode? newBacking, LinuxFile? triggeringFile = null)
    {
        if (newBacking == null) return;
        if (Type == InodeType.Fifo) _ = ((OverlaySuperBlock)SuperBlock).GetFifoState(_state, false);
        foreach (var alias in _state.SnapshotAliases())
        {
            alias.RebindAllFileBackings(newBacking, FileBackingTraceOperation.CopyUp);
            ProcessAddressSpaceSync.MigrateOverlayMappings(alias, newBacking);
        }

        if (triggeringFile != null)
            RebindFileBacking(triggeringFile, newBacking, FileBackingTraceOperation.CopyUp);
    }

    private int EnsureParentUpper(Dentry lowerDentry, out Dentry upperParent)
    {
        var osb = (OverlaySuperBlock)SuperBlock;
        var parentLower = lowerDentry.Parent;

        if (parentLower == null ||
            parentLower == lowerDentry ||
            parentLower.Name.IsEmpty ||
            parentLower.Name == "/")
        {
            upperParent = osb.UpperSB.Root;
            return 0;
        }

        // Recursively ensure parent's parent
        var parentRc = EnsureParentUpper(parentLower, out var upperParentOfParent);
        if (parentRc < 0)
        {
            upperParent = null!;
            return parentRc;
        }

        // Does the parent exist in the upper parent?
        var existing = upperParentOfParent.Inode!.Lookup(parentLower.Name);
        if (existing != null)
        {
            upperParent = existing;
            return 0;
        }

        // Must create parent directory in upper
        var newUpperParent = new Dentry(parentLower.Name, null, upperParentOfParent, osb.UpperSB);
        var mkdirRc = upperParentOfParent.Inode!.Mkdir(newUpperParent, parentLower.Inode!.Mode, parentLower.Inode.Uid,
            parentLower.Inode.Gid);
        if (mkdirRc < 0)
        {
            upperParent = null!;
            return mkdirRc;
        }

        upperParent = newUpperParent;
        return 0;
    }

    public override Dentry? Lookup(ReadOnlySpan<byte> name)
    {
        lock (((OverlaySuperBlock)SuperBlock).NamespaceGate)
            return LookupLocked(name);
    }

    private Dentry? LookupLocked(ReadOnlySpan<byte> name)
    {
        if (name.SequenceEqual(".."u8)) return null; // Handled by VFS
        if (name.SequenceEqual("."u8)) return null; // Handled by VFS
        var osb = (OverlaySuperBlock)SuperBlock;
        if (osb.WhiteoutCodec.IsInternalMarkerName(name)) return null;

        var dirKey = new InodeKey(Dev, Ino);
        var upper = UpperInode;
        var encoded = HybridWhiteoutCodec.ProbeUpper(upper, name, out var upperDentry);
        var visibility = osb.ResolveVisibility(dirKey, name, encoded, osb.WhiteoutCodec.IsEncodedOpaque(upper));
        if ((visibility & NativeOverlayWhiteouts.Visibility.Hidden) != 0) return null;
        var lowerDentry = (visibility & NativeOverlayWhiteouts.Visibility.Opaque) == 0
            ? LookupInAnyLower(name) : null;
        if (upperDentry == null && lowerDentry == null) return null;

        // Create Overlay Inode
        var childName = FsName.FromBytes(name);
        var state = _state.GetOrCreateChildState(childName, lowerDentry != null ? [lowerDentry] : null, upperDentry);
        var inode = new OverlayInode(SuperBlock, lowerDentry != null ? [lowerDentry] : null, upperDentry, state);

        var parentDentry = Dentries.Count > 0 ? Dentries[0] : null;
        return new Dentry(childName, inode, parentDentry, SuperBlock);
    }

    public override Dentry? Lookup(string name)
    {
        return FsEncoding.TryEncodeUtf8(name, out var encoded) ? Lookup(encoded) : null;
    }

    public override int Create(Dentry dentry, int mode, int uid, int gid)
    {
        lock (((OverlaySuperBlock)SuperBlock).NamespaceGate)
            return CreateLocked(dentry, mode, uid, gid);
    }

    private int CreateLocked(Dentry dentry, int mode, int uid, int gid)
    {
        if (Lookup(dentry.Name) != null)
            return -(int)Errno.EEXIST;

        // Create in Upper.
        if (UpperDentry == null)
        {
            var copyRc = CopyUpDirectory();
            if (copyRc < 0)
                return copyRc;
        }

        var osb = (OverlaySuperBlock)SuperBlock;
        if (!osb.WhiteoutCodec.IsInternalMarkerName(dentry.Name.Bytes))
        {
            osb.WhiteoutCodec.ClearEncodedWhiteout(this, dentry.Name.Bytes);
            osb.RemoveWhiteout(new InodeKey(Dev, Ino), dentry.Name.Bytes);
        }

        // Delegate to Upper
        var upperDentry = new Dentry(dentry.Name, null, UpperDentry, ((OverlaySuperBlock)SuperBlock).UpperSB);
        var createRc = UpperInode!.Create(upperDentry, mode, uid, gid);
        if (createRc < 0)
            return createRc;

        // Now update the overlay dentry's inode
        var childState = _state.GetOrCreateChildState(dentry.Name, null, upperDentry);
        var newOverlayInode = new OverlayInode(SuperBlock, null, upperDentry, childState); // Created only in upper
        dentry.Instantiate(newOverlayInode);
        InvalidateEntriesCache();

        return 0;
    }

    public override int Mkdir(Dentry dentry, int mode, int uid, int gid)
    {
        lock (((OverlaySuperBlock)SuperBlock).NamespaceGate)
            return MkdirLocked(dentry, mode, uid, gid);
    }

    private int MkdirLocked(Dentry dentry, int mode, int uid, int gid)
    {
        if (Lookup(dentry.Name) != null)
            return -(int)Errno.EEXIST;

        if (UpperDentry == null)
        {
            var copyRc = CopyUpDirectory();
            if (copyRc < 0)
                return copyRc;
        }

        var osb = (OverlaySuperBlock)SuperBlock;
        if (!osb.WhiteoutCodec.IsInternalMarkerName(dentry.Name.Bytes))
        {
            osb.WhiteoutCodec.ClearEncodedWhiteout(this, dentry.Name.Bytes);
            osb.RemoveWhiteout(new InodeKey(Dev, Ino), dentry.Name.Bytes);
        }

        var upperDentry = new Dentry(dentry.Name, null, UpperDentry, ((OverlaySuperBlock)SuperBlock).UpperSB);
        var mkdirRc = UpperInode!.Mkdir(upperDentry, mode, uid, gid);
        if (mkdirRc < 0)
            return mkdirRc;

        var childState = _state.GetOrCreateChildState(dentry.Name, null, upperDentry);
        var newOverlayInode = new OverlayInode(SuperBlock, null, upperDentry, childState);
        dentry.Instantiate(newOverlayInode);
        newOverlayInode.RefreshOverlayLinkCountFromSource("OverlayInode.Mkdir.child-refresh");
        RefreshOverlayLinkCountFromSource("OverlayInode.Mkdir.parent-refresh");
        InvalidateEntriesCache();

        return 0;
    }

    /// <summary>
    ///     Copy-up a lower-only directory to the upper FS.
    ///     Creates an empty directory in the upper FS with the same mode/uid/gid.
    ///     Does NOT copy children — they remain in the lower layer and are merged via Lookup.
    /// </summary>
    private int CopyUpDirectory()
    {
        if (UpperDentry != null) return 0;
        if (LowerDentry == null)
            return -(int)Errno.ENOENT;

        if (Dentries.Count > 0 && Dentries[0] is { Parent.Inode: OverlayInode parent } entry &&
            !ReferenceEquals(parent._state, _state) && parent._state.HasChildState(entry.Name, _state))
            return CopyUpToCurrentParent(entry.Name, parent, null);

        var ensureRc = EnsureUpperDir(LowerDentry, out var upperDir);
        if (ensureRc < 0)
            return ensureRc;

        _state.SetUpperDentry(upperDir);
        _ = GetFileLockState(false);
        return 0;
    }

    private int EnsureUpperDir(Dentry lowerDentry, out Dentry upperDir)
    {
        var osb = (OverlaySuperBlock)SuperBlock;
        if (lowerDentry.Parent == null || lowerDentry.Parent == lowerDentry)
        {
            upperDir = osb.UpperSB.Root;
            return 0;
        }

        var parentRc = EnsureParentUpper(lowerDentry, out var upperParent);
        if (parentRc < 0)
        {
            upperDir = null!;
            return parentRc;
        }

        var existing = upperParent.Inode!.Lookup(lowerDentry.Name);
        if (existing != null)
        {
            upperDir = existing;
            return 0;
        }

        var newUpper = new Dentry(lowerDentry.Name, null, upperParent, osb.UpperSB);
        var mkdirRc = upperParent.Inode!.Mkdir(newUpper, lowerDentry.Inode!.Mode, lowerDentry.Inode.Uid,
            lowerDentry.Inode.Gid);
        if (mkdirRc < 0)
        {
            upperDir = null!;
            return mkdirRc;
        }

        upperDir = newUpper;
        return 0;
    }

    protected override FileLockState? GetFileLockState(bool create)
    {
        // Aliases share the logical overlay node, not the current backing inode.
        // Copy-up must neither discard locks nor expose them to another overlay.
        return ((OverlaySuperBlock)SuperBlock).GetFileLockState(_state, create);
    }

    public override int Readlink(out byte[]? target)
    {
        if (UpperInode != null && UpperInode.Type == InodeType.Symlink)
            return UpperInode.Readlink(out target);
        if (LowerInode != null && LowerInode.Type == InodeType.Symlink)
            return LowerInode.Readlink(out target);
        target = null;
        return -(int)Errno.EINVAL;
    }

    public override int Readlink(out string? target)
    {
        var rc = Readlink(out byte[]? rawTarget);
        if (rc < 0 || rawTarget == null)
        {
            target = null;
            return rc;
        }

        target = FsEncoding.DecodeUtf8Lossy(rawTarget);
        return 0;
    }

    public override int Unlink(ReadOnlySpan<byte> name)
    {
        lock (((OverlaySuperBlock)SuperBlock).NamespaceGate)
            return UnlinkLocked(name);
    }

    private int UnlinkLocked(ReadOnlySpan<byte> name)
    {
        var overlayEntry = Lookup(name);
        if (overlayEntry == null)
            return -(int)Errno.ENOENT;
        if (overlayEntry.Inode?.Type == InodeType.Directory)
            return -(int)Errno.EISDIR;

        var inUpper = UpperInode?.Lookup(name) != null;
        var inLower = LookupInAnyLower(name) != null;
        var osb = (OverlaySuperBlock)SuperBlock;

        if (inUpper)
        {
            var unlinkRc = UpperInode!.Unlink(name);
            if (unlinkRc < 0)
                return unlinkRc;
        }

        if (inLower)
        {
            if (UpperDentry == null)
            {
                var copyRc = CopyUpDirectory();
                if (copyRc < 0)
                    return copyRc;
            }

            osb.AddWhiteout(new InodeKey(Dev, Ino), name);
            osb.WhiteoutCodec.TryCreateEncodedWhiteout(this, name);
        }

        if (overlayEntry.Inode is OverlayInode overlayChild)
        {
            overlayChild.RefreshOverlayLinkCountFromSource("OverlayInode.Unlink.child-refresh");
            DetachRemovedChildState(overlayEntry.Name, overlayEntry);
        }

        foreach (var alias in Dentries)
            alias.TryUncacheChild(name, "OverlayInode.Unlink.parent-drop-stale", out _);
        InvalidateEntriesCache();

        return 0;
    }

    public override int Unlink(string name)
    {
        return Unlink(FsEncoding.EncodeUtf8(name));
    }

    public override int Rmdir(ReadOnlySpan<byte> name)
    {
        lock (((OverlaySuperBlock)SuperBlock).NamespaceGate)
            return RmdirLocked(name);
    }

    private int RmdirLocked(ReadOnlySpan<byte> name)
    {
        var overlayEntry = Lookup(name);
        if (overlayEntry == null)
            return -(int)Errno.ENOENT;
        if (overlayEntry.Inode?.Type != InodeType.Directory)
            return -(int)Errno.ENOTDIR;
        if (overlayEntry.Inode.GetEntries().Any(e => !e.Name.IsDotOrDotDot))
            return -(int)Errno.ENOTEMPTY;

        var removedDirectory = new InodeKey(overlayEntry.Inode.Dev, overlayEntry.Inode.Ino);
        var inUpper = UpperInode?.Lookup(name) != null;
        var inLower = LookupInAnyLower(name) != null;
        var osb = (OverlaySuperBlock)SuperBlock;
        if (inUpper)
        {
            if (UpperInode!.Lookup(name) is { Inode: { } upperDirInode } upperDir)
            {
                var cleanupRc = RemoveUpperOverlayInternalEntries(upperDir);
                if (cleanupRc < 0)
                    return cleanupRc;
                if (upperDirInode.GetEntries().Any(e => !e.Name.IsDotOrDotDot))
                    return -(int)Errno.ENOTEMPTY;
            }

            var rmdirRc = UpperInode.Rmdir(name);
            if (rmdirRc < 0)
                return rmdirRc;
        }

        if (inLower)
        {
            if (UpperDentry == null)
            {
                var copyRc = CopyUpDirectory();
                if (copyRc < 0)
                    return copyRc;
            }

            if (UpperInode?.Lookup(name) is { } upperDir &&
                upperDir.Inode?.GetEntries().Any(e => !e.Name.IsDotOrDotDot) == true)
                return -(int)Errno.ENOTEMPTY;
            osb.AddWhiteout(new InodeKey(Dev, Ino), name);
            osb.WhiteoutCodec.TryCreateEncodedWhiteout(this, name);
        }

        osb.ForgetDirectory(removedDirectory);
        RefreshOverlayLinkCountFromSource("OverlayInode.Rmdir.parent-refresh");
        DetachRemovedChildState(overlayEntry.Name, overlayEntry);
        foreach (var alias in Dentries)
            alias.TryUncacheChild(name, "OverlayInode.Rmdir.parent-drop-stale", out _);
        InvalidateEntriesCache();
        return 0;
    }

    public override int Rmdir(string name)
    {
        return Rmdir(FsEncoding.EncodeUtf8(name));
    }

    private bool DetachRemovedChildState(FsName name, Dentry overlayEntry)
    {
        if (overlayEntry.Inode is not OverlayInode overlayChild)
            return false;

        // Removing the namespace mapping lets a later recreate of the same name
        // get a fresh child state without retargeting still-open aliases.
        return _state.TryRemoveChildState(name, overlayChild._state);
    }

    private int RemoveUpperOverlayInternalEntries(Dentry upperDir)
    {
        var upperDirInode = upperDir.Inode;
        if (upperDirInode == null) return 0;

        var osb = (OverlaySuperBlock)SuperBlock;
        foreach (var entry in upperDirInode.GetEntries().Where(e => !e.Name.IsDotOrDotDot).ToList())
        {
            var child = upperDirInode.Lookup(entry.Name);
            if (!osb.WhiteoutCodec.IsEncodedOpaqueEntry(entry) &&
                !osb.WhiteoutCodec.TryDecodeEncodedWhiteout(entry, child?.Inode, out _))
                continue;

            var unlinkRc = upperDirInode.Unlink(entry.Name);
            if (unlinkRc < 0)
                return unlinkRc;
        }

        return 0;
    }

    public override int Rename(ReadOnlySpan<byte> oldName, Inode newParent, ReadOnlySpan<byte> newName)
    {
        var target = newParent as OverlayInode;
        var sameParent = ReferenceEquals(_state, target?._state);
        var rc = NativeOverlayRename.CheckNames(oldName, newName,
            ReferenceEquals(SuperBlock, target?.SuperBlock), sameParent);
        if (rc <= 0) return rc;
        var osb = (OverlaySuperBlock)SuperBlock;
        lock (osb.NamespaceGate)
            return RenameLocked(osb, oldName, target!, newName, sameParent);
    }

    private int RenameLocked(OverlaySuperBlock osb, ReadOnlySpan<byte> oldName, OverlayInode targetParent,
        ReadOnlySpan<byte> newName, bool sameParent)
    {
        var sourceEntry = Lookup(oldName);
        if (sourceEntry == null) return -(int)Errno.ENOENT;
        if (sourceEntry.Inode is not OverlayInode sourceOverlay) return -(int)Errno.EXDEV;
        var targetOverlay = targetParent.Lookup(newName)?.Inode as OverlayInode;
        var upperTarget = targetParent.UpperInode?.Lookup(newName)?.Inode;
        var lowerTarget = targetParent.LookupInAnyLower(newName)?.Inode;
        var plan = NativeOverlayRename.Plan(this, targetParent, sourceOverlay, targetOverlay,
            upperTarget, lowerTarget, sameParent,
            sourceOverlay.Type == InodeType.Directory && targetParent.IsInsideRenameSource(sourceOverlay._state));
        if (plan <= 0) return plan;

        var oldNameFs = sourceEntry.Name;
        var newNameFs = FsName.FromBytes(newName);
        if ((plan & NativeOverlayRename.CopyOldParent) != 0)
        {
            var rc = CopyUpDirectory();
            if (rc < 0) return rc;
        }
        if ((plan & NativeOverlayRename.CopyNewParent) != 0)
        {
            var rc = targetParent.CopyUpDirectory();
            if (rc < 0) return rc;
        }
        var from = UpperInode;
        var to = targetParent.UpperInode;
        if (from == null || to == null) return -(int)Errno.EROFS;
        if ((plan & NativeOverlayRename.CopySource) != 0)
        {
            var rc = sourceOverlay.CopyUpToCurrentParent(oldNameFs, this, null);
            if (rc < 0) return rc;
        }

        // Driver calls can reenter the overlay. Check both upper parents,
        // the original child states and the physical names before staging.
        var actions = NativeOverlayRename.Validate(plan, IsCurrentUpperParent(from),
            targetParent.IsCurrentUpperParent(to),
            _state.HasChildState(oldNameFs, sourceOverlay._state) &&
            sourceOverlay.UpperInode != null &&
            NativeOverlayRename.SameBacking(sourceOverlay.UpperInode, from.Lookup(oldName)?.Inode),
            (targetOverlay == null || targetParent._state.HasChildState(newNameFs, targetOverlay._state)) &&
            NativeOverlayRename.SameBacking(upperTarget, to.Lookup(newName)?.Inode) &&
            NativeOverlayRename.SameBacking(lowerTarget, targetParent.LookupInAnyLower(newName)?.Inode));
        if (actions < 0) return actions;

        // Preserve the exact target inode and its internal markers until
        // the driver has committed the move. The gate hides this temporary
        // name from readers and other namespace operations.
        var parked = FsName.Empty;
        if ((actions & NativeOverlayRename.ParkTarget) != 0)
        {
            do
            {
                parked = FsName.FromString($".wh..rename-{Guid.NewGuid():N}");
            } while (to.Lookup(parked.Bytes) != null);
            var rc = to.Rename(newName, to, parked.Bytes);
            if (rc < 0) return rc;
        }

        var overwrittenKey = upperTarget?.Type == InodeType.Directory
            ? new InodeKey(upperTarget.Dev, upperTarget.Ino) : (InodeKey?)null;
        var publish = -(int)Errno.EIO;
        var restored = 0;
        try
        {
            publish = NativeOverlayRename.Publish(plan, from.Rename(oldName, to, newName));
        }
        finally
        {
            if (publish < 0 && !parked.IsEmpty)
                restored = to.Rename(parked.Bytes, to, newName);
        }
        if (publish < 0) return restored < 0 ? restored : publish;

        if (!parked.IsEmpty && to.Lookup(parked.Bytes) is { } previous)
        {
            if (previous.Inode?.Type == InodeType.Directory)
            {
                RemoveUpperOverlayInternalEntries(previous);
                to.Rmdir(parked.Bytes);
            }
            else
                to.Unlink(parked.Bytes);
        }

        osb.WhiteoutCodec.ClearEncodedWhiteout(targetParent, newName);
        osb.RemoveWhiteout(new InodeKey(targetParent.Dev, targetParent.Ino), newName);
        if ((publish & NativeOverlayRename.HideOld) != 0)
        {
            osb.AddWhiteout(new InodeKey(Dev, Ino), oldName);
            osb.WhiteoutCodec.TryCreateEncodedWhiteout(this, oldName);
        }
        if (overwrittenKey is { } key) osb.ForgetDirectory(key);
        if ((publish & NativeOverlayRename.MakeOpaque) != 0)
            osb.MarkOpaque(new InodeKey(sourceOverlay.Dev, sourceOverlay.Ino));

        _state.TryRemoveChildState(oldNameFs, sourceOverlay._state);
        targetParent._state.AttachChildState(newNameFs, sourceOverlay._state, sourceOverlay.LowerDentries,
            sourceOverlay.UpperDentry);
        foreach (var alias in Dentries)
            alias.TryUncacheChild(oldName, "OverlayInode.Rename.old-parent", out _);
        foreach (var alias in targetParent.Dentries)
            alias.TryUncacheChild(newName, "OverlayInode.Rename.new-parent.drop-stale", out _);
        InvalidateEntriesCache();
        if ((publish & NativeOverlayRename.CrossParent) != 0)
            targetParent.InvalidateEntriesCache();

        targetOverlay?.RefreshOverlayLinkCountFromSource("OverlayInode.Rename.overwrite-target");
        if ((publish & NativeOverlayRename.RefreshDirs) != 0)
        {
            RefreshOverlayLinkCountFromSource("OverlayInode.Rename.old-parent-refresh");
            if ((publish & NativeOverlayRename.CrossParent) != 0)
                targetParent.RefreshOverlayLinkCountFromSource("OverlayInode.Rename.new-parent-refresh");
        }
        else
            sourceOverlay.RefreshOverlayLinkCountFromSource("OverlayInode.Rename.source-refresh");
        return 0;
    }

    private bool IsCurrentUpperParent(Inode expected)
    {
        if (expected.IsFinalized || expected.IsNamespaceUnlinked ||
            !NativeOverlayRename.SameBacking(expected, UpperInode)) return false;
        var entry = UpperDentry!;
        return entry.Parent == null || ReferenceEquals(entry.Parent, entry) ||
               NativeOverlayRename.SameBacking(expected, entry.Parent.Inode?.Lookup(entry.Name)?.Inode);
    }

    private bool IsInsideRenameSource(OverlayNodeState source)
    {
        if (ReferenceEquals(source, _state)) return true;
        var parent = Dentries.Count == 0 ? null : Dentries[0].Parent;
        while (parent != null)
        {
            if (parent.Inode is OverlayInode overlay && ReferenceEquals(source, overlay._state)) return true;
            if (ReferenceEquals(parent.Parent, parent)) break;
            parent = parent.Parent;
        }
        return false;
    }

    public override int Rename(string oldName, Inode newParent, string newName)
    {
        return Rename(FsEncoding.EncodeUtf8(oldName), newParent, FsEncoding.EncodeUtf8(newName));
    }

    public override int Link(Dentry dentry, Inode oldInode)
    {
        lock (((OverlaySuperBlock)SuperBlock).NamespaceGate)
            return LinkLocked(dentry, oldInode);
    }

    private int LinkLocked(Dentry dentry, Inode oldInode)
    {
        if (oldInode is not OverlayInode oldOverlay)
            return -(int)Errno.EXDEV;
        if (Lookup(dentry.Name) != null)
            return -(int)Errno.EEXIST;

        // Link mutates directory entries, so parent must exist in upper
        if (UpperDentry == null)
        {
            var copyRc = CopyUpDirectory();
            if (copyRc < 0)
                return copyRc;
        }

        // Source must also be evaluated. If it only exists in lower, it needs to be copied up
        // because we can't create a hardlink in upper pointing to lower.
        // Inoverlayfs, a hardlink to a lower file triggers copy-up of the source.
        if (oldOverlay.UpperInode == null)
        {
            var res = oldOverlay.CopyUp(null);
            if (res < 0)
                return res;
        }

        if (UpperInode == null || oldOverlay.UpperInode == null)
            return -(int)Errno.EROFS;

        var osb = (OverlaySuperBlock)SuperBlock;
        // A hidden lower entry may leave an upper whiteout occupying the target name.
        osb.WhiteoutCodec.ClearEncodedWhiteout(this, dentry.Name.Bytes);
        osb.RemoveWhiteout(new InodeKey(Dev, Ino), dentry.Name.Bytes);

        var upperDentry = new Dentry(dentry.Name, null, UpperDentry, ((OverlaySuperBlock)SuperBlock).UpperSB);
        var linkRc = UpperInode.Link(upperDentry, oldOverlay.UpperInode);
        if (linkRc < 0)
            return linkRc;
        if (!osb.WhiteoutCodec.IsInternalMarkerName(dentry.Name.Bytes))
        {
            osb.WhiteoutCodec.ClearEncodedWhiteout(this, dentry.Name.Bytes);
            osb.RemoveWhiteout(new InodeKey(Dev, Ino), dentry.Name.Bytes);
        }

        var newOverlayInode = oldOverlay;
        newOverlayInode.InitializeOverlayLinkCount("OverlayInode.Link.copyup-source");
        dentry.Instantiate(newOverlayInode);
        newOverlayInode.RefreshOverlayLinkCountFromSource("OverlayInode.Link.refresh");
        InvalidateEntriesCache();

        return 0;
    }

    public override int Symlink(Dentry dentry, string target, int uid, int gid)
    {
        lock (((OverlaySuperBlock)SuperBlock).NamespaceGate)
            return SymlinkLocked(dentry, target, uid, gid);
    }

    private int SymlinkLocked(Dentry dentry, string target, int uid, int gid)
    {
        if (string.IsNullOrEmpty(target))
            return -(int)Errno.EINVAL;
        if (Lookup(dentry.Name) != null)
            return -(int)Errno.EEXIST;

        // Symlink mutates directory entries, so parent must exist in upper.
        if (UpperDentry == null)
        {
            var copyRc = CopyUpDirectory();
            if (copyRc < 0)
                return copyRc;
        }

        if (UpperDentry == null || UpperInode == null)
            return -(int)Errno.EROFS;

        var upperDentry = new Dentry(dentry.Name, null, UpperDentry, ((OverlaySuperBlock)SuperBlock).UpperSB);
        var symlinkRc = UpperInode.Symlink(upperDentry, target, uid, gid);
        if (symlinkRc < 0)
            return symlinkRc;
        var osb = (OverlaySuperBlock)SuperBlock;
        if (!osb.WhiteoutCodec.IsInternalMarkerName(dentry.Name.Bytes))
        {
            osb.WhiteoutCodec.ClearEncodedWhiteout(this, dentry.Name.Bytes);
            osb.RemoveWhiteout(new InodeKey(Dev, Ino), dentry.Name.Bytes);
        }

        var childState = _state.GetOrCreateChildState(dentry.Name, null, upperDentry);
        var newOverlayInode = new OverlayInode(SuperBlock, null, upperDentry, childState);
        dentry.Instantiate(newOverlayInode);
        InvalidateEntriesCache();
        return 0;
    }

    public override int Mknod(Dentry dentry, int mode, int uid, int gid, InodeType type, uint rdev)
    {
        lock (((OverlaySuperBlock)SuperBlock).NamespaceGate)
            return MknodLocked(dentry, mode, uid, gid, type, rdev);
    }

    private int MknodLocked(Dentry dentry, int mode, int uid, int gid, InodeType type, uint rdev)
    {
        if (Lookup(dentry.Name) != null)
            return -(int)Errno.EEXIST;

        // mknod mutates directory entries, so parent must exist in upper.
        if (UpperDentry == null)
        {
            var copyRc = CopyUpDirectory();
            if (copyRc < 0)
                return copyRc;
        }

        if (UpperDentry == null || UpperInode == null)
            return -(int)Errno.EROFS;

        var upperDentry = new Dentry(dentry.Name, null, UpperDentry, ((OverlaySuperBlock)SuperBlock).UpperSB);
        var mknodRc = UpperInode.Mknod(upperDentry, mode, uid, gid, type, rdev);
        if (mknodRc < 0)
            return mknodRc;

        var osb = (OverlaySuperBlock)SuperBlock;
        if (!osb.WhiteoutCodec.IsInternalMarkerName(dentry.Name.Bytes))
        {
            osb.WhiteoutCodec.ClearEncodedWhiteout(this, dentry.Name.Bytes);
            osb.RemoveWhiteout(new InodeKey(Dev, Ino), dentry.Name.Bytes);
        }

        var childState = _state.GetOrCreateChildState(dentry.Name, null, upperDentry);
        var newOverlayInode = new OverlayInode(SuperBlock, null, upperDentry, childState);
        dentry.Instantiate(newOverlayInode);
        InvalidateEntriesCache();
        return 0;
    }

    internal void InitializeOverlayLinkCount(string reason)
    {
        SetInitialLinkCount(ComputeOverlayLinkCount(), reason);
    }

    private int ComputeOverlayLinkCount()
    {
        if (Type == InodeType.Directory)
            return ComputeMergedDirectoryLinkCount();

        var source = SourceInode;
        var nlink = source != null
            ? checked((int)Math.Min(int.MaxValue, source.GetLinkCountForStat()))
            : 1;
        return Math.Max(0, nlink);
    }

    private int ComputeMergedDirectoryLinkCount()
    {
        var entries = GetEntries();
        var subdirCount = 0;
        foreach (var entry in entries)
        {
            if (entry.Name.IsDotOrDotDot) continue;
            if (entry.Type == InodeType.Directory) subdirCount++;
        }

        return 2 + subdirCount;
    }

    public override int SetXAttr(string name, ReadOnlySpan<byte> value, int flags)
    {
        if (UpperInode == null)
        {
            var res = CopyUp(null);
            if (res < 0) return res;
        }

        return UpperInode!.SetXAttr(name, value, flags);
    }

    public override int GetXAttr(string name, Span<byte> value)
    {
        if (UpperInode != null) return UpperInode.GetXAttr(name, value);
        if (LowerInode != null) return LowerInode.GetXAttr(name, value);
        return -(int)Errno.ENODATA;
    }

    public override int ListXAttr(Span<byte> list)
    {
        if (UpperInode != null) return UpperInode.ListXAttr(list);
        if (LowerInode != null) return LowerInode.ListXAttr(list);
        return 0;
    }

    public override int RemoveXAttr(string name)
    {
        if (UpperInode == null)
        {
            var res = CopyUp(null);
            if (res < 0) return res;
        }

        return UpperInode!.RemoveXAttr(name);
    }

    public override int UpdateTimes(DateTime? atime, DateTime? mtime, DateTime? ctime)
    {
        var resolveRc = ResolveMetadataMutationTarget(out var target);
        if (resolveRc < 0)
            return resolveRc;

        var rc = target!.UpdateTimes(atime, mtime, ctime);
        if (rc == 0 && target is SilkInode silkInode)
            silkInode.PersistMetadataImmediately();
        return rc;
    }

    public override int ReadToHost(FiberTask? task, LinuxFile linuxFile, Span<byte> buffer,
        long offset)
    {
        _ = task;
        return ReadWithPageCache(linuxFile, buffer, offset);
    }

    public override bool SupportsAsyncRead => ResolveSourceForFile(null)?.SupportsAsyncRead == true;

    public override ValueTask<int> ReadToHostAsync(FiberTask? task, LinuxFile? file, Memory<byte> buffer, long offset,
        bool noWait = false)
        => ResolveSourceForFile(file)?.ReadToHostAsync(task, file, buffer, offset, noWait) ?? ValueTask.FromResult(0);

    public override async ValueTask<int> PrepareWriteAsync(FiberTask? task, LinuxFile file, bool noWait = false)
    {
        if (task == null) return 0;
        var gate = ((OverlaySuperBlock)SuperBlock).NamespaceGate;
        Inode lower;
        NativeOverlayCopy.Source source;
        lock (gate)
        {
            if (UpperInode != null || LowerInode is not { SupportsAsyncRead: true, Type: InodeType.File } inode)
                return 0;
            lower = inode;
            source = new NativeOverlayCopy.Source(LowerDentry!, file.Dentry);
        }

        // A task can retire without running its continuation. Its registration
        // then releases all staged chunks, even during a suspended HTTP read.
        using var staged = new NativeOverlayCopy(source);
        if (!task.TryEnterAsyncOperation(null, out var operation) || operation == null)
            return -(int)Errno.ERESTARTSYS;
        try
        {
            if (!operation.TryAddRegistration(TaskAsyncRegistration.From(staged)))
                return -(int)Errno.ERESTARTSYS;
            byte[]? scratch = null;
            while (true)
            {
                var length = staged.Next(out var offset);
                if (length < 0) return length;
                if (length == 0) break;
                scratch ??= new byte[length];
                var count = await lower.ReadToHostAsync(task, file, scratch.AsMemory(0, length), offset, noWait);
                if (!operation.IsActive) return -(int)Errno.ERESTARTSYS;
                if (UpperInode != null) return 0;
                var rc = staged.Append(scratch.AsSpan(0, length), count);
                if (rc < 0) return rc;
            }

            lock (gate)
            {
                if (!operation.IsActive) return -(int)Errno.ERESTARTSYS;
                if (LowerDentry?.Inode is not { } current) return -(int)Errno.ENOENT;
                var attached = ReferenceEquals(lower, current) && (file.Dentry.Parent?.Inode is not OverlayInode parent ||
                    parent._state.HasChildState(file.Dentry.Name, _state));
                var rc = staged.Seal(new NativeOverlayCopy.Source(LowerDentry, file.Dentry), attached, UpperInode != null);
                if (rc != 0) return rc < 0 ? rc : 0;
                return CopyUp(file, false, staged, scratch);
            }
        }
        finally
        {
            operation.TryCompleteWithoutScheduling();
        }
    }

    public override ValueTask<int> ReadV(Engine engine, LinuxFile file, FiberTask? task, ArraySegment<Iovec> iovs,
        long offset, int flags)
    {
        var source = ResolveSourceForFile(file);
        return source != null
            ? source.ReadV(engine, file, task, iovs, offset, flags)
            : ValueTask.FromResult(0);
    }

    public override int WriteFromHost(FiberTask? task, LinuxFile linuxFile,
        ReadOnlySpan<byte> buffer, long offset)
    {
        _ = task;
        if (linuxFile == null) return -(int)Errno.EBADF;
        var copyRc = EnsureWritableBacking(linuxFile);
        if (copyRc < 0)
            return copyRc;

        var source = ResolveSourceForFile(linuxFile);
        if (source == null)
            return -(int)Errno.EROFS;

        var rc = source.WriteFromHost(null, linuxFile, buffer, offset);
        if (rc > 0)
            InvalidateAliasMappings();
        return rc;
    }

    public override ValueTask<int> WriteV(Engine engine, LinuxFile file, FiberTask? task,
        ArraySegment<Iovec> iovs, long offset, int flags)
    {
        if (Type == InodeType.File && !iovs.Any(iov => iov.Len != 0))
            return ValueTask.FromResult(0);
        var copyRc = EnsureWritableBacking(file);
        if (copyRc < 0)
            return ValueTask.FromResult(copyRc);

        var source = ResolveSourceForFile(file);
        if (source == null)
            return ValueTask.FromResult(-(int)Errno.EROFS);

        return WriteVCoreAsync();

        async ValueTask<int> WriteVCoreAsync()
        {
            var rc = await source.WriteV(engine, file, task, iovs, offset, flags);
            if (rc > 0)
                InvalidateAliasMappings();
            return rc;
        }
    }

    public override int ReadPage(LinuxFile? linuxFile, PageIoRequest request, Span<byte> pageBuffer)
    {
        if (request.Length < 0 || request.Length > pageBuffer.Length)
            return -(int)Errno.EINVAL;
        pageBuffer.Clear();
        if (request.Length == 0) return 0;
        var source = ResolvePagingSource(linuxFile);
        if (source != null)
            return source.ReadPage(linuxFile, request, pageBuffer);

        var rc = BackendRead(linuxFile, pageBuffer[..request.Length], request.FileOffset);
        return rc < 0 ? rc : 0;
    }

    public override int Readahead(LinuxFile? linuxFile, ReadaheadRequest request)
    {
        var source = ResolvePagingSource(linuxFile);
        return source?.Readahead(linuxFile, request) ?? 0;
    }

    public override int WritePage(LinuxFile? linuxFile, PageIoRequest request, ReadOnlySpan<byte> pageBuffer, bool sync)
    {
        if (request.Length < 0 || request.Length > pageBuffer.Length)
            return -(int)Errno.EINVAL;
        if (request.Length == 0) return 0;
        if (linuxFile == null) return -(int)Errno.EBADF;

        var copyRc = EnsureWritableBacking(linuxFile);
        if (copyRc < 0) return copyRc;

        var source = ResolveSourceForFile(linuxFile);
        if (source == null) return -(int)Errno.EROFS;
        return source.WritePage(linuxFile, request, pageBuffer, sync);
    }

    public override int WritePages(LinuxFile? linuxFile, WritePagesRequest request)
    {
        var source = ResolveSourceForFile(linuxFile);
        if (source != null) return source.WritePages(linuxFile, request);
        return 0;
    }

    // fsync requests WritebackOnly first, then a separate durability barrier.
    // Resolve the same backing as WritePages, including a still-open unlinked file.
    protected internal override int FlushWritebackToDurable(LinuxFile? linuxFile) =>
        ResolveSourceForFile(linuxFile)?.FlushWritebackToDurable(linuxFile) ?? 0;

    protected internal override ValueTask<int> FlushWritebackToDurableAsync(LinuxFile? linuxFile, FiberTask? task) =>
        ResolveSourceForFile(linuxFile)?.FlushWritebackToDurableAsync(linuxFile, task) ?? ValueTask.FromResult(0);

    public override void Sync(LinuxFile linuxFile) => ResolveSourceForFile(linuxFile)?.Sync(linuxFile);

    public override int SetPageDirty(long pageIndex)
    {
        var source = UpperInode ?? LowerInode ?? GetAnyOpenBackingInode();
        if (source != null) return source.SetPageDirty(pageIndex);
        return 0;
    }

    public override bool TryAcquireMappedPageHandle(LinuxFile? linuxFile, long pageIndex, long absoluteFileOffset,
        bool writable, out BackingPageHandle backingPageHandle)
    {
        if (writable)
        {
            var copyRc = EnsureWritableBacking(linuxFile);
            if (copyRc < 0)
            {
                backingPageHandle = default;
                return false;
            }
        }

        var source = ResolveSourceForFile(linuxFile);
        if (source == null)
        {
            backingPageHandle = default;
            return false;
        }

        return source.TryAcquireMappedPageHandle(linuxFile, pageIndex, absoluteFileOffset, writable, out backingPageHandle);
    }

    public override bool TryFlushMappedPage(LinuxFile? linuxFile, long pageIndex,
        PageWritebackMode mode = PageWritebackMode.Durable)
    {
        var source = ResolveSourceForFile(linuxFile);
        return source?.TryFlushMappedPage(linuxFile, pageIndex, mode) == true;
    }

    internal override int SyncCachedPage(LinuxFile? linuxFile, AddressSpace mapping,
        PageSyncRequest request)
    {
        var source = ResolveSourceForFile(linuxFile) as MappingBackedInode;
        return source?.SyncCachedPage(linuxFile, mapping, request) ?? 0;
    }

    internal override int SyncCachedPages(LinuxFile? linuxFile, AddressSpace mapping,
        WritePagesRequest request)
    {
        var source = ResolveSourceForFile(linuxFile) as MappingBackedInode;
        return source?.SyncCachedPages(linuxFile, mapping, request) ?? 0;
    }

    public override void Open(LinuxFile linuxFile)
    {
        var source = UpperInode ?? LowerInode;
        if (source == null) return;
        BindFileBacking(linuxFile, source, FileBackingTraceOperation.Open);
    }

    public override void Release(LinuxFile linuxFile)
    {
        _ = Flock(linuxFile, LinuxConstants.LOCK_UN);
        UnbindFileBacking(linuxFile, FileBackingTraceOperation.Release);
    }

    protected override void OnEvictCache()
    {
        _state.UnregisterAlias(this);
        base.OnEvictCache();
    }

    protected override void OnFinalizeDelete()
    {
        _state.UnregisterAlias(this);
        base.OnFinalizeDelete();
    }

    public override int Truncate(long size)
    {
        if (UpperInode != null)
        {
            var rc = UpperInode.Truncate(size);
            if (rc == 0)
                InvalidateAliasMappings();
            return rc;
        }
        if (LowerInode == null)
        {
            var detachedBacking = GetAnyOpenBackingInode();
            var rc = detachedBacking?.Truncate(size) ?? -(int)Errno.EROFS;
            if (rc == 0)
                InvalidateAliasMappings();
            return rc;
        }

        var res = CopyUp(null, size == 0);
        if (res < 0) return res;
        var truncateRc = UpperInode!.Truncate(size);
        if (truncateRc == 0)
            InvalidateAliasMappings();
        return truncateRc;
    }

    protected internal override int TruncateWithContextCore(long length, in FileMutationContext context)
    {
        var previousSize = (long)Size;
        if (UpperInode != null)
        {
            var rc = UpperInode.Truncate(length, context);
            if (rc < 0)
                return rc;
            InvalidateAliasMappings();
            if (length < previousSize)
                ProcessAddressSpaceSync.NotifyInodeTruncated(this, length, context);
            return rc;
        }

        if (LowerInode == null)
        {
            var detachedBacking = GetAnyOpenBackingInode();
            var rc = detachedBacking?.Truncate(length, context) ?? -(int)Errno.EROFS;
            if (rc == 0)
                InvalidateAliasMappings();
            if (rc == 0 && length < previousSize)
                ProcessAddressSpaceSync.NotifyInodeTruncated(this, length, context);
            return rc;
        }

        var res = CopyUp(null, length == 0);
        if (res < 0) return res;
        var truncateRc = UpperInode!.Truncate(length, context);
        if (truncateRc == 0)
            InvalidateAliasMappings();
        if (truncateRc == 0 && length < previousSize)
            ProcessAddressSpaceSync.NotifyInodeTruncated(this, length, context);
        return truncateRc;
    }

    public override List<DirectoryEntry> GetEntries()
    {
        lock (((OverlaySuperBlock)SuperBlock).NamespaceGate)
            return GetEntriesLocked();
    }

    private List<DirectoryEntry> GetEntriesLocked()
    {
        if (_state.TryGetCachedEntries(out var cachedEntries))
            return cachedEntries;

        var osb = (OverlaySuperBlock)SuperBlock;
        var dirKey = new InodeKey(Dev, Ino);
        var upper = UpperInode;
        var upperEntries = upper?.GetEntries();
        var visibility = osb.ResolveVisibility(dirKey, default, encodedOpaque: osb.WhiteoutCodec.IsEncodedOpaque(upper));
        var entries = new Dictionary<FsName, DirectoryEntry>(upperEntries?.Count ?? 0);

        // Merge lower layers from bottom to top. An opaque upper suppresses
        // the whole lower tree, including same-name subdirectories.
        if ((visibility & NativeOverlayWhiteouts.Visibility.Opaque) == 0)
            for (var i = LowerDentries.Count - 1; i >= 0; i--)
            {
                var lowerEntries = LowerDentries[i].Inode?.GetEntries();
                if (lowerEntries == null) continue;
                entries.EnsureCapacity(entries.Count + lowerEntries.Count);
                foreach (var e in lowerEntries)
                    if (!osb.WhiteoutCodec.IsInternalMarkerName(e.Name.Bytes))
                        entries[e.Name] = e;
            }

        if (upperEntries != null)
            foreach (var e in upperEntries)
            {
                // Only a device or an entry without a known type needs an inode probe.
                var child = e.Type is InodeType.CharDev or InodeType.Unknown ? upper!.Lookup(e.Name)?.Inode : null;
                var marker = NativeOverlayWhiteouts.Marker(e.Name.Bytes, child);
                switch (marker)
                {
                    case NativeOverlayWhiteouts.OpaqueMarker:
                        osb.MarkOpaque(dirKey);
                        break;
                    case NativeOverlayWhiteouts.DeviceMarker:
                        osb.AddWhiteout(dirKey, e.Name.Bytes);
                        break;
                    case > 0:
                        osb.AddWhiteout(dirKey, e.Name.Bytes[marker..]);
                        break;
                    case 0:
                        entries[e.Name] = e;
                        break;
                }
            }

        foreach (var whiteout in osb.GetWhiteouts(dirKey))
            entries.Remove(whiteout);

        List<DirectoryEntry> visibleEntries = [.. entries.Values];
        _state.SetCachedEntries(visibleEntries);
        return visibleEntries;
    }

    private Dentry? LookupInAnyLower(ReadOnlySpan<byte> name)
    {
        foreach (var lower in LowerDentries)
        {
            var candidate = lower.Inode?.Lookup(name);
            if (candidate != null) return candidate;
        }

        return null;
    }

    private Dentry? LookupInAnyLower(string name)
    {
        return LookupInAnyLower(FsEncoding.EncodeUtf8(name));
    }

    protected internal override int BackendRead(LinuxFile? linuxFile, Span<byte> buffer, long offset)
    {
        var source = ResolveSourceForFile(linuxFile);
        if (source != null) return source.ReadToHost(null, linuxFile!, buffer, offset);
        return 0;
    }

    protected internal override int BackendWrite(LinuxFile? linuxFile, ReadOnlySpan<byte> buffer, long offset)
    {
        if (linuxFile == null) return -(int)Errno.EBADF;
        var copyRc = EnsureWritableBacking(linuxFile);
        if (copyRc < 0) return copyRc;

        var source = ResolveSourceForFile(linuxFile);
        if (source == null) return -(int)Errno.EROFS;
        return source.WriteFromHost(null, linuxFile, buffer, offset);
    }
}

public interface IOverlayWhiteoutCodec
{
    bool IsInternalMarkerName(ReadOnlySpan<byte> name);
    bool HasEncodedWhiteout(Inode? upperDir, ReadOnlySpan<byte> name);
    bool IsEncodedOpaque(Inode? upperDir);
    bool IsEncodedOpaqueEntry(DirectoryEntry entry);
    bool TryDecodeEncodedWhiteout(DirectoryEntry entry, Inode? inode, out FsName targetName);
    bool IsWhiteoutInode(Inode? inode);
    bool TryCreateEncodedWhiteout(OverlayInode dir, ReadOnlySpan<byte> name);
    void ClearEncodedWhiteout(OverlayInode dir, ReadOnlySpan<byte> name);
}

public sealed class LogicalWhiteoutCodec : IOverlayWhiteoutCodec
{
    public bool IsInternalMarkerName(ReadOnlySpan<byte> name)
    {
        return false;
    }

    public bool HasEncodedWhiteout(Inode? upperDir, ReadOnlySpan<byte> name)
    {
        return false;
    }

    public bool IsEncodedOpaque(Inode? upperDir)
    {
        return false;
    }

    public bool IsEncodedOpaqueEntry(DirectoryEntry entry)
    {
        return false;
    }

    public bool TryDecodeEncodedWhiteout(DirectoryEntry entry, Inode? inode, out FsName targetName)
    {
        targetName = FsName.Empty;
        return false;
    }

    public bool IsWhiteoutInode(Inode? inode)
    {
        return false;
    }

    public bool TryCreateEncodedWhiteout(OverlayInode dir, ReadOnlySpan<byte> name)
    {
        return false;
    }

    public void ClearEncodedWhiteout(OverlayInode dir, ReadOnlySpan<byte> name)
    {
    }
}

public sealed class HybridWhiteoutCodec : IOverlayWhiteoutCodec
{
    private const int MaxStackEncodedWhiteoutBytes = 320;
    private static readonly byte[] OpaqueMarkerBytes = BuildEncodedName(default);

    public bool IsInternalMarkerName(ReadOnlySpan<byte> name) => NativeOverlayWhiteouts.Marker(name) != 0;

    public bool HasEncodedWhiteout(Inode? upperDir, ReadOnlySpan<byte> name) =>
        ProbeUpper(upperDir, name, out _);

    internal static bool ProbeUpper(Inode? upperDir, ReadOnlySpan<byte> name, out Dentry? upper)
    {
        upper = null;
        if (upperDir == null) return false;
        Span<byte> scratch = stackalloc byte[MaxStackEncodedWhiteoutBytes];
        if (upperDir.Lookup(EncodeName(name, scratch)) != null) return true;
        upper = upperDir.Lookup(name);
        return NativeOverlayWhiteouts.Marker(default, upper?.Inode) == NativeOverlayWhiteouts.DeviceMarker;
    }

    public bool IsEncodedOpaque(Inode? upperDir) => upperDir?.Lookup(OpaqueMarkerBytes) != null;

    public bool IsEncodedOpaqueEntry(DirectoryEntry entry) =>
        NativeOverlayWhiteouts.Marker(entry.Name.Bytes) == NativeOverlayWhiteouts.OpaqueMarker;

    public bool TryDecodeEncodedWhiteout(DirectoryEntry entry, Inode? inode, out FsName targetName)
    {
        var marker = NativeOverlayWhiteouts.Marker(entry.Name.Bytes, inode);
        targetName = marker switch
        {
            > 0 => FsName.FromBytes(entry.Name.Bytes[marker..]),
            NativeOverlayWhiteouts.DeviceMarker => entry.Name,
            _ => FsName.Empty
        };
        return !targetName.IsEmpty;
    }

    public bool IsWhiteoutInode(Inode? inode) =>
        NativeOverlayWhiteouts.Marker(default, inode) == NativeOverlayWhiteouts.DeviceMarker;

    public bool TryCreateEncodedWhiteout(OverlayInode dir, ReadOnlySpan<byte> name)
    {
        var parent = dir.UpperDentry;
        var upper = dir.UpperInode;
        if (parent == null || upper is not (TmpfsInode or HostInode or SilkInode)) return false;
        if (upper.Lookup(name) != null) return false;
        var encoded = upper is SilkInode ? FsName.FromOwnedBytes(BuildEncodedName(name)) : FsName.FromBytes(name);
        if (upper is SilkInode && upper.Lookup(encoded.Bytes) != null) return false;
        var dentry = new Dentry(encoded, null, parent, parent.SuperBlock);
        return upper.Mknod(dentry, 0x1B6, 0, 0, InodeType.CharDev, 0) == 0;
    }

    public void ClearEncodedWhiteout(OverlayInode dir, ReadOnlySpan<byte> name)
    {
        var upper = dir.UpperInode;
        if (upper == null) return;
        if (IsWhiteoutInode(upper.Lookup(name)?.Inode))
        {
            upper.Unlink(name);
            return;
        }

        Span<byte> scratch = stackalloc byte[MaxStackEncodedWhiteoutBytes];
        var encoded = EncodeName(name, scratch);
        if (upper.Lookup(encoded) != null) upper.Unlink(encoded);
    }

    private static byte[] BuildEncodedName(ReadOnlySpan<byte> name)
    {
        var result = new byte[NativeOverlayWhiteouts.Encode(name, default)];
        NativeOverlayWhiteouts.Encode(name, result);
        return result;
    }

    private static ReadOnlySpan<byte> EncodeName(ReadOnlySpan<byte> name, Span<byte> scratch)
    {
        var length = NativeOverlayWhiteouts.Encode(name, scratch);
        return length <= scratch.Length ? scratch[..length] : BuildEncodedName(name);
    }
}
