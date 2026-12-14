using System.Buffers;
using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.SilkFS;

namespace Fiberish.VFS;

/// <summary>
///     Core-side VFS adapter for SilkFS.
///     SilkFS project stays storage-focused and independent from Core VFS types.
/// </summary>
public sealed class SilkFileSystem : FileSystem
{
    public SilkFileSystem(DeviceNumberManager? devManager = null, MemoryRuntimeContext? memoryContext = null)
        : base(devManager, memoryContext)
    {
        Name = "silkfs";
    }

    public override SuperBlock ReadSuper(FileSystemType fsType, int flags, string devName, object? data)
    {
        var options = data as SilkFsOptions ?? SilkFsOptions.FromSource(devName);
        if (data is string mountOptions)
        {
            foreach (var option in mountOptions.Split(','))
            {
                const string thresholdKey = "inline_threshold_bytes=";
                if (option.StartsWith(thresholdKey, StringComparison.Ordinal))
                    options = options with { InlineThresholdBytes = int.Parse(option[thresholdKey.Length..]) };
            }
        }
        var repository = new SilkRepository(options);
        repository.Initialize();

        var sb = new SilkSuperBlock(fsType, repository, DevManager, MemoryContext);
        try
        {
            sb.LoadFromMetadata();
            return sb;
        }
        catch
        {
            sb.AbortInitialization();
            throw;
        }
    }
}

public sealed class SilkSuperBlock : SuperBlock, IDentryCacheDropper, IDisposable
{
    private ulong _nextIno = 1;
    private readonly Dictionary<ulong, FsNameMap<Dentry>> _dentriesByParent = [];
    private readonly object _metadataSessionGate = new();
    private SilkMetadataSession? _metadataSession;
    private bool _metadataSessionDisposed;
    private int _shutdownState;

    public SilkSuperBlock(FileSystemType type, SilkRepository repository, DeviceNumberManager devManager,
        MemoryRuntimeContext? memoryContext = null) : base(devManager, memoryContext ?? new MemoryRuntimeContext())
    {
        Type = type;
        Repository = repository;
    }

    public SilkRepository Repository { get; }
    public long QuotaBytes => Repository.Options.QuotaBytes;
    public long UsedBytes => Interlocked.Read(ref _usedBytes);
    private long _usedBytes;

    // Size-changing operations hold the metadata session gate across quota check and mutation.
    internal bool CanGrow(long oldSize, long newSize) =>
        newSize <= oldSize || QuotaBytes == 0 || newSize - oldSize <= QuotaBytes - UsedBytes;

    internal int LimitWrite(long oldSize, long offset, int length)
    {
        if (offset < 0) return -(int)Errno.EINVAL;
        if (offset > long.MaxValue - length) return -(int)Errno.EFBIG;
        if (length == 0) return 0;
        const long maxSize = ((long)uint.MaxValue + 1) * LinuxConstants.PageSize;
        var limit = QuotaBytes == 0 ? maxSize :
            oldSize + Math.Min(maxSize - oldSize, Math.Max(0, QuotaBytes - UsedBytes));
        if (offset >= limit) return -(int)Errno.ENOSPC;
        return (int)Math.Min(length, limit - offset);
    }

    internal void AccountSizeChange(long delta) => Interlocked.Add(ref _usedBytes, delta);

    public override FileSystemCapacity GetCapacity()
    {
        // The explicit quota is a logical byte limit (including sparse and
        // inline files), independent of physical payload allocation.
        if (QuotaBytes > 0)
        {
            var free = Math.Max(0, QuotaBytes - UsedBytes);
            return FileSystemCapacity.FromBytes((ulong)QuotaBytes, (ulong)free, (ulong)free);
        }

        // Unlimited Native volumes report the actual backing volume. OPFS
        // has no synchronous per-volume capacity query; report unknown there.
        return FileSystemCapacity.ForHostPath(Repository.Options.LiveDataPath);
    }

    public override Inode AllocInode()
    {
        lock (Lock)
        {
            var inode = new SilkInode(_nextIno++, this, Repository);
            TrackInode(inode);
            return inode;
        }
    }

    public override void WriteInode(Inode inode)
    {
    }

    public long DropDentryCache()
    {
        if (Root == null) return 0;

        long dropped = 0;
        var children = Root.Children.Values.ToList();
        foreach (var child in children)
        {
            if (child.IsMounted) continue;
            dropped += VfsShrinker.DetachCachedSubtree(child);
        }

        return dropped;
    }

    protected override void Shutdown()
    {
        if (Interlocked.Exchange(ref _shutdownState, 1) != 0)
            return;

        try { FlushVolume(); }
        finally
        {
            base.Shutdown();
            _dentriesByParent.Clear();
            DisposeMetadataSession();
        }
    }

    internal void AbortInitialization()
    {
        // A partially loaded mount must close SQLite without flushing incomplete state.
        if (Interlocked.Exchange(ref _shutdownState, 1) != 0) return;
        try { base.Shutdown(); }
        finally { DisposeMetadataSession(); }
    }

    public void FlushVolume()
    {
        List<SilkInode> trackedInodes;
        lock (Lock)
        {
            trackedInodes = Inodes.OfType<SilkInode>().Where(inode => !inode.IsFinalized).ToList();
        }
        using var lease = AcquireMetadataSession(out var session);
        foreach (var inode in trackedInodes)
            inode.FlushForShutdown(session);
    }

    public bool ContainsDentry(ulong parentIno, ReadOnlySpan<byte> name)
    {
        lock (Lock)
        {
            return _dentriesByParent.TryGetValue(parentIno, out var names) && names.TryGetValue(name, out _);
        }
    }

    public bool TryGetDentry(ulong parentIno, ReadOnlySpan<byte> name, out Dentry dentry)
    {
        lock (Lock)
        {
            if (_dentriesByParent.TryGetValue(parentIno, out var names) && names.TryGetValue(name, out dentry))
                return true;
        }

        dentry = null!;
        return false;
    }

    public void SetDentry(ulong parentIno, Dentry dentry)
    {
        lock (Lock)
        {
            if (!_dentriesByParent.TryGetValue(parentIno, out var names))
            {
                names = new FsNameMap<Dentry>();
                _dentriesByParent[parentIno] = names;
            }

            names.Set(dentry.Name, dentry);
        }
    }

    public bool RemoveDentry(ulong parentIno, ReadOnlySpan<byte> name, out Dentry? removed)
    {
        lock (Lock)
        {
            if (_dentriesByParent.TryGetValue(parentIno, out var names) && names.Remove(name, out removed))
            {
                if (names.Count == 0)
                    _dentriesByParent.Remove(parentIno);
                return true;
            }
        }

        removed = null;
        return false;
    }

    internal static long ToUnixNanoseconds(DateTime value)
    {
        var utc = value.Kind == DateTimeKind.Utc ? value : value.ToUniversalTime();
        var offset = new DateTimeOffset(utc);
        var seconds = offset.ToUnixTimeSeconds();
        var nanos = utc.Ticks % TimeSpan.TicksPerSecond * 100;
        return checked(seconds * 1_000_000_000L + nanos);
    }

    internal static DateTime FromUnixNanoseconds(long nanoseconds)
    {
        var seconds = nanoseconds / 1_000_000_000L;
        var nanosRemainder = nanoseconds % 1_000_000_000L;
        return DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime.AddTicks(nanosRemainder / 100);
    }

    public SilkInode? GetOrLoadInode(long ino)
    {
        lock (Lock)
        {
            var tracked = Inodes.OfType<SilkInode>().FirstOrDefault(i => (long)i.Ino == ino && !i.IsCacheEvicted);
            if (tracked != null) return tracked;
        }

        using var lease = AcquireMetadataSession(out var session);
        var rec = session.GetInode(ino);
        if (rec == null) return null;

        var loaded = new SilkInode((ulong)rec.Value.Ino, this, Repository)
        {
            Type = SilkInode.MapInodeType(rec.Value.Kind)
        };
        loaded.RestorePersistedMetadata(rec.Value);
        var persistedNlink = (int)Math.Max(0, rec.Value.Nlink);
        if (rec.Value.Ino == SilkMetadataStore.RootInode && loaded.Type == InodeType.Directory && persistedNlink < 2)
            persistedNlink = 2;
        loaded.SetInitialLinkCount(persistedNlink, "SilkSuperBlock.GetOrLoadInode");
        loaded.RestorePersistedTimestamps(rec.Value);
        loaded.LoadXAttrsFromMetadata(session);
        loaded.LoadInlinePayload(session);
        if (loaded.Type == InodeType.Symlink)
            loaded.LoadDataFromMetadata();

        lock (Lock)
        {
            var tracked = Inodes.OfType<SilkInode>().FirstOrDefault(i => (long)i.Ino == ino && !i.IsCacheEvicted);
            if (tracked != null) return tracked;
            TrackInode(loaded);
        }

        return loaded;
    }

    public void LoadFromMetadata()
    {
        using var lease = AcquireMetadataSession(out var session);
        var orphanInodes = session.ListOrphanInodes();
        foreach (var orphanIno in orphanInodes)
        {
            Repository.DeleteLiveInodeData(orphanIno);
            session.DeleteInode(orphanIno);
        }

        var inodeRecords = session.ListInodes();
        _usedBytes = inodeRecords.Where(rec => rec.Kind == SilkInodeKind.File).Sum(rec => rec.Size);
        long maxIno = 0;

        SilkInode? rootInode = null;
        foreach (var rec in inodeRecords)
        {
            if (rec.Ino == SilkMetadataStore.RootInode)
                rootInode = GetOrLoadInode(rec.Ino);
            if (rec.Ino > maxIno) maxIno = rec.Ino;
        }

        if (rootInode == null)
        {
            rootInode = (SilkInode)AllocInode();
            rootInode.Type = InodeType.Directory;
            rootInode.Mode = 0x1FF;
            rootInode.SetInitialLinkCount(2, "SilkSuperBlock.LoadFromMetadata.root-init");
            session.UpsertInode((long)rootInode.Ino, SilkInodeKind.Directory, rootInode.Mode, 0, 0,
                rootInode.LinkCount);
            maxIno = Math.Max(maxIno, (long)rootInode.Ino);
        }

        Root = new Dentry(FsName.Empty, rootInode, null, this);
        Root.Parent = Root;

        var primaryDentryByInode = new Dictionary<long, Dentry> { [SilkMetadataStore.RootInode] = Root };
        var pending = session.ListDentries();
        while (pending.Count > 0)
        {
            var progressed = false;
            for (var i = pending.Count - 1; i >= 0; i--)
            {
                var rec = pending[i];
                if (rec.Name.Length == 0)
                {
                    if (rec.Ino == SilkMetadataStore.RootInode)
                    {
                        primaryDentryByInode.TryAdd(rec.Ino, Root);
                        pending.RemoveAt(i);
                        progressed = true;
                        continue;
                    }

                    throw new InvalidDataException(
                        $"Silk metadata contains an empty dentry name for parent={rec.ParentIno} ino={rec.Ino}.");
                }

                if (!primaryDentryByInode.TryGetValue(rec.ParentIno, out var parent)) continue;

                var childName = FsName.FromOwnedBytes(rec.Name);
                var child = new Dentry(childName, null, parent, this);
                if (parent.Inode is SilkInode dirInode)
                    dirInode.RegisterChild(parent, childName, child);
                else
                    parent.CacheChild(child, "SilkSuperBlock.LoadFromMetadata");

                primaryDentryByInode.TryAdd(rec.Ino, child);
                pending.RemoveAt(i);
                progressed = true;
            }

            if (!progressed) break;
        }

        _nextIno = (ulong)Math.Max(maxIno + 1, 2);
    }

