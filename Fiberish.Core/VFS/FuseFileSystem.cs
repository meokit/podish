using System.Buffers;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.X86;
using static Fiberish.VFS.FuseConnection;

namespace Fiberish.VFS;

// The existing VFS path walker is synchronous. Only a read-only LOOKUP or
// READLINK can suspend it. The syscall dispatcher provides a per-attempt
// scope, remembers replies, and re-enters pathname resolution after the
// response. Mutations below use explicit async methods; they are never replayed.
internal sealed class FuseDeferredQuery(Task<FuseReply> pending) : Exception
{
    internal Task<FuseReply> Pending { get; } = pending;
}

internal sealed class FuseQueryScope(FiberTask task)
{
    [ThreadStatic] private static FuseQueryScope? _current;
    private readonly Dictionary<(FuseInode Node, FuseOp Op, FsName Name), Task<FuseReply>> _queries = new();
    private readonly HashSet<(FuseInode Node, FuseOp Op, FsName Name)> _accounted = new();
    internal static FuseQueryScope? Current => _current;
    internal FiberTask Task => task;

    internal IDisposable Enter()
    {
        var previous = _current;
        _current = this;
        return new ScopeRestore(previous);
    }

    private sealed class ScopeRestore(FuseQueryScope? previous) : IDisposable
    {
        public void Dispose() => _current = previous;
    }

    internal FuseReply Query(FuseInode node, FuseOp op, FsName name, byte[] body)
    {
        if (op is not (FuseOp.Lookup or FuseOp.Readlink or FuseOp.Getattr))
            throw new InvalidOperationException("Only pure FUSE pathname queries may be deferred.");
        var key = (node, op, name);
        if (!_queries.TryGetValue(key, out var pending))
        {
            if (_queries.Count >= 1024) return FuseReply.Fail(Errno.ELOOP);
            pending = node.Connection.Request(op, node.NodeId, body, task).AsTask();
            _queries.Add(key, pending);
        }
        if (!pending.IsCompleted) throw new FuseDeferredQuery(pending);
        var reply = pending.GetAwaiter().GetResult();
        if (op == FuseOp.Lookup && reply.Error == 0 && reply.Data.Length >= 128 && _accounted.Add(key))
            ((FuseSuperBlock)node.SuperBlock).RecordLookup(R64(reply.Data, 0));
        return reply;
    }
}

internal sealed class FuseSuperBlock : SuperBlock
{
    private readonly Dictionary<ulong, FuseInode> _nodes = new();
    private readonly Dictionary<ulong, ulong> _lookupRefs = new();
    private readonly HashSet<FuseInode> _mappedNodes = new();
    internal FuseConnection Connection { get; }
    private readonly int _ownerUid;
    private readonly bool _allowOther;

    public FuseSuperBlock(DeviceNumberManager devices, MemoryRuntimeContext memory, FuseConnection connection,
        int ownerUid, int ownerGid, int rootMode, bool allowOther) : base(devices, memory)
    {
        Type = new FileSystemType { Name = "fuse" };
        Connection = connection;
        _ownerUid = ownerUid;
        _allowOther = allowOther;
        var inode = new FuseInode(this, 1) { Type = InodeType.Directory, Mode = rootMode, Uid = ownerUid, Gid = ownerGid };
        inode.SetInitialLinkCount(2);
        TrackInode(inode);
        _nodes.Add(1, inode);
        Root = new Dentry(FsName.Empty, inode, null, this);
        Root.Parent = Root;
    }

    internal bool Allows(FiberTask task) =>
        _allowOther || task.Process.FSUID == _ownerUid;

    // Each successful entry-producing request adds one kernel lookup reference.
    // Keep one for the cached inode and return excess refs immediately. If the
    // queue is full, retain the count and retry on a later lookup or eviction.
    internal void RecordLookup(ulong id)
    {
        if (id <= 1) return;
        var count = _lookupRefs.GetValueOrDefault(id) + 1;
        _lookupRefs[id] = count;
        if (count > 1) ReturnLookups(id, count - 1);
    }

    private void ReturnLookups(ulong id, ulong count)
    {
        if (count == 0) return;
        var body = new byte[8];
        U64(body, 0, count);
        if (!Connection.SendCleanup(FuseOp.Forget, id, body, null, false)) return;
        var remaining = _lookupRefs[id] - count;
        if (remaining == 0) _lookupRefs.Remove(id);
        else _lookupRefs[id] = remaining;
    }

    internal void Evict(FuseInode inode)
    {
        var id = inode.NodeId;
        if (id <= 1 || !_nodes.TryGetValue(id, out var current) || !ReferenceEquals(current, inode)) return;
        _nodes.Remove(id);
        _mappedNodes.Remove(inode);
        ReturnLookups(id, _lookupRefs.GetValueOrDefault(id));
    }

