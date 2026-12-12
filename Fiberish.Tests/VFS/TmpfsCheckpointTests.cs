using Fiberish.Native;
using Fiberish.VFS;
using Xunit;

namespace Fiberish.Tests.VFS;

public sealed class TmpfsCheckpointTests
{
    private static (FileSystemType Type, TmpfsSuperBlock Sb) Create()
    {
        var type = new FileSystemType { Name = "tmpfs", Factory = static d => new Tmpfs(d) };
        return (type, (TmpfsSuperBlock)type.CreateAnonymousFileSystem().ReadSuper(type, 0, "tmpfs", "size=64k"));
    }

    [Fact]
    public void RestoresSparseFilesHardLinksAndMetadataIntoNewSuperblock()
    {
        var (type, sb) = Create();
        var root = sb.Root;
        var file = new Dentry(FsName.FromString("file"), null, root, sb);
        Assert.Equal(0, root.Inode!.Create(file, 0x180, 12, 34));
        var mount = new Mount(sb, root);
        var handle = new LinuxFile(file, FileFlags.O_RDWR, mount);
        Assert.Equal(3, file.Inode!.WriteFromHost(null, handle, new byte[] { 1, 2, 3 }, 8192));
        Assert.Equal(0, file.Inode.Truncate(16384));
        Assert.Equal(0, file.Inode.SetXAttr("user.test", new byte[] { 9 }, 0));
        var alias = new Dentry(FsName.FromString("alias"), null, root, sb);
        Assert.Equal(0, root.Inode.Link(alias, file.Inode));
        var stamp = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        file.Inode.MTime = stamp;
        var snapshot = TmpfsCheckpoint.Capture(sb);
        using var restored = snapshot.Restore(type, new DeviceNumberManager());
        var newFile = restored.SuperBlock.Root.Inode!.Lookup("file")!.Inode!;
        Assert.NotSame(file.Inode, newFile);
        Assert.Same(newFile, restored.SuperBlock.Root.Inode.Lookup("alias")!.Inode);
        Assert.Same(newFile, restored.Inodes[file.Inode.Ino]);
        Assert.Equal(2, newFile.LinkCount);
        Assert.Equal((ulong)16384, newFile.Size);
        Assert.Equal(1, newFile.Mapping!.PageCount);
        Assert.Equal(12, newFile.Uid);
        Assert.Equal(34, newFile.Gid);
        Assert.Equal(stamp, newFile.MTime);
        var xattr = new byte[1];
        Assert.Equal(1, newFile.GetXAttr("user.test", xattr));
        Assert.Equal(9, xattr[0]);
        var data = new byte[3];
        var newHandle = new LinuxFile(newFile.Dentries[0], FileFlags.O_RDWR, new Mount(restored.SuperBlock, restored.SuperBlock.Root));
        Assert.Equal(3, newFile.ReadToHost(null, newHandle, data, 8192));
        Assert.Equal(new byte[] { 1, 2, 3 }, data);
        Assert.Equal(1, newFile.WriteFromHost(null, newHandle, new byte[] { 7 }, 0));
        Assert.Equal(1, newFile.ReadToHost(null, newHandle, data.AsSpan(0, 1), 0));
        Assert.Equal(7, data[0]);
    }

    [Fact]
    public void RestoresExplicitDetachedMemfdAndSeals()
    {
        var (type, sb) = Create();
        var root = sb.Root;
        var dentry = new Dentry(FsName.FromString("temporary"), null, root, sb);
        Assert.Equal(0, root.Inode!.Create(dentry, 0x180, 1, 2));
        var inode = (TmpfsInode)dentry.Inode!;
        inode.InitializeMemfd("ashmem", true);
        var handle = new LinuxFile(dentry, FileFlags.O_RDWR, new Mount(sb, root));
        Assert.Equal(1, inode.WriteFromHost(null, handle, new byte[] { 42 }, 4096));
        Assert.Equal(0, inode.AddSeals(2));
        Assert.Equal(0, root.Inode.Unlink("temporary"));
        var detachedRecord = TmpfsCheckpoint.CaptureDetached(inode);
        var (_, destination) = Create();
        var standalone = TmpfsCheckpoint.RestoreDetached(destination, detachedRecord);
        Assert.Equal(2, standalone.GetSeals());
        Assert.Equal(1, standalone.Mapping!.PageCount);
        standalone.ReleaseRef(InodeRefKind.KernelInternal, "test");
        var snapshot = TmpfsCheckpoint.Capture(sb, new[] { inode });
        using var restored = snapshot.Restore(type, new DeviceNumberManager());
        var copy = restored.Inodes[inode.Ino];
        Assert.Equal(0, copy.LinkCount);
        Assert.Equal("ashmem", copy.MemfdDisplayName);
        Assert.Equal(2, copy.GetSeals());
        Assert.Equal(-(int)Errno.EPERM, copy.Truncate(0));
        Assert.Equal(1, copy.Mapping!.PageCount);
        var restoredDentry = new Dentry(FsName.FromString("detached"), copy, restored.SuperBlock.Root, restored.SuperBlock);
        var restoredHandle = new LinuxFile(restoredDentry, FileFlags.O_RDWR, new Mount(restored.SuperBlock, restored.SuperBlock.Root));
        Assert.Same(copy, restoredHandle.Dentry.Inode);
        var data = new byte[1];
        Assert.Equal(1, copy.ReadToHost(null, restoredHandle, data, 4096));
        Assert.Equal(42, data[0]);
        Assert.Equal(1, copy.WriteFromHost(null, restoredHandle, new byte[] { 7 }, 4096));
        Assert.Equal(1, copy.ReadToHost(null, restoredHandle, data, 4096));
        Assert.Equal(7, data[0]);
    }

