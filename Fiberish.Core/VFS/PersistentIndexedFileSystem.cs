using System.Buffers.Binary;
using System.Security.Cryptography;
using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;

namespace Fiberish.VFS;

/// <summary>A single-owner, synchronous random-access durable byte store. No guest paths reach it.</summary>
public interface IPersistentVolumeStorage : IDisposable
{
    long Length { get; }
    int Read(long offset, Span<byte> destination);
    void Write(long offset, ReadOnlySpan<byte> source);
    void Flush();
}

public sealed class PersistentVolumeIOException(int errno, string message) : IOException(message)
{
    public int Errno { get; } = errno;
}

/// <summary>
/// Persistent implementation of the shared indexed inode/dentry namespace. The volume uses
/// copy-on-write payload pages and a metadata checkpoint, not a dump of the guest's RAM.
/// The backing store must be exclusively owned for the lifetime of the mount.
/// </summary>
public sealed class PersistentIndexedSuperBlock : IndexedMemorySuperBlock
{
    private const int Block = LinuxConstants.PageSize;
    private const int HeaderSlots = 2;
    private const int HeaderLength = 128;
    private const int MaxMetadataLength = 64 * 1024 * 1024;
    private static ReadOnlySpan<byte> Magic => "PODVOL01"u8;
    private readonly IPersistentVolumeStorage _storage;
    private readonly PersistentVolumeProfile? _profile;
    private readonly SortedSet<long> _freeBlocks = [];
    private readonly HashSet<long> _committedBlocks = [];
    private readonly HashSet<long> _allocatedBlocks = [];
    private long _nextBlock;
    private long _generation;
    private long _usedBytes;
    private volatile bool _dirty;
    private bool _loading;
    private bool _closed;
    private bool _poisoned;
    private bool _checkpointing;

    public long QuotaBytes { get; }
    public long UsedBytes
    {
        get
        {
            long start = _profile == null ? 0 : PersistentVolumeProfile.Timestamp();
            try
            {
                return Interlocked.Read(ref _usedBytes);
            }
            finally
            {
                if (_profile != null)
                {
                    _profile.QuotaScans++;
                    _profile.QuotaScanNanoseconds += PersistentVolumeProfile.ElapsedNanoseconds(start);
                }
            }
        }
    }

    /// <summary>Returns opt-in adapter counters; null when profiling is disabled.</summary>
    public PersistentVolumeProfileSnapshot? GetProfileSnapshot() => _profile?.Snapshot();

    public static PersistentIndexedSuperBlock Open(DeviceNumberManager devices, MemoryRuntimeContext memory,
        IPersistentVolumeStorage storage, long quotaBytes = 0, bool enableProfile = false)
    {
        if (quotaBytes < 0) throw new ArgumentOutOfRangeException(nameof(quotaBytes));
        var type = new FileSystemType { Name = "persistentfs" };
        // Factory is intentionally absent: the byte store is supplied by a trusted host launcher,
        // not obtained through a guest mount argument.
        var sb = new PersistentIndexedSuperBlock(type, devices, memory, storage, quotaBytes,
            enableProfile || (!OperatingSystem.IsBrowser() && Environment.GetEnvironmentVariable("PODISH_STORAGE_PROFILE") == "1"));
        try
        {
            sb.Load();
            return sb;
        }
        catch
        {
            sb._closed = true;
            sb.Put();
            throw;
        }
    }

    private PersistentIndexedSuperBlock(FileSystemType type, DeviceNumberManager devices, MemoryRuntimeContext memory,
        IPersistentVolumeStorage storage, long quotaBytes, bool enableProfile) : base(type, devices, memory)
    {
        _storage = storage;
        QuotaBytes = quotaBytes;
        _profile = enableProfile ? new PersistentVolumeProfile() : null;
    }

    protected override IndexedMemoryInode CreateIndexedInode(ulong ino) => new PersistentIndexedInode(ino, this);

    internal int LimitWrite(PersistentIndexedInode inode, long offset, int requested)
    {
        if (_poisoned) return -(int)Errno.EIO;
        if (offset < 0 || requested < 0) return -(int)Errno.EINVAL;
        if (offset > long.MaxValue - requested) return -(int)Errno.EFBIG;
        // MappingBackedInode uses uint page numbers.
        long limit = ((long)uint.MaxValue + 1) * Block;
        if (QuotaBytes > 0)
            limit = Math.Min(limit, (long)inode.Size + Math.Min(limit - (long)inode.Size, Math.Max(0, QuotaBytes - UsedBytes)));
        if (requested == 0) return 0;
        if (offset >= limit) return -(int)Errno.ENOSPC;
        return (int)Math.Min(requested, limit - offset);
    }