    internal MetadataSessionLease AcquireMetadataSession(out SilkMetadataSession session)
    {
        Monitor.Enter(_metadataSessionGate);
        try
        {
            ObjectDisposedException.ThrowIf(_metadataSessionDisposed, this);
            session = _metadataSession ??= Repository.OpenMetadataSession();
            return new MetadataSessionLease(this);
        }
        catch
        {
            Monitor.Exit(_metadataSessionGate);
            throw;
        }
    }

    private void DisposeMetadataSession()
    {
        lock (_metadataSessionGate)
        {
            if (_metadataSessionDisposed)
                return;

            _metadataSession?.Dispose();
            _metadataSession = null;
            _metadataSessionDisposed = true;
        }
    }

    public void Dispose()
    {
        Shutdown();
        GC.SuppressFinalize(this);
    }

    internal readonly struct MetadataSessionLease : IDisposable
    {
        private readonly SilkSuperBlock? _owner;

        public MetadataSessionLease(SilkSuperBlock owner)
        {
            _owner = owner;
        }

        public void Dispose()
        {
            if (_owner != null)
                Monitor.Exit(_owner._metadataSessionGate);
        }
    }
}

public sealed class SilkInode : MappingBackedInode, IHostMappedCacheDropper
{
    private static readonly FsName DotName = FsName.FromString(".");
    private static readonly FsName DotDotName = FsName.FromString("..");
    private static readonly AsyncLocal<int> NamespaceMutationDepth = new();
    private readonly object _flockGate = new();
    private readonly HashSet<LinuxFile> _sharedHolders = [];
    private readonly FsNameSet _childNames = [];
    private readonly HashSet<long> _dirtyPageIndexes = [];
    private readonly Lock _dirtyPageLock = new();
    private readonly Lock _mappedCacheLock = new();
    private readonly SilkRepository _repository;
    private readonly FsNameMap<byte[]> _xAttrs = [];
    private List<DirectoryEntry>? _cachedEntries;
    private MappedFilePageCache? _mappedPageCache;
    private DateTime _atime = DateTime.Now;
    private DateTime _ctime = DateTime.Now;
    private int _metadataDirty;
    private int _metadataMutationSuppressionDepth;
    private int _mode;
    private DateTime _mtime = DateTime.Now;
    private uint _rdev;
    private ulong _size;
    private byte[]? _symlinkData;
    private byte[]? _inlineData;
    private int _uid;
    private int _gid;

    public SilkInode(ulong ino, SilkSuperBlock sb, SilkRepository repository)
    {
        Ino = ino;
        SuperBlock = sb;
        MTime = ATime = CTime = DateTime.Now;
        _repository = repository;
    }

    private SilkSuperBlock SilkSb => (SilkSuperBlock)SuperBlock;

    public override bool SupportsMmap => Type == InodeType.File;

    private ISilkAsyncPayloadReader? AsyncPayloadReader =>
        Type == InodeType.File && _inlineData == null && _repository.Options.PageCacheMode == SilkFsPageCacheMode.Software
            ? _repository.PayloadStore as ISilkAsyncPayloadReader
            : null;

    public override bool SupportsAsyncRead => AsyncPayloadReader != null;
    public override bool SupportsAsyncMappingRead => SupportsAsyncRead;

    private void InvalidatePendingPayloadReads()
    {
        if (SupportsAsyncRead) InvalidateAsyncMappingReads();
    }

    protected override AddressSpacePolicy.AddressSpaceCacheClass? MappingCacheClass =>
        AddressSpacePolicy.AddressSpaceCacheClass.File;

    private static bool IsNamespaceMutationSuppressed => NamespaceMutationDepth.Value > 0;
    private bool IsMetadataMutationTrackingSuppressed => _metadataMutationSuppressionDepth > 0;

    private void TouchDirectoryMutationTimestamps()
    {
        var now = DateTime.Now;
        MTime = now;
        CTime = now;
    }

    private void AttachNamespaceChild(Dentry parentDentry, Dentry childDentry, string reason)
    {
        parentDentry.CacheChild(childDentry, reason);
    }

    private bool DetachNamespaceChild(Dentry parentDentry, ReadOnlySpan<byte> name, string reason,
        out Dentry? removed)
    {
        return parentDentry.TryUncacheChild(name, reason, out removed);
    }

    public void RegisterChild(Dentry parentDentry, FsName name, Dentry childDentry)
    {
        lock (Lock)
        {
            SilkSb.SetDentry(Ino, childDentry);
            AttachNamespaceChild(parentDentry, childDentry, "SilkInode.RegisterChild");
            _childNames.Add(name);
        }
    }

    public override int Mode
    {
        get => _mode;
        set
        {
            if (_mode == value)
                return;
            _mode = value;
            OnMetadataFieldChanged();
        }
    }

    public override int Uid
    {
        get => _uid;
        set
        {
            if (_uid == value)
                return;
            _uid = value;
            OnMetadataFieldChanged();
        }
    }

    public override int Gid
    {
        get => _gid;
        set
        {
            if (_gid == value)
                return;
            _gid = value;
            OnMetadataFieldChanged();
        }
    }

    public override ulong Size
    {
        get => _size;
        set
        {
            if (_size == value)
                return;
            if (Type == InodeType.File && !IsMetadataMutationTrackingSuppressed)
                SilkSb.AccountSizeChange(checked((long)value - (long)_size));
            _size = value;
            InvalidatePendingPayloadReads();
            OnMetadataFieldChanged();
        }
    }

    public override DateTime MTime
    {
        get => _mtime;
        set
        {
            if (_mtime == value)
                return;
            _mtime = value;
            OnMetadataFieldChanged();
        }
    }

    public override DateTime ATime
    {
        get => _atime;
        set
        {
            if (_atime == value)
                return;
            _atime = value;
            OnMetadataFieldChanged();
        }
    }

    public override DateTime CTime
    {
        get => _ctime;
        set
        {
            if (_ctime == value)
                return;
            _ctime = value;
            OnMetadataFieldChanged();
        }
    }

    public override uint Rdev
    {
        get => _rdev;
        set
        {
            if (_rdev == value)
                return;
            _rdev = value;
            OnMetadataFieldChanged();
        }
    }

    FilePageBackendDiagnostics IHostMappedCacheDropper.GetMappedCacheDiagnostics()
    {
        return GetMappedPageCacheDiagnostics();
    }

    bool IHostMappedCacheDropper.TryDescribeMappedPage(long filePageIndex, IntPtr pointer,
        out FilePageLeaseDiagnostics diagnostics)
    {
        lock (_mappedCacheLock)
        {
            diagnostics = default;
            return _mappedPageCache?.TryDescribePagePointer(filePageIndex, pointer, out diagnostics) == true;
        }
    }

    long IHostMappedCacheDropper.TrimMappedCache(bool aggressive)
    {
        lock (_mappedCacheLock)
        {
            return _mappedPageCache?.Trim(aggressive) ?? 0;
        }
    }

    HostPageResidencyStatus IHostMappedCacheDropper.CheckPageResidency(long filePageIndex)
    {
        lock (_mappedCacheLock)
        {
            return _mappedPageCache?.CheckPageResidency(filePageIndex) ?? HostPageResidencyStatus.NonResident;
        }
    }

    bool IHostMappedCacheDropper.TryPrefaultPage(long filePageIndex, bool writable)
    {
        lock (_mappedCacheLock)
        {
            return _mappedPageCache?.TryPrefaultPage(filePageIndex, writable) ?? false;
        }
    }

    bool IHostMappedCacheDropper.TryLockPageRange(long startFilePageIndex, int pageCount, out int lockedPages)
    {
        lock (_mappedCacheLock)
        {
            if (_mappedPageCache != null)
                return _mappedPageCache.TryLockPageRange(startFilePageIndex, pageCount, out lockedPages);
            lockedPages = 0;
            return false;
        }
    }

    bool IHostMappedCacheDropper.TryUnlockPageRange(long startFilePageIndex, int pageCount)
    {
        lock (_mappedCacheLock)
        {
            return _mappedPageCache?.TryUnlockPageRange(startFilePageIndex, pageCount) ?? true;
        }
    }

    private static readonly byte[] ZeroPunchBuffer = new byte[64 * 1024];

    protected override int PunchHoleBackingCore(long offset, long length)
    {
        try
        {
            using var scope = EnterMetadataSessionScope(out var session);
            if (!FlushDirtyDataIfNeeded(null)) return -(int)Errno.EIO;
            if (_inlineData != null)
            {
                var data = (byte[])_inlineData.Clone();
                var end = Math.Min(data.LongLength, offset + length);
                if (end > offset) data.AsSpan((int)offset, (int)(end - offset)).Clear();
                PersistInlinePayload(session, data);
                return 0;
            }

            using var handle = _repository.OpenLiveInodeHandle((long)Ino, FileMode.Open, FileAccess.ReadWrite);
            InvalidatePendingPayloadReads();
            var remaining = length;
            var current = offset;
            while (remaining > 0)
            {
                var chunk = (int)Math.Min(ZeroPunchBuffer.Length, remaining);
                handle.Write(ZeroPunchBuffer.AsSpan(0, chunk), current);
                current += chunk;
                remaining -= chunk;
            }
            return 0;
        }
        catch (UnauthorizedAccessException)
        {
            return -(int)Errno.EACCES;
        }
        catch (IOException)
        {
            return -(int)Errno.EIO;
        }
    }

    internal override bool PreferHostMappedMappingPage(PageCacheAccessMode accessMode)
    {
        return Type == InodeType.File && _inlineData == null &&
               _repository.Options.PageCacheMode != SilkFsPageCacheMode.Software &&
               SuperBlock.MemoryContext.HostMemoryMapGeometry.SupportsMappedFileBackend &&
               _repository.PayloadStore.GetHostMappingPath((long)Ino) != null;
    }

    internal void LoadInlinePayload(SilkMetadataSession session)
    {
        if (Type != InodeType.File) return;
        _inlineData = session.GetInlineData((long)Ino);
        if (_inlineData != null && _repository.PayloadStore.Exists((long)Ino))
            _repository.DeleteLiveInodeData((long)Ino); // interrupted promotion
    }

    private void PersistInlinePayload(SilkMetadataSession session, byte[] data)
    {
        session.UpdateInlinePayload((long)Ino, data, data.Length);
        _inlineData = data;
    }

    private void PromoteInlinePayload(SilkMetadataSession session, long length)
    {
        if (_inlineData == null) return;
        using var handle = _repository.OpenLiveInodeHandle((long)Ino, FileMode.Create, FileAccess.ReadWrite);
        handle.SetLength(length);
        var copyLength = (int)Math.Min(length, _inlineData.Length);
        if (copyLength != 0)
            handle.Write(_inlineData.AsSpan(0, copyLength), 0);
        handle.Flush();
        session.UpdateInlinePayload((long)Ino, null, length);
        // Existing allocated cache pages remain authoritative for their page indices.
        // Future misses may use host-mapped windows without replacing live guest mappings.
        _inlineData = null;
    }

