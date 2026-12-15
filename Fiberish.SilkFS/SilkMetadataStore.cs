using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Request = Fiberish.SilkFS.NativeSilkSession.Request;

namespace Fiberish.SilkFS;

public enum SilkInodeKind
{
    File = 1,
    Directory = 2,
    Symlink = 3,
    CharDevice = 4,
    BlockDevice = 5,
    Fifo = 6,
    Socket = 7
}

public readonly record struct SilkInodeRecord(
    long Ino,
    SilkInodeKind Kind,
    int Mode,
    int Uid,
    int Gid,
    long Nlink,
    long Rdev,
    long Size,
    long ATimeNs,
    long MTimeNs,
    long CTimeNs);

public readonly record struct SilkDentryRecord(
    long ParentIno,
    byte[] Name,
    long Ino);

public readonly record struct SilkXAttrRecord(
    byte[] Key,
    byte[] Value);

public sealed class SilkMetadataStore
{
    public const long RootInode = 1;
    public const int CurrentSchemaVersion = 4;
    public static ReadOnlySpan<byte> OpaqueMarkerNameBytes => ".wh..wh..opq"u8;

    private readonly string _path;
    private readonly string? _vfs;

    public SilkMetadataStore(string dbPath, string? vfs = null) => (_path, _vfs) = (dbPath, vfs);

    public SilkMetadataSession OpenSession() => new(this, new NativeSilkSession(_path, _vfs, false));

    public void Initialize()
    {
        using var session = new NativeSilkSession(_path, _vfs, true);
    }

    // Capture spans at the point of each edit. A callback exception discards
    // the entire batch before the connection is touched.
    public sealed class SilkMetadataTransaction : IDisposable
    {
        private enum Edit : byte
        {
            UpsertInode = 1, SetInline, UpsertDentry, SetLinkCount, RemoveDentry, DeleteInode,
            MarkWhiteout, ClearWhiteout, MarkOpaque, ClearOpaque, InlinePayload, ExternalPayload,
            SetXAttr, RemoveXAttr
        }

        private readonly ArrayBufferWriter<byte> _buffer = new(128);
        private bool _disposed;
        internal SilkMetadataTransaction() { }

        internal void Commit(NativeSilkSession session)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_buffer.WrittenCount == 0) return;
            using var result = session.Call(Request.Apply, data: _buffer.WrittenSpan);
        }

        internal NativeSilkSession.Ticket? TrySubmit(NativeSilkSession session, Action wake)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_buffer.WrittenCount == 0) throw new InvalidOperationException("Empty metadata transaction.");
            return session.TrySubmit(_buffer.WrittenSpan, wake);
        }

        private void Begin(Edit edit, long ino)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var dest = _buffer.GetSpan(9);
            dest[0] = (byte)edit;
            BinaryPrimitives.WriteInt64LittleEndian(dest[1..], ino);
            _buffer.Advance(9);
        }

        private void Number(long value)
        {
            BinaryPrimitives.WriteInt64LittleEndian(_buffer.GetSpan(8), value);
            _buffer.Advance(8);
        }

        private void Bytes(ReadOnlySpan<byte> data)
        {
            BinaryPrimitives.WriteInt32LittleEndian(_buffer.GetSpan(4), data.Length);
            _buffer.Advance(4);
            _buffer.Write(data);
        }

        public void UpsertInode(long ino, SilkInodeKind kind, int mode, int uid, int gid, int nlink = 1, uint rdev = 0,
            long size = 0, long? atimeNs = null, long? mtimeNs = null, long? ctimeNs = null)
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000;
            Begin(Edit.UpsertInode, ino);
            Number((long)kind);
            Number(mode);
            Number(uid);
            Number(gid);
            Number(nlink);
            Number(rdev);
            Number(size);
            Number(atimeNs ?? now);
            Number(mtimeNs ?? now);
            Number(ctimeNs ?? now);
        }

        public void SetInlineData(long ino, ReadOnlySpan<byte> data)
        {
            Begin(Edit.SetInline, ino);
            Bytes(data);
        }

        public void UpsertDentry(long parentIno, ReadOnlySpan<byte> name, long ino)
        {
            Begin(Edit.UpsertDentry, parentIno);
            Bytes(name);
            Number(ino);
        }

        public void SetLinkCount(long ino, long links)
        {
            Begin(Edit.SetLinkCount, ino);
            Number(links);
        }

        public void RemoveDentry(long parentIno, ReadOnlySpan<byte> name)
        {
            Begin(Edit.RemoveDentry, parentIno);
            Bytes(name);
        }

        public void DeleteInode(long ino) => Begin(Edit.DeleteInode, ino);

        public void MarkWhiteout(long parentIno, ReadOnlySpan<byte> name)
        {
            Begin(Edit.MarkWhiteout, parentIno);
            Bytes(name);
        }

        public void ClearWhiteout(long parentIno, ReadOnlySpan<byte> name)
        {
            Begin(Edit.ClearWhiteout, parentIno);
            Bytes(name);
        }

        public void MarkOpaque(long parentIno) => Begin(Edit.MarkOpaque, parentIno);
        internal void ClearOpaque(long parentIno) => Begin(Edit.ClearOpaque, parentIno);

        internal void UpdatePayload(long ino, byte[]? data, long size)
        {
            Begin(data == null ? Edit.ExternalPayload : Edit.InlinePayload, ino);
            if (data == null) Number(size);
            else Bytes(data);
        }

        internal void SetXAttr(long ino, ReadOnlySpan<byte> key, ReadOnlySpan<byte> value)
        {
            Begin(Edit.SetXAttr, ino);
            Bytes(key);
            Bytes(value);
        }

        internal void RemoveXAttr(long ino, ReadOnlySpan<byte> key)
        {
            Begin(Edit.RemoveXAttr, ino);
            Bytes(key);
        }

        public void Dispose() => _disposed = true;
    }
}