    [Fact]
    public void RestoresDirectoriesAndSymlinks()
    {
        var (type, sb) = Create();
        var dir = new Dentry(FsName.FromString("dir"), null, sb.Root, sb);
        Assert.Equal(0, sb.Root.Inode!.Mkdir(dir, 0x1ed, 7, 8));
        var link = new Dentry(FsName.FromString("link"), null, dir, sb);
        Assert.Equal(0, dir.Inode!.Symlink(link, "../target", 7, 8));
        using var restored = TmpfsCheckpoint.Capture(sb).Restore(type, new DeviceNumberManager());
        var newDir = restored.SuperBlock.Root.Inode!.Lookup("dir")!.Inode!;
        var newLink = newDir.Lookup("link")!.Inode!;
        Assert.Equal(0, newLink.Readlink(out byte[]? target));
        Assert.Equal(System.Text.Encoding.UTF8.GetBytes("../target"), target);
        Assert.Equal(3, restored.SuperBlock.Root.Inode.LinkCount);
        Assert.Equal(2, newDir.LinkCount);
    }

    [Fact]
    public void DetachedCaptureEnforcesBudgetBeforeCopyingPageData()
    {
        var (_, sb) = Create();
        var dentry = new Dentry(FsName.FromString("tmp"), null, sb.Root, sb);
        Assert.Equal(0, sb.Root.Inode!.Create(dentry, 0x180, 0, 0));
        var inode = (TmpfsInode)dentry.Inode!;
        inode.InitializeMemfd("m", true);
        using var handle = new LinuxFile(dentry, FileFlags.O_RDWR, new Mount(sb, sb.Root));
        Assert.Equal(1, inode.WriteFromHost(null, handle, new byte[] { 1 }, 0));
        Assert.Equal(1, inode.WriteFromHost(null, handle, new byte[] { 2 }, 4096));
        Assert.Equal(0, sb.Root.Inode.Unlink("tmp"));
        // Two bytes of UTF-16 name, one full page, and one byte of the last page.
        Assert.Throws<NotSupportedException>(() => TmpfsCheckpoint.CaptureDetached(inode, 4098));
        var record = TmpfsCheckpoint.CaptureDetached(inode, 4099);
        Assert.Equal(2, record.Pages.Count);
        TmpfsCheckpoint.ValidateDetached(record, 4099);
        Assert.Throws<InvalidDataException>(() => TmpfsCheckpoint.ValidateDetached(record, 4098));
    }

    [Fact]
    public void DetachedRestoreRejectsInvalidPayloadBeforeAllocatingInode()
    {
        var (_, sb) = Create();
        var record = new TmpfsCheckpointInode { Type = InodeType.File, Mode = 0x180, Size = 1,
            IsMemfd = true, AllowSealing = true, SealFlags = 0, MemfdDisplayName = "m" };
        record.Pages.Add(new TmpfsCheckpointPage { Index = 0, Data = [1] });
        record.Pages.Add(new TmpfsCheckpointPage { Index = 0, Data = [2] });
        var before = sb.AllocInode().Ino;
        Assert.Throws<InvalidDataException>(() => TmpfsCheckpoint.RestoreDetached(sb, record));
        Assert.Equal(before + 1, sb.AllocInode().Ino);
        Assert.Equal(0, sb.UsedDataBytes);
        record.Pages.RemoveAt(1);
        record.SealFlags = 0x80000000;
        Assert.Throws<InvalidDataException>(() => TmpfsCheckpoint.RestoreDetached(sb, record));
        record.SealFlags = 0;
        record.Xattrs.Add(new TmpfsCheckpointXattr { Name = [0], Value = [] });
        Assert.Throws<InvalidDataException>(() => TmpfsCheckpoint.RestoreDetached(sb, record));
        Assert.Equal(0, sb.UsedDataBytes);
    }

    [Fact]
    public void DetachedRestoreReferenceTransfersToOpenFileAndFinalizesOnClose()
    {
        var (_, sb) = Create();
        var record = new TmpfsCheckpointInode { Type = InodeType.File, Mode = 0x180, Size = 1,
            IsMemfd = true, AllowSealing = true, SealFlags = 0, MemfdDisplayName = "m" };
        record.Pages.Add(new TmpfsCheckpointPage { Index = 0, Data = [1] });
        var inode = TmpfsCheckpoint.RestoreDetached(sb, record);
        var dentry = new Dentry(FsName.FromString("detached"), inode, sb.Root, sb);
        var file = new LinuxFile(dentry, FileFlags.O_RDWR, new Mount(sb, sb.Root));
        inode.ReleaseRef(InodeRefKind.KernelInternal, "test");
        Assert.False(inode.IsFinalized);
        Assert.Same(inode, file.Dentry.Inode);
        file.Close();
        Assert.True(inode.IsFinalized);
        Assert.Null(dentry.Inode);
        Assert.Equal(0, sb.UsedDataBytes);
    }

    [Fact]
    public void RejectsSpecialNodes()
    {
        var (_, sb) = Create();
        var dentry = new Dentry(FsName.FromString("pipe"), null, sb.Root, sb);
        Assert.Equal(0, sb.Root.Inode!.Mknod(dentry, 0x180, 0, 0, InodeType.Fifo, 0));
        Assert.Throws<NotSupportedException>(() => TmpfsCheckpoint.Capture(sb));
    }
}