    public static SilkInodeKind MapInodeKind(InodeType type)
    {
        return type switch
        {
            InodeType.Directory => SilkInodeKind.Directory,
            InodeType.File => SilkInodeKind.File,
            InodeType.Symlink => SilkInodeKind.Symlink,
            InodeType.CharDev => SilkInodeKind.CharDevice,
            InodeType.BlockDev => SilkInodeKind.BlockDevice,
            InodeType.Fifo => SilkInodeKind.Fifo,
            InodeType.Socket => SilkInodeKind.Socket,
            _ => SilkInodeKind.File
        };
    }

    public static InodeType MapInodeType(SilkInodeKind type)
    {
        return type switch
        {
            SilkInodeKind.Directory => InodeType.Directory,
            SilkInodeKind.File => InodeType.File,
            SilkInodeKind.Symlink => InodeType.Symlink,
            SilkInodeKind.CharDevice => InodeType.CharDev,
            SilkInodeKind.BlockDevice => InodeType.BlockDev,
            SilkInodeKind.Fifo => InodeType.Fifo,
            SilkInodeKind.Socket => InodeType.Socket,
            _ => InodeType.File
        };
    }

    private static IDisposable SuppressNamespaceMetadataMutations()
    {
        return new NamespaceMutationScope();
    }

    private IDisposable SuppressMetadataMutationTracking()
    {
        return new MetadataMutationTrackingScope(this);
    }

    private SilkSuperBlock.MetadataSessionLease EnterMetadataSessionScope(out SilkMetadataSession session)
    {
        return SilkSb.AcquireMetadataSession(out session);
    }

    internal void RestorePersistedMetadata(SilkInodeRecord record)
    {
        using var suppression = SuppressMetadataMutationTracking();
        Type = MapInodeType(record.Kind);
        Mode = record.Mode;
        Uid = record.Uid;
        Gid = record.Gid;
        Rdev = (uint)record.Rdev;
        Size = (ulong)Math.Max(0, record.Size);
        RestorePersistedTimestamps(record);
    }

    internal void RestorePersistedTimestamps(SilkInodeRecord record)
    {
        using var suppression = SuppressMetadataMutationTracking();
        ATime = SilkSuperBlock.FromUnixNanoseconds(record.ATimeNs);
        MTime = SilkSuperBlock.FromUnixNanoseconds(record.MTimeNs);
        CTime = SilkSuperBlock.FromUnixNanoseconds(record.CTimeNs);
    }

    public void LoadXAttrsFromMetadata(SilkMetadataSession session)
    {
        lock (Lock)
        {
            _xAttrs.Clear();
        foreach (var kv in session.ListXAttrs((long)Ino))
                _xAttrs.Set(FsName.FromBytes(kv.Key), kv.Value.ToArray());
        }
    }

    public void LoadDataFromMetadata()
    {
        if (Type != InodeType.Symlink) return;
        var data = _repository.ReadLiveInodeData((long)Ino);
        if (data == null) return;

        _symlinkData = data.Length == 0 ? Array.Empty<byte>() : [.. data];
        Size = (ulong)_symlinkData.Length;
    }

    private void InvalidateEntriesCache()
    {
        lock (Lock)
        {
            _cachedEntries = null;
        }
    }

    private void SyncSelf(SilkMetadataSession session)
    {
        session.UpsertInode(
            (long)Ino,
            MapInodeKind(Type),
            Mode,
            Uid,
            Gid,
            LinkCount,
            Rdev,
            (long)Size,
            SilkSuperBlock.ToUnixNanoseconds(ATime),
            SilkSuperBlock.ToUnixNanoseconds(MTime),
            SilkSuperBlock.ToUnixNanoseconds(CTime));
    }

    private void MarkMetadataDirty()
    {
        Volatile.Write(ref _metadataDirty, 1);
    }

    private void OnMetadataFieldChanged()
    {
        if (!IsMetadataMutationTrackingSuppressed)
            MarkMetadataDirty();
    }

    private void FlushDirtyMetadataIfNeeded(SilkMetadataSession session)
    {
        if (Interlocked.Exchange(ref _metadataDirty, 0) == 0)
            return;

        try
        {
            SyncSelf(session);
        }
        catch
        {
            MarkMetadataDirty();
            throw;
        }
    }

    private void FlushDirtyMetadataIfNeeded()
    {
        using var metadataScope = EnterMetadataSessionScope(out var session);
        FlushDirtyMetadataIfNeeded(session);
    }

    internal void FlushForShutdown(SilkMetadataSession session)
    {
        if (!FlushDirtyDataIfNeeded(null))
            throw new IOException($"Failed to flush SilkFS inode {Ino}.");
        if (Type == InodeType.File && (_inlineData != null || _repository.PayloadStore.Exists((long)Ino)) &&
            FlushWritebackToDurable(null) < 0)
            throw new IOException($"Failed to make SilkFS inode {Ino} durable.");
        FlushDirtyMetadataIfNeeded(session);
    }

    internal void PersistMetadataImmediately()
    {
        FlushDirtyMetadataIfNeeded();
    }

    public override int UpdateTimes(DateTime? atime, DateTime? mtime, DateTime? ctime)
    {
        var rc = base.UpdateTimes(atime, mtime, ctime);
        if (rc == 0)
            MarkMetadataDirty();

        return rc;
    }