    internal FuseInode? LoadEntry(byte[] data, bool record = true)
    {
        if (data.Length < 128) return null;
        var id = R64(data, 0);
        if (id == 0) return null;
        if (record) RecordLookup(id);
        if (!_nodes.TryGetValue(id, out var inode) || inode.IsFinalized)
        {
            inode = new FuseInode(this, id);
            _nodes[id] = inode;
            TrackInode(inode);
        }
        if (!inode.ApplyAttr(data.AsSpan(40, 88))) return null;
        return inode;
    }

    // Local daemon-backed changes invalidate clean mappings for known
    // hardlink aliases without discarding their materialized private CoW pages.
    internal void NoteMapped(FuseInode inode) => _mappedNodes.Add(inode);

    internal void InvalidateMappedAliases(FuseInode source, ulong? newLength = null)
    {
        source.InvalidateRemoteMapping(newLength);
        if (_mappedNodes.Count == 0) return;
        // Unmapping clean pages can release cache references; avoid enumerating
        // a live inode table while doing so, and don't scan every looked-up inode.
        foreach (var inode in _mappedNodes.ToArray())
        {
            if (ReferenceEquals(inode, source)) continue;
            var sameNode = inode.NodeId == source.NodeId ||
                (source.Ino != 0 && source.Ino != ulong.MaxValue && inode.Ino == source.Ino);
            if (!sameNode) continue;
            inode.InvalidateRemoteMapping(newLength);
        }
    }

    protected override void Shutdown()
    {
        Connection.Disconnect();
        _nodes.Clear();
        _lookupRefs.Clear();
        _mappedNodes.Clear();
        base.Shutdown();
    }
}

internal sealed class FuseInode : MappingBackedInode, IContextualDirectoryInode
{
    private FuseSuperBlock Sb => (FuseSuperBlock)SuperBlock;
    internal FuseConnection Connection => Sb.Connection;
    private uint? _remoteLinks;
    private CacheLease _attrLease;
    private ConditionalWeakTable<Dentry, EntryLease>? _entryLeases;

    private readonly record struct CacheLease(long Until, int Uid, int Gid, int Pid)
    {
        internal bool Valid(FiberTask task) => Until > Stopwatch.GetTimestamp() &&
            Uid == task.Process.FSUID && Gid == task.Process.FSGID && Pid == task.Process.TGID;

        internal static CacheLease From(FiberTask task, long now, ulong seconds, uint nanos)
        {
            if ((seconds == 0 && nanos == 0) || nanos >= 1_000_000_000) return default;
            double ticks = (seconds + nanos / 1_000_000_000.0) * Stopwatch.Frequency;
            long until = ticks >= long.MaxValue - now ? long.MaxValue : now + (long)ticks;
            return new CacheLease(until, task.Process.FSUID, task.Process.FSGID, task.Process.TGID);
        }
    }

    private sealed record EntryLease(CacheLease Lease);

    private void CacheEntry(FiberTask task, Dentry dentry, FuseReply reply)
    {
        var data = reply.Data;
        _entryLeases?.Remove(dentry);
        var lease = CacheLease.From(task, reply.ReceivedAt, R64(data, 16), R32(data, 32));
        if (lease.Until != 0) (_entryLeases ??= new()).Add(dentry, new EntryLease(lease));
        ((FuseInode)dentry.Inode!).CacheAttr(task, reply, 24, 36);
    }

    private void CacheAttr(FiberTask task, FuseReply reply, int seconds, int nanos) =>
        _attrLease = CacheLease.From(task, reply.ReceivedAt, R64(reply.Data, seconds), R32(reply.Data, nanos));

    private bool ApplyAttrOut(FiberTask task, FuseReply reply)
    {
        if (reply.Data.Length < 104 || !ApplyAttr(reply.Data.AsSpan(16, 88))) return false;
        CacheAttr(task, reply, 0, 8);
        return true;
    }

    private void InvalidateMetadata() => _attrLease = default;

    private void InvalidateNamespace(FsName name)
    {
        InvalidateMetadata();
        foreach (var parent in Dentries)
        {
            if (!parent.TryGetCachedChild(name.Bytes, out var child)) continue;
            _entryLeases?.Remove(child);
            (child.Inode as FuseInode)?.InvalidateMetadata();
        }
    }

    internal ulong NodeId { get; }
    private sealed record Handle(ulong Id, FiberTask Owner);

    internal FuseInode(FuseSuperBlock sb, ulong id)
    {
        SuperBlock = sb;
        Ino = id;
        NodeId = id;
        SetInitialLinkCount(1);
    }

    public override bool SupportsMmap => Type == InodeType.File;
    public override bool SupportsAsyncMappingRead => Type == InodeType.File;
    public override bool RequiresAsyncMappingRead => true;
    public override bool RequiresMmapIoFile => true;
    // No synchronous callback may wait on a guest FUSE daemon. Shared writable
    // mappings require an asynchronous dirty-page writeback and retirement
    // contract; do not silently accept them yet.
    public override bool SupportsWritableSharedMmap => false;

    public override FilePageIdentity GetFilePageIdentity(uint pageIndex) =>
        new(SuperBlock.Dev, NodeId, pageIndex);