    internal int CanResize(PersistentIndexedInode inode, long length)
    {
        if (_poisoned) return -(int)Errno.EIO;
        if (length < 0) return -(int)Errno.EINVAL;
        if (length > ((long)uint.MaxValue + 1) * Block) return -(int)Errno.EFBIG;
        if (QuotaBytes > 0 && length > (long)inode.Size && length - (long)inode.Size > Math.Max(0, QuotaBytes - UsedBytes))
            return -(int)Errno.ENOSPC;
        return 0;
    }

    private readonly record struct Checkpoint(long Generation, long MetadataBlock, byte[] Metadata);

    private Checkpoint? ReadCheckpoint(int slot)
    {
        Span<byte> header = stackalloc byte[HeaderLength];
        if (!ReadExact(slot * Block, header) || !header[..8].SequenceEqual(Magic) ||
            !SHA256.HashData(header[..96]).AsSpan().SequenceEqual(header[96..128]))
            return null;
        long generation = BinaryPrimitives.ReadInt64LittleEndian(header[8..]);
        long metadataBlock = BinaryPrimitives.ReadInt64LittleEndian(header[16..]);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header[24..]);
        if (generation <= 0 || metadataBlock < HeaderSlots || length <= 0 || length > MaxMetadataLength ||
            metadataBlock > (_storage.Length - length) / Block)
            return null;
        var metadata = new byte[length];
        if (!ReadExact(metadataBlock * Block, metadata) ||
            !SHA256.HashData(metadata).AsSpan().SequenceEqual(header[32..64]))
            return null;
        return new Checkpoint(generation, metadataBlock, metadata);
    }

    private bool ReadExact(long offset, Span<byte> target)
    {
        while (!target.IsEmpty)
        {
            var read = StorageRead(offset, target);
            if (read <= 0 || read > target.Length) return false;
            offset += read;
            target = target[read..];
        }
        return true;
    }

    private enum StorageWriteKind { Metadata, Payload, Header }

    private int StorageRead(long offset, Span<byte> bytes)
    {
        if (_profile == null) return _storage.Read(offset, bytes);
        long start = PersistentVolumeProfile.Timestamp();
        _profile.ReadCalls++;
        try
        {
            int read = _storage.Read(offset, bytes);
            if (read > 0) _profile.ReadBytes += read;
            return read;
        }
        finally { _profile.ReadNanoseconds += PersistentVolumeProfile.ElapsedNanoseconds(start); }
    }

    private void StorageWrite(long offset, ReadOnlySpan<byte> bytes, StorageWriteKind kind)
    {
        if (_profile == null)
        {
            _storage.Write(offset, bytes);
            return;
        }
        long start = PersistentVolumeProfile.Timestamp();
        _profile.WriteCalls++;
        try
        {
            _storage.Write(offset, bytes);
            switch (kind)
            {
                case StorageWriteKind.Metadata: _profile.MetadataWriteBytes += bytes.Length; break;
                case StorageWriteKind.Payload:
                    _profile.PayloadWriteBytes += bytes.Length;
                    _profile.PayloadWrites++;
                    break;
                case StorageWriteKind.Header: _profile.HeaderWriteBytes += bytes.Length; break;
            }
        }
        finally { _profile.WriteNanoseconds += PersistentVolumeProfile.ElapsedNanoseconds(start); }
    }

    private void StorageFlush()
    {
        if (_profile == null)
        {
            _storage.Flush();
            return;
        }
        long start = PersistentVolumeProfile.Timestamp();
        _profile.FlushCalls++;
        try { _storage.Flush(); }
        finally { _profile.FlushNanoseconds += PersistentVolumeProfile.ElapsedNanoseconds(start); }
    }

    private void Load()
    {
        _nextBlock = Math.Max(HeaderSlots, checked((_storage.Length + Block - 1) / Block));
        if (_storage.Length == 0)
        {
            var inode = AllocInode();
            inode.Type = InodeType.Directory;
            inode.Mode = 0x1ED;
            inode.SetInitialLinkCount(2);
            Root = new Dentry(FsName.Empty, inode, null, this);
            Root.Parent = Root;
            if (Commit() < 0)
                throw new IOException("Could not initialize the empty persistent volume.");
            return;
        }
        var a = ReadCheckpoint(0);
        var b = ReadCheckpoint(1);
        var checkpoint = a?.Generation > b?.Generation || b == null ? a : b;
        if (checkpoint == null)
            throw new IOException("Persistent volume has no valid checkpoint; refusing to initialize damaged data.");
        var value = checkpoint.Value;
        _generation = value.Generation;
        for (var block = value.MetadataBlock; block < value.MetadataBlock + BlocksFor(value.Metadata.Length); block++)
            _committedBlocks.Add(block);

        using var reader = new BinaryReader(new MemoryStream(value.Metadata, writable: false));
        var nextInode = reader.ReadUInt64();
        var rootIno = reader.ReadUInt64();
        var count = ReadCount(reader, 1_000_000);
        Dictionary<ulong, PersistentIndexedInode> inodes = [];
        _loading = true;
        try
        {
            for (var i = 0; i < count; i++)
            {
                var ino = reader.ReadUInt64();
                var inode = (PersistentIndexedInode)CreateIndexedInode(ino);
                TrackInode(inode);
                inodes.Add(ino, inode);
                inode.Deserialize(reader, _committedBlocks, _nextBlock);
            }
            _nextIno = Math.Max(nextInode, checked(inodes.Keys.Max() + 1));
            var root = inodes[rootIno];
            if (root.Type != InodeType.Directory) throw new IOException("Invalid volume root inode.");
            Root = new Dentry(FsName.Empty, root, null, this);
            Root.Parent = Root;

            var edgeCount = ReadCount(reader, 1_000_000);
            var dirs = new Dictionary<ulong, Dentry> { [root.Ino] = Root };
            for (var i = 0; i < edgeCount; i++)
            {
                var parent = dirs[reader.ReadUInt64()];
                var child = inodes[reader.ReadUInt64()];
                var name = FsName.FromBytes(ReadBytes(reader, 255));
                if (name.Length == 0 || name.IsDotOrDotDot || ((PersistentIndexedInode)parent.Inode!).Lookup(name.Bytes) != null)
                    throw new IOException("Invalid volume dentry.");
                var dentry = new Dentry(name, child, parent, this);
                ((PersistentIndexedInode)parent.Inode!).RegisterChild(parent, name, dentry);
                if (child.Type == InodeType.Directory) dirs.Add(child.Ino, dentry);
            }
            if (reader.BaseStream.Position != reader.BaseStream.Length)
                throw new IOException("Trailing persistent volume metadata.");
            long used = 0;
            foreach (var inode in inodes.Values)
            {
                if (inode.Type == InodeType.File && !inode.IsFinalized)
                    used = checked(used + checked((long)inode.Size));
            }
            Interlocked.Exchange(ref _usedBytes, used);
        }
        finally
        {
            _loading = false;
        }
        _dirty = false;
        // Before reclaiming blocks of any obsolete generation, durably retire its
        // header. A crash between publication and retirement leaves both recoverable.
        if (a != null && b != null)
            RetireHeader((int)((_generation + 1) % HeaderSlots));
        _allocatedBlocks.UnionWith(_committedBlocks);
        for (long i = HeaderSlots; i < _nextBlock; i++)
            if (!_allocatedBlocks.Contains(i)) _freeBlocks.Add(i);
    }

    private void RetireHeader(int slot)
    {
        Span<byte> empty = stackalloc byte[HeaderLength];
        empty.Clear();
        StorageWrite(slot * Block, empty, StorageWriteKind.Header);
        StorageFlush();
    }

    internal static byte[] ReadBytes(BinaryReader reader, int maximum)
    {
        var length = ReadCount(reader, maximum);
        var bytes = reader.ReadBytes(length);
        if (bytes.Length != length) throw new EndOfStreamException();
        return bytes;
    }

    internal static int ReadCount(BinaryReader reader, int maximum)
    {
        var count = reader.ReadInt32();
        if (count < 0 || count > maximum) throw new IOException("Invalid persistent volume metadata length.");
        return count;
    }

    internal static void WriteBytes(BinaryWriter writer, ReadOnlySpan<byte> value)
    {
        writer.Write(value.Length);
        writer.Write(value);
    }

    private static long BlocksFor(int length) => (length + (long)Block - 1) / Block;

    private long AllocateBlocks(long count)
    {
        // Reclaim holes only after publication of the next durable checkpoint.
        long start = -1, last = -2, run = 0;
        foreach (var block in _freeBlocks)
        {
            if (block != last + 1) { start = block; run = 0; }
            last = block;
            if (++run == count) break;
        }
        if (run != count)
        {
            start = _nextBlock;
            _nextBlock = checked(_nextBlock + count);
        }
        for (var i = start; i < start + count; i++)
        {
            _freeBlocks.Remove(i);
            _allocatedBlocks.Add(i);
        }
        return start;
    }

    internal int ReadPayload(long block, Span<byte> page)
    {
        try
        {
            return ReadExact(checked(block * Block), page) ? 0 : -(int)Errno.EIO;
        }
        catch (IOException ex) { return IoError(ex); }
    }

    internal int WritePayload(ReadOnlySpan<byte> page, out long block)
    {
        block = AllocateBlocks(1);
        try
        {
            StorageWrite(checked(block * Block), page, StorageWriteKind.Payload);
            return 0;
        }
        catch (IOException ex)
        {
            ReleasePayload(block);
            block = 0;
            return IoError(ex);
        }
    }

    internal void ReleasePayload(long block)
    {
        // Never overwrite data needed to recover the currently committed generation.
        if (!_committedBlocks.Contains(block) && _allocatedBlocks.Remove(block))
            _freeBlocks.Add(block);
    }

    internal void MarkDirty()
    {
        if (!_loading) _dirty = true;
    }

    /// <summary>Discard uncommitted changes before closing an aborted maintenance operation.</summary>
    public void AbandonPendingChanges()
    {
        if (!_poisoned) _dirty = false;
    }

    internal void AdjustUsedBytes(long delta)
    {
        if (delta != 0)
            Interlocked.Add(ref _usedBytes, delta);
    }

    internal void OnInodeTypeChanged(PersistentIndexedInode inode, InodeType previousType, InodeType newType)
    {
        if (_loading) return;
        _dirty = true;
        if (inode.IsFinalized) return;
        var size = checked((long)inode.Size);
        if (previousType == InodeType.File && newType != InodeType.File)
            AdjustUsedBytes(-size);
        else if (previousType != InodeType.File && newType == InodeType.File)
            AdjustUsedBytes(size);
    }

    internal void OnInodeSizeChanged(PersistentIndexedInode inode, ulong previousSize, ulong newSize)
    {
        if (_loading) return;
        _dirty = true;
        if (!inode.IsFinalized && inode.Type == InodeType.File)
            AdjustUsedBytes(checked((long)newSize - (long)previousSize));
    }

    internal void OnInodeFinalized(PersistentIndexedInode inode)
    {
        if (_loading) return;
        _dirty = true;
        if (inode.Type == InodeType.File)
            AdjustUsedBytes(-checked((long)inode.Size));
    }

    internal int CommitIfDirty() => _dirty || _poisoned ? Commit() : 0;

    internal static int IoError(IOException ex) =>
        ex is PersistentVolumeIOException storageError ? -storageError.Errno : -(int)Errno.EIO;

    /// <summary>Flush dirty pages and atomically publish one complete volume generation.</summary>
    public int Commit()
    {
        if (_closed || _poisoned) return -(int)Errno.EIO;
        if (_checkpointing) return 0;
        _checkpointing = true;
        long profileStart = _profile == null ? 0 : PersistentVolumeProfile.Timestamp();
        if (_profile != null) _profile.CommitAttempts++;
        long metadataBlock = -1, metadataBlocks = 0;
        // Once header publication is attempted we must not make more changes to an
        // uncertain generation on I/O failure; close/reopen to recover it.
        bool publishing = false;
        try
        {
            List<PersistentIndexedInode> nodes = [];
            List<(ulong Parent, ulong Child, FsName Name)> entries = [];
            HashSet<ulong> seen = [];
            var queue = new Queue<Dentry>();
            queue.Enqueue(Root);
            while (queue.TryDequeue(out var current))
            {
                var inode = (PersistentIndexedInode)current.Inode!;
                if (!seen.Add(inode.Ino)) continue;
                nodes.Add(inode);
                if (inode.Type != InodeType.Directory) continue;
                foreach (var entry in inode.GetEntries())
                {
                    if (entry.Name.IsDotOrDotDot) continue;
                    var child = inode.Lookup(entry.Name.Bytes)!;
                    entries.Add((inode.Ino, child.Inode!.Ino, entry.Name));
                    queue.Enqueue(child);
                }
            }
            foreach (var node in nodes)
            {
                var rc = node.WritePages(null, new WritePagesRequest(0, long.MaxValue, PageWritebackMode.WritebackOnly));
                if (rc < 0) return rc;
            }

            long serializeStart = _profile == null ? 0 : PersistentVolumeProfile.Timestamp();
            using var stream = new MemoryStream();
            var newCommit = new HashSet<long>();
            using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true))
            {
                writer.Write(_nextIno);
                writer.Write(Root.Inode!.Ino);
                writer.Write(nodes.Count);
                foreach (var node in nodes)
                {
                    writer.Write(node.Ino);
                    node.Serialize(writer, newCommit);
                }
                writer.Write(entries.Count);
                foreach (var (parent, child, name) in entries)
                {
                    writer.Write(parent);
                    writer.Write(child);
                    WriteBytes(writer, name.Bytes);
                }
            }
            if (_profile != null)
                _profile.MetadataSerializeNanoseconds += PersistentVolumeProfile.ElapsedNanoseconds(serializeStart);
            if (stream.Length > MaxMetadataLength) return -(int)Errno.ENOSPC;
            var metadata = stream.GetBuffer().AsSpan(0, (int)stream.Length);
            metadataBlocks = BlocksFor(metadata.Length);
            metadataBlock = AllocateBlocks(metadataBlocks);
            StorageWrite(checked(metadataBlock * Block), metadata, StorageWriteKind.Metadata);
            StorageFlush();

            Span<byte> header = stackalloc byte[HeaderLength];
            header.Clear();
            Magic.CopyTo(header);
            var generation = checked(_generation + 1);
            BinaryPrimitives.WriteInt64LittleEndian(header[8..], generation);
            BinaryPrimitives.WriteInt64LittleEndian(header[16..], metadataBlock);
            BinaryPrimitives.WriteInt32LittleEndian(header[24..], metadata.Length);
            SHA256.HashData(metadata).AsSpan().CopyTo(header[32..64]);
            SHA256.HashData(header[..96]).AsSpan().CopyTo(header[96..128]);
            publishing = true;
            StorageWrite(generation % HeaderSlots * Block, header, StorageWriteKind.Header);
            StorageFlush();

            // Keep the preceding committed checkpoint intact until the new one is
            // durable. Invalidate its header before returning any referenced blocks
            // to the allocator. If retirement fails, require reopen and recovery.
            if (_generation != 0)
                RetireHeader((int)(_generation % HeaderSlots));
            _generation = generation;
            for (var i = metadataBlock; i < metadataBlock + metadataBlocks; i++) newCommit.Add(i);

            // Open-unlinked inodes may still have live payload pages. They are not in
            // the persisted namespace, but stay reserved until their final release.
            var live = new HashSet<long>(newCommit);
            foreach (var inode in Inodes.OfType<PersistentIndexedInode>())
                live.UnionWith(inode.PayloadBlocks);
            foreach (var block in _allocatedBlocks.Where(b => !live.Contains(b)).ToArray())
            {
                _allocatedBlocks.Remove(block);
                _freeBlocks.Add(block);
            }
            _committedBlocks.Clear();
            _committedBlocks.UnionWith(newCommit);
            _dirty = false;
            if (_profile != null) _profile.CommitSuccesses++;
            return 0;
        }
        catch (IOException ex)
        {
            if (publishing) _poisoned = true;
            else if (metadataBlock >= 0)
                for (var i = metadataBlock; i < metadataBlock + metadataBlocks; i++) ReleasePayload(i);
            return IoError(ex);
        }
        finally
        {
            _checkpointing = false;
            if (_profile != null)
                _profile.CommitNanoseconds += PersistentVolumeProfile.ElapsedNanoseconds(profileStart);
        }
    }

    protected override void Shutdown()
    {
        try
        {
            if (!_closed && CommitIfDirty() < 0)
                throw new IOException("Failed to commit persistent volume on shutdown.");
        }
        finally
        {
            _closed = true;
            try
            {
                if (_profile != null)
                    Console.Error.WriteLine(_profile.Snapshot().ToReportLine());
            }
            finally
            {
                try { _storage.Dispose(); }
                finally { base.Shutdown(); }
            }
        }
    }
}

