using Fiberish.Syscalls;
using Fiberish.Core;
using Fiberish.VFS;
using Xunit;

namespace Fiberish.Tests.VFS;

public sealed class OverlayOpenFileCheckpointTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WritableOpenFilesRetainUpperIdentityAndRejectUnlink(bool subtree)
    {
        using var source = KernelRuntime.BootstrapBare(false, null, null, initializeVdso: false);
        var devices = source.Syscalls.DeviceNumbers; var memory = source.Syscalls.MemoryContext;
        var layerType = FileSystemRegistry.Get("layerfs")!; var tmpType = FileSystemRegistry.Get("tmpfs")!;
        var overlayType = FileSystemRegistry.Get("overlay")!;
        var index = new LayerIndex(); index.AddEntry(new LayerIndexEntry("/lower", InodeType.File, 420, Size: 3, InlineData: "old"u8.ToArray()));
        var lower = (LayerSuperBlock)layerType.CreateFileSystem(devices, memory).ReadSuper(layerType, 0, "", new LayerMountOptions { Index = index });
        var upper = (TmpfsSuperBlock)tmpType.CreateFileSystem(devices, memory).ReadSuper(tmpType, 0, "", null);
        var upperRoot = upper.Root;
        if (subtree)
        {
            upperRoot = new Dentry(FsName.FromString("upper"), null, upper.Root, upper);
            var work = new Dentry(FsName.FromString("work"), null, upper.Root, upper);
            Assert.Equal(0, upper.Root.Inode!.Mkdir(upperRoot, 493, 0, 0));
            Assert.Equal(0, upper.Root.Inode.Mkdir(work, 493, 0, 0));
        }
        var overlay = (OverlaySuperBlock)overlayType.CreateFileSystem(devices, memory).ReadSuper(overlayType, 0, "", new OverlayMountOptions { Lower = lower, Upper = upper, UpperRoot = upperRoot });
        source.Syscalls.MountRoot(overlay, new Fiberish.Syscalls.SyscallManager.RootMountOptions { Source = "overlay", FsType = "overlay" });
        var dentry = new Dentry(FsName.FromString("state"), null, overlay.Root, overlay);
        Assert.Equal(0, overlay.Root.Inode!.Create(dentry, 420, 0, 0));
        using var open = new LinuxFile(dentry, FileFlags.O_RDWR, source.Syscalls.RootMount);
        Assert.Equal(3, dentry.Inode!.WriteFromHost(null, open, "abc"u8, 0));
        using var second = new LinuxFile(dentry, FileFlags.O_RDWR, source.Syscalls.RootMount);
        PathLocation Resolve(byte[] p) => source.Syscalls.PathWalker.PathWalk(p, p.Length);
        var snapshot = OverlayCheckpoint.Capture(overlay);
        var identity = snapshot.CaptureOpenFile(open, Resolve); var identity2 = snapshot.CaptureOpenFile(second, Resolve);
        Assert.Equal(identity.UpperInodeId, identity2.UpperInodeId);
        Assert.Throws<NotSupportedException>(() => snapshot.CaptureOpenFile(open, _ => default));
        using var lowerFile = new LinuxFile(overlay.Root.Inode.Lookup("lower")!, FileFlags.O_RDONLY, source.Syscalls.RootMount);
        Assert.Throws<NotSupportedException>(() => snapshot.CaptureOpenFile(lowerFile, Resolve));
        Assert.Equal(0, overlay.Root.Inode.Unlink("state"u8));
        Assert.Throws<NotSupportedException>(() => snapshot.CaptureOpenFile(open, Resolve));
        using var target = KernelRuntime.BootstrapBare(false, null, null, initializeVdso: false);
        var targetLower = (LayerSuperBlock)layerType.CreateFileSystem(target.Syscalls.DeviceNumbers, target.Syscalls.MemoryContext)
            .ReadSuper(layerType, 0, "", new LayerMountOptions { Index = index });
        snapshot = System.Text.Json.JsonSerializer.Deserialize<OverlayCheckpoint>(System.Text.Json.JsonSerializer.Serialize(snapshot))!;
        identity = System.Text.Json.JsonSerializer.Deserialize<OverlayCheckpointFileIdentity>(System.Text.Json.JsonSerializer.Serialize(identity))!;
        using var restored = snapshot.Restore([targetLower], overlayType, tmpType, target.Syscalls.DeviceNumbers, target.Syscalls.MemoryContext);
        target.Syscalls.MountRoot(restored.SuperBlock, new Fiberish.Syscalls.SyscallManager.RootMountOptions { Source = "overlay", FsType = "overlay" });
        var path = restored.ResolveOpenFile(identity);
        using var reopened = new LinuxFile(path, FileFlags.O_RDWR, target.Syscalls.RootMount);
        restored.VerifyOpenFile(reopened, identity);
        var bytes = new byte[3]; Assert.Equal(3, reopened.OpenedInode!.ReadToHost(null, reopened, bytes, 0));
        Assert.Equal("abc"u8.ToArray(), bytes);
        var bad = new OverlayCheckpointFileIdentity { UpperInodeId = identity.UpperInodeId + 1, Path = identity.Path };
        Assert.Throws<InvalidDataException>(() => restored.ResolveOpenFile(bad));
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DetachedUpperOpenKeepsOldContentsAndSharesBacking(bool keepAnotherLink)
    {
        using var source = KernelRuntime.BootstrapBare(false, null, null, initializeVdso: false);
        var layerType = FileSystemRegistry.Get("layerfs")!; var tmpType = FileSystemRegistry.Get("tmpfs")!;
        var overlayType = FileSystemRegistry.Get("overlay")!; var index = new LayerIndex();
        var lower = (LayerSuperBlock)layerType.CreateFileSystem(source.Syscalls.DeviceNumbers, source.Syscalls.MemoryContext)
            .ReadSuper(layerType, 0, "", new LayerMountOptions { Index = index });
        var upper = tmpType.CreateFileSystem(source.Syscalls.DeviceNumbers, source.Syscalls.MemoryContext).ReadSuper(tmpType, 0, "", null);
        var overlay = (OverlaySuperBlock)overlayType.CreateFileSystem(source.Syscalls.DeviceNumbers, source.Syscalls.MemoryContext)
            .ReadSuper(overlayType, 0, "", new OverlayMountOptions { Lower = lower, Upper = upper });
        source.Syscalls.MountRoot(overlay, new SyscallManager.RootMountOptions { Source = "overlay", FsType = "overlay" });
        var old = new Dentry(FsName.FromString("state"), null, overlay.Root, overlay);
        Assert.Equal(0, overlay.Root.Inode!.Create(old, 420, 0, 0));
        using var opened = new LinuxFile(old, FileFlags.O_RDWR, source.Syscalls.RootMount);
        Assert.Equal(3, opened.OpenedInode!.WriteFromHost(null, opened, "old"u8, 0));
        if (keepAnotherLink)
        {
            var alias = new Dentry(FsName.FromString("other-link"), null, overlay.Root, overlay);
            Assert.Equal(0, overlay.Root.Inode.Link(alias, old.Inode!));
        }
        Assert.Equal(0, overlay.Root.Inode.Unlink("state"));
        var pinned = OverlayCheckpoint.GetPinnedUpperForCheckpoint(opened, overlay);
        Assert.Equal(keepAnotherLink ? 1 : 0, pinned.LinkCount);
        var replacement = new Dentry(FsName.FromString("state"), null, overlay.Root, overlay);
        Assert.Equal(0, overlay.Root.Inode.Create(replacement, 420, 0, 0));
        using var replacementFile = new LinuxFile(replacement, FileFlags.O_RDWR, source.Syscalls.RootMount);
        Assert.Equal(3, replacementFile.OpenedInode!.WriteFromHost(null, replacementFile, "new"u8, 0));
        var snapshot = OverlayCheckpoint.Capture(overlay, [pinned]);
        var identity = snapshot.CapturePinnedUpper(opened);
        var captureGraph = new FileGraphCaptureContext(_ => "/state", null, source.Syscalls, snapshot);
        var fileId = captureGraph.Capture(opened);
        var graphSnapshot = System.Text.Json.JsonSerializer.Deserialize<FileGraphSnapshot>(
            System.Text.Json.JsonSerializer.Serialize(captureGraph.Snapshot))!;
        using var target = KernelRuntime.BootstrapBare(false, null, null, initializeVdso: false);
        var targetLower = (LayerSuperBlock)layerType.CreateFileSystem(target.Syscalls.DeviceNumbers, target.Syscalls.MemoryContext)
            .ReadSuper(layerType, 0, "", new LayerMountOptions { Index = index });
        using var restored = snapshot.Restore([targetLower], overlayType, tmpType, target.Syscalls.DeviceNumbers, target.Syscalls.MemoryContext);
        target.Syscalls.MountRoot(restored.SuperBlock, new SyscallManager.RootMountOptions { Source = "overlay", FsType = "overlay" });
        var stale = restored.CreatePinnedUpperDentry(identity, FsName.FromString("state"), restored.SuperBlock.Root);
        var stale2 = restored.CreatePinnedUpperDentry(identity, FsName.FromString("state"), restored.SuperBlock.Root);
        Assert.Same(stale.Inode, stale2.Inode);
        using var first = new LinuxFile(stale, FileFlags.O_RDWR, target.Syscalls.RootMount);
        using var second = new LinuxFile(stale2, FileFlags.O_RDWR, target.Syscalls.RootMount);
        using var current = new LinuxFile(restored.SuperBlock.Root.Inode!.Lookup("state")!, FileFlags.O_RDONLY, target.Syscalls.RootMount);
        var bytes = new byte[3];
        Assert.Equal(3, first.OpenedInode!.ReadToHost(null, first, bytes, 0)); Assert.Equal("old"u8.ToArray(), bytes);
        Assert.Equal(3, current.OpenedInode!.ReadToHost(null, current, bytes, 0)); Assert.Equal("new"u8.ToArray(), bytes);
        Assert.Equal(3, first.OpenedInode.WriteFromHost(null, first, "one"u8, 0));
        Assert.Equal(3, second.OpenedInode!.ReadToHost(null, second, bytes, 0)); Assert.Equal("one"u8.ToArray(), bytes);
        Assert.Equal(3, current.OpenedInode.ReadToHost(null, current, bytes, 0)); Assert.Equal("new"u8.ToArray(), bytes);
        Assert.Throws<InvalidDataException>(() => restored.CreatePinnedUpperDentry(new OverlayPinnedUpperIdentity { UpperInodeId = ulong.MaxValue }, FsName.FromString("bad"), restored.SuperBlock.Root));
        using var graph = new FileGraphRestoreContext(graphSnapshot,
            e => target.Syscalls.PathWalk(e.GuestPath), target.Syscalls, null, null, restored);
        using var graphFile = graph.GetOwnedReference(fileId);
        Assert.Equal(3, graphFile.OpenedInode!.ReadToHost(null, graphFile, bytes, 0));
        Assert.Equal("one"u8.ToArray(), bytes);
        Assert.Equal(3, current.OpenedInode.ReadToHost(null, current, bytes, 0)); Assert.Equal("new"u8.ToArray(), bytes);
    }

    [Fact]
    public void HistoricalParentRestoresThroughCanonicalRenamedDirectory()
    {
        using var source = KernelRuntime.BootstrapBare(false, null, null, initializeVdso: false);
        var layerType = FileSystemRegistry.Get("layerfs")!; var tmpType = FileSystemRegistry.Get("tmpfs")!;
        var overlayType = FileSystemRegistry.Get("overlay")!; var index = new LayerIndex();
        var lower = (LayerSuperBlock)layerType.CreateFileSystem(source.Syscalls.DeviceNumbers, source.Syscalls.MemoryContext)
            .ReadSuper(layerType, 0, "", new LayerMountOptions { Index = index });
        var upper = tmpType.CreateFileSystem(source.Syscalls.DeviceNumbers, source.Syscalls.MemoryContext).ReadSuper(tmpType, 0, "", null);
        var overlay = (OverlaySuperBlock)overlayType.CreateFileSystem(source.Syscalls.DeviceNumbers, source.Syscalls.MemoryContext)
            .ReadSuper(overlayType, 0, "", new OverlayMountOptions { Lower = lower, Upper = upper });
        source.Syscalls.MountRoot(overlay, new SyscallManager.RootMountOptions { Source = "overlay", FsType = "overlay" });
        var root = overlay.Root.Inode!;
        var dir = new Dentry("old-dir", null, overlay.Root, overlay); Assert.Equal(0, root.Mkdir(dir, 493, 0, 0));
        var old = new Dentry("file", null, dir, overlay); Assert.Equal(0, dir.Inode!.Create(old, 420, 0, 0));
        var historicalParent = new Dentry("old-dir", dir.Inode, overlay.Root, overlay);
        var historicalFile = new Dentry("file", old.Inode, historicalParent, overlay);
        using var open = new LinuxFile(historicalFile, FileFlags.O_RDWR, source.Syscalls.RootMount);
        Assert.Equal(3, open.OpenedInode!.WriteFromHost(null, open, "old"u8, 0));
        Assert.Equal(0, root.Rename("old-dir", root, "moved-dir"));
        var replacementDir = new Dentry("old-dir", null, overlay.Root, overlay); Assert.Equal(0, root.Mkdir(replacementDir, 493, 0, 0));
        var replacement = new Dentry("file", null, replacementDir, overlay); Assert.Equal(0, replacementDir.Inode!.Create(replacement, 420, 0, 0));
        using var newFile = new LinuxFile(replacement, FileFlags.O_RDWR, source.Syscalls.RootMount);
        Assert.Equal(3, newFile.OpenedInode!.WriteFromHost(null, newFile, "new"u8, 0));
        var snapshot = OverlayCheckpoint.Capture(overlay);
        var capture = new FileGraphCaptureContext(_ => "/old-dir/file", null, source.Syscalls, snapshot);
        var id = capture.Capture(open); var state = capture.Snapshot;
        Assert.NotNull(state.Descriptions[id].PinnedOverlay!.HistoricalParents);
        var movedSource = root.Lookup("moved-dir")!;
        Assert.Equal(0, movedSource.Inode!.Unlink("file"));
        Assert.Equal(0, root.Rmdir("moved-dir"));
        var detachedUpper = OverlayCheckpoint.GetPinnedUpperForCheckpoint(open, overlay);
        var detachedSnapshot = OverlayCheckpoint.Capture(overlay, [detachedUpper]);
        var detachedGraph = new FileGraphCaptureContext(_ => "/old-dir/file", null, source.Syscalls, detachedSnapshot);
        Assert.Throws<NotSupportedException>(() => detachedGraph.Capture(open));
        using var target = KernelRuntime.BootstrapBare(false, null, null, initializeVdso: false);
        var targetLower = (LayerSuperBlock)layerType.CreateFileSystem(target.Syscalls.DeviceNumbers, target.Syscalls.MemoryContext)
            .ReadSuper(layerType, 0, "", new LayerMountOptions { Index = index });
        using var restored = snapshot.Restore([targetLower], overlayType, tmpType, target.Syscalls.DeviceNumbers, target.Syscalls.MemoryContext);
        target.Syscalls.MountRoot(restored.SuperBlock, new SyscallManager.RootMountOptions { Source = "overlay", FsType = "overlay" });
        using var graph = new FileGraphRestoreContext(state, e => target.Syscalls.PathWalk(e.GuestPath), target.Syscalls, null, null, restored);
        using var reopened = graph.GetOwnedReference(id);
        var data = new byte[3]; Assert.Equal(3, reopened.OpenedInode!.ReadToHost(null, reopened, data, 0)); Assert.Equal("old"u8.ToArray(), data);
        Assert.Equal("/old-dir/file", target.Syscalls.GetAbsolutePath(reopened.LivePath));
        var moved = target.Syscalls.PathWalk("/moved-dir");
        Assert.Same(((OverlayInode)moved.Dentry!.Inode!).UpperInode, ((OverlayInode)reopened.Dentry.Parent!.Inode!).UpperInode);
        Assert.NotSame(((OverlayInode)target.Syscalls.PathWalk("/old-dir").Dentry!.Inode!).UpperInode, ((OverlayInode)reopened.Dentry.Parent.Inode!).UpperInode);
        using var current = new LinuxFile(target.Syscalls.PathWalk("/old-dir/file"), FileFlags.O_RDONLY);
        Assert.Equal(3, current.OpenedInode!.ReadToHost(null, current, data, 0)); Assert.Equal("new"u8.ToArray(), data);
    }

    [Fact]
    public void BindAliasRequiresSameUpperBackingAndMountedPathOnCaptureAndRestore()
    {
        using var source = KernelRuntime.BootstrapBare(false, null, null, initializeVdso: false);
        var layerType = FileSystemRegistry.Get("layerfs")!; var tmpType = FileSystemRegistry.Get("tmpfs")!;
        var overlayType = FileSystemRegistry.Get("overlay")!;
        var index = new LayerIndex();
        index.AddEntry(new LayerIndexEntry("/base", InodeType.Directory, 493));
        index.AddEntry(new LayerIndexEntry("/alias", InodeType.Directory, 493));
        var lower = (LayerSuperBlock)layerType.CreateFileSystem(source.Syscalls.DeviceNumbers, source.Syscalls.MemoryContext)
            .ReadSuper(layerType, 0, "", new LayerMountOptions { Index = index });
        var upper = tmpType.CreateFileSystem(source.Syscalls.DeviceNumbers, source.Syscalls.MemoryContext).ReadSuper(tmpType, 0, "", null);
        var overlay = (OverlaySuperBlock)overlayType.CreateFileSystem(source.Syscalls.DeviceNumbers, source.Syscalls.MemoryContext)
            .ReadSuper(overlayType, 0, "", new OverlayMountOptions { Lower = lower, Upper = upper });
        source.Syscalls.MountRoot(overlay, new SyscallManager.RootMountOptions { Source = "overlay", FsType = "overlay" });
        var baseDir = overlay.Root.Inode!.Lookup("base")!;
        var file = new Dentry(FsName.FromString("state"), null, baseDir, overlay);
        var other = new Dentry(FsName.FromString("other"), null, baseDir, overlay);
        Assert.Equal(0, baseDir.Inode!.Create(file, 420, 0, 0));
        Assert.Equal(0, baseDir.Inode.Create(other, 420, 0, 0));
        var hardlink = new Dentry(FsName.FromString("hardlink"), null, baseDir, overlay);
        Assert.Equal(0, baseDir.Inode.Link(hardlink, file.Inode!));
        void BindAlias(KernelRuntime runtime)
        {
            var root = runtime.Syscalls.RootMount!;
            var from = root.Root.Inode!.Lookup("base")!; var to = root.Root.Inode.Lookup("alias")!;
            runtime.Syscalls.RegisterMount(new Mount(root.SB, from) { Source = "overlay", FsType = "overlay" }, root, to);
        }
        PathLocation Resolve(KernelRuntime runtime, byte[] path) => runtime.Syscalls.PathWalker.PathWalk(path, path.Length);
        BindAlias(source);
        var aliasPath = "/alias/state"u8.ToArray();
        using var opened = new LinuxFile(Resolve(source, aliasPath), FileFlags.O_RDWR);
        Assert.Equal(3, opened.OpenedInode!.WriteFromHost(null, opened, "abc"u8, 0));
        var snapshot = OverlayCheckpoint.Capture(overlay);
        var identity = snapshot.CaptureOpenFile(opened, aliasPath, p => Resolve(source, p));
        Assert.Equal(aliasPath, identity.GuestPath);
        Assert.Equal(new[] { "base", "state" }, identity.Path.Select(System.Text.Encoding.UTF8.GetString));
        Assert.Throws<NotSupportedException>(() => snapshot.CaptureOpenFile(opened, "/alias/other"u8.ToArray(), p => Resolve(source, p)));
        Assert.Throws<NotSupportedException>(() => snapshot.CaptureOpenFile(opened, "/alias/hardlink"u8.ToArray(), p => Resolve(source, p)));
        Assert.Throws<NotSupportedException>(() => snapshot.CaptureOpenFile(opened, "/base/state"u8.ToArray(), p => Resolve(source, p)));
        using var target = KernelRuntime.BootstrapBare(false, null, null, initializeVdso: false);
        var targetLower = (LayerSuperBlock)layerType.CreateFileSystem(target.Syscalls.DeviceNumbers, target.Syscalls.MemoryContext)
            .ReadSuper(layerType, 0, "", new LayerMountOptions { Index = index });
        identity = System.Text.Json.JsonSerializer.Deserialize<OverlayCheckpointFileIdentity>(System.Text.Json.JsonSerializer.Serialize(identity))!;
        using var staged = snapshot.Restore([targetLower], overlayType, tmpType, target.Syscalls.DeviceNumbers, target.Syscalls.MemoryContext);
        target.Syscalls.MountRoot(staged.SuperBlock, new SyscallManager.RootMountOptions { Source = "overlay", FsType = "overlay" });
        BindAlias(target);
        using var reopened = new LinuxFile(Resolve(target, identity.GuestPath), FileFlags.O_RDWR);
        staged.VerifyOpenFile(reopened, identity, p => Resolve(target, p));
        var data = new byte[3]; Assert.Equal(3, reopened.OpenedInode!.ReadToHost(null, reopened, data, 0)); Assert.Equal("abc"u8.ToArray(), data);
        using var wrongMount = new LinuxFile(Resolve(target, "/base/state"u8.ToArray()), FileFlags.O_RDWR);
        Assert.Throws<InvalidDataException>(() => staged.VerifyOpenFile(wrongMount, identity, p => Resolve(target, p)));
        identity.GuestPath = "/alias/other"u8.ToArray();
        Assert.Throws<InvalidDataException>(() => staged.VerifyOpenFile(reopened, identity, p => Resolve(target, p)));
        identity.GuestPath = "/alias/hardlink"u8.ToArray();
        Assert.Throws<InvalidDataException>(() => staged.VerifyOpenFile(reopened, identity, p => Resolve(target, p)));
    }

}