    protected internal override int BackendRead(LinuxFile? linuxFile, Span<byte> buffer, long offset)
    {
        if (Type == InodeType.Directory) return 0;
        if (Type == InodeType.Symlink)
            lock (Lock)
            {
                EnsureSymlinkDataLoadedLocked();
                if (_symlinkData == null || offset >= _symlinkData.Length) return 0;
                var n = Math.Min(buffer.Length, _symlinkData.Length - (int)offset);
                _symlinkData.AsSpan((int)offset, n).CopyTo(buffer);
                return n;
            }

        if (offset < 0) return -(int)Errno.EINVAL;

        var fileSize = (long)Size;
        if (offset >= fileSize) return 0;

        try
        {
            using var scope = EnterMetadataSessionScope(out _);
            buffer = buffer[..(int)Math.Min(buffer.Length, fileSize - offset)];
            if (_inlineData != null)
            {
                var length = (int)Math.Min(buffer.Length, Math.Max(0, _inlineData.LongLength - offset));
                if (length > 0) _inlineData.AsSpan((int)offset, length).CopyTo(buffer);
                return length;
            }

            if (GetOpenPayloadHandle(linuxFile) is { CanRead: true } handle)
                try
                {
                    return handle.Read(buffer, offset);
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                {
                    // O_WRONLY handles cannot service read-for-prefill; fall back to a temporary read handle.
                }

            using var tempHandle = _repository.OpenLiveInodeHandle((long)Ino, FileMode.Open, FileAccess.Read);
            return tempHandle.Read(buffer, offset);
        }
        catch (FileNotFoundException)
        {
            return -(int)Errno.EIO;
        }
        catch (DirectoryNotFoundException)
        {
            return -(int)Errno.EIO;
        }
        catch (IOException)
        {
            return -(int)Errno.EIO;
        }
    }

    public override int Readlink(out byte[]? target)
    {
        lock (Lock)
        {
            EnsureSymlinkDataLoadedLocked();
            if (Type != InodeType.Symlink || _symlinkData == null)
            {
                target = null;
                return -(int)Errno.EINVAL;
            }

            target = _symlinkData;
            return 0;
        }
    }

    public override bool RevalidateCachedChild(Dentry parent, ReadOnlySpan<byte> name, Dentry cached)
    {
        using var metadataScope = EnterMetadataSessionScope(out var session);
        lock (Lock)
        {
            return TryHydrateChildDentry(parent, name, cached, session);
        }
    }

    public override Dentry? Lookup(ReadOnlySpan<byte> name)
    {
        using var metadataScope = EnterMetadataSessionScope(out var session);
        lock (Lock)
        {
            if (Type != InodeType.Directory) return null;
            if (Dentries.Count == 0) return null;
            var primaryDentry = Dentries[0];
            if (SilkSb.TryGetDentry(Ino, name, out var cached))
            {
                if (!TryHydrateChildDentry(primaryDentry, name, cached, session))
                {
                    _ = SilkSb.RemoveDentry(Ino, name, out _);
                    _ = primaryDentry.TryUncacheChild(name, "SilkInode.Lookup.refresh-missing", out _);
                    _childNames.Remove(name);
                    return null;
                }

                primaryDentry.CacheChild(cached, "SilkInode.Lookup.refresh-hit");
                _childNames.Add(cached.Name);
                return cached;
            }

            var childIno = session.LookupDentry((long)Ino, name);
            if (childIno == null) return null;

            var childInode = SilkSb.GetOrLoadInode(childIno.Value);
            if (childInode == null) return null;

            var childName = FsName.FromBytes(name);
            var created = new Dentry(childName, childInode, primaryDentry, SuperBlock);
            SilkSb.SetDentry(Ino, created);

            primaryDentry.CacheChild(created, "SilkInode.Lookup.refresh-create");
            _childNames.Add(childName);
            return created;
        }
    }

    public override Dentry? Lookup(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return Lookup(FsEncoding.EncodeUtf8(name));
    }

    public override List<DirectoryEntry> GetEntries()
    {
        if (Type != InodeType.Directory)
            return base.GetEntries();

        using var metadataScope = EnterMetadataSessionScope(out var session);
        lock (Lock)
        {
            if (_cachedEntries != null)
                return _cachedEntries;

            var entries = new List<DirectoryEntry>
            {
                new() { Name = FsName.FromString("."), Ino = Ino, Type = InodeType.Directory },
                new() { Name = FsName.FromString(".."), Ino = Ino, Type = InodeType.Directory }
            };

            foreach (var rec in session.ListDentriesByParent((long)Ino))
            {
                InodeType childType;
                if (SilkSb.TryGetDentry(Ino, rec.Name, out var cached) && cached.Inode != null)
                {
                    childType = cached.Inode.Type;
                }
                else
                {
                    var childRec = session.GetInode(rec.Ino);
                    if (childRec == null) continue;
                    childType = MapInodeType(childRec.Value.Kind);
                }

                entries.Add(new DirectoryEntry
                {
                    Name = FsName.FromOwnedBytes(rec.Name),
                    Ino = (ulong)rec.Ino,
                    Type = childType
                });
            }

            _cachedEntries = entries;
            return entries;
        }
    }

    private bool TryHydrateChildDentry(Dentry parent, ReadOnlySpan<byte> name, Dentry childDentry,
        SilkMetadataSession session)
    {
        if (childDentry.Inode != null)
            return true;

        var childIno = session.LookupDentry((long)Ino, name);
        if (childIno == null)
            return false;

        var childInode = SilkSb.GetOrLoadInode(childIno.Value);
        if (childInode == null)
            return false;

        if (childDentry.Inode == null)
            childDentry.Instantiate(childInode);
        childDentry.Parent ??= parent;
        if (!childDentry.Name.Equals(name))
            childDentry.Name = FsName.FromBytes(name);
        return true;
    }

    private void EnsureSymlinkDataLoadedLocked()
    {
        if (Type != InodeType.Symlink) return;
        if (_symlinkData != null) return;

        var data = _repository.ReadLiveInodeData((long)Ino) ?? Array.Empty<byte>();
        _symlinkData = data.Length == 0 ? Array.Empty<byte>() : data;
        Size = (ulong)_symlinkData.Length;
    }

    private static void UpsertInodeMetadata(SilkMetadataStore.SilkMetadataTransaction tx, Inode inode)
    {
        tx.UpsertInode(
            (long)inode.Ino,
            MapInodeKind(inode.Type),
            inode.Mode,
            inode.Uid,
            inode.Gid,
            inode.LinkCount,
            inode.Rdev,
            (long)inode.Size,
            SilkSuperBlock.ToUnixNanoseconds(inode.ATime),
            SilkSuperBlock.ToUnixNanoseconds(inode.MTime),
            SilkSuperBlock.ToUnixNanoseconds(inode.CTime));
    }

    private static void UpsertInodeMetadataIfLive(SilkMetadataStore.SilkMetadataTransaction tx, Inode? inode)
    {
        if (inode == null || inode.IsFinalized)
            return;

        if (inode.LinkCount == 0)
        {
            tx.DeleteInode((long)inode.Ino);
            return;
        }

        UpsertInodeMetadata(tx, inode);
    }

    private static void DeleteInodeMetadataIfReleased(SilkMetadataSession session, Inode? inode)
    {
        if (inode == null || inode.IsFinalized)
            return;

        session.DeleteInode((long)inode.Ino);
    }

    private void BestEffortRollbackCreatedEntry(Dentry dentry)
    {
        try
        {
            _ = UnlinkLocal(dentry.Name.Bytes);
        }
        catch
        {
            // Preserve the original create/open failure; rollback is best-effort.
        }
    }

    private bool EntryExists(SilkMetadataSession session, FsName name) =>
        SilkSb.ContainsDentry(Ino, name.Bytes) || session.LookupDentry((long)Ino, name.Bytes).HasValue;

    private int CreateLocal(SilkMetadataSession session, Dentry dentry, int mode, int uid, int gid)
    {
        lock (Lock)
        {
            if (Type != InodeType.Directory) return -(int)Errno.ENOTDIR;
            if (Dentries.Count == 0) return -(int)Errno.ENOENT;

            var primaryDentry = Dentries[0];
            if (EntryExists(session, dentry.Name)) return -(int)Errno.EEXIST;

            var inode = (SilkInode)SilkSb.AllocInode();
            inode.Type = InodeType.File;
            inode.Mode = mode;
            inode.Uid = uid;
            inode.Gid = gid;
            inode.SetInitialLinkCount(1, "SilkInode.CreateLocal");

            dentry.Instantiate(inode);

            SilkSb.SetDentry(Ino, dentry);
            AttachNamespaceChild(primaryDentry, dentry, "SilkInode.CreateLocal");
            _childNames.Add(dentry.Name);
            TouchDirectoryMutationTimestamps();

            return 0;
        }
    }

    private int MkdirLocal(SilkMetadataSession session, Dentry dentry, int mode, int uid, int gid)
    {
        lock (Lock)
        {
            if (Type != InodeType.Directory) return -(int)Errno.ENOTDIR;
            if (Dentries.Count == 0) return -(int)Errno.ENOENT;

            var primaryDentry = Dentries[0];
            if (EntryExists(session, dentry.Name)) return -(int)Errno.EEXIST;

            var inode = (SilkInode)SilkSb.AllocInode();
            inode.Type = InodeType.Directory;
            inode.Mode = mode;
            inode.Uid = uid;
            inode.Gid = gid;
            NamespaceOps.OnDirectoryCreated(this, inode, "SilkInode.MkdirLocal");

            dentry.Instantiate(inode);

            SilkSb.SetDentry(Ino, dentry);
            AttachNamespaceChild(primaryDentry, dentry, "SilkInode.MkdirLocal");
            _childNames.Add(dentry.Name);
            TouchDirectoryMutationTimestamps();

            return 0;
        }
    }

    private int MknodLocal(SilkMetadataSession session, Dentry dentry, int mode, int uid, int gid, InodeType type, uint rdev)
    {
        lock (Lock)
        {
            if (Type != InodeType.Directory) return -(int)Errno.ENOTDIR;
            if (type != InodeType.CharDev && type != InodeType.BlockDev && type != InodeType.Fifo &&
                type != InodeType.Socket)
                return -(int)Errno.EINVAL;
            if (Dentries.Count == 0) return -(int)Errno.ENOENT;

            var primaryDentry = Dentries[0];
            if (EntryExists(session, dentry.Name)) return -(int)Errno.EEXIST;

            var inode = (SilkInode)SilkSb.AllocInode();
            inode.Type = type;
            inode.Mode = mode;
            inode.Uid = uid;
            inode.Gid = gid;
            inode.Rdev = rdev;
            inode.SetInitialLinkCount(1, "SilkInode.MknodLocal");

            dentry.Instantiate(inode);

            SilkSb.SetDentry(Ino, dentry);
            AttachNamespaceChild(primaryDentry, dentry, "SilkInode.MknodLocal");
            _childNames.Add(dentry.Name);
            TouchDirectoryMutationTimestamps();
            return 0;
        }
    }

    private int SymlinkLocal(SilkMetadataSession session, Dentry dentry, byte[] target, int uid, int gid)
    {
        lock (Lock)
        {
            if (Type != InodeType.Directory) return -(int)Errno.ENOTDIR;
            if (Dentries.Count == 0) return -(int)Errno.ENOENT;

            var primaryDentry = Dentries[0];
            if (EntryExists(session, dentry.Name)) return -(int)Errno.EEXIST;

            var inode = (SilkInode)SilkSb.AllocInode();
            inode.Type = InodeType.Symlink;
            inode.Mode = 0x1FF;
            inode.Uid = uid;
            inode.Gid = gid;
            inode._symlinkData = target.ToArray();
            inode.Size = (ulong)inode._symlinkData.Length;
            inode.SetInitialLinkCount(1, "SilkInode.SymlinkLocal");

            dentry.Instantiate(inode);

            SilkSb.SetDentry(Ino, dentry);
            AttachNamespaceChild(primaryDentry, dentry, "SilkInode.SymlinkLocal");
            _childNames.Add(dentry.Name);
            TouchDirectoryMutationTimestamps();

            return 0;
        }
    }

    private int LinkLocal(SilkMetadataSession session, Dentry dentry, Inode oldInode)
    {
        lock (Lock)
        {
            if (Type != InodeType.Directory) return -(int)Errno.ENOTDIR;
            if (Dentries.Count == 0) return -(int)Errno.ENOENT;

            var primaryDentry = Dentries[0];
            if (EntryExists(session, dentry.Name)) return -(int)Errno.EEXIST;

            dentry.Instantiate(oldInode);
            NamespaceOps.OnLinkAdded(oldInode, "SilkInode.LinkLocal");

            SilkSb.SetDentry(Ino, dentry);
            AttachNamespaceChild(primaryDentry, dentry, "SilkInode.LinkLocal");
            _childNames.Add(dentry.Name);
            TouchDirectoryMutationTimestamps();
            return 0;
        }
    }

    private int UnlinkLocal(ReadOnlySpan<byte> name)
    {
        lock (Lock)
        {
            if (Dentries.Count == 0) return 0;
            var primaryDentry = Dentries[0];
            if (!SilkSb.TryGetDentry(Ino, name, out var dentry))
                return -(int)Errno.ENOENT;

            if (dentry.Inode?.Type == InodeType.Directory)
                return -(int)Errno.EISDIR;

            _ = SilkSb.RemoveDentry(Ino, name, out _);
            _ = DetachNamespaceChild(primaryDentry, name, "SilkInode.UnlinkLocal", out _);
            var unlinkedInode = dentry.Inode;
            if (unlinkedInode != null)
            {
                NamespaceOps.OnEntryRemoved(unlinkedInode, "SilkInode.UnlinkLocal");
                if (!unlinkedInode.HasActiveRuntimeRefs)
                    dentry.UnbindInode("SilkInode.UnlinkLocal");
            }

            _childNames.Remove(name);
            TouchDirectoryMutationTimestamps();
            return 0;
        }
    }

    private int RmdirLocal(SilkMetadataSession session, ReadOnlySpan<byte> name)
    {
        lock (Lock)
        {
            if (Dentries.Count == 0) return 0;
            var primaryDentry = Dentries[0];
            if (!SilkSb.TryGetDentry(Ino, name, out var dentry))
                return -(int)Errno.ENOENT;

            if (dentry.Inode?.Type != InodeType.Directory)
                return -(int)Errno.ENOTDIR;

            if (dentry.Children.Count > 0 || session.HasDentries((long)dentry.Inode.Ino))
                return -(int)Errno.ENOTEMPTY;

            _ = SilkSb.RemoveDentry(Ino, name, out _);
            _ = DetachNamespaceChild(primaryDentry, name, "SilkInode.RmdirLocal", out _);
            var removedInode = dentry.Inode;
            if (removedInode != null)
            {
                NamespaceOps.OnDirectoryRemoved(this, removedInode, "SilkInode.RmdirLocal");
                dentry.UnbindInode("SilkInode.RmdirLocal");
            }

            _childNames.Remove(name);
            TouchDirectoryMutationTimestamps();
            return 0;
        }
    }

    private int RenameLocal(SilkMetadataSession session, ReadOnlySpan<byte> oldName, SilkInode targetParent, ReadOnlySpan<byte> newName)
    {
        var oldNameFs = FsName.FromBytes(oldName);
        var newNameFs = FsName.FromBytes(newName);
        if (oldNameFs.IsDotOrDotDot || newNameFs.IsDotOrDotDot)
            return -(int)Errno.EINVAL;

        Inode first = this;
        Inode second = targetParent;
        if (first.Ino > second.Ino)
        {
            first = targetParent;
            second = this;
        }

        lock (first.Lock)
        {
            if (first != second)
            {
                lock (second.Lock)
                {
                    return RenameLocalLocked(session, oldName, targetParent, newName);
                }
            }

            return RenameLocalLocked(session, oldName, targetParent, newName);
        }
    }

    private int RenameLocalLocked(SilkMetadataSession session, ReadOnlySpan<byte> oldName, SilkInode targetParent, ReadOnlySpan<byte> newName)
    {
        if (Dentries.Count == 0) return -(int)Errno.ENOENT;
        var oldPrimary = Dentries[0];
        if (targetParent.Dentries.Count == 0) return -(int)Errno.ENOENT;
        var newPrimary = targetParent.Dentries[0];

        if (!oldPrimary.Children.TryGetValue(oldName, out var dentry))
        {
            foreach (var parentDentry in Dentries)
                if (parentDentry.Children.TryGetValue(oldName, out dentry))
                    break;

            if (dentry == null && !SilkSb.TryGetDentry(Ino, oldName, out dentry))
                return -(int)Errno.ENOENT;
        }

        if (dentry.Inode!.Type == InodeType.Directory)
        {
            var curr = newPrimary;
            while (curr != null)
            {
                if (curr == dentry)
                    return -(int)Errno.EINVAL;
                if (curr == curr.Parent) break;
                curr = curr.Parent;
            }
        }

        if (SilkSb.TryGetDentry(targetParent.Ino, newName, out var existingDentry))
        {
            if (ReferenceEquals(existingDentry.Inode, dentry.Inode))
                return 0;

            var sourceEntryIsDirectory = dentry.Inode.Type == InodeType.Directory;
            var targetIsDirectory = existingDentry.Inode!.Type == InodeType.Directory;
            if (sourceEntryIsDirectory && !targetIsDirectory)
                return -(int)Errno.ENOTDIR;
            if (!sourceEntryIsDirectory && targetIsDirectory)
                return -(int)Errno.EISDIR;

            if (targetIsDirectory)
            {
                var rmdirRc = targetParent.RmdirLocal(session, newName);
                if (rmdirRc < 0)
                    return rmdirRc;
            }
            else
            {
                var unlinkRc = targetParent.UnlinkLocal(newName);
                if (unlinkRc < 0)
                    return unlinkRc;
            }
        }

        var sourceIsDirectory = dentry.Inode.Type == InodeType.Directory;
        var movedAcrossParents = sourceIsDirectory && !ReferenceEquals(this, targetParent);

        _ = SilkSb.RemoveDentry(Ino, oldName, out _);
        _ = DetachNamespaceChild(oldPrimary, oldName, "SilkInode.RenameLocal.old-parent", out _);
        _childNames.Remove(oldName);

        dentry.Parent = newPrimary;
        dentry.Name = FsName.FromBytes(newName);
        SilkSb.SetDentry(targetParent.Ino, dentry);

        AttachNamespaceChild(newPrimary, dentry, "SilkInode.RenameLocal.new-parent");
        targetParent._childNames.Add(dentry.Name);
        TouchDirectoryMutationTimestamps();
        targetParent.TouchDirectoryMutationTimestamps();

        if (movedAcrossParents)
            NamespaceOps.OnDirectoryMovedAcrossParents(this, targetParent, "SilkInode.RenameLocal");

        return 0;
    }

    public override int Create(Dentry dentry, int mode, int uid, int gid)
    {
        using var metadataScope = EnterMetadataSessionScope(out var session);
        var rc = CreateLocal(session, dentry, mode, uid, gid);
        if (rc < 0)
            return rc;

        try
        {
            if (dentry.Inode is SilkInode child)
            {
                if (child.Type == InodeType.Symlink)
                    child.PersistSymlinkData();
                else if (child.Type == InodeType.File)
                    child.EnsureRegularFileBackingExists();
            }

            session.ExecuteTransaction(tx =>
            {
                UpsertCreatedInodeMetadata(tx, dentry.Inode!);
                tx.UpsertDentry((long)Ino, dentry.Name.Bytes, (long)dentry.Inode!.Ino);
                tx.ClearWhiteout((long)Ino, dentry.Name.Bytes);
            });
        }
        catch
        {
            BestEffortRollbackCreatedEntry(dentry);
            throw;
        }

        InvalidateEntriesCache();
        return 0;
    }

    private static void UpsertCreatedInodeMetadata(SilkMetadataStore.SilkMetadataTransaction tx, Inode inode)
    {
        UpsertInodeMetadata(tx, inode);
        if (inode is SilkInode { _inlineData: not null } inline)
            tx.SetInlineData((long)inline.Ino, inline._inlineData);
    }

    /// <summary>Create a stopped-volume staging file without a persistent directory entry.
    /// Its nlink=0 record is recoverable by the normal orphan cleanup after interruption.</summary>
    public LinuxFile OpenUnlinkedStagingFile(Dentry directory, Mount mount, int mode)
    {
        if (Type != InodeType.Directory || !ReferenceEquals(directory.Inode, this) ||
            !ReferenceEquals(mount.SB, SuperBlock))
            throw new ArgumentException("Staging file requires a directory in the same SilkFS mount.");

        using var scope = EnterMetadataSessionScope(out var session);
        var inode = (SilkInode)SilkSb.AllocInode();
        inode.Type = InodeType.File;
        inode.Mode = mode;
        var dentry = new Dentry(FsName.FromString(".podish-upload"), inode, directory, SuperBlock);
        inode.SetInitialLinkCount(0, "SilkInode.OpenUnlinkedStagingFile");
        try
        {
            inode.EnsureRegularFileBackingExists();
            session.ExecuteTransaction(tx => UpsertCreatedInodeMetadata(tx, inode));
            return new LinuxFile(dentry, FileFlags.O_RDWR, mount);
        }
        catch
        {
            dentry.UnbindInode("SilkInode.OpenUnlinkedStagingFile.failed");
            throw;
        }
    }

    public override int Symlink(Dentry dentry, string target, int uid, int gid)
    {
        ArgumentNullException.ThrowIfNull(target);
        return Symlink(dentry, FsEncoding.EncodeUtf8(target), uid, gid);
    }

    public override int Mkdir(Dentry dentry, int mode, int uid, int gid)
    {
        using var metadataScope = EnterMetadataSessionScope(out var session);
        var rc = MkdirLocal(session, dentry, mode, uid, gid);
        if (rc < 0)
            return rc;

        session.ExecuteTransaction(tx =>
        {
            UpsertInodeMetadata(tx, this);
            UpsertInodeMetadata(tx, dentry.Inode!);
            tx.UpsertDentry((long)Ino, dentry.Name.Bytes, (long)dentry.Inode!.Ino);
            tx.ClearWhiteout((long)Ino, dentry.Name.Bytes);
        });
        InvalidateEntriesCache();
        return 0;
    }

    public override int Mknod(Dentry dentry, int mode, int uid, int gid, InodeType type, uint rdev)
    {
        using var metadataScope = EnterMetadataSessionScope(out var session);
        var rc = MknodLocal(session, dentry, mode, uid, gid, type, rdev);
        if (rc < 0)
            return rc;

        session.ExecuteTransaction(tx =>
        {
            UpsertInodeMetadata(tx, dentry.Inode!);
            tx.UpsertDentry((long)Ino, dentry.Name.Bytes, (long)dentry.Inode!.Ino);
            tx.ClearWhiteout((long)Ino, dentry.Name.Bytes);
            if (type == InodeType.CharDev && rdev == 0)
            {
                var parentIno = (long)Ino;
                if (dentry.Name.Bytes.SequenceEqual(SilkMetadataStore.OpaqueMarkerNameBytes))
                    tx.MarkOpaque(parentIno);
                else if (dentry.Name.Bytes.StartsWith(".wh."u8) && dentry.Name.Length > 4)
                    tx.MarkWhiteout(parentIno, dentry.Name.Bytes[4..]);
            }
        });
        InvalidateEntriesCache();
        return 0;
    }

    public override int Symlink(Dentry dentry, byte[] target, int uid, int gid)
    {
        using var metadataScope = EnterMetadataSessionScope(out var session);
        var rc = SymlinkLocal(session, dentry, target, uid, gid);
        if (rc < 0)
            return rc;

        try
        {
            if (dentry.Inode is SilkInode child)
                child.PersistSymlinkData();

            session.ExecuteTransaction(tx =>
            {
                UpsertInodeMetadata(tx, dentry.Inode!);
                tx.UpsertDentry((long)Ino, dentry.Name.Bytes, (long)dentry.Inode!.Ino);
                tx.ClearWhiteout((long)Ino, dentry.Name.Bytes);
            });
        }
        catch
        {
            BestEffortRollbackCreatedEntry(dentry);
            throw;
        }

        InvalidateEntriesCache();
        return 0;
    }

    public override int Link(Dentry dentry, Inode oldInode)
    {
        using var metadataScope = EnterMetadataSessionScope(out var session);
        var rc = LinkLocal(session, dentry, oldInode);
        if (rc < 0)
            return rc;

        session.ExecuteTransaction(tx =>
        {
            UpsertInodeMetadata(tx, oldInode);
            tx.UpsertDentry((long)Ino, dentry.Name.Bytes, (long)oldInode.Ino);
            tx.ClearWhiteout((long)Ino, dentry.Name.Bytes);
        });
        InvalidateEntriesCache();
        return 0;
    }

    public override void Open(LinuxFile linuxFile)
    {
        if (Type != InodeType.File || _inlineData != null) return;

        var mode = FileMode.Open;
        var hasCreate = (linuxFile.Flags & FileFlags.O_CREAT) != 0;
        var hasExcl = (linuxFile.Flags & FileFlags.O_EXCL) != 0;
        if (hasCreate && hasExcl) mode = FileMode.CreateNew;
        else if (hasCreate) mode = FileMode.OpenOrCreate;

        linuxFile.PrivateData = _repository.OpenLiveInodeHandle((long)Ino, mode, GetFileAccess(linuxFile));
    }

    private static FileAccess GetFileAccess(LinuxFile file) => ((int)file.Flags & 3) switch
    {
        (int)FileFlags.O_WRONLY => FileAccess.Write,
        (int)FileFlags.O_RDWR => FileAccess.ReadWrite,
        _ => FileAccess.Read
    };

    private ISilkOpenHandle? GetOpenPayloadHandle(LinuxFile? file)
    {
        if (file == null) return null;
        if (file.PrivateData is ISilkOpenHandle handle) return handle;
        if (file.PrivateData != null || _inlineData != null) return null;

        // An open description created while inline acquires its external handle lazily.
        lock (file)
        {
            if (file.PrivateData is ISilkOpenHandle existing) return existing;
            var opened = _repository.OpenLiveInodeHandle((long)Ino, FileMode.Open, GetFileAccess(file));
            file.PrivateData = opened;
            return opened;
        }
    }

    public override void Release(LinuxFile linuxFile)
    {
        if (Type == InodeType.File)
        {
            if (LinkCount > 0 && _inlineData != null) FlushDirtyDataIfNeeded(linuxFile);
            Flock(linuxFile, LinuxConstants.LOCK_UN);
        }
        if (linuxFile.PrivateData is ISilkOpenHandle handle)
        {
            handle.Dispose();
            linuxFile.PrivateData = null;
        }

        base.Release(linuxFile);
    }

    public override void Sync(LinuxFile linuxFile)
    {
        FlushDirtyDataIfNeeded(linuxFile);
        _ = FlushWritebackToDurable(linuxFile);
    }

    public override int Unlink(ReadOnlySpan<byte> name)
    {
        using var metadataScope = EnterMetadataSessionScope(out var session);
        var victim = Lookup(name)?.Inode;
        var rc = UnlinkLocal(name);
        if (rc < 0)
            return rc;
        if (IsNamespaceMutationSuppressed)
            return 0;

        var nameBytes = name.ToArray();
        session.ExecuteTransaction(tx =>
        {
            tx.RemoveDentry((long)Ino, nameBytes);
            tx.ClearWhiteout((long)Ino, nameBytes);
            UpsertInodeMetadataIfLive(tx, victim);
        });
        DeleteInodeMetadataIfReleased(session, victim);

        InvalidateEntriesCache();
        return 0;
    }

    public override int Unlink(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return Unlink(FsEncoding.EncodeUtf8(name));
    }

    public override int Rmdir(ReadOnlySpan<byte> name)
    {
        using var metadataScope = EnterMetadataSessionScope(out var session);
        var victim = Lookup(name)?.Inode;
        var rc = RmdirLocal(session, name);
        if (rc < 0)
            return rc;
        if (IsNamespaceMutationSuppressed)
            return 0;

        var nameBytes = name.ToArray();
        session.ExecuteTransaction(tx =>
        {
            UpsertInodeMetadataIfLive(tx, this);
            tx.RemoveDentry((long)Ino, nameBytes);
            tx.ClearWhiteout((long)Ino, nameBytes);
            UpsertInodeMetadataIfLive(tx, victim);
        });
        DeleteInodeMetadataIfReleased(session, victim);

        InvalidateEntriesCache();
        return 0;
    }

    public override int Rmdir(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return Rmdir(FsEncoding.EncodeUtf8(name));
    }

    public override int Rename(ReadOnlySpan<byte> oldName, Inode newParent, ReadOnlySpan<byte> newName)
    {
        using var metadataScope = EnterMetadataSessionScope(out var session);
        var sourceInode = Lookup(oldName)?.Inode;
        if (sourceInode == null)
            return -(int)Errno.ENOENT;
        if (newParent is not SilkInode targetParent)
            return -(int)Errno.EXDEV;

        var overwrittenInode = newParent.Lookup(newName)?.Inode;
        // POSIX rename of two names for the same inode is a no-op.
        if (ReferenceEquals(sourceInode, overwrittenInode)) return 0;
        using (SuppressNamespaceMetadataMutations())
        {
            var rc = RenameLocal(session, oldName, targetParent, newName);
            if (rc < 0)
                return rc;
        }

        var movedInode = newParent.Lookup(newName)?.Inode;
        var oldNameBytes = oldName.ToArray();
        var newNameBytes = newName.ToArray();
        session.ExecuteTransaction(tx =>
        {
            tx.RemoveDentry((long)Ino, oldNameBytes);
            if (movedInode != null && !movedInode.IsFinalized)
            {
                UpsertInodeMetadata(tx, movedInode);
                tx.UpsertDentry((long)newParent.Ino, newNameBytes, (long)movedInode.Ino);
                tx.ClearWhiteout((long)newParent.Ino, newNameBytes);
            }

            UpsertInodeMetadataIfLive(tx, this);
            UpsertInodeMetadataIfLive(tx, newParent);
            if (!ReferenceEquals(overwrittenInode, movedInode))
                UpsertInodeMetadataIfLive(tx, overwrittenInode);
        });
        if (!ReferenceEquals(overwrittenInode, movedInode))
            DeleteInodeMetadataIfReleased(session, overwrittenInode);

        InvalidateEntriesCache();
        if (newParent is SilkInode parentSilk)
            parentSilk.InvalidateEntriesCache();
        return 0;
    }

    public override int Rename(string oldName, Inode newParent, string newName)
    {
        ArgumentNullException.ThrowIfNull(oldName);
        ArgumentNullException.ThrowIfNull(newName);
        return Rename(FsEncoding.EncodeUtf8(oldName), newParent, FsEncoding.EncodeUtf8(newName));
    }

    public override int ReadToHost(FiberTask? task, LinuxFile linuxFile, Span<byte> buffer,
        long offset)
    {
        _ = task;
        return ReadWithPageCache(linuxFile, buffer, offset);
    }

    public override async ValueTask<int> ReadToHostAsync(FiberTask? task, LinuxFile? file, Memory<byte> buffer,
        long offset, bool noWait = false)
    {
        if (task == null || AsyncPayloadReader is not { } reader)
            return ReadWithPageCache(file, buffer.Span, offset);
        if (offset < 0) return -(int)Errno.EINVAL;

        const int pageSize = LinuxConstants.PageSize;
        var total = 0;
        byte[]? scratch = null;
        while (total < buffer.Length && offset < (long)Size)
        {
            var pageOffset = (int)(offset & LinuxConstants.PageOffsetMask);
            var start = offset - pageOffset;
            var index = (uint)(start / pageSize);
            var length = (int)Math.Min(pageSize, (long)Size - start);
            var count = Math.Min(buffer.Length - total, length - pageOffset);
            if (HasResidentMappingPage(index))
            {
                // Consume just this resident page. Reading the rest of the vector
                // through ReadWithPageCache could issue synchronous payload I/O.
                var copied = ReadWithPageCache(file, buffer.Span.Slice(total, count), offset);
                if (copied != count) return PartialIoResult(total, copied < 0 ? copied : -(int)Errno.EIO);
            }
            else
            {
                if (noWait) return PartialIoResult(total, -(int)Errno.EAGAIN);
                scratch ??= new byte[pageSize];
                var version = MappingReadVersion;
                var page = scratch.AsMemory(0, length);
                var rc = await ReadPayloadPageAsync(reader, task, start, page);
                if (rc == -(int)Errno.ERESTARTSYS || task.IsRetiring || task.Exited)
                    return PartialIoResult(total, -(int)Errno.ERESTARTSYS);
                if (file is { IsClosed: true } || IsFinalized || IsCacheEvicted)
                    return PartialIoResult(total, -(int)Errno.EBADF);

                // The owner may have truncated, punched, written back or dirtied
                // this page while the worker ran. Replan before publishing.
                if (version != MappingReadVersion || HasResidentMappingPage(index)) continue;
                if (rc < 0) return PartialIoResult(total, rc);
                // As in the synchronous path, a transient read still succeeds
                // when the page pool has no room for a persistent cache entry.
                InstallReadMappingPage(index, page.Span);
                page.Span.Slice(pageOffset, count).CopyTo(buffer.Span[total..]);
            }

            total += count;
            offset += count;
        }
        return total;
    }

    public override ValueTask<int> ReadMappingPageAsync(FiberTask task, LinuxFile mappingFile,
        Memory<byte> buffer, long offset, bool noWait = false)
    {
        if (AsyncPayloadReader is not { } reader)
            return base.ReadMappingPageAsync(task, mappingFile, buffer, offset, noWait);
        // VMAManager owns the mapping hold and revalidates the VMA and inode
        // generation before installing this reply, even after close(fd).
        return noWait ? ValueTask.FromResult(-(int)Errno.EAGAIN) : ReadPayloadPageAsync(reader, task, offset, buffer);
    }

    private async ValueTask<int> ReadPayloadPageAsync(ISilkAsyncPayloadReader reader, FiberTask task,
        long offset, Memory<byte> page)
    {
        if (task.IsRetiring || task.Exited) return -(int)Errno.ERESTARTSYS;
        var count = await reader.ReadAsync(task, (long)Ino, offset, page);
        return FinishPayloadRead(offset / LinuxConstants.PageSize, page.Span, count);
    }

    protected internal override int BackendWrite(LinuxFile? linuxFile, ReadOnlySpan<byte> buffer, long offset)
    {
        if (Type == InodeType.Directory) return -(int)Errno.EISDIR;
        if (Type == InodeType.Symlink) return -(int)Errno.EINVAL;
        if (offset < 0) return -(int)Errno.EINVAL;

        if (buffer.IsEmpty) return 0;
        if (offset > ((long)uint.MaxValue + 1) * LinuxConstants.PageSize - buffer.Length)
            return -(int)Errno.EFBIG;

        using var scope = EnterMetadataSessionScope(out var session);
        var end = Math.Max((long)Size, offset + buffer.Length);
        if (!SilkSb.CanGrow((long)Size, end)) return -(int)Errno.ENOSPC;
        if (_inlineData != null && end > _repository.Options.InlineThresholdBytes)
            PromoteInlinePayload(session, end);

        if (_inlineData != null)
        {
            var data = new byte[checked((int)end)];
            _inlineData.CopyTo(data, 0);
            buffer.CopyTo(data.AsSpan((int)offset));
            PersistInlinePayload(session, data);
        }
        else
        {
            var open = GetOpenPayloadHandle(linuxFile);
            using var temp = open is { CanWrite: true } ? null :
                _repository.OpenLiveInodeHandle((long)Ino, FileMode.OpenOrCreate, FileAccess.ReadWrite);
            var handle = temp ?? open!;
            InvalidatePendingPayloadReads();
            handle.Write(buffer, offset);
        }

        Size = (ulong)end;
        MTime = CTime = DateTime.Now;
        return buffer.Length;
    }

    protected override bool UseHostBufferVectorRead => !PreferHostMappedMappingPage(PageCacheAccessMode.Read);
    protected override bool UseHostBufferVectorWrite => SilkSb.QuotaBytes > 0 ||
        !PreferHostMappedMappingPage(PageCacheAccessMode.Write);

    public override int WriteFromHost(FiberTask? task, LinuxFile linuxFile,
        ReadOnlySpan<byte> buffer, long offset)
    {
        _ = task;
        using var scope = EnterMetadataSessionScope(out _);
        if (Type != InodeType.File) return -(int)Errno.EINVAL;
        var length = SilkSb.LimitWrite((long)Size, offset, buffer.Length);
        if (length <= 0) return length;
        buffer = buffer[..length];
        var prepareRc = PrepareHostMappedWrite(linuxFile, buffer.Length, offset);
        if (prepareRc < 0)
            return prepareRc;

        var rc = WriteWithPageCache(linuxFile, buffer, offset);
        if (rc > 0)
            MarkMetadataDirty();

        return rc;
    }

    internal bool FlushDirtyDataIfNeeded(LinuxFile? linuxFile)
    {
        if (Type != InodeType.File || Mapping == null)
            return true;

        bool hasDirtyPages;
        lock (_dirtyPageLock)
        {
            hasDirtyPages = _dirtyPageIndexes.Count > 0;
        }

        if (!hasDirtyPages)
        {
            Mapping.GetPageStats(out _, out var dirtyPages);
            if (dirtyPages == 0) return true;
        }

        var rc = WritePages(linuxFile, new WritePagesRequest(0, long.MaxValue, PageWritebackMode.Durable));
        if (rc < 0)
            return false;

        lock (_dirtyPageLock)
        {
            return _dirtyPageIndexes.Count == 0;
        }
    }

    protected override bool FlushMappedWindowsToBacking()
    {
        if (!SuperBlock.MemoryContext.HostMemoryMapGeometry.SupportsMappedFileBackend)
            return true;

        lock (_mappedCacheLock)
        {
            return _mappedPageCache?.TryFlushAllActiveWritableWindows() ?? true;
        }
    }

    protected override int FlushDeferredMetadata(LinuxFile? linuxFile)
    {
        _ = linuxFile;
        FlushDirtyMetadataIfNeeded();
        return 0;
    }

    protected internal override int FlushWritebackToDurable(LinuxFile? linuxFile)
    {
        using var scope = EnterMetadataSessionScope(out _);
        if (!FlushMappedWindowsToBacking()) return -(int)Errno.EIO;
        try
        {
            if (Type == InodeType.File && _inlineData == null)
            {
                var open = GetOpenPayloadHandle(linuxFile);
                using var temp = open is { CanWrite: true } ? null :
                    _repository.OpenLiveInodeHandle((long)Ino, FileMode.Open, FileAccess.ReadWrite);
                (temp ?? open!).Flush();
            }
            return FlushDeferredMetadata(linuxFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return -(int)Errno.EIO;
        }
    }

    private bool HasDirtyPageAtOrAfter(long pageIndex)
    {
        lock (_dirtyPageLock)
        {
            foreach (var dirtyPageIndex in _dirtyPageIndexes)
                if (dirtyPageIndex >= pageIndex)
                    return true;

            return false;
        }
    }

    private int FinishPayloadRead(long pageIndex, Span<byte> page, int count)
    {
        if (count < 0 || count == page.Length) return count;
        if (count > page.Length || !HasDirtyPageAtOrAfter(pageIndex))
            return -(int)Errno.EIO;
        // Buffered sparse writes can extend logical size before the live inode file is written back.
        page[count..].Clear();
        return page.Length;
    }

    protected override int AopsReadPage(LinuxFile? linuxFile, PageIoRequest request, Span<byte> pageBuffer)
    {
        if (request.Length < 0 || request.Length > pageBuffer.Length)
            return -(int)Errno.EINVAL;
        pageBuffer.Clear();
        if (request.Length == 0) return 0;
        var page = pageBuffer[..request.Length];
        var rc = FinishPayloadRead(request.PageIndex, page, BackendRead(linuxFile, page, request.FileOffset));
        return rc < 0 ? rc : 0;
    }

    internal override void OnMappingPageReleased(uint pageIndex, InodePageRecord record)
    {
        lock (_dirtyPageLock)
        {
            _dirtyPageIndexes.Remove(pageIndex);
        }
    }

    internal override int SyncMappedPage(LinuxFile? linuxFile, AddressSpace mapping,
        PageSyncRequest request, InodePageRecord record)
    {
        _ = linuxFile;
        _ = mapping;
        _ = record;
        lock (_mappedCacheLock)
        {
            return _mappedPageCache?.TryFlushPage(request.PageIndex) == true ? 0 : -(int)Errno.EIO;
        }
    }

    internal override void CompleteCachedPageSync(LinuxFile? linuxFile, AddressSpace mapping, uint pageIndex,
        InodePageRecord? record)
    {
        lock (_dirtyPageLock)
        {
            _dirtyPageIndexes.Remove(pageIndex);
        }

        base.CompleteCachedPageSync(linuxFile, mapping, pageIndex, record);
    }

    protected override int AopsWritePage(LinuxFile? linuxFile, PageIoRequest request, ReadOnlySpan<byte> pageBuffer,
        bool sync)
    {
        if (request.Length < 0 || request.Length > pageBuffer.Length)
            return -(int)Errno.EINVAL;
        if (request.Length == 0) return 0;
        if (!sync) return 0;

        int rc;
        SuperBlock.MemoryContext.AddressSpacePolicy.BeginAddressSpaceWriteback();
        try
        {
            rc = BackendWrite(linuxFile, pageBuffer[..request.Length], request.FileOffset);
        }
        finally
        {
            SuperBlock.MemoryContext.AddressSpacePolicy.EndAddressSpaceWriteback();
        }

        if (rc < 0) return rc;
        lock (_dirtyPageLock)
        {
            _dirtyPageIndexes.Remove(request.PageIndex);
        }

        if (request.PageIndex >= 0 && request.PageIndex <= uint.MaxValue)
            Mapping?.ClearDirty((uint)request.PageIndex);
        SyncRegularFileIfNeeded();
        return 0;
    }

    internal override unsafe int SyncCachedPages(LinuxFile? linuxFile, AddressSpace mapping,
        WritePagesRequest request)
    {
        if (!request.Sync) return 0;
        using var scope = EnterMetadataSessionScope(out _);
        const int maxPages = 128;
        const int pageSize = LinuxConstants.PageSize;
        var dirty = mapping.GetDirtyPageIndicesInRangeOrdered(request.StartPageIndex, request.EndPageIndex);
        byte[]? buffer = null;
        try
        {
            for (var i = 0; i < dirty.Count;)
            {
                var first = dirty[i];
                var offset = (long)first * pageSize;
                var length = (int)Math.Min(pageSize, Math.Max(0, (long)Size - offset));
                if (length == 0 || mapping.PeekPage(first) == IntPtr.Zero ||
                    IsHostMappedPage(first))
                {
                    var rc = SyncCachedPage(linuxFile, mapping,
                        new PageSyncRequest(first, offset, length, PageWritebackMode.WritebackOnly));
                    if (rc < 0) return rc;
                    i++;
                    continue;
                }

                buffer ??= ArrayPool<byte>.Shared.Rent(maxPages * pageSize);
                var count = 0;
                var bytes = 0;
                var policy = SuperBlock.MemoryContext.AddressSpacePolicy;
                policy.BeginAddressSpaceWriteback();
                try
                {
                    while (i + count < dirty.Count && count < maxPages)
                    {
                        var page = dirty[i + count];
                        if ((long)page != (long)first + count || IsHostMappedPage(page)) break;
                        var pointer = mapping.PeekPage(page);
                        if (pointer == IntPtr.Zero || !mapping.IsDirty(page)) break;
                        var n = (int)Math.Min(pageSize, Math.Max(0, (long)Size - (long)page * pageSize));
                        if (n == 0) break;
                        new ReadOnlySpan<byte>((void*)pointer, n).CopyTo(buffer.AsSpan(bytes));
                        bytes += n;
                        count++;
                        if (n < pageSize) break;
                    }
                    if (count == 0)
                    {
                        i++;
                        continue;
                    }
                    var written = BackendWrite(linuxFile, buffer.AsSpan(0, bytes), offset);
                    if (written < 0) return written;
                    if (written != bytes) return -(int)Errno.EIO;
                    for (var j = 0; j < count; j++)
                        CompleteCachedPageSync(linuxFile, mapping, dirty[i + j], null);
                }
                finally { policy.EndAddressSpaceWriteback(); }
                i += count;
            }

            SyncRegularFileIfNeeded();
            return request.Mode == PageWritebackMode.Durable ? FlushWritebackToDurable(linuxFile) : 0;
        }
        finally
        {
            if (buffer != null) ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private bool IsHostMappedPage(uint page) =>
        TryGetMappingPageRecord(page, out var record) && record.BackingKind == FilePageBackingKind.HostMappedWindow;

    protected override int AopsSetPageDirty(long pageIndex)
    {
        InvalidatePendingPayloadReads();
        lock (_dirtyPageLock)
        {
            _dirtyPageIndexes.Add(pageIndex);
        }

        return 0;
    }

    public override int SetXAttr(ReadOnlySpan<byte> name, ReadOnlySpan<byte> value, int flags)
    {
        const int XATTR_CREATE = 1;
        const int XATTR_REPLACE = 2;

        int rc;
        lock (Lock)
        {
            var exists = _xAttrs.TryGetValue(name, out _);
            if ((flags & XATTR_CREATE) != 0 && exists) return -(int)Errno.EEXIST;
            if ((flags & XATTR_REPLACE) != 0 && !exists) return -(int)Errno.ENODATA;
            _xAttrs.Set(FsName.FromBytes(name), value.ToArray());
            rc = 0;
        }

        if (rc == 0)
        {
            using var metadataScope = EnterMetadataSessionScope(out var session);
            session.SetXAttr((long)Ino, name, value);
        }

        return rc;
    }

    public override int SetXAttr(string name, ReadOnlySpan<byte> value, int flags)
    {
        ArgumentNullException.ThrowIfNull(name);
        return SetXAttr(FsEncoding.EncodeUtf8(name), value, flags);
    }

    public override int GetXAttr(ReadOnlySpan<byte> name, Span<byte> value)
    {
        lock (Lock)
        {
            if (!_xAttrs.TryGetValue(name, out var data)) return -(int)Errno.ENODATA;
            if (value.Length == 0) return data.Length;
            if (value.Length < data.Length) return -(int)Errno.ERANGE;
            data.CopyTo(value);
            return data.Length;
        }
    }

    public override int GetXAttr(string name, Span<byte> value)
    {
        ArgumentNullException.ThrowIfNull(name);
        return GetXAttr(FsEncoding.EncodeUtf8(name), value);
    }

    public override int ListXAttr(Span<byte> list)
    {
        lock (Lock)
        {
            var names = _xAttrs.Select(static kv => kv.Key).OrderBy(static k => k, FsName.BytewiseComparer).ToArray();
            var required = 0;
            foreach (var n in names) required += n.Length + 1;
            if (list.Length == 0) return required;
            if (list.Length < required) return -(int)Errno.ERANGE;

            var off = 0;
            foreach (var n in names)
            {
                n.Bytes.CopyTo(list[off..]);
                off += n.Length;
                list[off++] = 0;
            }

            return required;
        }
    }

    public override int RemoveXAttr(ReadOnlySpan<byte> name)
    {
        int rc;
        lock (Lock)
        {
            rc = _xAttrs.Remove(name) ? 0 : -(int)Errno.ENODATA;
        }

        if (rc == 0)
        {
            using var metadataScope = EnterMetadataSessionScope(out var session);
            session.RemoveXAttr((long)Ino, name);
        }

        return rc;
    }

    public override int RemoveXAttr(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return RemoveXAttr(FsEncoding.EncodeUtf8(name));
    }

    private void ClearPageCacheDirtyState()
    {
        lock (_dirtyPageLock)
        {
            if (Mapping != null)
                foreach (var state in Mapping.SnapshotPageStates())
                    Mapping.ClearDirty(state.PageIndex);

            _dirtyPageIndexes.Clear();
        }
    }

    public override int Truncate(long size)
    {
        if (Type != InodeType.Symlink)
            return TruncateWithContextCore(size, default);

        return TruncateCore(size);
    }

    protected internal override int TruncateWithContextCore(long length, in FileMutationContext context)
    {
        if (Type == InodeType.Symlink)
            return TruncateCore(length);

        using var scope = EnterMetadataSessionScope(out _);
        if (length < 0) return -(int)Errno.EINVAL;
        if (length > ((long)uint.MaxValue + 1) * LinuxConstants.PageSize) return -(int)Errno.EFBIG;
        var previousSize = CachedSizeForShrinkCoordinator;
        if (Type == InodeType.File && !SilkSb.CanGrow(previousSize, length)) return -(int)Errno.ENOSPC;
        var resizeScope = ProcessAddressSpaceSync.SuspendHostMappedFileViewsForResize(this, context);
        var finalSize = previousSize;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                RetireHostMappedWindowsBeforeFileShrink(length);
                RetireAllHostMappedMappingPagesForResize();
            }

            var rc = TruncateCore(length);
            if (rc != 0)
                return rc;

            finalSize = Math.Max(0, length);
            FinalizeExplicitSizeChange(previousSize, length, context);
            return 0;
        }
        finally
        {
            if (resizeScope.HasMappings)
                resizeScope.Restore(finalSize);
        }
    }

    private int TruncateCore(long size)
    {
        int rc;
        if (Type == InodeType.Symlink)
        {
            if (size < 0) return -(int)Errno.EINVAL;
            lock (Lock)
            {
                Array.Resize(ref _symlinkData, (int)size);
                Size = (ulong)size;
                var timestamp = DateTime.Now;
                MTime = timestamp;
                CTime = timestamp;
            }

            rc = 0;
            if (rc == 0)
                PersistSymlinkData();
            return rc;
        }

        if (Type == InodeType.Directory) return -(int)Errno.EISDIR;
        if (size < 0) return -(int)Errno.EINVAL;
        if (size > ((long)uint.MaxValue + 1) * LinuxConstants.PageSize) return -(int)Errno.EFBIG;
        using var scope = EnterMetadataSessionScope(out var session);
        if (!SilkSb.CanGrow((long)Size, size)) return -(int)Errno.ENOSPC;
        if (_inlineData != null && size > _repository.Options.InlineThresholdBytes)
            PromoteInlinePayload(session, size);

        if (_inlineData != null)
        {
            var data = new byte[checked((int)size)];
            _inlineData.AsSpan(0, Math.Min(data.Length, _inlineData.Length)).CopyTo(data);
            PersistInlinePayload(session, data);
        }
        else
        {
            using var handle = _repository.OpenLiveInodeHandle((long)Ino, FileMode.OpenOrCreate, FileAccess.ReadWrite);
            handle.SetLength(size);
        }

        Size = (ulong)size;
        var now = DateTime.Now;
        MTime = now;
        CTime = now;
        rc = 0;
        if (rc == 0)
        {
            MarkMetadataDirty();
        }

        return rc;
    }

    protected override void RetireHostMappedWindowsBeforeFileShrink(long newSize)
    {
        lock (_mappedCacheLock)
        {
            _mappedPageCache?.Truncate(newSize);
        }
    }

    protected override void OnFileShrinkReconciled(long previousSize, long newSize)
    {
        _ = previousSize;
        var firstDroppedPage = (newSize + LinuxConstants.PageOffsetMask) / LinuxConstants.PageSize;
        lock (_dirtyPageLock)
        {
            _dirtyPageIndexes.RemoveWhere(i => i >= firstDroppedPage);
        }
    }

    public override bool TryAcquireMappedPageHandle(LinuxFile? linuxFile, long pageIndex, long absoluteFileOffset,
        bool writable, out BackingPageHandle backingPageHandle)
    {
        backingPageHandle = default;
        if (!PreferHostMappedMappingPage(writable ? PageCacheAccessMode.Write : PageCacheAccessMode.Read)) return false;
        if (absoluteFileOffset < 0) return false;
        if ((absoluteFileOffset & LinuxConstants.PageOffsetMask) != 0) return false;
        if (!TryGetLiveBackingFileLength(linuxFile, out var backingLength)) return false;

        lock (_mappedCacheLock)
        {
            var livePath = _repository.PayloadStore.GetHostMappingPath((long)Ino);
            if (livePath == null) return false;
            _mappedPageCache ??= new MappedFilePageCache(
                livePath,
                SuperBlock.MemoryContext.HostMemoryMapGeometry);
            if (!_mappedPageCache.TryAcquirePageLease(
                    pageIndex,
                    backingLength,
                    writable,
                    out var pointer,
                    out var releaseToken))
                return false;

            backingPageHandle = BackingPageHandle.CreateOwned(pointer, this, releaseToken);
            return true;
        }
    }

    protected internal override void ReleaseMappedPageHandle(long releaseToken)
    {
        lock (_mappedCacheLock)
        {
            _mappedPageCache?.ReleasePageLease(releaseToken);
        }
    }

    public override bool TryFlushMappedPage(LinuxFile? linuxFile, long pageIndex,
        PageWritebackMode mode = PageWritebackMode.Durable)
    {
        _ = mode;
        lock (_mappedCacheLock)
        {
            if (_mappedPageCache?.TryFlushPage(pageIndex) != true)
                return false;
        }

        lock (_dirtyPageLock)
        {
            _dirtyPageIndexes.Remove(pageIndex);
        }

        if (pageIndex >= 0 && pageIndex <= uint.MaxValue)
            Mapping?.ClearDirty((uint)pageIndex);
        if (linuxFile != null) Sync(linuxFile);
        SyncRegularFileIfNeeded();
        return true;
    }

    internal FilePageBackendDiagnostics GetMappedPageCacheDiagnostics()
    {
        lock (_mappedCacheLock)
        {
            return _mappedPageCache?.GetDiagnostics() ?? default;
        }
    }

    protected override void OnEvictCache()
    {
        if (LinkCount > 0)
        {
            _ = FlushDirtyDataIfNeeded(null);
            FlushDirtyMetadataIfNeeded();
        }
        _symlinkData = null;
        _childNames.Clear();
        _cachedEntries = null;
        base.OnEvictCache();
        lock (_mappedCacheLock)
        {
            _mappedPageCache?.Dispose();
            _mappedPageCache = null;
        }
    }

    protected override void OnFinalizeDelete()
    {
        var ino = (long)Ino;
        if (ino != SilkMetadataStore.RootInode)
        {
            using var metadataScope = EnterMetadataSessionScope(out var session);
            _repository.DeleteLiveInodeData(ino);
            session.DeleteInode(ino);
            if (Type == InodeType.File) SilkSb.AccountSizeChange(-(long)Size);
        }

        base.OnFinalizeDelete();
    }

    private void PersistSymlinkData()
    {
        if (Type != InodeType.Symlink) return;
        _repository.WriteLiveInodeData((long)Ino, _symlinkData ?? Array.Empty<byte>());
    }

    private void EnsureRegularFileBackingExists()
    {
        if (Type != InodeType.File) return;
        if (_repository.Options.InlineThresholdBytes > 0)
            _inlineData = [];
        else
            _repository.EnsureLiveInodeDataFile((long)Ino);
    }

    private void SyncRegularFileIfNeeded()
    {
        if (Type == InodeType.File && LinkCount > 0)
            FlushDirtyMetadataIfNeeded();
    }

    private bool TryGetLiveBackingFileLength(LinuxFile? linuxFile, out long backingLength)
    {
        backingLength = 0;
        if (Type != InodeType.File && Type != InodeType.Symlink)
            return false;

        ISilkOpenHandle? tempHandle = null;
        try
        {
            var handle = GetOpenPayloadHandle(linuxFile);
            if (handle == null)
                tempHandle = handle = _repository.OpenLiveInodeHandle((long)Ino, FileMode.Open, FileAccess.Read);

            backingLength = handle.Length;
            return backingLength >= 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            tempHandle?.Dispose();
        }
    }

    protected override int TryAcquireHostMappedPageLeases(LinuxFile? linuxFile, uint startPageIndex, int pageCount,
        long fileSize, bool writable, Span<IntPtr> pointers, Span<long> releaseTokens)
    {
        if (!PreferHostMappedMappingPage(writable ? PageCacheAccessMode.Write : PageCacheAccessMode.Read) || pageCount <= 0)
            return 0;
        if (pointers.Length < pageCount)
            throw new ArgumentException("Pointer output span is smaller than page count.", nameof(pointers));
        if (releaseTokens.Length < pageCount)
            throw new ArgumentException("Release-token output span is smaller than page count.", nameof(releaseTokens));

        if (!TryGetLiveBackingFileLength(linuxFile, out var backingLength))
            backingLength = Math.Max(0, fileSize);

        lock (_mappedCacheLock)
        {
            var livePath = _repository.PayloadStore.GetHostMappingPath((long)Ino);
            if (livePath == null) return 0;
            _mappedPageCache ??= new MappedFilePageCache(
                livePath,
                SuperBlock.MemoryContext.HostMemoryMapGeometry);
            return _mappedPageCache.TryAcquirePageLeases((long)startPageIndex, pageCount, backingLength, writable,
                pointers, releaseTokens);
        }
    }

    protected override void OnMappingPagesMarkedDirty(uint startPageIndex, uint endPageIndexInclusive)
    {
        InvalidatePendingPayloadReads();
        lock (_dirtyPageLock)
        {
            for (var pageIndex = startPageIndex; pageIndex <= endPageIndexInclusive; pageIndex++)
                _dirtyPageIndexes.Add(pageIndex);
        }
    }

    protected override void OnWriteCompleted(long bytesWritten)
    {
        if (bytesWritten <= 0)
            return;

        var now = DateTime.Now;
        MTime = now;
        CTime = now;
        MarkMetadataDirty();
    }

    protected override void ReleaseHostMappedPageLease(long releaseToken)
    {
        lock (_mappedCacheLock)
        {
            _mappedPageCache?.ReleasePageLease(releaseToken);
        }
    }

    protected override int PrepareHostMappedWrite(LinuxFile? linuxFile, long bufferLength, long offset)
    {
        if (bufferLength == 0) return 0;
        if (Type != InodeType.File) return 0;
        if (offset < 0) return -(int)Errno.EINVAL;
        using var scope = EnterMetadataSessionScope(out var session);
        long writeEnd;
        try
        {
            writeEnd = checked(offset + bufferLength);
        }
        catch (OverflowException)
        {
            return -(int)Errno.EINVAL;
        }

        if (writeEnd > ((long)uint.MaxValue + 1) * LinuxConstants.PageSize) return -(int)Errno.EFBIG;
        if (!SilkSb.CanGrow((long)Size, writeEnd)) return -(int)Errno.ENOSPC;
        if (_inlineData != null && writeEnd > _repository.Options.InlineThresholdBytes)
            PromoteInlinePayload(session, (long)Size);
        if (_inlineData != null || !PreferHostMappedMappingPage(PageCacheAccessMode.Write)) return 0;

        if (!TryGetLiveBackingFileLength(linuxFile, out var backingLength))
            return -(int)Errno.EIO;
        if (writeEnd <= backingLength)
        {
            Size = Math.Max(Size, (ulong)writeEnd);
            return 0;
        }

        ISilkOpenHandle? tempHandle = null;
        try
        {
            var handle = GetOpenPayloadHandle(linuxFile);
            if (handle is not { CanWrite: true })
                tempHandle = handle = _repository.OpenLiveInodeHandle((long)Ino, FileMode.OpenOrCreate,
                    FileAccess.ReadWrite);

            handle.SetLength(writeEnd);
            Size = (ulong)writeEnd;
            return 0;
        }
        catch (UnauthorizedAccessException)
        {
            return -(int)Errno.EACCES;
        }
        catch (IOException)
        {
            return -(int)Errno.EIO;
        }
        finally
        {
            tempHandle?.Dispose();
        }
    }

    private sealed class NamespaceMutationScope : IDisposable
    {
        public NamespaceMutationScope()
        {
            NamespaceMutationDepth.Value = NamespaceMutationDepth.Value + 1;
        }

        public void Dispose()
        {
            NamespaceMutationDepth.Value = Math.Max(0, NamespaceMutationDepth.Value - 1);
        }
    }

    private sealed class MetadataMutationTrackingScope : IDisposable
    {
        private readonly SilkInode _owner;

        public MetadataMutationTrackingScope(SilkInode owner)
        {
            _owner = owner;
            _owner._metadataMutationSuppressionDepth++;
        }

        public void Dispose()
        {
            _owner._metadataMutationSuppressionDepth = Math.Max(0, _owner._metadataMutationSuppressionDepth - 1);
        }
    }
}