internal sealed class PersistentIndexedInode(ulong ino, PersistentIndexedSuperBlock sb) : IndexedMemoryInode(ino, sb)
{
    private const int Block = LinuxConstants.PageSize;
    private readonly Dictionary<uint, long> _pages = [];
    internal IEnumerable<long> PayloadBlocks => _pages.Values;

    protected override bool PinNamespaceDentries => true;
    protected override AddressSpacePolicy.AddressSpaceCacheClass CacheClass => AddressSpacePolicy.AddressSpaceCacheClass.File;
    internal override bool PreferHostMappedMappingPage(PageCacheAccessMode accessMode) => false;

    public override InodeType Type
    {
        get => base.Type;
        set
        {
            lock (Lock)
            {
                var previous = base.Type;
                if (previous == value) return;
                base.Type = value;
                sb.OnInodeTypeChanged(this, previous, value);
            }
        }
    }

    public override int Mode
    {
        get => base.Mode;
        set { if (base.Mode == value) return; base.Mode = value; sb.MarkDirty(); }
    }

    public override int Uid
    {
        get => base.Uid;
        set { if (base.Uid == value) return; base.Uid = value; sb.MarkDirty(); }
    }

    public override int Gid
    {
        get => base.Gid;
        set { if (base.Gid == value) return; base.Gid = value; sb.MarkDirty(); }
    }