    internal override AddressSpace AcquireMappingRef()
    {
        var mapping = base.AcquireMappingRef();
        Sb.NoteMapped(this);
        return mapping;
    }

    internal void InvalidateRemoteMapping(ulong? newLength)
    {
        InvalidateMetadata();
        InvalidateAsyncMappingReads();
        var oldLength = Size;
        if (newLength.HasValue) Size = newLength.Value;
        if (Mapping == null) return;
        UnmapMappingRange(0, long.MaxValue, false);
        InvalidateInodePages2Range(0, uint.MaxValue);
        if (newLength.HasValue && newLength.Value < oldLength && newLength.Value <= long.MaxValue)
            ProcessAddressSpaceSync.NotifyInodeTruncated(this, (long)newLength.Value);
    }

    internal bool ApplyAttr(ReadOnlySpan<byte> attr)
    {
        if (attr.Length < 88) return false;
        InvalidateMetadata();
        var mode = R32(attr, 60);
        var type = (InodeType)(mode & 0xf000);
        if (type is not (InodeType.File or InodeType.Directory or InodeType.Symlink or InodeType.Fifo or
            InodeType.Socket or InodeType.CharDev or InodeType.BlockDev)) return false;
        var oldLength = Size;
        var oldMtime = MTime;
        var newLength = R64(attr, 8);
        var newMtime = Time(attr, 32, 52);
        bool invalidate = Type == InodeType.File && (oldLength != newLength || oldMtime != newMtime);
        Type = type; Mode = (int)(mode & 0xfff);
        Ino = R64(attr, 0); // exported st_ino, not the protocol node ID
        Uid = unchecked((int)R32(attr, 68)); Gid = unchecked((int)R32(attr, 72));
        Rdev = R32(attr, 76);
        _remoteLinks = R32(attr, 64);
        ATime = Time(attr, 24, 48); MTime = newMtime; CTime = Time(attr, 40, 56);
        if (invalidate) Sb.InvalidateMappedAliases(this, newLength);
        else Size = newLength;
        return true;
    }
    private static DateTime Time(ReadOnlySpan<byte> attr, int sec, int nsec)
    {
        try { return DateTime.UnixEpoch.AddSeconds(unchecked((long)R64(attr, sec))).AddTicks(R32(attr, nsec) / 100); }
        catch (ArgumentOutOfRangeException) { return DateTime.UnixEpoch; }
    }
    protected override void OnEvictCache()
    {
        Sb.Evict(this);
        base.OnEvictCache();
    }
    public override uint GetLinkCountForStat() => _remoteLinks ?? base.GetLinkCountForStat();

    internal bool Allows(FiberTask task) => Sb.Allows(task);

    public Dentry? Lookup(FiberTask task, ReadOnlySpan<byte> name)
    {
        if (!Allows(task)) { SetLookupFailureError(-(int)Errno.EACCES); return null; }
        if (Connection.IsDead) { SetLookupFailureError(-(int)Errno.ENOTCONN); return null; }
        var scope = FuseQueryScope.Current;
        if (scope == null) { SetLookupFailureError(-(int)Errno.EOPNOTSUPP); return null; }
        var key = FsName.FromBytes(name);
        var reply = scope.Query(this, FuseOp.Lookup, key, Z(name));
        if (reply.Error != 0) { SetLookupFailureError(reply.Error); return null; }
        if (reply.Data.Length >= 8 && R64(reply.Data, 0) == 0)
        { SetLookupFailureError(-(int)Errno.ENOENT); return null; }
        var inode = Sb.LoadEntry(reply.Data, false);
        if (inode == null) { SetLookupFailureError(-(int)Errno.EIO); return null; }
        var parent = Dentries.FirstOrDefault(d => d.IsHashed) ?? Dentries.FirstOrDefault();
        if (parent == null) { SetLookupFailureError(-(int)Errno.ENOENT); return null; }
        var child = parent.TryGetCachedChild(name, out var cached) && ReferenceEquals(cached.Inode, inode)
            ? cached : new Dentry(key, inode, parent, SuperBlock);
        CacheEntry(task, child, reply);
        return child;
    }
    public override Dentry? Lookup(ReadOnlySpan<byte> name)
    {
        var scope = FuseQueryScope.Current;
        if (scope == null) { SetLookupFailureError(-(int)Errno.EOPNOTSUPP); return null; }
        return Lookup(scope.Task, name);
    }
    public bool RevalidateCachedChild(FiberTask task, Dentry parent, ReadOnlySpan<byte> name, Dentry cached)
    {
        var scope = FuseQueryScope.Current;
        if (scope == null || !Allows(task) || Connection.IsDead) return false;
        if (cached.Inode is FuseInode known && !known.IsFinalized &&
            _entryLeases != null && _entryLeases.TryGetValue(cached, out var lease) && lease.Lease.Valid(task) &&
            known._attrLease.Valid(task))
            return true;
        _entryLeases?.Remove(cached);
        var reply = scope.Query(this, FuseOp.Lookup, FsName.FromBytes(name), Z(name));
        if (reply.Error != 0 || reply.Data.Length < 128 || R64(reply.Data, 0) != (cached.Inode as FuseInode)?.NodeId)
            return false;
        if (cached.Inode is not FuseInode inode || !inode.ApplyAttr(reply.Data.AsSpan(40, 88))) return false;
        CacheEntry(task, cached, reply);
        return true;
    }
    public override bool RevalidateCachedChild(Dentry parent, ReadOnlySpan<byte> name, Dentry cached) =>
        FuseQueryScope.Current is { } scope && RevalidateCachedChild(scope.Task, parent, name, cached);

