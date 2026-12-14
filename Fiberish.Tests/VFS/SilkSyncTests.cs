using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.SilkFS;
using Fiberish.Native;
using Fiberish.VFS;
using Xunit;

namespace Fiberish.Tests.VFS;

public sealed class SilkSyncTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"silk-sync-{Guid.NewGuid():N}");

    private SilkSuperBlock Open(MemoryRuntimeContext memory, FaultStore store)
    {
        var options = new SilkFsOptions
        {
            RootPath = _path, InlineThresholdBytes = 0,
            PageCacheMode = SilkFsPageCacheMode.Software, PayloadStore = store
        };
        return (SilkSuperBlock)new SilkFileSystem(new DeviceNumberManager(), memory)
            .ReadSuper(new FileSystemType { Name = "silkfs" }, 0, _path, options);
    }

    private static LinuxFile Create(SilkSuperBlock sb, out SilkInode inode)
    {
        var entry = new Dentry(FsName.FromString("file"), null, sb.Root, sb);
        Assert.Equal(0, sb.Root.Inode!.Create(entry, 0x1A4, 0, 0));
        inode = Assert.IsType<SilkInode>(entry.Inode);
        return new LinuxFile(entry, FileFlags.O_RDWR, null);
    }

    [Fact]
    public void WritebackOnlyAndFailedPayloadFlushDoNotPublishSize()
    {
        using var memory = new MemoryRuntimeContext();
        var store = new FaultStore(Path.Combine(_path, "live"));
        using var sb = Open(memory, store);
        using var file = Create(sb, out var inode);
        using var metadata = sb.Repository.OpenMetadataSession();
        long Size() => metadata.GetInode((long)inode.Ino)!.Value.Size;

        Assert.Equal(4, inode.WriteFromHost(null, file, "DATA"u8, 0));
        var writeback = new WritePagesRequest(0, long.MaxValue, PageWritebackMode.WritebackOnly);
        store.FailNextWrite = true;
        Assert.Equal(-(int)Errno.EIO, inode.WritePages(file, writeback));
        Assert.Equal(0, Size());
        Assert.Equal(0, inode.WritePages(file, writeback));
        Assert.Equal(0, Size());
        Assert.Equal(new[] { "write", "write" }, store.Events);

        store.FailNextFlush = true;
        Assert.Equal(-(int)Errno.EIO, inode.FlushWritebackToDurable(file));
        Assert.Equal(0, Size());
        Assert.Equal(0, inode.FlushWritebackToDurable(file));
        Assert.Equal(4, Size());
        Assert.Equal(new[] { "write", "write", "flush", "flush" }, store.Events);
        Assert.Equal("DATA"u8.ToArray(), sb.Repository.ReadLiveInodeData((long)inode.Ino));
    }

    [Fact]
    public void PartialDurableWriteWaitsForOtherDirtyPagesBeforePublishingSize()
    {
        using var memory = new MemoryRuntimeContext();
        var store = new FaultStore(Path.Combine(_path, "live"));
        using var sb = Open(memory, store);
        using var file = Create(sb, out var inode);
        using var metadata = sb.Repository.OpenMetadataSession();
        Assert.Equal(1, inode.WriteFromHost(null, file, "a"u8, 0));
        Assert.Equal(1, inode.WriteFromHost(null, file, "b"u8, LinuxConstants.PageSize));
        Assert.Equal(0, inode.WritePages(file, new WritePagesRequest(0, 0)));
        Assert.Equal(0, metadata.GetInode((long)inode.Ino)!.Value.Size);
        Assert.Equal(0, inode.WritePages(file, new WritePagesRequest(1, 1)));
        Assert.Equal(LinuxConstants.PageSize + 1, metadata.GetInode((long)inode.Ino)!.Value.Size);
        Assert.Equal(new[] { "write", "flush", "write", "flush" }, store.Events);
    }

    [Fact]
    public void CloseRetriesDirtyPagesAndVolumeRetriesPayloadBeforeMetadata()
    {
        using var memory = new MemoryRuntimeContext();
        var store = new FaultStore(Path.Combine(_path, "live"));
        using (var sb = Open(memory, store))
        {
            using var metadata = sb.Repository.OpenMetadataSession();
            SilkInode inode;
            using (var file = Create(sb, out inode))
            {
                Assert.Equal(3, inode.WriteFromHost(null, file, "abc"u8, 0));
                store.FailNextWrite = true;
                inode.Sync(file);
                Assert.Equal(new[] { "write" }, store.Events);
                Assert.Equal(0, metadata.GetInode((long)inode.Ino)!.Value.Size);
                store.FailNextFlush = true;
            }
            Assert.Equal(new[] { "write", "write", "flush" }, store.Events);
            Assert.Equal(0, metadata.GetInode((long)inode.Ino)!.Value.Size);
            store.FailNextFlush = true;
            Assert.Throws<IOException>(sb.FlushVolume);
            Assert.Equal(0, metadata.GetInode((long)inode.Ino)!.Value.Size);
            sb.FlushVolume();
            Assert.Equal(3, metadata.GetInode((long)inode.Ino)!.Value.Size);
            Assert.Equal(new[] { "write", "write", "flush", "flush", "flush" }, store.Events);
        }
        using var reopened = Open(memory, store);
        var persisted = reopened.Root.Inode!.Lookup("file")!.Inode!;
        Assert.Equal(3UL, persisted.Size);
        Assert.Equal("abc"u8.ToArray(), reopened.Repository.ReadLiveInodeData((long)persisted.Ino));
    }

    private sealed class FaultStore(string path) : ISilkPayloadStore
    {
        private readonly NativeSilkPayloadStore _store = new(path);
        public List<string> Events { get; } = [];
        public bool FailNextWrite { get; set; }
        public bool FailNextFlush { get; set; }
        public ISilkOpenHandle Open(long ino, FileMode mode, FileAccess access) =>
            new Handle(_store.Open(ino, mode, access), this);
        public bool Exists(long ino) => _store.Exists(ino);
        public void Delete(long ino) => _store.Delete(ino);

        private sealed class Handle(ISilkOpenHandle handle, FaultStore store) : ISilkOpenHandle
        {
            public bool CanRead => handle.CanRead;
            public bool CanWrite => handle.CanWrite;
            public long Length => handle.Length;
            public int Read(Span<byte> buffer, long offset) => handle.Read(buffer, offset);
            public void Write(ReadOnlySpan<byte> buffer, long offset)
            {
                store.Events.Add("write");
                if (store.FailNextWrite)
                {
                    store.FailNextWrite = false;
                    throw new IOException("Injected page transfer failure.");
                }
                handle.Write(buffer, offset);
            }
            public void SetLength(long length) => handle.SetLength(length);
            public void Flush()
            {
                store.Events.Add("flush");
                if (store.FailNextFlush)
                {
                    store.FailNextFlush = false;
                    throw new IOException("Injected payload flush failure.");
                }
                handle.Flush();
            }
            public void Dispose() => handle.Dispose();
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_path)) Directory.Delete(_path, true);
    }
}