    public override ulong Size
    {
        get => base.Size;
        set
        {
            lock (Lock)
            {
                var previous = base.Size;
                if (previous == value) return;
                base.Size = value;
                sb.OnInodeSizeChanged(this, previous, value);
            }
        }
    }

    public override DateTime MTime
    {
        get => base.MTime;
        set { if (base.MTime == value) return; base.MTime = value; sb.MarkDirty(); }
    }

    public override DateTime ATime
    {
        get => base.ATime;
        set { if (base.ATime == value) return; base.ATime = value; sb.MarkDirty(); }
    }

    public override DateTime CTime
    {
        get => base.CTime;
        set { if (base.CTime == value) return; base.CTime = value; sb.MarkDirty(); }
    }

    public override uint Rdev
    {
        get => base.Rdev;
        set { if (base.Rdev == value) return; base.Rdev = value; sb.MarkDirty(); }
    }

    protected override void OnMappingPagesMarkedDirty(uint startPageIndex, uint endPageIndexInclusive)
    {
        sb.MarkDirty();
        base.OnMappingPagesMarkedDirty(startPageIndex, endPageIndexInclusive);
    }

    private int MarkIfSucceeded(int rc)
    {
        if (rc >= 0) sb.MarkDirty();
        return rc;
    }

    public override int Create(Dentry dentry, int mode, int uid, int gid) =>
        MarkIfSucceeded(base.Create(dentry, mode, uid, gid));