    public override int Readlink(out byte[]? target)
    {
        target = null;
        var scope = FuseQueryScope.Current;
        if (scope == null) return -(int)Errno.EOPNOTSUPP;
        var reply = scope.Query(this, FuseOp.Readlink, FsName.Empty, []);
        if (reply.Error != 0) return reply.Error;
        if (reply.Data.Length == 0 || reply.Data.Length > 4096 || reply.Data.Contains((byte)0))
            return -(int)Errno.EIO;
        target = reply.Data;
        return 0;
    }
    public async ValueTask<int> Refresh(FiberTask task, LinuxFile? file = null)
    {
        if (!Allows(task)) return -(int)Errno.EACCES;
        if (Connection.IsDead) return -(int)Errno.ENOTCONN;
        if (file == null && _attrLease.Valid(task)) return 0;
        var body = new byte[16];
        if (file?.PrivateData is Handle h) { U32(body, 0, 1); U64(body, 8, h.Id); }
        var reply = await Connection.Request(FuseOp.Getattr, NodeId, body, task);
        if (reply.Error != 0) return reply.Error;
        if (file != null)
        {
            InvalidateMetadata();
            return reply.Data.Length >= 104 && ApplyAttr(reply.Data.AsSpan(16, 88)) ? 0 : -(int)Errno.EIO;
        }
        return ApplyAttrOut(task, reply) ? 0 : -(int)Errno.EIO;
    }

    internal async ValueTask<(int Error, LinuxFile? File)> OpenAsync(FiberTask task, Dentry dentry,
        Mount mount, FileFlags flags)
    {
        if (!Allows(task)) return (-(int)Errno.EACCES, null);
        if ((flags & FileFlags.O_PATH) != 0) return (0, new LinuxFile(dentry, flags, mount));
        if ((flags & FileFlags.O_TRUNC) != 0 && !Connection.AtomicTrunc)
        {
            var rc = await ResizeAsync(task, 0);
            if (rc != 0) return (rc, null);
            flags &= ~FileFlags.O_TRUNC;
        }
        var body = new byte[8];
        U32(body, 0, (uint)(flags & ~(FileFlags.O_CREAT | FileFlags.O_EXCL)));
        var reply = await Connection.Request(Type == InodeType.Directory ? FuseOp.Opendir : FuseOp.Open, NodeId, body, task);
        if (reply.Error != 0) return (reply.Error, null);
        if (reply.Data.Length < 16) return (-(int)Errno.EIO, null);
        if ((flags & FileFlags.O_TRUNC) != 0) Sb.InvalidateMappedAliases(this, 0);
        return (0, MakeFile(dentry, mount, flags, R64(reply.Data, 0), task));
    }

    private static LinuxFile MakeFile(Dentry dentry, Mount mount, FileFlags flags, ulong fh, FiberTask task) =>
        new(dentry, flags, mount) { PrivateData = new Handle(fh, task) };

    internal async ValueTask<(int Error, LinuxFile? File)> CreateAsync(FiberTask task, Dentry dentry,
        Mount mount, FileFlags flags, int mode)
    {
        if (!Allows(task)) return (-(int)Errno.EACCES, null);
        byte[] body = new byte[16 + dentry.Name.Length + 1];
        U32(body, 0, (uint)flags); U32(body, 4, (uint)(mode | (int)InodeType.File));
        dentry.Name.Bytes.CopyTo(body.AsSpan(16));
        InvalidateNamespace(dentry.Name);
        var reply = await Connection.Request(FuseOp.Create, NodeId, body, task);
        InvalidateNamespace(dentry.Name);
        if (reply.Error != 0) return (reply.Error, null);
        if (reply.Data.Length < 144 || Sb.LoadEntry(reply.Data) is not { } inode)
            return (-(int)Errno.EIO, null);
        dentry.Instantiate(inode);
        dentry.Parent?.CacheChild(dentry, "Fuse.Create");
        CacheEntry(task, dentry, reply);
        return (0, MakeFile(dentry, mount, flags & ~(FileFlags.O_CREAT | FileFlags.O_EXCL | FileFlags.O_TRUNC),
            R64(reply.Data, 128), task));
    }

