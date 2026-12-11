using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.SilkFS;
using Fiberish.VFS;
using Xunit;

namespace Fiberish.Tests.VFS;

public sealed class SilkFsStorageModeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"silk-modes-{Guid.NewGuid():N}");

    private SilkSuperBlock Open(MemoryRuntimeContext memory, int threshold = 4096,
        SilkFsPageCacheMode mode = SilkFsPageCacheMode.Auto, long quota = 0)
    {
        var options = new SilkFsOptions
        {
            RootPath = _root, InlineThresholdBytes = threshold, PageCacheMode = mode, QuotaBytes = quota
        };
        var type = new FileSystemType { Name = "silkfs" };
        return (SilkSuperBlock)new SilkFileSystem(new DeviceNumberManager(), memory)
            .ReadSuper(type, 0, _root, options);
    }

    private static Dentry Create(SilkSuperBlock sb, string name)
    {
        var entry = new Dentry(FsName.FromString(name), null, sb.Root, sb);
        Assert.Equal(0, sb.Root.Inode!.Create(entry, 0x1A4, 0, 0));
        return entry;
    }

    private static byte[] Read(Inode inode, LinuxFile fd, int size)
    {
        var data = new byte[size];
        Assert.Equal(size, inode.ReadToHost(null, fd, data, 0));
        return data;
    }

    [Fact]
    public void InlineSparsePunchTruncatePromotionAndReopen()
    {
        using var memory = new MemoryRuntimeContext();
        long ino;
        string path;
        using (var sb = Open(memory))
        {
            var entry = Create(sb, "file");
            var inode = entry.Inode!;
            ino = (long)inode.Ino;
            path = sb.Repository.GetLiveInodePath(ino);
            using var session = sb.Repository.OpenMetadataSession();
            Assert.Empty(session.GetInlineData(ino)!);
            Assert.False(File.Exists(path));
            using var fd = new LinuxFile(entry, FileFlags.O_RDWR, null);
            Assert.Equal(3, inode.WriteFromHost(null, fd, "abc"u8, 3));
            Assert.Equal(2, inode.WriteFromHost(null, fd, "XY"u8, 4));
            Assert.Equal(new byte[] { 0, 0, 0, (byte)'a', (byte)'X', (byte)'Y' }, Read(inode, fd, 6));
            inode.Sync(fd);
            Assert.Equal(Read(inode, fd, 6), session.GetInlineData(ino));
            Assert.False(File.Exists(path));
            Assert.Equal(0, inode.PunchHole(3, 2, default));
            Assert.Equal(0, inode.Truncate(8));
            inode.Sync(fd);
            Assert.Equal(new byte[] { 0, 0, 0, 0, 0, (byte)'Y', 0, 0 }, Read(inode, fd, 8));
            Assert.Equal(0, inode.Truncate(4096));
            Assert.False(File.Exists(path));
            Assert.Equal(1, inode.WriteFromHost(null, fd, "Z"u8, 4096));
            inode.Sync(fd);
            Assert.Null(session.GetInlineData(ino));
            Assert.True(File.Exists(path));
            Assert.Equal(4097, new FileInfo(path).Length);
            Assert.Equal((byte)'Z', Read(inode, fd, 4097)[4096]);
        }
        using (var sb = Open(memory))
        {
            var entry = sb.Root.Inode!.Lookup("file")!;
            Assert.Equal((ulong)ino, entry.Inode!.Ino);
            using var fd = new LinuxFile(entry, FileFlags.O_RDONLY, null);
            var data = Read(entry.Inode, fd, 4097);
            Assert.Equal((byte)'Y', data[5]);
            Assert.Equal((byte)'Z', data[4096]);
            Assert.Equal(4097, sb.UsedBytes);
        }
    }

    [Theory]
    [InlineData(0, SilkFsPageCacheMode.HostMapped)]
    [InlineData(0, SilkFsPageCacheMode.Software)]
    [InlineData(4096, SilkFsPageCacheMode.HostMapped)]
    [InlineData(4096, SilkFsPageCacheMode.Software)]
    public async Task QuotaHardlinksOpenUnlinkVectorShrinkAndRestart(int threshold, SilkFsPageCacheMode mode)
    {
        using var memory = new MemoryRuntimeContext();
        const long quota = 8192;
        using (var sb = Open(memory, threshold, mode, quota))
        {
            var entry = Create(sb, "file");
            var inode = entry.Inode!;
            var alias = new Dentry(FsName.FromString("alias"), null, sb.Root, sb);
            Assert.Equal(0, sb.Root.Inode!.Link(alias, inode));
            using (var fd = new LinuxFile(entry, FileFlags.O_RDWR, null))
            {
                Assert.Equal(3, inode.WriteFromHost(null, fd, "abc"u8, 1021));
                Assert.Equal(1024, sb.UsedBytes);
                Assert.Equal(0, sb.Root.Inode.Unlink("file"));
                Assert.Equal(1024, sb.UsedBytes);
                Assert.Equal(0, sb.Root.Inode.Unlink("alias"));
                Assert.Equal(1024, sb.UsedBytes);
                var next = Create(sb, "next");
                using var nextFd = new LinuxFile(next, FileFlags.O_RDWR, null);
                Assert.Equal(-(int)Errno.ENOSPC, next.Inode!.Truncate(7169));
                Assert.Equal(0, next.Inode.Truncate(7168));
                Assert.Equal(quota, sb.UsedBytes);
                Assert.Equal(-(int)Errno.ENOSPC, inode.WriteFromHost(null, fd, "z"u8, 1024));
                Assert.Equal(1, inode.WriteFromHost(null, fd, "z"u8, 0));
                Assert.Equal(0, next.Inode.Truncate(4096));
                Assert.Equal(5120, sb.UsedBytes);
                using var engine = new Engine(memory);
                var mm = new VMAManager(memory);
                const uint addr = 0x51000;
                mm.Mmap(addr, 4096, Protection.Read | Protection.Write,
                    MapFlags.Private | MapFlags.Fixed | MapFlags.Anonymous, null, 0, "quota-test", engine);
                Assert.True(mm.HandleFault(addr, true, engine));
                Assert.True(engine.CopyToUser(addr, new byte[4096]));
                var iov = new ArraySegment<Iovec>([new Iovec { BaseAddr = addr, Len = 4096 }]);
                Assert.Equal(3072, await next.Inode.WriteV(engine, nextFd, null, iov, 4096, 0));
                Assert.Equal(quota, sb.UsedBytes);
                Assert.Equal(-(int)Errno.ENOSPC, await next.Inode.WriteV(engine, nextFd, null, iov, 7168, 0));
                mm.Munmap(addr, 4096, engine);
            }
            Assert.Equal(7168, sb.UsedBytes);
            Assert.Null(sb.Root.Inode!.Lookup("file"));
        }
        using (var sb = Open(memory, threshold, mode, quota))
        {
            Assert.Equal(7168, sb.UsedBytes);
            Assert.Equal(quota, sb.QuotaBytes);
            var entry = sb.Root.Inode!.Lookup("next")!;
            Assert.Equal(0, entry.Inode!.Truncate(2));
            Assert.Equal(2, sb.UsedBytes);
        }
    }

    [Theory]
    [InlineData(0, SilkFsPageCacheMode.HostMapped)]
    [InlineData(0, SilkFsPageCacheMode.Software)]
    [InlineData(4096, SilkFsPageCacheMode.HostMapped)]
    [InlineData(4096, SilkFsPageCacheMode.Software)]
    public void SharedAndPrivateMappingsPersistOnlySharedWrites(int threshold, SilkFsPageCacheMode mode)
    {
        using var memory = new MemoryRuntimeContext();
        using (var sb = Open(memory, threshold, mode))
        {
            using var engine = new Engine(memory);
            var mm = new VMAManager(memory);
            var entry = Create(sb, "mapped");
            var inode = Assert.IsType<SilkInode>(entry.Inode);
            using var fd = new LinuxFile(entry, FileFlags.O_RDWR, null);
            Assert.Equal(0, inode.Truncate(4096));
            Assert.Equal(4, inode.WriteFromHost(null, fd, "abcd"u8, 0));
            const uint shared = 0x51000000;
            const uint priv = 0x52000000;
            foreach (var (address, flags) in new[] { (shared, MapFlags.Shared), (priv, MapFlags.Private) })
            {
                fd.Get();
                mm.Mmap(address, 4096, Protection.Read | Protection.Write,
                    flags | MapFlags.Fixed, fd, 0, "silk-test", engine);
                Assert.True(mm.HandleFault(address, true, engine));
            }
            Assert.True(engine.CopyToUser(shared, "S"u8.ToArray()));
            Assert.True(engine.CopyToUser(priv + 1, "P"u8.ToArray()));
            var vma = Assert.Single(mm.VMAs.Where(v => v.Start == shared));
            VMAManager.SyncVmArea(vma, engine);
            inode.Sync(fd);
            Assert.Equal("Sbcd"u8.ToArray(), Read(inode, fd, 4));
            if (threshold > 0 || mode == SilkFsPageCacheMode.Software)
                Assert.Equal(0, inode.GetMappedPageCacheDiagnostics().WindowCount);
            mm.Munmap(priv, 4096, engine);
            mm.Munmap(shared, 4096, engine);
            Assert.Equal(0, inode.Truncate(4));
        }
        using (var sb = Open(memory, threshold, mode))
        {
            var entry = sb.Root.Inode!.Lookup("mapped")!;
            using var fd = new LinuxFile(entry, FileFlags.O_RDONLY, null);
            Assert.Equal("Sbcd"u8.ToArray(), Read(entry.Inode!, fd, 4));
        }
    }

    [Fact]
    public void InterruptedPromotionAndOpenUnlinkedRecordsRecover()
    {
        using var memory = new MemoryRuntimeContext();
        var repo = new SilkRepository(new SilkFsOptions { RootPath = _root });
        repo.Initialize();
        long linked, inlineOrphan, externalOrphan;
        using (var session = repo.OpenMetadataSession())
        {
            linked = session.CreateInode(SilkInodeKind.File, 0x1A4);
            session.UpsertDentry(1, "linked"u8, linked);
            session.UpdateInlinePayload(linked, "durable"u8.ToArray(), 7);
            repo.WriteLiveInodeData(linked, "incomplete promotion"u8);
            inlineOrphan = session.CreateInode(SilkInodeKind.File, 0x1A4);
            session.UpsertInode(inlineOrphan, SilkInodeKind.File, 0x1A4, 0, 0, nlink: 0);
            session.UpdateInlinePayload(inlineOrphan, "orphan"u8.ToArray(), 6);
            externalOrphan = session.CreateInode(SilkInodeKind.File, 0x1A4);
            session.UpsertInode(externalOrphan, SilkInodeKind.File, 0x1A4, 0, 0, nlink: 0, size: 8192);
            repo.TruncateLiveInodeData(externalOrphan, 8192);
        }
        using var sb = Open(memory, quota: 100);
        Assert.Equal(7, sb.UsedBytes);
        using var metadata = repo.OpenMetadataSession();
        Assert.Null(metadata.GetInode(inlineOrphan));
        Assert.Null(metadata.GetInlineData(inlineOrphan));
        Assert.Null(metadata.GetInode(externalOrphan));
        Assert.False(repo.PayloadStore.Exists(externalOrphan));
        var file = sb.Root.Inode!.Lookup("linked")!;
        using var fd = new LinuxFile(file, FileFlags.O_RDONLY, null);
        Assert.Equal("durable"u8.ToArray(), Read(file.Inode!, fd, 7));
        Assert.False(repo.PayloadStore.Exists(linked));
    }

    [Fact]
    public void PromotionWhileSharedMappingIsLivePreservesPageIdentity()
    {
        using var memory = new MemoryRuntimeContext();
        using var sb = Open(memory, mode: SilkFsPageCacheMode.HostMapped);
        using var engine = new Engine(memory);
        var mm = new VMAManager(memory);
        var entry = Create(sb, "live");
        var inode = Assert.IsType<SilkInode>(entry.Inode);
        using var fd = new LinuxFile(entry, FileFlags.O_RDWR, null);
        Assert.Equal(0, inode.Truncate(4096));
        Assert.Equal(4, inode.WriteFromHost(null, fd, "abcd"u8, 0));
        const uint address = 0x51000000;
        fd.Get();
        mm.Mmap(address, 8192, Protection.Read | Protection.Write,
            MapFlags.Shared | MapFlags.Fixed, fd, 0, "promotion", engine);
        Assert.True(mm.HandleFault(address, true, engine));
        Assert.True(engine.CopyToUser(address, "S"u8.ToArray()));
        Assert.Equal(1, inode.WriteFromHost(null, fd, "Z"u8, 4096));
        Assert.True(mm.HandleFault(address + 4096, true, engine));
        Assert.True(engine.CopyToUser(address + 4096, "Y"u8.ToArray()));
        var bytes = new byte[1];
        Assert.True(engine.CopyFromUser(address, bytes));
        Assert.Equal((byte)'S', bytes[0]);
        Assert.Equal((byte)'S', Read(inode, fd, 4097)[0]);
        VMAManager.SyncVmArea(Assert.Single(mm.VMAs), engine);
        inode.Sync(fd);
        using var session = sb.Repository.OpenMetadataSession();
        Assert.Null(session.GetInlineData((long)inode.Ino));
        var backing = sb.Repository.ReadLiveInodeData((long)inode.Ino)!;
        Assert.Equal((byte)'S', backing[0]);
        Assert.Equal((byte)'Y', backing[4096]);
        mm.Munmap(address, 8192, engine);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