    public override int Mkdir(Dentry dentry, int mode, int uid, int gid) =>
        MarkIfSucceeded(base.Mkdir(dentry, mode, uid, gid));

    public override int Unlink(ReadOnlySpan<byte> name) =>
        MarkIfSucceeded(base.Unlink(name));

    public override int Rmdir(ReadOnlySpan<byte> name) =>
        MarkIfSucceeded(base.Rmdir(name));

    public override int Rename(ReadOnlySpan<byte> oldName, Inode newParent, ReadOnlySpan<byte> newName) =>
        MarkIfSucceeded(base.Rename(oldName, newParent, newName));

    public override int Link(Dentry dentry, Inode oldInode) =>
        MarkIfSucceeded(base.Link(dentry, oldInode));

    public override int Symlink(Dentry dentry, byte[] target, int uid, int gid) =>
        MarkIfSucceeded(base.Symlink(dentry, target, uid, gid));

    public override int Mknod(Dentry dentry, int mode, int uid, int gid, InodeType type, uint rdev) =>
        MarkIfSucceeded(base.Mknod(dentry, mode, uid, gid, type, rdev));

    public override int SetXAttr(ReadOnlySpan<byte> name, ReadOnlySpan<byte> value, int flags) =>
        MarkIfSucceeded(base.SetXAttr(name, value, flags));