    internal async ValueTask<int> MkdirAsync(FiberTask task, Dentry dentry, int mode)
    {
        if (!Allows(task)) return -(int)Errno.EACCES;
        var body = new byte[8 + dentry.Name.Length + 1];
        U32(body, 0, (uint)(mode | (int)InodeType.Directory));
        dentry.Name.Bytes.CopyTo(body.AsSpan(8));
        InvalidateNamespace(dentry.Name);
        var reply = await Connection.Request(FuseOp.Mkdir, NodeId, body, task);
        InvalidateNamespace(dentry.Name);
        if (reply.Error != 0) return reply.Error;
        var inode = Sb.LoadEntry(reply.Data);
        if (inode == null) return -(int)Errno.EIO;
        dentry.Instantiate(inode);
        dentry.Parent?.CacheChild(dentry, "Fuse.Mkdir");
        CacheEntry(task, dentry, reply);
        return 0;
    }

    internal async ValueTask<int> MknodAsync(FiberTask task, Dentry dentry, int mode)
    {
        if (!Allows(task)) return -(int)Errno.EACCES;
        var body = new byte[16 + dentry.Name.Length + 1];
        U32(body, 0, (uint)(mode | (int)InodeType.File));
        dentry.Name.Bytes.CopyTo(body.AsSpan(16));
        InvalidateNamespace(dentry.Name);
        var reply = await Connection.Request(FuseOp.Mknod, NodeId, body, task);
        InvalidateNamespace(dentry.Name);
        return InstallEntry(task, dentry, reply);
    }

    internal async ValueTask<int> RemoveAsync(FiberTask task, FsName name, bool dir)
    {
        if (!Allows(task)) return -(int)Errno.EACCES;
        InvalidateNamespace(name);
        var reply = await Connection.Request(dir ? FuseOp.Rmdir : FuseOp.Unlink, NodeId, Z(name.Bytes), task);
        InvalidateNamespace(name);
        if (reply.Error == 0)
            foreach (var parent in Dentries.ToList())
                _ = parent.TryUncacheChild(name.Bytes, "Fuse.Remove", out _);
        return reply.Error;
    }

    internal async ValueTask<int> RenameAsync(FiberTask task, FsName name, FuseInode parent, FsName target, uint flags = 0)
    {
        if (!Allows(task) || !parent.Allows(task)) return -(int)Errno.EACCES;
        if (!ReferenceEquals(SuperBlock, parent.SuperBlock)) return -(int)Errno.EXDEV;
        int header = flags == 0 ? 8 : 16;
        var body = new byte[header + name.Length + 1 + target.Length + 1];
        U64(body, 0, parent.NodeId);
        if (flags != 0) U32(body, 8, flags);
        name.Bytes.CopyTo(body.AsSpan(header)); target.Bytes.CopyTo(body.AsSpan(header + 1 + name.Length));
        InvalidateNamespace(name);
        parent.InvalidateNamespace(target);
        var reply = await Connection.Request(flags == 0 ? FuseOp.Rename : FuseOp.Rename2, NodeId, body, task);
        InvalidateNamespace(name);
        parent.InvalidateNamespace(target);
        if (flags != 0 && reply.Error == -(int)Errno.ENOSYS) return -(int)Errno.EINVAL;
        if (reply.Error == 0)
        {
            foreach (var d in Dentries.ToList()) _ = d.TryUncacheChild(name.Bytes, "Fuse.Rename", out _);
            foreach (var d in parent.Dentries.ToList()) _ = d.TryUncacheChild(target.Bytes, "Fuse.Rename", out _);
        }
        return reply.Error;
    }

    internal int RefreshPath(FiberTask task)
    {
        if (!Allows(task)) return -(int)Errno.EACCES;
        if (Connection.IsDead) return -(int)Errno.ENOTCONN;
        if (_attrLease.Valid(task)) return 0;
        if (FuseQueryScope.Current is not { } scope) return 0;
        var reply = scope.Query(this, FuseOp.Getattr, FsName.Empty, new byte[16]);
        if (reply.Error != 0) return reply.Error;
        return ApplyAttrOut(task, reply) ? 0 : -(int)Errno.EIO;
    }

    internal async ValueTask<int> LinkAsync(FiberTask task, Dentry dentry, FuseInode target)
    {
        if (!Allows(task)) return -(int)Errno.EACCES;
        if (!ReferenceEquals(SuperBlock, target.SuperBlock)) return -(int)Errno.EXDEV;
        var body = new byte[8 + dentry.Name.Length + 1];
        U64(body, 0, target.NodeId); dentry.Name.Bytes.CopyTo(body.AsSpan(8));
        InvalidateNamespace(dentry.Name);
        target.InvalidateMetadata();
        var reply = await Connection.Request(FuseOp.Link, NodeId, body, task);
        InvalidateNamespace(dentry.Name);
        target.InvalidateMetadata();
        return InstallEntry(task, dentry, reply);
    }

    internal async ValueTask<int> SymlinkAsync(FiberTask task, Dentry dentry, byte[] target)
    {
        if (!Allows(task)) return -(int)Errno.EACCES;
        var body = new byte[dentry.Name.Length + 1 + target.Length + 1];
        dentry.Name.Bytes.CopyTo(body);
        target.CopyTo(body, dentry.Name.Length + 1);
        InvalidateNamespace(dentry.Name);
        var reply = await Connection.Request(FuseOp.Symlink, NodeId, body, task);
        InvalidateNamespace(dentry.Name);
        return InstallEntry(task, dentry, reply);
    }

