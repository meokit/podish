using Fiberish.Core;
using Fiberish.Native;
using Fiberish.VFS;
using Xunit;

namespace Fiberish.Tests.VFS;

public sealed class OverlayRenameTransactionTests
{
    private sealed class Upper() : TmpfsSuperBlock(new FileSystemType { Name = "tmpfs" }, new DeviceNumberManager())
    {
        internal bool FailSource;
        internal bool ThrowInstead;
        internal Action? AfterCreate;
        internal Action? FailWrite;
        protected override IndexedMemoryInode CreateIndexedInode(ulong ino) => new FaultingInode(ino, this);
    }

    private sealed class FaultingInode(ulong ino, Upper upper) : TmpfsInode(ino, upper)
    {
        public override int Create(Dentry dentry, int mode, int uid, int gid)
        {
            var rc = base.Create(dentry, mode, uid, gid);
            if (rc == 0 && upper.AfterCreate is { } callback)
            {
                upper.AfterCreate = null;
                callback();
            }
            return rc;
        }

        public override int WriteFromHost(FiberTask? task, LinuxFile file, ReadOnlySpan<byte> data, long offset)
        {
            if (upper.FailWrite is not { } fail) return base.WriteFromHost(task, file, data, offset);
            upper.FailWrite = null;
            fail();
            return -(int)Errno.ENOSPC;
        }

        public override int Rename(ReadOnlySpan<byte> oldName, Inode newParent, ReadOnlySpan<byte> newName)
        {
            if (upper.FailSource && oldName.SequenceEqual("src"u8))
            {
                if (upper.ThrowInstead) throw new IOException("Injected upper rename error");
                return -(int)Errno.EIO;
            }
            return base.Rename(oldName, newParent, newName);
        }
    }