    public override int RemoveXAttr(ReadOnlySpan<byte> name) =>
        MarkIfSucceeded(base.RemoveXAttr(name));

    public override int ReadToHost(FiberTask? task, LinuxFile linuxFile, Span<byte> buffer, long offset) =>
        Type == InodeType.File ? ReadWithPageCache(linuxFile, buffer, offset) : base.ReadToHost(task, linuxFile, buffer, offset);

    public override ReadableSegmentEnumerator GetReadableSegments(LinuxFile? file, long offset, int length)
    {
        if (Type == InodeType.File) EnsureMapping();
        return base.GetReadableSegments(file, offset, length);
    }

    // MappingBackedInode's host-vector fast path batches writes without calling
    // WriteFromHost. Use the shared bounded guest-buffer path on every host so
    // the same growth check applies to write(2), pwrite(2), and writev(2).
    public override ValueTask<int> WriteV(Engine engine, LinuxFile file, FiberTask? task,
        ArraySegment<Iovec> iovs, long offset, int flags) =>
        WriteVViaHostBuffer(engine, file, task, iovs, offset, flags);

    protected override int PrepareHostMappedWrite(LinuxFile? file, long length, long offset)
    {
        if (length < 0 || offset < 0 || offset > long.MaxValue - length)
            return -(int)Errno.EINVAL;
        return length == 0 ? 0 : sb.CanResize(this, Math.Max((long)Size, offset + length));
    }

