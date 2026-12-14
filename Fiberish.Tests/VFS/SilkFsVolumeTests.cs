using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.SilkFS;
using Fiberish.Syscalls;
using Fiberish.Tests.Syscalls;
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
            RootPath = _root, QuotaBytes = quota, InlineThresholdBytes = 4096,
            PageCacheMode = SilkFsPageCacheMode.Software, PayloadStore = store
        };
        return (SilkSuperBlock)new SilkFileSystem(new DeviceNumberManager(), memory)
            .ReadSuper(new FileSystemType { Name = "silkfs" }, 0, _root, options);
    }

    [Fact]
    public void CapacityTracksLogicalBytesAcrossReopenAndQuotaShrink()
    {
        const int page = LinuxConstants.PageSize;
        using var memory = new MemoryRuntimeContext();
        using (var sb = Open(memory, 8 * page))
        {
            sb.Get();
            Assert.Equal(new FileSystemCapacity(8, 8, 8), sb.GetCapacity());
            DataVolumeInbox.ImportFile(sb, "inline.bin", new MemoryStream(new byte[page]));
            DataVolumeInbox.ImportFile(sb, "external.bin", new MemoryStream(new byte[2 * page]));
            Assert.Equal(new FileSystemCapacity(8, 5, 5), sb.GetCapacity());
            sb.Put();
        }
        using (var sb = Open(memory, 2 * page))
        {
            Assert.Equal(3 * page, sb.UsedBytes);
            Assert.Equal(new FileSystemCapacity(2, 0, 0), sb.GetCapacity());
        }
        using (var sb = Open(memory))
        {
            var capacity = sb.GetCapacity();
            Assert.True(capacity.Blocks > 0);
            Assert.True(capacity.AvailableBlocks <= capacity.FreeBlocks && capacity.FreeBlocks <= capacity.Blocks);
        }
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
    public void ColdNestedNamespaceNeverReplacesExistingOrNonemptyDirectories()
    {
        using var memory = new MemoryRuntimeContext();
        ulong directoryIno, markerIno;
        using (var sb = Open(memory))
        {
            var media = new Dentry(FsName.FromString("media"), null, sb.Root, sb);
            Assert.Equal(0, sb.Root.Inode!.Mkdir(media, 0x1ed, 0, 0));
            var zero = new Dentry(FsName.FromString("0"), null, media, sb);
            Assert.Equal(0, media.Inode!.Mkdir(zero, 0x1ed, 0, 0));
            var marker = new Dentry(FsName.FromString("marker"), null, zero, sb);
            Assert.Equal(0, zero.Inode!.Create(marker, 0x1a4, 0, 0));
            using (var file = new LinuxFile(marker, FileFlags.O_RDWR, null))
                Assert.Equal(5, marker.Inode!.WriteFromHost(null, file, "kept!"u8, 0));
            directoryIno = zero.Inode.Ino;
            markerIno = marker.Inode!.Ino;
        }

        using (var reopened = Open(memory))
        {
            var media = reopened.Root.Inode!.Lookup("media")!;
            var dir = media.Inode!;
            Dentry Duplicate() => new(FsName.FromString("0"), null, media, reopened);
            Assert.Equal(-(int)Errno.EEXIST, dir.Mkdir(Duplicate(), 0x1ed, 0, 0));
            Assert.Equal(-(int)Errno.EEXIST, dir.Create(Duplicate(), 0x1a4, 0, 0));
            Assert.Equal(-(int)Errno.EEXIST, dir.Symlink(Duplicate(), "elsewhere", 0, 0));
            Assert.Equal(-(int)Errno.EEXIST, dir.Mknod(Duplicate(), 0x1a4, 0, 0, InodeType.Fifo, 0));
            var zero = dir.Lookup("0")!;
            Assert.Equal(directoryIno, zero.Inode!.Ino);
            Assert.Equal(-(int)Errno.ENOTEMPTY, dir.Rmdir("0"));
            var sibling = new Dentry(FsName.FromString("sibling"), null, media, reopened);
            Assert.Equal(0, dir.Mkdir(sibling, 0x1ed, 0, 0));
            Assert.Equal(-(int)Errno.ENOTEMPTY, dir.Rename("sibling", dir, "0"));
            var marker = zero.Inode.Lookup("marker")!;
            Assert.Equal(markerIno, marker.Inode!.Ino);
            Assert.Equal(-(int)Errno.EEXIST, dir.Link(Duplicate(), marker.Inode));
            using var fd = new LinuxFile(marker, FileFlags.O_RDONLY, null);
            var actual = new byte[5];
            Assert.Equal(5, marker.Inode.ReadToHost(null, fd, actual, 0));
            Assert.Equal("kept!"u8.ToArray(), actual);
            var alias = new Dentry(FsName.FromString("alias"), null, zero, reopened);
            Assert.Equal(0, zero.Inode.Link(alias, marker.Inode));
            Assert.Equal(0, zero.Inode.Rename("marker", zero.Inode, "alias"));
            Assert.Equal(markerIno, zero.Inode.Lookup("marker")!.Inode!.Ino);
            Assert.Equal(markerIno, zero.Inode.Lookup("alias")!.Inode!.Ino);
        }
        using var final = Open(memory);
        var finalDir = final.Root.Inode!.Lookup("media")!.Inode!.Lookup("0")!.Inode!;
        Assert.Equal(markerIno, finalDir.Lookup("marker")!.Inode!.Ino);
        Assert.Equal(markerIno, finalDir.Lookup("alias")!.Inode!.Ino);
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

    private static LinuxFile CreateColdFile(SilkSuperBlock sb, out SilkInode inode)
    {
        var entry = new Dentry(FsName.FromString("external"), null, sb.Root, sb);
        Assert.Equal(0, sb.Root.Inode!.Create(entry, 0x1A4, 0, 0));
        inode = Assert.IsType<SilkInode>(entry.Inode);
        Assert.False(inode.SupportsAsyncRead);
        Assert.Equal(0, inode.Truncate(4099));
        Assert.True(inode.SupportsAsyncRead);
        using var handle = sb.Repository.PayloadStore.Open((long)inode.Ino, FileMode.Open, FileAccess.Write);
        handle.Write("ABCDE"u8, 4094);
        return new LinuxFile(entry, FileFlags.O_RDWR, null);
    }

    [Fact]
    public async Task AsyncPayloadReadVAndPreadUseResidentPagesAndRecheckSharedPosition()
    {
        using var env = new SyscallTestEnv();
        var store = new RecordingStore(Path.Combine(_root, "live"));
        using var sb = Open(env.Sb.MemoryContext, store: store);
        using var file = CreateColdFile(sb, out var inode);
        var iov = new ArraySegment<Iovec>([new Iovec { BaseAddr = 0x10000, Len = 5 }]);
        file.Position = 4094;
        Assert.Equal(-(int)Errno.EAGAIN, await inode.ReadV(env.Engine, file, env.Task, iov, -1, 8));
        Assert.Empty(store.Reads);
        var pending = inode.ReadV(env.Engine, file, env.Task, iov, -1, 0);
        Assert.False(pending.IsCompleted);
        file.Position = 4095;
        store.Reply.SetResult();
        Assert.Equal(4, await pending);
        Assert.Equal(4099, file.Position);
        var bytes = new byte[5];
        Assert.True(env.Engine.CopyFromUser(0x10000, bytes));
        Assert.Equal("BCDE"u8.ToArray(), bytes[..4]);
        Assert.Equal(5, await inode.ReadV(env.Engine, file, env.Task, iov, 4094, 8));
        Assert.Equal(4099, file.Position);
        Assert.True(env.Engine.CopyFromUser(0x10000, bytes));
        Assert.Equal("ABCDE"u8.ToArray(), bytes);
        Assert.Equal(new[] { (0L, 4096), (4096L, 3) }, store.Reads);
        Assert.Equal(0, store.SyncReads);
    }

    [Fact]
    public async Task AsyncPayloadReadKeepsUnlinkedDescriptionAliveAcrossClose()
    {
        using var env = new SyscallTestEnv();
        var store = new RecordingStore(Path.Combine(_root, "live"));
        using var sb = Open(env.Sb.MemoryContext, store: store);
        var file = CreateColdFile(sb, out var inode);
        var fd = (uint)env.Sm.AllocFD(file);
        file.Position = 4096;
        var pending = env.Sm.SysRead(env.Engine, fd, 0x10000, 3, 0, 0, 0);
        Assert.False(pending.IsCompleted);
        Assert.Equal(0, sb.Root.Inode!.Unlink("external"));
        Assert.Equal(0, env.Invoke("SysClose", fd));
        Assert.False(file.IsClosed);
        Assert.False(inode.IsFinalized);
        store.Reply.SetResult();
        Assert.Equal(3, await pending);
        var bytes = new byte[3];
        Assert.True(env.Engine.CopyFromUser(0x10000, bytes));
        Assert.Equal("CDE"u8.ToArray(), bytes);
        Assert.True(file.IsClosed);
        Assert.Equal(0, store.SyncReads);
    }

    [Fact]
    public async Task AsyncPayloadReadPrefersConcurrentDirtyPageAndZeroesSparseGap()
    {
        using var env = new SyscallTestEnv();
        var store = new RecordingStore(Path.Combine(_root, "live"));
        using var sb = Open(env.Sb.MemoryContext, store: store);
        using var file = CreateColdFile(sb, out var inode);
        var bytes = new byte[5];
        var pending = inode.ReadToHostAsync(env.Task, file, bytes, 4094);
        Assert.False(pending.IsCompleted);
        var replacement = Enumerable.Repeat((byte)'x', 4096).ToArray();
        Assert.Equal(4096, inode.WriteFromHost(env.Task, file, replacement, 0));
        store.Reply.SetResult();
        Assert.Equal(5, await pending);
        Assert.Equal("xxCDE"u8.ToArray(), bytes);
        Assert.Equal(1, inode.WriteFromHost(env.Task, file, "z"u8, 3 * 4096));
        Assert.Equal(5, await inode.ReadToHostAsync(env.Task, file, bytes, 3 * 4096 - 4));
        Assert.Equal(new byte[] { 0, 0, 0, 0, (byte)'z' }, bytes);
        Assert.Equal(new[] { (0L, 4096), (4096L, 3), (8192L, 4096) }, store.Reads);
        Assert.Equal(0, store.SyncReads);
    }

    [Theory]
    [InlineData(-(int)Errno.ERESTARTSYS, -(int)Errno.ERESTARTSYS)]
    [InlineData(1, -(int)Errno.EIO)]
    public async Task AsyncPayloadFailedReplyLeavesCacheAndDestinationUntouched(int reply, int error)
    {
        using var env = new SyscallTestEnv();
        var store = new RecordingStore(Path.Combine(_root, "live")) { OverrideCount = reply };
        using var sb = Open(env.Sb.MemoryContext, store: store);
        using var file = CreateColdFile(sb, out var inode);
        var bytes = "xy"u8.ToArray();
        var pending = inode.ReadToHostAsync(env.Task, file, bytes, 4094);
        Assert.False(pending.IsCompleted);
        store.Reply.SetResult();
        Assert.Equal(error, await pending);
        Assert.Equal("xy"u8.ToArray(), bytes);
        Assert.False(inode.HasResidentMappingPage(0));
        Assert.Equal(0, store.SyncReads);
    }

    [Fact]
    public async Task AsyncPayloadMappingRejectsStaleReplyAfterTruncateAndRegrow()
    {
        using var env = new SyscallTestEnv();
        var store = new RecordingStore(Path.Combine(_root, "live"));
        using var sb = Open(env.Sb.MemoryContext, store: store);
        var fd = (uint)env.Sm.AllocFD(CreateColdFile(sb, out var inode));
        const uint address = 0x51000;
        Assert.Equal(address, (uint)env.Invoke("SysMmap2", address, 4096, (uint)Protection.Read,
            (uint)(MapFlags.Private | MapFlags.Fixed), fd));
        try
        {
            Assert.Equal(0, env.Invoke("SysClose", fd));
            Assert.Equal(-(int)Errno.EAGAIN,
                await env.Mem.PrepareFilePageAsync(env.Task, address, NativeFaultAccess.Read, noWait: true));
            Assert.Empty(store.Reads);
            var pending = env.Mem.PrepareFilePageAsync(env.Task, address, NativeFaultAccess.Read);
            Assert.False(pending.IsCompleted);
            Assert.Equal(0, inode.Truncate(0));
            Assert.Equal(0, inode.Truncate(4099));
            store.Reply.SetResult();
            Assert.Equal(0, await pending);
            Assert.Equal(2, store.Reads.Count);
            Assert.True(inode.HasResidentMappingPage(0));
            var bytes = new byte[2];
            Assert.True(env.Engine.CopyFromUser(address + 4094, bytes));
            Assert.Equal(new byte[2], bytes);
            Assert.Equal(0, store.SyncReads);
        }
        finally { env.Mem.Munmap(address, 4096, env.Engine); }
    }

    private sealed class RecordingStore(string path) : ISilkPayloadStore, ISilkAsyncPayloadReader
    {
        private readonly NativeSilkPayloadStore _native = new(path);
        public List<(long Offset, int Length)> Writes { get; } = [];
        public List<(long Offset, int Length)> Reads { get; } = [];
        public int SyncReads { get; private set; }
        public int? OverrideCount { get; init; }
        public TaskCompletionSource Reply { get; } = new();

        public async ValueTask<int> ReadAsync(FiberTask task, long ino, long offset, Memory<byte> destination)
        {
            Reads.Add((offset, destination.Length));
            int count;
            using (var handle = _native.Open(ino, FileMode.Open, FileAccess.Read))
                count = handle.Read(destination.Span, offset);
            await Reply.Task;
            return OverrideCount ?? count;
        }

        public ISilkOpenHandle Open(long ino, FileMode mode, FileAccess access) =>
            new RecordingHandle(_native.Open(ino, mode, access), this);
        public bool Exists(long ino) => _native.Exists(ino);
        public void Delete(long ino) => _native.Delete(ino);

        private sealed class RecordingHandle(ISilkOpenHandle handle, RecordingStore store) : ISilkOpenHandle
        {
            public bool CanRead => handle.CanRead;
            public bool CanWrite => handle.CanWrite;
            public long Length => handle.Length;
            public int Read(Span<byte> buffer, long offset)
            { store.SyncReads++; return handle.Read(buffer, offset); }
            public void Write(ReadOnlySpan<byte> buffer, long offset)
            { store.Writes.Add((offset, buffer.Length)); handle.Write(buffer, offset); }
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