public sealed class SilkMetadataSession : IDisposable
{
    private readonly NativeSilkSession _session;
    internal SafeHandle Handle => _session;
    public SilkMetadataStore Store { get; }

    internal SilkMetadataSession(SilkMetadataStore store, NativeSilkSession session) =>
        (Store, _session) = (store, session);

    public void Dispose() => _session.Dispose();

    internal NativeSilkSession.Ticket? TrySubmit(SilkMetadataStore.SilkMetadataTransaction batch, Action wake) =>
        batch.TrySubmit(_session, wake);

    public void ExecuteTransaction(Action<SilkMetadataStore.SilkMetadataTransaction> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        ObjectDisposedException.ThrowIf(_session.IsClosed, this);
        using var batch = new SilkMetadataStore.SilkMetadataTransaction();
        action(batch);
        batch.Commit(_session);
    }

    public long CreateInode(SilkInodeKind kind, int mode, int uid = 0, int gid = 0, uint rdev = 0)
    {
        Span<byte> args = stackalloc byte[32];
        BinaryPrimitives.WriteInt64LittleEndian(args, mode);
        BinaryPrimitives.WriteInt64LittleEndian(args[8..], uid);
        BinaryPrimitives.WriteInt64LittleEndian(args[16..], gid);
        BinaryPrimitives.WriteInt64LittleEndian(args[24..], rdev);
        return Scalar(Request.CreateInode, (long)kind, args)!.Value;
    }

    private long? Scalar(Request request, long ino = 0, ReadOnlySpan<byte> key = default)
    {
        using var result = _session.Call(request, ino, key);
        return result.Found ? result.Number : null;
    }

    private byte[]? Blob(Request request, long ino, ReadOnlySpan<byte> key = default)
    {
        using var result = _session.Call(request, ino, key);
        return result.Found ? result.Bytes.ToArray() : null;
    }

    private ref struct Rows(ReadOnlySpan<byte> data)
    {
        private ReadOnlySpan<byte> _data = data;
        public bool HasNext => !_data.IsEmpty;
        public long Number()
        {
            var n = BinaryPrimitives.ReadInt64LittleEndian(_data);
            _data = _data[8..];
            return n;
        }

        public byte[] Bytes()
        {
            var len = BinaryPrimitives.ReadInt32LittleEndian(_data);
            var bytes = _data.Slice(4, len).ToArray();
            _data = _data[(4 + len)..];
            return bytes;
        }

        public SilkInodeRecord Inode() => new(Number(), (SilkInodeKind)Number(), (int)Number(),
            (int)Number(), (int)Number(), Number(), Number(), Number(), Number(), Number(), Number());
    }

    public bool InodeExists(long ino) => Scalar(Request.InodeExists, ino) == 1;
    public long InodeHighWater => Scalar(Request.HighWater)!.Value;
    public SilkInodeRecord? GetInode(long ino)
    {
        using var result = _session.Call(Request.GetInode, ino);
        return result.Found ? new Rows(result.Bytes).Inode() : null;
    }

    public List<SilkInodeRecord> ListInodes()
    {
        using var result = _session.Call(Request.ListInodes);
        var rows = new Rows(result.Bytes);
        var list = new List<SilkInodeRecord>(result.Bytes.Length / 88);
        while (rows.HasNext) list.Add(rows.Inode());
        return list;
    }

