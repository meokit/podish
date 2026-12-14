using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.SilkFS;
using Fiberish.VFS;
using SQLitePCL;
using Xunit;

namespace Fiberish.Tests.VFS;

public sealed class SilkMetadataRecoveryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"silk-recovery-{Guid.NewGuid():N}");
    private readonly MemoryRuntimeContext _memory = new();

    private SilkSuperBlock Open(int threshold = 0) =>
        (SilkSuperBlock)new SilkFileSystem(new DeviceNumberManager(), _memory)
            .ReadSuper(new FileSystemType { Name = "silkfs" }, 0, _root,
                new SilkFsOptions { RootPath = _root, InlineThresholdBytes = threshold });

    private static Dentry Create(SilkSuperBlock sb, string name)
    {
        var entry = new Dentry(FsName.FromString(name), null, sb.Root, sb);
        Assert.Equal(0, sb.Root.Inode!.Create(entry, 0x1a4, 0, 0));
        return entry;
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(4096, false)]
    [InlineData(4096, true)]
    public void RemainingAliasAndBytesSurviveRestart(int threshold, bool rename)
    {
        long ino;
        byte[] rawName = [0xfe, 0x61];
        using (var sb = Open(threshold))
        {
            var original = Create(sb, "original");
            ino = (long)original.Inode!.Ino;
            using (var file = new LinuxFile(original, FileFlags.O_RDWR, null))
                Assert.Equal(3, original.Inode.WriteFromHost(null, file, "old"u8, 0));
            var alias = new Dentry(FsName.FromBytes(rawName), null, sb.Root, sb);
            var root = sb.Root.Inode!;
            Assert.Equal(0, root.Link(alias, original.Inode));
            if (rename)
            {
                Create(sb, "new");
                Assert.Equal(0, root.Rename("new", root, "original"));
            }
            else Assert.Equal(0, root.Unlink("original"));

            using var metadata = sb.Repository.OpenMetadataSession();
            Assert.Equal(1, metadata.GetInode(ino)!.Value.Nlink);
            Assert.Equal(ino, metadata.LookupDentry(1, rawName));
        }

        using var volume = Open(threshold);
        var reopened = volume.Root.Inode!.Lookup(rawName)!;
        Assert.Equal(ino, (long)reopened.Inode!.Ino);
        Assert.Equal(1, reopened.Inode.LinkCount);
        Assert.Equal(3, volume.UsedBytes);
        using var fd = new LinuxFile(reopened, FileFlags.O_RDONLY, null);
        var data = new byte[3];
        Assert.Equal(3, reopened.Inode.ReadToHost(null, fd, data, 0));
        Assert.Equal("old"u8.ToArray(), data);
    }

    [Fact]
    public void LastUnlinkRetainsRecoveryRecordUntilCloseAndNeverReusesId()
    {
        long ino;
        using (var sb = Open())
        {
            var entry = Create(sb, "held");
            ino = (long)entry.Inode!.Ino;
            using var metadata = sb.Repository.OpenMetadataSession();
            using (var file = new LinuxFile(entry, FileFlags.O_RDWR, null))
            {
                Assert.Equal(0, sb.Root.Inode!.Unlink("held"));
                Assert.Equal(0, metadata.GetInode(ino)!.Value.Nlink);
                Assert.True(File.Exists(sb.Repository.GetLiveInodePath(ino)));
            }
            Assert.Null(metadata.GetInode(ino));
            Assert.False(File.Exists(sb.Repository.GetLiveInodePath(ino)));
        }
        using var volume = Open();
        Assert.True((long)Create(volume, "fresh").Inode!.Ino > ino);
    }

    [Fact]
    public void SQLiteAbortKeepsBothBindingsAndPayloads()
    {
        using var sb = Open();
        var source = Create(sb, "from").Inode!;
        var victim = Create(sb, "to").Inode!;
        var root = sb.Root.Inode!;
        Assert.Equal(raw.SQLITE_OK, raw.sqlite3_open(sb.Repository.Options.MetadataPath, out var db));
        using (db)
        {
            Assert.Equal(raw.SQLITE_OK, raw.sqlite3_exec(db,
                "CREATE TRIGGER fail_count BEFORE UPDATE OF nlink ON inodes BEGIN SELECT RAISE(ABORT,'reject'); END"));
            Assert.Throws<InvalidOperationException>(() => root.Rename("from", root, "to"));
            Assert.Throws<InvalidOperationException>(() => root.Unlink("to"));
            Assert.Same(source, root.Lookup("from")!.Inode);
            Assert.Same(victim, root.Lookup("to")!.Inode);
            using var metadata = sb.Repository.OpenMetadataSession();
            Assert.Equal((long)source.Ino, metadata.LookupDentry(1, "from"u8));
            Assert.Equal((long)victim.Ino, metadata.LookupDentry(1, "to"u8));
            Assert.True(File.Exists(sb.Repository.GetLiveInodePath((long)victim.Ino)));
            Assert.Equal(raw.SQLITE_OK, raw.sqlite3_exec(db, "DROP TRIGGER fail_count"));
        }
        Assert.Equal(0, root.Rename("from", root, "to"));
        Assert.Same(source, root.Lookup("to")!.Inode);
    }

    [Fact]
    public void AbortedCreationRollsBackParentAndCanRetry()
    {
        using var sb = Open();
        var root = sb.Root.Inode!;
        Dentry New(string name) => new(FsName.FromString(name), null, sb.Root, sb);
        var before = root.LinkCount;
        Assert.Equal(raw.SQLITE_OK, raw.sqlite3_open(sb.Repository.Options.MetadataPath, out var db));
        using (db)
        {
            Assert.Equal(raw.SQLITE_OK, raw.sqlite3_exec(db,
                "CREATE TRIGGER fail_create BEFORE INSERT ON dentries BEGIN SELECT RAISE(ABORT,'reject'); END"));
            Assert.Throws<InvalidOperationException>(() => root.Mkdir(New("dir"), 0x1ed, 0, 0));
            Assert.Throws<InvalidOperationException>(() =>
                root.Mknod(New("pipe"), 0x1a4, 0, 0, InodeType.Fifo, 0));
            Assert.Throws<InvalidOperationException>(() => root.Create(New("file"), 0x1a4, 0, 0));
            Assert.Throws<InvalidOperationException>(() => root.Symlink(New("link"), "dir", 0, 0));
            Assert.Equal(before, root.LinkCount);
            foreach (var name in new[] { "dir", "pipe", "file", "link" })
                Assert.Null(root.Lookup(name));
            Assert.Equal(raw.SQLITE_OK, raw.sqlite3_exec(db, "DROP TRIGGER fail_create"));
        }
        using var session = sb.Repository.OpenMetadataSession();
        Assert.Single(session.ListInodes());
        Assert.Equal(0, root.Mkdir(New("dir"), 0x1ed, 0, 0));
        Assert.Equal(before + 1, root.LinkCount);
    }

    [Fact]
    public void WhiteoutFollowsRenamedMarkerAndClearsOnUnlink()
    {
        using var sb = Open();
        var root = sb.Root.Inode!;
        var marker = new Dentry(FsName.FromString(".wh.old"), null, sb.Root, sb);
        using var session = sb.Repository.OpenMetadataSession();
        Assert.Equal(0, root.Mknod(marker, 0x180, 0, 0, InodeType.CharDev, 0));
        Assert.True(session.HasWhiteout(1, "old"u8));
        Assert.Equal(0, root.Rename(".wh.old", root, ".wh.new"));
        Assert.False(session.HasWhiteout(1, "old"u8));
        Assert.True(session.HasWhiteout(1, "new"u8));
        Assert.Equal(0, root.Unlink(".wh.new"));
        Assert.False(session.HasWhiteout(1, "new"u8));
    }

    [Fact]
    public void InvalidGraphDoesNotSweepPayloadsUntilRepaired()
    {
        var repo = new SilkRepository(new SilkFsOptions { RootPath = _root });
        repo.Initialize();
        using var session = repo.OpenMetadataSession();
        var dir = session.CreateInode(SilkInodeKind.Directory, 0x1ed);
        session.UpsertDentry(dir, "loop"u8, dir);
        var orphan = session.CreateInode(SilkInodeKind.File, 0x1a4);
        session.UpsertInode(orphan, SilkInodeKind.File, 0x1a4, 0, 0, nlink: 0);
        repo.WriteLiveInodeData(orphan, "pending"u8);
        Assert.Throws<InvalidDataException>(() => Open());
        Assert.True(File.Exists(repo.GetLiveInodePath(orphan)));
        Assert.NotNull(session.GetInode(orphan));
        session.RemoveDentry(dir, "loop"u8);
        session.UpsertDentry(1, "dir"u8, dir);
        using var volume = Open();
        Assert.False(File.Exists(repo.GetLiveInodePath(orphan)));
        Assert.Null(session.GetInode(orphan));
    }

    public void Dispose()
    {
        _memory.Dispose();
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
