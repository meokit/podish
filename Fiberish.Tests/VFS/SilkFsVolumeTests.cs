using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.SilkFS;
using Fiberish.Syscalls;
using Fiberish.VFS;
using Podish.Core;
using Xunit;

namespace Fiberish.Tests.VFS;

public sealed class SilkFsVolumeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"silk-volume-{Guid.NewGuid():N}");

    private SilkSuperBlock Open(MemoryRuntimeContext memory, long quota = 0, ISilkPayloadStore? store = null)
    {
        var options = new SilkFsOptions
        {
            RootPath = _root, QuotaBytes = quota,
            PageCacheMode = SilkFsPageCacheMode.Software, PayloadStore = store
        };
        return (SilkSuperBlock)new SilkFileSystem(new DeviceNumberManager(), memory)
            .ReadSuper(new FileSystemType { Name = "silkfs" }, 0, _root, options);
    }

    [Fact]
    public void InboxImportRejectsDuplicateInvalidNameAndQuotaAcrossReopen()
    {
        using var memory = new MemoryRuntimeContext();
        using (var sb = Open(memory, 8))
        {
            sb.Get();
            DataVolumeInbox.ImportFile(sb, "app.txt", new MemoryStream("payload"u8.ToArray()));
            Assert.Throws<IOException>(() => DataVolumeInbox.ImportFile(sb, "app.txt", new MemoryStream()));
            Assert.Throws<ArgumentException>(() => DataVolumeInbox.ImportFile(sb, "../file", new MemoryStream()));
            Assert.Throws<IOException>(() => DataVolumeInbox.ImportFile(sb, "other.txt", new MemoryStream("no"u8.ToArray())));
            Assert.Equal(7, sb.UsedBytes);
            sb.Put();
        }
        using (var sb = Open(memory, 8))
        {
            Assert.Equal(7, sb.UsedBytes);
            var inbox = sb.Root.Inode!.Lookup("inbox")!.Inode!;
            Assert.Null(inbox.Lookup("other.txt"));
            var entry = inbox.Lookup("app.txt")!;
            using var file = new LinuxFile(entry, FileFlags.O_RDONLY, null);
            var data = new byte[7];
            Assert.Equal(7, entry.Inode!.ReadToHost(null, file, data, 0));
            Assert.Equal("payload"u8.ToArray(), data);
        }
    }

    [Fact]
    public void InboxImportDoesNotFollowSymlinkAndCleansFailedStage()
    {
        using var memory = new MemoryRuntimeContext();
        using (var sb = Open(memory, 65536))
        {
            sb.Get();
            var link = new Dentry(FsName.FromString("inbox"), null, sb.Root, sb);
            Assert.Equal(0, sb.Root.Inode!.Symlink(link, "/"u8.ToArray(), 0, 0));
            Assert.Throws<IOException>(() => DataVolumeInbox.ImportFile(sb, "file", new MemoryStream("data"u8.ToArray())));
            Assert.Equal(0, sb.Root.Inode.Unlink("inbox"));
            using var source = new FailingStream();
            Assert.Throws<IOException>(() => DataVolumeInbox.ImportFile(sb, "broken.bin", source));
            Assert.Equal(0, sb.UsedBytes);
            Assert.Null(sb.Root.Inode.Lookup("inbox"));
            sb.Put();
        }
        using (var sb = Open(memory))
        {
            Assert.Equal(0, sb.UsedBytes);
            Assert.Null(sb.Root.Inode!.Lookup("inbox"));
            Assert.Empty(Directory.EnumerateFiles(sb.Repository.Options.LiveDataPath));
        }
    }

    [Fact]
    public void StreamingUploadPublishesOnlyDurableDataAndLeavesNoOrphan()
    {
        using var memory = new MemoryRuntimeContext();
        var data = Enumerable.Range(0, 1024 * 1024 + 17).Select(i => (byte)(i % 251)).ToArray();
        using (var sb = Open(memory, data.Length))
        {
            sb.Get();
            DataVolumeInbox.ImportFile(sb, "large.bin", new MemoryStream(data));
            using var metadata = sb.Repository.OpenMetadataSession();
            Assert.Empty(metadata.ListOrphanInodes());
            Assert.Equal(data.Length, sb.UsedBytes);
            sb.Put();
        }
        using (var sb = Open(memory, data.Length))
        {
            var directory = sb.Root.Inode!.Lookup("inbox")!.Inode!;
            var file = directory.Lookup("large.bin")!;
            using var fd = new LinuxFile(file, FileFlags.O_RDONLY, null);
            var actual = new byte[data.Length];
            Assert.Equal(actual.Length, file.Inode!.ReadToHost(null, fd, actual, 0));
            Assert.Equal(data, actual);
            Assert.Equal(data.Length, sb.UsedBytes);
        }
    }

    private sealed class FailingStream() : MemoryStream(new byte[32768])
    {
        public override int Read(Span<byte> buffer)
        {
            if (Position >= 8192) throw new IOException("Injected source read failure");
            return base.Read(buffer[..Math.Min(buffer.Length, 8192)]);
        }
    }

    [Fact]
    public void ContainerSyncPersistsNamespaceWithoutOpenFilesOrPages()
    {
        using var memory = new MemoryRuntimeContext();
        using (var engine = new Engine(memory))
        {
            var sm = new SyscallManager(engine, new VMAManager(memory), 0);
            var sb = Open(memory);
            sm.MountRoot(sb, new SyscallManager.RootMountOptions { FsType = "silkfs", Options = "rw" });
            var dir = new Dentry(FsName.FromString("empty"), null, sb.Root, sb);
            Assert.Equal(0, sb.Root.Inode!.Mkdir(dir, 0x1C0, 1234, 2345));
            dir.Inode!.Uid = 555;
            sm.SyncContainerPageCache();
            using var session = sb.Repository.OpenMetadataSession();
            Assert.Equal(555, session.GetInode((long)dir.Inode.Ino)!.Value.Uid);
            sm.Close();
        }
        using var reopened = Open(memory);
        Assert.Equal(555, reopened.Root.Inode!.Lookup("empty")!.Inode!.Uid);
    }

    [Fact]
    public void CoalescedWritebackBoundsRunsAndPreservesSparseTail()
    {
        using var memory = new MemoryRuntimeContext();
        var store = new RecordingStore(Path.Combine(_root, "live"));
        using var sb = Open(memory, store: store);
        var entry = new Dentry(FsName.FromString("data"), null, sb.Root, sb);
        Assert.Equal(0, sb.Root.Inode!.Create(entry, 0x1A4, 0, 0));
        var inode = entry.Inode!;
        using var fd = new LinuxFile(entry, FileFlags.O_RDWR, null);
        var bytes = Enumerable.Repeat((byte)123, 600 * 1024 + 3).ToArray();
        Assert.Equal(bytes.Length, inode.WriteFromHost(null, fd, bytes, 4096));
        // An isolated dirty page is not combined with the first run.
        const long tail = 1024 * 1024;
        Assert.Equal(3, inode.WriteFromHost(null, fd, "end"u8, tail));
        Assert.Equal(0, inode.WritePages(fd, new WritePagesRequest(0, long.MaxValue, PageWritebackMode.Durable)));
        Assert.Equal(new[] { (4096L, 512 * 1024), (4096L + 512 * 1024, 92 * 1024), (tail, 3) },
            store.Writes);
        var native = sb.Repository.ReadLiveInodeData((long)inode.Ino)!;
        Assert.Equal(bytes, native.AsSpan(4096, bytes.Length).ToArray());
        Assert.All(native.AsSpan(4096 + bytes.Length, (int)tail - 4096 - bytes.Length).ToArray(), b => Assert.Equal(0, b));
        Assert.Equal("end"u8.ToArray(), native.AsSpan((int)tail).ToArray());
    }

    private sealed class RecordingStore(string path) : ISilkPayloadStore
    {
        private readonly NativeSilkPayloadStore _native = new(path);
        public List<(long Offset, int Length)> Writes { get; } = [];
        public ISilkOpenHandle Open(long ino, FileMode mode, FileAccess access) =>
            new RecordingHandle(_native.Open(ino, mode, access), Writes);
        public bool Exists(long ino) => _native.Exists(ino);
        public void Delete(long ino) => _native.Delete(ino);

        private sealed class RecordingHandle(ISilkOpenHandle handle, List<(long, int)> writes) : ISilkOpenHandle
        {
            public bool CanRead => handle.CanRead;
            public bool CanWrite => handle.CanWrite;
            public long Length => handle.Length;
            public int Read(Span<byte> buffer, long offset) => handle.Read(buffer, offset);
            public void Write(ReadOnlySpan<byte> buffer, long offset)
            { writes.Add((offset, buffer.Length)); handle.Write(buffer, offset); }
            public void SetLength(long length) => handle.SetLength(length);
            public void Flush() => handle.Flush();
            public void Dispose() => handle.Dispose();
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