    public override int WriteFromHost(FiberTask? task, LinuxFile file, ReadOnlySpan<byte> buffer, long offset)
    {
        if (Type != InodeType.File) return -(int)Errno.EINVAL;
        var length = sb.LimitWrite(this, offset, buffer.Length);
        return length <= 0 ? length : WriteWithPageCache(file, buffer[..length], offset);
    }

    protected internal override int BackendRead(LinuxFile? file, Span<byte> buffer, long offset)
    {
        if (offset < 0) return -(int)Errno.EINVAL;
        if (offset >= (long)Size) return 0;
        var count = (int)Math.Min(buffer.Length, (long)Size - offset);
        Span<byte> page = stackalloc byte[Block];
        int read = 0;
        while (read < count)
        {
            var absolute = offset + read;
            var index = (uint)(absolute / Block);
            var start = (int)(absolute % Block);
            var n = Math.Min(Block - start, count - read);
            var rc = ReadPayloadPage(index, page);
            if (rc < 0) return read > 0 ? read : rc;
            page.Slice(start, n).CopyTo(buffer[read..]);
            read += n;
        }
        return read;
    }

    private int ReadPayloadPage(uint index, Span<byte> page)
    {
        if (_pages.TryGetValue(index, out var block))
            return sb.ReadPayload(block, page);
        page.Clear();
        return 0;
    }

    private int WritePayloadPage(uint index, ReadOnlySpan<byte> page)
    {
        var rc = sb.WritePayload(page, out var block);
        if (rc < 0) return rc;
        if (_pages.TryGetValue(index, out var old)) sb.ReleasePayload(old);
        _pages[index] = block;
        sb.MarkDirty();
        return 0;
    }

    protected internal override int BackendWrite(LinuxFile? file, ReadOnlySpan<byte> buffer, long offset)
    {
        if (offset < 0 || offset > long.MaxValue - buffer.Length) return -(int)Errno.EINVAL;
        var allowed = sb.LimitWrite(this, offset, buffer.Length);
        if (allowed < 0) return allowed;
        Span<byte> page = stackalloc byte[Block];
        int written = 0;
        while (written < allowed)
        {
            var absolute = offset + written;
            var index = (uint)(absolute / Block);
            var start = (int)(absolute % Block);
            var count = Math.Min(Block - start, allowed - written);
            if (count != Block)
            {
                var rc = ReadPayloadPage(index, page);
                if (rc < 0) return written > 0 ? written : rc;
            }
            buffer.Slice(written, count).CopyTo(page[start..]);
            var write = WritePayloadPage(index, page);
            if (write < 0) return written > 0 ? written : write;
            written += count;
            Size = Math.Max(Size, (ulong)(offset + written));
        }
        return written;
    }

    protected override int AopsReadPage(LinuxFile? file, PageIoRequest request, Span<byte> buffer)
    {
        if (request.Length < 0 || request.Length > buffer.Length) return -(int)Errno.EINVAL;
        buffer.Clear();
        var rc = BackendRead(file, buffer[..request.Length], request.FileOffset);
        return rc < 0 ? rc : 0;
    }

    protected override int AopsWritePage(LinuxFile? file, PageIoRequest request, ReadOnlySpan<byte> buffer, bool sync)
    {
        if (!sync || request.Length == 0) return 0;
        if (request.Length < 0 || request.Length > Block || request.PageIndex < 0 || request.PageIndex > uint.MaxValue ||
            request.Length > buffer.Length) return -(int)Errno.EINVAL;
        Span<byte> page = stackalloc byte[Block];
        page.Clear();
        buffer[..request.Length].CopyTo(page);
        var rc = WritePayloadPage((uint)request.PageIndex, page);
        if (rc == 0) DirtyPageIndexes.Remove(request.PageIndex);
        return rc;
    }

    protected override int AopsSetPageDirty(long pageIndex)
    {
        sb.MarkDirty();
        return base.AopsSetPageDirty(pageIndex);
    }

    protected override int AopsWritePages(LinuxFile? file, WritePagesRequest request) => 0;
    protected internal override int FlushWritebackToDurable(LinuxFile? file) => sb.CommitIfDirty();

