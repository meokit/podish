using Fiberish.Native;
using Fiberish.VFS;
using Xunit;

namespace Fiberish.Tests.Syscalls;

public partial class FsFdReviewRegressionTests
{
    [Theory]
    [InlineData("replace", -(int)Errno.ENOENT)]
    [InlineData("resize", -(int)Errno.EAGAIN)]
    [InlineData("short", -(int)Errno.EIO)]
    [InlineData("truncate", 0)]
    public async Task PendingCopyUpCannotPublishOverAReplacementOrWinner(string action, int expected)
    {
        var provider = new DeferredLayerContent();
        using var env = new TestEnv(overlay: true, lower: context => MountDeferredSyscallFile(context, provider, 4));
        env.WriteString(PathPtr, "/deferred");
        var fd = await env.Call("SysOpen", PathPtr, (uint)FileFlags.O_RDWR);
        Assert.True(fd >= 0);
        var file = env.Sm.GetFD(fd)!;
        var inode = Assert.IsType<OverlayInode>(file.OpenedInode);
        var root = Assert.IsType<OverlayInode>(env.Sm.Root.Dentry!.Inode);
        var pending = inode.PrepareWriteAsync(env.Task, file);
        Assert.False(pending.IsCompleted);
        Assert.Null(root.UpperInode!.Lookup("deferred"));

        var replacement = -1;
        switch (action)
        {
            case "replace":
                Assert.Equal(0, root.Unlink("deferred"));
                replacement = env.AddFile("deferred", "replacement");
                break;
            case "resize":
                inode.LowerInode!.Size = 5;
                break;
            case "truncate":
                Assert.Equal(0, inode.Truncate(0));
                break;
        }
        provider.Complete(action == "short" ? "DA"u8.ToArray() : "DATA"u8.ToArray());
        Assert.Equal(expected, await pending);
        if (action == "truncate")
        {
            Assert.Equal(0UL, inode.UpperInode!.Size);
            return;
        }
        Assert.Null(inode.UpperInode);
        if (replacement >= 0) Assert.Equal("replacement", env.FileContents(replacement));
        else Assert.Null(root.UpperInode.Lookup("deferred"));
    }

    [Fact]
    public async Task PendingCopyUpFollowsTheRenamedParentWithoutRecreatingItsOldPath()
    {
        var provider = new DeferredLayerContent();
        using var env = new TestEnv(overlay: true, lower: context =>
        {
            var index = new LayerIndex();
            index.AddEntry(new LayerIndexEntry("/old/deferred", InodeType.File, 0x1B6, Size: 4));
            return new LayerFileSystem(memoryContext: context).ReadSuper(new FileSystemType { Name = "layerfs" },
                0, "rename-parent", new LayerMountOptions { Index = index, ContentProvider = provider });
        });
        env.WriteString(PathPtr, "/old/deferred");
        var fd = await env.Call("SysOpen", PathPtr, (uint)FileFlags.O_RDWR);
        Assert.True(fd >= 0);
        var file = env.Sm.GetFD(fd)!;
        var inode = Assert.IsType<OverlayInode>(file.OpenedInode);
        var root = Assert.IsType<OverlayInode>(env.Sm.Root.Dentry!.Inode);
        var pending = inode.PrepareWriteAsync(env.Task, file);
        Assert.False(pending.IsCompleted);
        Assert.Equal(0, root.Rename("old", root, "new"));
        provider.Complete("DATA"u8.ToArray());
        Assert.Equal(0, await pending);
        Assert.Null(root.Lookup("old"));
        Assert.Equal("DATA", env.FileContents(fd));
        Assert.Same(inode.UpperInode, root.UpperInode!.Lookup("new")!.Inode!.Lookup("deferred")!.Inode);
    }
}