    public List<long> ListOrphanInodes()
    {
        using var result = _session.Call(Request.ListOrphans);
        var rows = new Rows(result.Bytes);
        var list = new List<long>();
        while (rows.HasNext) list.Add(rows.Number());
        return list;
    }

    public void UpsertInode(long ino, SilkInodeKind kind, int mode, int uid, int gid, int nlink = 1, uint rdev = 0,
        long size = 0, long? atimeNs = null, long? mtimeNs = null, long? ctimeNs = null)
    {
        using var batch = new SilkMetadataStore.SilkMetadataTransaction();
        batch.UpsertInode(ino, kind, mode, uid, gid, nlink, rdev, size, atimeNs, mtimeNs, ctimeNs);
        batch.Commit(_session);
    }

    public void UpsertDentry(long parentIno, ReadOnlySpan<byte> name, long ino)
    {
        using var batch = new SilkMetadataStore.SilkMetadataTransaction();
        batch.UpsertDentry(parentIno, name, ino);
        batch.Commit(_session);
    }

    public long? LookupDentry(long parentIno, ReadOnlySpan<byte> name) => Scalar(Request.Lookup, parentIno, name);
    public List<SilkDentryRecord> ListDentries() => Dentries(Request.ListDentries, 0);
    public List<SilkDentryRecord> ListDentriesByParent(long parentIno) => Dentries(Request.Children, parentIno);
    private List<SilkDentryRecord> Dentries(Request request, long parent)
    {
        using var result = _session.Call(request, parent);
        var rows = new Rows(result.Bytes);
        var list = new List<SilkDentryRecord>();
        while (rows.HasNext) list.Add(new(rows.Number(), rows.Bytes(), rows.Number()));
        return list;
    }

    public bool HasDentries(long parentIno) => Scalar(Request.HasDentries, parentIno) == 1;

    public void RemoveDentry(long parentIno, ReadOnlySpan<byte> name)
    {
        using var batch = new SilkMetadataStore.SilkMetadataTransaction();
        batch.RemoveDentry(parentIno, name);
        batch.Commit(_session);
    }

    public void DeleteInode(long ino) => ExecuteTransaction(tx => tx.DeleteInode(ino));
    public byte[]? GetInlineData(long ino) => Blob(Request.GetInline, ino);

    public void UpdateInlinePayload(long ino, byte[]? data, long size)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(size);
        if (data != null && data.LongLength != size)
            throw new ArgumentException("Inline payload length must match inode size.", nameof(data));
        using var batch = new SilkMetadataStore.SilkMetadataTransaction();
        batch.UpdatePayload(ino, data, size);
        batch.Commit(_session);
    }

    public void SetXAttr(long ino, ReadOnlySpan<byte> key, ReadOnlySpan<byte> value)
    {
        using var batch = new SilkMetadataStore.SilkMetadataTransaction();
        batch.SetXAttr(ino, key, value);
        batch.Commit(_session);
    }

    public byte[]? GetXAttr(long ino, ReadOnlySpan<byte> key) => Blob(Request.GetXAttr, ino, key);
    public List<SilkXAttrRecord> ListXAttrs(long ino)
    {
        using var result = _session.Call(Request.ListXAttrs, ino);
        var rows = new Rows(result.Bytes);
        var list = new List<SilkXAttrRecord>();
        while (rows.HasNext) list.Add(new(rows.Bytes(), rows.Bytes()));
        return list;
    }

    public void RemoveXAttr(long ino, ReadOnlySpan<byte> key)
    {
        using var batch = new SilkMetadataStore.SilkMetadataTransaction();
        batch.RemoveXAttr(ino, key);
        batch.Commit(_session);
    }

    public void MarkWhiteout(long parentIno, ReadOnlySpan<byte> name)
    {
        using var batch = new SilkMetadataStore.SilkMetadataTransaction();
        batch.MarkWhiteout(parentIno, name);
        batch.Commit(_session);
    }

    public bool HasWhiteout(long parentIno, ReadOnlySpan<byte> name) => Scalar(Request.HasWhiteout, parentIno, name) == 1;
    public void ClearWhiteout(long parentIno, ReadOnlySpan<byte> name)
    {
        using var batch = new SilkMetadataStore.SilkMetadataTransaction();
        batch.ClearWhiteout(parentIno, name);
        batch.Commit(_session);
    }

    public void MarkOpaque(long parentIno) => ExecuteTransaction(tx => tx.MarkOpaque(parentIno));
    public bool IsOpaque(long parentIno) => Scalar(Request.IsOpaque, parentIno) == 1;
    public void ClearOpaque(long parentIno) => ExecuteTransaction(tx => tx.ClearOpaque(parentIno));
}