    protected override int TruncateCore(long length)
    {
        if (Type != InodeType.File) return base.TruncateCore(length);
        var rc = sb.CanResize(this, length);
        if (rc < 0) return rc;
        if (length < (long)Size)
        {
            var index = length / Block;
            var tail = (int)(length % Block);
            if (tail != 0 && _pages.ContainsKey((uint)index))
            {
                Span<byte> page = stackalloc byte[Block];
                rc = ReadPayloadPage((uint)index, page);
                if (rc < 0) return rc;
                page[tail..].Clear();
                rc = WritePayloadPage((uint)index, page);
                if (rc < 0) return rc;
            }
            var firstRemoved = index + (tail != 0 ? 1 : 0);
            foreach (var removed in _pages.Keys.Where(p => p >= firstRemoved).ToArray())
            {
                sb.ReleasePayload(_pages[removed]);
                _pages.Remove(removed);
                sb.MarkDirty();
            }
        }
        return base.TruncateCore(length);
    }

    protected override int PunchHoleBackingCore(long offset, long length)
    {
        if (length <= 0) return 0;
        var end = offset + length;
        Span<byte> page = stackalloc byte[Block];
        foreach (var index in _pages.Keys.Where(i => (long)i * Block < end && ((long)i + 1) * Block > offset).ToArray())
        {
            var pageStart = (long)index * Block;
            var start = (int)Math.Max(0, offset - pageStart);
            var stop = (int)Math.Min(Block, end - pageStart);
            if (start == 0 && stop == Block)
            {
                sb.ReleasePayload(_pages[index]);
                _pages.Remove(index);
                sb.MarkDirty();
            }
            else
            {
                var rc = ReadPayloadPage(index, page);
                if (rc < 0) return rc;
                page[start..stop].Clear();
                rc = WritePayloadPage(index, page);
                if (rc < 0) return rc;
            }
        }
        return 0;
    }

    protected override void OnFinalizeDelete()
    {
        foreach (var block in _pages.Values) sb.ReleasePayload(block);
        _pages.Clear();
        sb.OnInodeFinalized(this);
        base.OnFinalizeDelete();
    }

    internal void Serialize(BinaryWriter writer, HashSet<long> committed)
    {
        writer.Write((int)Type);
        writer.Write(Mode);
        writer.Write(Uid);
        writer.Write(Gid);
        writer.Write(Size);
        writer.Write(MTime.ToBinary());
        writer.Write(ATime.ToBinary());
        writer.Write(CTime.ToBinary());
        writer.Write(LinkCount);
        writer.Write(Rdev);
        PersistentIndexedSuperBlock.WriteBytes(writer, SymlinkData ?? []);
        writer.Write(XAttrs.Count);
        foreach (var (name, value) in XAttrs)
        {
            PersistentIndexedSuperBlock.WriteBytes(writer, name.Bytes);
            PersistentIndexedSuperBlock.WriteBytes(writer, value);
        }
        writer.Write(_pages.Count);
        foreach (var (index, block) in _pages)
        {
            writer.Write(index);
            writer.Write(block);
            committed.Add(block);
        }
    }

    internal void Deserialize(BinaryReader reader, HashSet<long> committed, long nextBlock)
    {
        Type = (InodeType)reader.ReadInt32();
        Mode = reader.ReadInt32();
        Uid = reader.ReadInt32();
        Gid = reader.ReadInt32();
        Size = reader.ReadUInt64();
        MTime = DateTime.FromBinary(reader.ReadInt64());
        ATime = DateTime.FromBinary(reader.ReadInt64());
        CTime = DateTime.FromBinary(reader.ReadInt64());
        var nlink = reader.ReadInt32();
        if (nlink <= 0) throw new IOException("Invalid link count.");
        SetInitialLinkCount(nlink);
        Rdev = reader.ReadUInt32();
        SymlinkData = PersistentIndexedSuperBlock.ReadBytes(reader, 4096);
        var attrCount = PersistentIndexedSuperBlock.ReadCount(reader, 1_000_000);
        for (var i = 0; i < attrCount; i++)
            XAttrs.Set(FsName.FromBytes(PersistentIndexedSuperBlock.ReadBytes(reader, 255)),
                PersistentIndexedSuperBlock.ReadBytes(reader, 65536));
        var pageCount = PersistentIndexedSuperBlock.ReadCount(reader, 8_000_000);
        for (var i = 0; i < pageCount; i++)
        {
            var index = reader.ReadUInt32();
            var block = reader.ReadInt64();
            if (block < 2 || block >= nextBlock || !committed.Add(block))
                throw new IOException("Invalid or duplicate persistent payload block.");
            _pages.Add(index, block);
        }
    }
}