    private static (OverlayInode Root, Upper Upper) Mount(LayerNode target)
    {
        var lower = new LayerFileSystem().ReadSuper(new FileSystemType { Name = "layerfs" }, 0, "lower",
            new LayerMountOptions { Root = LayerNode.Directory("/").AddChild(target) });
        var upper = new Upper();
        var root = upper.AllocInode();
        root.Type = InodeType.Directory;
        root.Mode = 0x1ff;
        root.SetInitialLinkCount(2, "rename test root");
        upper.Root = new Dentry(FsName.Empty, root, null, upper);
        upper.Root.Parent = upper.Root;
        var source = new Dentry(FsName.FromString("src"), null, upper.Root, upper);
        Assert.Equal(0, root.Mkdir(source, 0x1ed, 0, 0));
        var sb = new OverlayFileSystem().ReadSuper(new FileSystemType { Name = "overlay" }, 0, "overlay",
            new OverlayMountOptions { Lower = lower, Upper = upper });
        return (Assert.IsType<OverlayInode>(sb.Root.Inode), upper);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedRenameRestoresDirectoryAndPhysicalWhiteoutBeforeRetry(bool throws)
    {
        var (root, upper) = Mount(LayerNode.Directory("dst").AddChild(LayerNode.File("hidden", [42])));
        var target = Assert.IsType<OverlayInode>(root.Lookup("dst")!.Inode);
        Assert.Equal(0, target.Unlink("hidden"));
        var physical = target.UpperInode!;
        var marker = physical.Lookup("hidden")!.Inode;
        var key = new InodeKey(target.Dev, target.Ino);
        var sb = (OverlaySuperBlock)root.SuperBlock;
        Assert.True(sb.HasWhiteout(key, "hidden"u8));

        upper.FailSource = true;
        upper.ThrowInstead = throws;
        if (throws)
            Assert.Throws<IOException>(() => root.Rename("src", root, "dst"));
        else
            Assert.Equal(-(int)Errno.EIO, root.Rename("src", root, "dst"));
        Assert.NotNull(root.Lookup("src"));
        Assert.Same(physical, upper.Root.Inode!.Lookup("dst")!.Inode);
        Assert.Same(marker, physical.Lookup("hidden")!.Inode);
        Assert.True(sb.HasWhiteout(key, "hidden"u8));
        Assert.Null(root.Lookup("dst")!.Inode!.Lookup("hidden"));

        upper.FailSource = false;
        Assert.Equal(0, root.Rename("src", root, "dst"));
        Assert.Null(root.Lookup("src"));
        Assert.Null(root.Lookup("dst")!.Inode!.Lookup("hidden"));
        Assert.False(sb.HasWhiteout(key, "hidden"u8));
        Assert.Single(upper.Root.Inode.GetEntries().Where(e => !e.Name.IsDotOrDotDot));
    }

    [Fact]
    public void FailureOverRemovedDirectoryPreservesLogicalAndCharacterWhiteouts()
    {
        var (root, upper) = Mount(LayerNode.Directory("dst"));
        var sb = (OverlaySuperBlock)root.SuperBlock;
        var key = new InodeKey(root.Dev, root.Ino);
        Assert.Equal(0, root.Rmdir("dst"));
        var marker = upper.Root.Inode!.Lookup("dst")!.Inode;
        Assert.True(sb.WhiteoutCodec.IsWhiteoutInode(marker));
        upper.FailSource = true;
        Assert.Equal(-(int)Errno.EIO, root.Rename("src", root, "dst"));
        Assert.Same(marker, upper.Root.Inode.Lookup("dst")!.Inode);
        Assert.True(sb.HasWhiteout(key, "dst"u8));
        Assert.Null(root.Lookup("dst"));
        upper.FailSource = false;
        Assert.Equal(0, root.Rename("src", root, "dst"));
        Assert.False(sb.HasWhiteout(key, "dst"u8));
        Assert.Equal(InodeType.Directory, root.Lookup("dst")!.Inode!.Type);
    }

    [Fact]
    public void TargetCreatedByDriverDuringCopyUpIsNotOverwritten()
    {
        var (root, upper) = Mount(LayerNode.File("lower", []));
        var injected = new Dentry(FsName.FromString("destination"), null, upper.Root, upper);
        upper.AfterCreate = () => Assert.Equal(0, upper.Root.Inode!.Create(injected, 0x1a4, 0, 0));

        Assert.Equal(-(int)Errno.EAGAIN, root.Rename("lower", root, "destination"));
        Assert.NotNull(injected.Inode);
        Assert.Same(injected.Inode, upper.Root.Inode!.Lookup("destination")!.Inode);
        Assert.NotNull(root.Lookup("lower"));
    }

    [Fact]
    public void DifferentOverlaySuperblocksAreRejectedBeforeCopyUp()
    {
        var (root, upper) = Mount(LayerNode.File("lower", [42]));
        var (other, _) = Mount(LayerNode.Directory("other"));
        Assert.Equal(-(int)Errno.EXDEV, root.Rename("lower", other, "moved"));
        Assert.Null(upper.Root.Inode!.Lookup("lower"));
        Assert.NotNull(root.Lookup("lower"));
        Assert.Null(other.Lookup("moved"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedWriteOnlyRemovesTheUpperEntryOwnedByTheCopy(bool replace)
    {
        var (root, upper) = Mount(LayerNode.File("lower", [42]));
        var inode = Assert.IsType<OverlayInode>(root.Lookup("lower")!.Inode);
        var replacement = new Dentry(FsName.FromString("lower"), null, upper.Root, upper);
        upper.FailWrite = () =>
        {
            if (!replace) return;
            Assert.Equal(0, upper.Root.Inode!.Unlink("lower"));
            Assert.Equal(0, upper.Root.Inode.Create(replacement, 0x1a4, 0, 0));
        };
        Assert.Equal(-(int)Errno.ENOSPC, inode.CopyUp(null));
        Assert.Null(inode.UpperInode);
        if (replace)
            Assert.Same(replacement.Inode, upper.Root.Inode!.Lookup("lower")!.Inode);
        else
        {
            Assert.Null(upper.Root.Inode!.Lookup("lower"));
            Assert.Equal(0, inode.CopyUp(null));
            Assert.Equal(1UL, inode.UpperInode!.Size);
        }
    }
}