    private int InstallEntry(FiberTask task, Dentry dentry, FuseReply reply)
    {
        if (reply.Error != 0) return reply.Error;
        var inode = Sb.LoadEntry(reply.Data);
        if (inode == null) return -(int)Errno.EIO;
        dentry.Instantiate(inode);
        dentry.Parent?.CacheChild(dentry, "Fuse.InstallEntry");
        CacheEntry(task, dentry, reply);
        return 0;
    }

    internal ValueTask<int> SetModeAsync(FiberTask task, int mode, LinuxFile? file = null)
    {
        var body = new byte[88];
        U32(body, 0, 1); U32(body, 68, (uint)mode);
        return SetattrAsync(task, body, file);
    }

    internal ValueTask<int> SetOwnershipAsync(FiberTask task, int uid, int gid, LinuxFile? file = null)
    {
        var body = new byte[88];
        uint valid = 0;
        if (uid != -1) { valid |= 2; U32(body, 76, unchecked((uint)uid)); }
        if (gid != -1) { valid |= 4; U32(body, 80, unchecked((uint)gid)); }
        if (valid == 0) return ValueTask.FromResult(0);
        U32(body, 0, valid);
        return SetattrAsync(task, body, file);
    }

    internal ValueTask<int> SetTimesAsync(FiberTask task, DateTime? atime, DateTime? mtime, LinuxFile? file = null)
    {
        var body = new byte[88];
        uint valid = 0;
        void TimeField(DateTime? value, uint field, int second, int nanos)
        {
            if (!value.HasValue) return;
            valid |= field;
            var ticks = value.Value.ToUniversalTime().Ticks - DateTime.UnixEpoch.Ticks;
            var sec = Math.DivRem(ticks, TimeSpan.TicksPerSecond, out var remainder);
            if (remainder < 0) { sec--; remainder += TimeSpan.TicksPerSecond; }
            U64(body, second, unchecked((ulong)sec)); U32(body, nanos, (uint)(remainder * 100));
        }
        TimeField(atime, 16, 32, 56); TimeField(mtime, 32, 40, 60);
        if (valid == 0) return ValueTask.FromResult(0);
        U32(body, 0, valid);
        return SetattrAsync(task, body, file);
    }

    private async ValueTask<int> SetattrAsync(FiberTask task, byte[] body, LinuxFile? file)
    {
        if (!Allows(task)) return -(int)Errno.EACCES;
        if (file?.PrivateData is Handle h) { U32(body, 0, R32(body, 0) | 64); U64(body, 8, h.Id); }
        InvalidateMetadata();
        var reply = await Connection.Request(FuseOp.Setattr, NodeId, body, task);
        InvalidateMetadata();
        if (reply.Error != 0) return reply.Error;
        return ApplyAttrOut(task, reply) ? 0 : -(int)Errno.EIO;
    }

    internal async ValueTask<int> SetXAttrAsync(FiberTask task, byte[] name, byte[] value, int flags)
    {
        if (!Allows(task)) return -(int)Errno.EACCES;
        if (value.Length > 65536) return -(int)Errno.E2BIG;
        var body = new byte[8 + name.Length + 1 + value.Length];
        U32(body, 0, (uint)value.Length); U32(body, 4, (uint)flags);
        name.CopyTo(body, 8); value.CopyTo(body, 9 + name.Length);
        InvalidateMetadata();
        var reply = await Connection.Request(FuseOp.Setxattr, NodeId, body, task);
        InvalidateMetadata();
        return reply.Error;
    }

    internal async ValueTask<int> GetXAttrAsync(FiberTask task, Engine engine, byte[]? name, ulong address, int length)
    {
        if (!Allows(task)) return -(int)Errno.EACCES;
        if (length < 0) return -(int)Errno.EINVAL;
        var body = new byte[8 + (name == null ? 0 : name.Length + 1)];
        U32(body, 0, (uint)Math.Min(length, 65536));
        name?.CopyTo(body, 8);
        var reply = await Connection.Request(name == null ? FuseOp.Listxattr : FuseOp.Getxattr, NodeId, body, task);
        if (reply.Error != 0) return reply.Error;
        if (length == 0)
            return reply.Data.Length >= 8 && R32(reply.Data, 0) <= int.MaxValue
                ? (int)R32(reply.Data, 0) : -(int)Errno.EIO;
        if (reply.Data.Length > length) return -(int)Errno.ERANGE;
        return engine.CopyToUser(address, reply.Data) ? reply.Data.Length : -(int)Errno.EFAULT;
    }

    internal async ValueTask<int> RemoveXAttrAsync(FiberTask task, byte[] name)
    {
        if (!Allows(task)) return -(int)Errno.EACCES;
        InvalidateMetadata();
        var reply = await Connection.Request(FuseOp.Removexattr, NodeId, Z(name), task);
        InvalidateMetadata();
        return reply.Error;
    }

