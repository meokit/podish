using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.SilkFS;
using Fiberish.VFS;
using Xunit;

namespace Fiberish.Tests.VFS;

public sealed class SilkPayloadPolicyTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"silk-policy-{Guid.NewGuid():N}");

    private SilkSuperBlock Open(MemoryRuntimeContext memory, ISilkPayloadStore store, int threshold = 4)
    {
        var options = new SilkFsOptions
        {
            RootPath = _root, InlineThresholdBytes = threshold, QuotaBytes = 8,
            PageCacheMode = SilkFsPageCacheMode.Software, PayloadStore = store
        };
        return (SilkSuperBlock)new SilkFileSystem(new DeviceNumberManager(), memory)
            .ReadSuper(new FileSystemType { Name = "silkfs" }, 0, _root, options);
    }

    private static SilkInode Create(SilkSuperBlock sb)
    {
        var entry = new Dentry(FsName.FromString("file"), null, sb.Root, sb);
        Assert.Equal(0, sb.Root.Inode!.Create(entry, 0x1A4, 0, 0));
        return Assert.IsType<SilkInode>(entry.Inode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedPromotionPreservesInlineDataAndQuotaAcrossRemount(bool truncate)
    {
        using var memory = new MemoryRuntimeContext();
        var store = new FaultStore(Path.Combine(_root, "payload")) { FailFlush = truncate, FailPatch = !truncate };
        long ino;
        using (var sb = Open(memory, store))
        {
            var inode = Create(sb);
            ino = (long)inode.Ino;
            Assert.Equal(4, inode.WriteFromHost(null, null!, "abcd"u8, 0));
            Assert.Equal(-(int)Errno.ENOSPC, inode.Truncate(9));
            Assert.False(store.Exists(ino));
            var rc = truncate ? inode.Truncate(8) : inode.WriteFromHost(null, null!, "efgh"u8, 4);
            Assert.Equal(-(int)Errno.EIO, rc);
            Assert.True(store.Exists(ino));
            Assert.Equal(4UL, inode.Size);
            Assert.Equal(4, sb.UsedBytes);
            using var session = sb.Repository.OpenMetadataSession();
            Assert.Equal("abcd"u8.ToArray(), session.GetInlineData(ino));
        }

        store.FailPatch = store.FailFlush = false;
        using (var sb = Open(memory, store))
        {
            var inode = Assert.IsType<SilkInode>(sb.Root.Inode!.Lookup("file")!.Inode);
            Assert.False(store.Exists(ino));
            Assert.Equal(4, sb.UsedBytes);
            Assert.Equal(4, inode.WriteFromHost(null, null!, "efghij"u8, 4));
            Assert.Equal(8UL, inode.Size);
            Assert.Equal(8, sb.UsedBytes);
            Assert.Equal(-(int)Errno.ENOSPC, inode.WriteFromHost(null, null!, "i"u8, 8));
            using var session = sb.Repository.OpenMetadataSession();
            Assert.Null(session.GetInlineData(ino));
        }

        using (var sb = Open(memory, store))
        {
            var inode = Assert.IsType<SilkInode>(sb.Root.Inode!.Lookup("file")!.Inode);
            Assert.Equal(8, sb.UsedBytes);
            var data = new byte[8];
            Assert.Equal(data.Length, inode.BackendRead(null, data, 0));
            Assert.Equal("abcdefgh"u8.ToArray(), data);
        }
    }

    [Fact]
    public void NewExternalFileTruncatesOrphanBeforeSparseWrite()
    {
        using var memory = new MemoryRuntimeContext();
        var store = new FaultStore(Path.Combine(_root, "payload")) { SeedOrphan = true };
        using var sb = Open(memory, store, 0);
        var inode = Create(sb);
        Assert.False(store.SeedOrphan);
        Assert.Equal(1, inode.WriteFromHost(null, null!, "X"u8, 3));
        var data = new byte[4];
        Assert.Equal(4, inode.BackendRead(null, data, 0));
        Assert.Equal(new byte[] { 0, 0, 0, (byte)'X' }, data);
    }

    private sealed class FaultStore(string directory) : ISilkPayloadStore
    {
        private readonly NativeSilkPayloadStore _native = new(directory);
        public bool FailPatch, FailFlush, SeedOrphan;
        public bool Exists(long ino) => _native.Exists(ino);
        public void Delete(long ino) => _native.Delete(ino);
        public ISilkOpenHandle Open(long ino, FileMode mode, FileAccess access)
        {
            if (SeedOrphan)
            {
                SeedOrphan = false;
                using var orphan = _native.Open(ino, FileMode.Create, FileAccess.ReadWrite);
                orphan.Write("stale"u8, 0);
            }
            return new Handle(_native.Open(ino, mode, access), this);
        }

        private sealed class Handle(ISilkOpenHandle inner, FaultStore faults) : ISilkOpenHandle
        {
            public long Length => inner.Length;
            public bool CanRead => inner.CanRead;
            public bool CanWrite => inner.CanWrite;
            public int Read(Span<byte> buffer, long offset) => inner.Read(buffer, offset);
            public void Write(ReadOnlySpan<byte> buffer, long offset)
            {
                if (faults.FailPatch && offset == 4) throw new IOException("Injected patch failure");
                inner.Write(buffer, offset);
            }
            public void SetLength(long length) => inner.SetLength(length);
            public void Flush()
            {
                if (faults.FailFlush) throw new IOException("Injected flush failure");
                inner.Flush();
            }
            public void Dispose() => inner.Dispose();
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