    internal async ValueTask<int> ResizeAsync(FiberTask task, long length, LinuxFile? file = null)
    {
        if (!Allows(task)) return -(int)Errno.EACCES;
        if (length < 0) return -(int)Errno.EINVAL;
        var body = new byte[88];
        U32(body, 0, 8); U64(body, 16, (ulong)length); // FATTR_SIZE
        return await SetattrAsync(task, body, file);
    }

    internal async ValueTask<int> FlushAsync(FiberTask task, LinuxFile file)
    {
        if (Type == InodeType.Directory || file.PrivateData is not Handle h) return 0;
        var body = new byte[24];
        U64(body, 0, h.Id);
        U64(body, 16, unchecked((ulong)task.Process.TGID));
        var reply = await Connection.Request(FuseOp.Flush, NodeId, body, task);
        return reply.Error == -(int)Errno.ENOSYS ? 0 : reply.Error;
    }

    public override void Release(LinuxFile file)
    {
        if (file.PrivateData is not Handle h) return;
        var body = new byte[24];
        U64(body, 0, h.Id); U32(body, 8, (uint)file.Flags);
        Connection.SendCleanup(Type == InodeType.Directory ? FuseOp.Releasedir : FuseOp.Release,
            NodeId, body, h.Owner, true);
        file.PrivateData = null;
    }

    public override bool SupportsAsyncRead => true;
    public override ValueTask<int> ReadV(Engine engine, LinuxFile file, FiberTask? task, ArraySegment<Iovec> iovs,
        long offset, int flags) => task == null ? ValueTask.FromResult(-(int)Errno.EBADF)
            : ReadVRemoteAsync(engine, file, task, iovs, offset, flags);

    // Request a negotiated contiguous run, but resolve destination pages again
    // after the daemon reply. A user mapping or the shared file position can
    // change while the requester is asleep.
    private async ValueTask<int> ReadVRemoteAsync(Engine engine, LinuxFile file, FiberTask task,
        ArraySegment<Iovec> iovs, long offset, int flags)
    {
        if (file.PrivateData is not Handle h) return -(int)Errno.EBADF;
        if (!Allows(task)) return -(int)Errno.EACCES;
        if (Type != InodeType.File) return -(int)Errno.EISDIR;
        if ((flags & 8) != 0) return -(int)Errno.EAGAIN;
        if (offset < -1) return -(int)Errno.EINVAL;
        bool usePosition = offset == -1;
        long current = usePosition ? file.Position : offset;
        if (current < 0) return -(int)Errno.EINVAL;

        int total = 0;
        foreach (var iov in iovs)
        {
            uint remaining = iov.Len;
            ulong address = iov.BaseAddr;
            while (remaining > 0)
            {
                if (usePosition && file.Position != current)
                {
                    if (total > 0) return total;
                    current = file.Position;
                }
                var (_, pageError) = await engine.ResolveUserIoPageAsync(address, true, false);
                if (pageError != 0) return total > 0 ? total : pageError;
                int length = (int)Math.Min(remaining, (uint)Connection.MaxRead);
                var reply = await Connection.Request(FuseOp.Read, NodeId,
                    ReadWriteBody(h.Id, current, length, file.Flags), task);
                if (reply.Error != 0) return total > 0 ? total : reply.Error;
                if (usePosition && file.Position != current)
                {
                    if (total > 0) return total;
                    continue;
                }
                if (reply.Data.Length > length) return total > 0 ? total : -(int)Errno.EIO;
                if (reply.Data.Length == 0) return total;

                int copied = 0;
                while (copied < reply.Data.Length)
                {
                    var (destination, copyError) = await engine.ResolveUserIoPageAsync(address, true, false);
                    if (copyError != 0) return total > 0 ? total : copyError;
                    if (usePosition && file.Position != current)
                    {
                        if (total > 0) return total;
                        break; // No prefix copied: retry at the current position.
                    }
                    int count = Math.Min(reply.Data.Length - copied,
                        (int)(LinuxConstants.PageSize - (address & LinuxConstants.PageOffsetMask)));
                    unsafe { reply.Data.AsSpan(copied, count).CopyTo(new Span<byte>((void*)destination, count)); }
                    copied += count;
                    total += count;
                    current += count;
                    remaining -= (uint)count;
                    address += (uint)count;
                    if (usePosition) file.Position = current;
                }
                if (copied == reply.Data.Length && copied < length) return total;
            }
        }
        return total;
    }

    public override async ValueTask<int> ReadToHostAsync(FiberTask? task, LinuxFile? file, Memory<byte> buffer,
        long offset, bool noWait)
    {
        if (task == null || file?.PrivateData is not Handle h) return -(int)Errno.EBADF;
        if (!Allows(task)) return -(int)Errno.EACCES;
        if (noWait) return -(int)Errno.EAGAIN;
        if (Type != InodeType.File) return -(int)Errno.EISDIR;
        var n = Math.Min(buffer.Length, Connection.MaxRead);
        var reply = await Connection.Request(FuseOp.Read, NodeId, ReadWriteBody(h.Id, offset, n, file.Flags), task);
        if (reply.Error != 0) return reply.Error;
        if (reply.Data.Length > n) return -(int)Errno.EIO;
        reply.Data.CopyTo(buffer);
        return reply.Data.Length;
    }
    public override int ReadToHost(FiberTask? task, LinuxFile file, Span<byte> buffer, long offset) =>
        -(int)Errno.EOPNOTSUPP;

    public override async ValueTask<int> WriteV(Engine engine, LinuxFile file, FiberTask? task, ArraySegment<Iovec> iovs,
        long offset, int flags)
    {
        if (task == null || file.PrivateData is not Handle h) return -(int)Errno.EBADF;
        if (!Allows(task)) return -(int)Errno.EACCES;
        if ((flags & 8) != 0) return -(int)Errno.EAGAIN;
        if (Type != InodeType.File) return -(int)Errno.EISDIR;
        var current = offset == -1 ? file.Position : offset;
        if (current < 0) return -(int)Errno.EINVAL;
        if ((file.Flags & FileFlags.O_APPEND) != 0)
        {
            var rc = await Refresh(task, file);
            if (rc != 0) return rc;
            current = checked((long)Size);
        }
        var total = 0;
        foreach (var iov in iovs)
        {
            uint done = 0;
            while (done < iov.Len)
            {
                var n = (int)Math.Min(iov.Len - done, (uint)Connection.MaxWrite);
                FuseReply reply;
                var body = ArrayPool<byte>.Shared.Rent(40 + n);
                try
                {
                    var header = body.AsSpan(0, 40);
                    header.Clear();
                    FillReadWriteBody(header, h.Id, current, n, file.Flags);
                    if (!engine.CopyFromUser(iov.BaseAddr + done, body.AsSpan(40, n)))
                        return total > 0 ? total : -(int)Errno.EFAULT;
                    InvalidateMetadata();
                    reply = await Connection.RequestMemory(FuseOp.Write, NodeId, body.AsMemory(0, 40 + n), task);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(body);
                }
                if (reply.Error != 0) return total > 0 ? total : reply.Error;
                if (reply.Data.Length < 8 || R32(reply.Data, 0) > n)
                    return total > 0 ? total : -(int)Errno.EIO;
                var written = (int)R32(reply.Data, 0);
                current += written; total += written; done += (uint)written;
                if (offset == -1) file.Position = current;
                if (written > 0)
                    Sb.InvalidateMappedAliases(this, Math.Max(Size, (ulong)current));
                if (written < n) return total;
            }
        }
        return total;
    }

    private static byte[] ReadWriteBody(ulong fh, long offset, int n, FileFlags flags)
    {
        var body = new byte[40];
        FillReadWriteBody(body, fh, offset, n, flags);
        return body;
    }

    private static void FillReadWriteBody(Span<byte> body, ulong fh, long offset, int n, FileFlags flags)
    {
        U64(body, 0, fh); U64(body, 8, (ulong)offset); U32(body, 16, (uint)n); U32(body, 32, (uint)flags);
    }

    internal async ValueTask<(int Error, byte[] Data)> ReaddirAsync(FiberTask task, LinuxFile file)
    {
        if (!Allows(task)) return (-(int)Errno.EACCES, []);
        if (file.PrivateData is not Handle h) return (-(int)Errno.EBADF, []);
        var reply = await Connection.Request(FuseOp.Readdir, NodeId,
            ReadWriteBody(h.Id, file.Position, Math.Min(32 * 1024, Connection.MaxRead), file.Flags), task);
        return (reply.Error, reply.Data);
    }

    public List<DirectoryEntry> GetEntries(FiberTask task) => throw new NotSupportedException("FUSE readdir requires an open directory handle");
    public override List<DirectoryEntry> GetEntries() => throw new NotSupportedException("FUSE readdir requires an open directory handle");
    public override int WriteFromHost(FiberTask? task, LinuxFile file, ReadOnlySpan<byte> buffer, long offset = -1) =>
        -(int)Errno.EOPNOTSUPP;
    protected internal override async ValueTask<int> FlushWritebackToDurableAsync(LinuxFile? file, FiberTask? task)
    {
        if (task == null || file?.PrivateData is not Handle h) return -(int)Errno.EBADF;
        var body = new byte[16]; U64(body, 0, h.Id);
        var reply = await Connection.Request(Type == InodeType.Directory ? FuseOp.Fsyncdir : FuseOp.Fsync,
            NodeId, body, task);
        return reply.Error;
    }

    internal ValueTask<FuseReply> StatfsAsync(FiberTask task) => Connection.Request(FuseOp.Statfs, NodeId, [], task);
    private static byte[] Z(ReadOnlySpan<byte> name)
    {
        var b = new byte[name.Length + 1]; name.CopyTo(b); return b;
    }
}
