using Fiberish.Syscalls;
using Fiberish.VFS;
using Xunit;

namespace Fiberish.Tests.VFS;

public sealed class OverlayCheckpointTests
{
    [Fact]
    public void InotifyOverlayDirectoryWatchesRestoreThroughBindAliasAndUpper()
    {
        using var source = Fiberish.Core.KernelRuntime.BootstrapBare(false, null, null, initializeVdso: false);
        using var sourceScheduler = new Fiberish.Core.KernelScheduler();
        var sys = source.Syscalls;
        var layerType = FileSystemRegistry.Get("layerfs")!;
        var tmpType = FileSystemRegistry.Get("tmpfs")!;
        var overlayType = FileSystemRegistry.Get("overlay")!;
        var index = new LayerIndex();
        index.AddEntry(new LayerIndexEntry("/watched", InodeType.Directory, 493));
        index.AddEntry(new LayerIndexEntry("/alias", InodeType.Directory, 493));
        var lower = (LayerSuperBlock)layerType.CreateFileSystem(sys.DeviceNumbers, sys.MemoryContext)
            .ReadSuper(layerType, 0, "", new LayerMountOptions { Index = index });
        var upper = (TmpfsSuperBlock)tmpType.CreateFileSystem(sys.DeviceNumbers, sys.MemoryContext)
            .ReadSuper(tmpType, 0, "", null);
        var overlay = (OverlaySuperBlock)overlayType.CreateFileSystem(sys.DeviceNumbers, sys.MemoryContext)
            .ReadSuper(overlayType, 0, "", new OverlayMountOptions { Lower = lower, Upper = upper });
        sys.MountRoot(overlay, new SyscallManager.RootMountOptions { Source = "overlay", FsType = "overlay" });
        var created = new Dentry(FsName.FromString("upper-dir"), null, overlay.Root, overlay);
        Assert.Equal(0, overlay.Root.Inode!.Mkdir(created, 493, 0, 0));
        var baseline = sys.CaptureCheckpointMountBaseline();
        var watched = sys.PathWalk("/watched");
        var bind = sys.RootMount!.Clone(watched.Dentry!);
        bind.Source = "/watched"; bind.FsType = "none";
        var aliasPoint = sys.PathWalk("/alias");
        sys.RegisterMount(bind, aliasPoint.Mount, aliasPoint.Dentry!);
        var alias = sys.PathWalk("/alias");
        var upperLocation = sys.PathWalk("/upper-dir");
        var inotify = new InotifyInode(0, sys.MemfdSuperBlock);
        var inotifyFile = new LinuxFile(new Dentry(FsName.FromString("inotify"), inotify, null, sys.MemfdSuperBlock),
            FileFlags.O_RDONLY | FileFlags.O_NONBLOCK, sys.AnonMount);
        Assert.Equal(1, inotify.AddWatch(Fiberish.Native.LinuxConstants.IN_CREATE, true, alias.Dentry!.Inode!.SuperBlock,
            alias.Dentry.Inode.Ino, alias.Dentry.Inode, alias.Dentry, alias.Mount));
        Assert.Equal(2, inotify.AddWatch(Fiberish.Native.LinuxConstants.IN_CREATE, true, upperLocation.Dentry!.Inode!.SuperBlock,
            upperLocation.Dentry.Inode.Ino, upperLocation.Dentry.Inode, upperLocation.Dentry, upperLocation.Mount));
        InotifyEvents.Raise(alias.Dentry.Inode, Fiberish.Native.LinuxConstants.IN_CREATE, "before");
        var mounts = sys.CaptureCheckpointDynamicMounts(baseline);
        var overlayState = OverlayCheckpoint.Capture(overlay);
        var graph = new FileGraphCaptureContext(_ => throw new InvalidOperationException(), mounts, sys, overlayState);
        var fd = graph.Capture(inotifyFile);
        var json = System.Text.Json.JsonSerializer.Serialize(graph.Snapshot);
        var graphState = System.Text.Json.JsonSerializer.Deserialize<FileGraphSnapshot>(json)!;
        sys.UnregisterMount(bind);
        var detachedGraph = new FileGraphCaptureContext(_ => throw new InvalidOperationException(), mounts, sys, overlayState);
        Assert.Throws<NotSupportedException>(() => detachedGraph.Capture(inotifyFile));

        using var target = Fiberish.Core.KernelRuntime.BootstrapBare(false, null, null, initializeVdso: false);
        using var targetScheduler = new Fiberish.Core.KernelScheduler();
        var targetLower = (LayerSuperBlock)layerType.CreateFileSystem(target.Syscalls.DeviceNumbers, target.MemoryContext)
            .ReadSuper(layerType, 0, "", new LayerMountOptions { Index = index });
        using var restoredOverlay = overlayState.Restore([targetLower], overlayType, tmpType,
            target.Syscalls.DeviceNumbers, target.MemoryContext);
        target.Syscalls.MountRoot(restoredOverlay.SuperBlock,
            new SyscallManager.RootMountOptions { Source = "overlay", FsType = "overlay" });
        var targetBaseline = target.Syscalls.CaptureCheckpointMountBaseline();
        using var restoredMounts = target.Syscalls.RestoreCheckpointDynamicMounts(targetBaseline, mounts);
        using var restoredGraph = new FileGraphRestoreContext(graphState, _ => throw new InvalidOperationException(),
            target.Syscalls, targetScheduler, restoredMounts, restoredOverlay);
        var restoredFile = restoredGraph.GetOwnedReference(fd);
        restoredGraph.RestoreFileState();
        var restored = Assert.IsType<InotifyInode>(restoredFile.OpenedInode);
        var buffer = new byte[128];
        Assert.Equal(24, restored.ReadToHost(null, restoredFile, buffer, 0));
        Assert.Equal(1, System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(buffer));
        Assert.Equal(-(int)Fiberish.Native.Errno.EAGAIN, restored.ReadToHost(null, restoredFile, buffer, 0));
        InotifyEvents.Raise(target.Syscalls.PathWalk("/watched").Dentry!.Inode, Fiberish.Native.LinuxConstants.IN_CREATE, "after");
        Assert.Equal(24, restored.ReadToHost(null, restoredFile, buffer, 0));
        Assert.Equal(1, System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(buffer));
        InotifyEvents.Raise(target.Syscalls.PathWalk("/upper-dir").Dentry!.Inode, Fiberish.Native.LinuxConstants.IN_CREATE, "new");
        Assert.Equal(20, restored.ReadToHost(null, restoredFile, buffer, 0));
        Assert.Equal(2, System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(buffer));
        var malformed = System.Text.Json.JsonSerializer.Deserialize<FileGraphSnapshot>(json)!;
        malformed.InotifyDevices[fd].Watches.Single(watch => watch.Descriptor == 1).OverlayDirectory!.GuestPath = "/upper-dir"u8.ToArray();
        Assert.Throws<InvalidDataException>(() => new FileGraphRestoreContext(malformed, _ => throw new InvalidOperationException(),
            target.Syscalls, targetScheduler, restoredMounts, restoredOverlay));
        inotifyFile.Close();
        restoredFile.Close();
    }

    [Fact]
    public void RestoresUpperWhiteoutsOpaqueAndVerifiesLowerBytes()
    {
        using var runtime = Fiberish.Core.KernelRuntime.BootstrapBare(false, null, null, initializeVdso: false);
        var devices = new DeviceNumberManager();
        var memory = runtime.MemoryContext;
        var layerType = FileSystemRegistry.Get("layerfs")!;
        var tmpType = FileSystemRegistry.Get("tmpfs")!;
        var overlayType = FileSystemRegistry.Get("overlay")!;
        var data = "lower"u8.ToArray();
        var index = new LayerIndex();
        index.AddEntry(new LayerIndexEntry("/removed", InodeType.File, 420, Size: (ulong)data.Length, InlineData: data));
        index.AddEntry(new LayerIndexEntry("/dir", InodeType.Directory, 493));
        index.AddEntry(new LayerIndexEntry("/dir/hidden", InodeType.File, 420, Size: (ulong)data.Length, InlineData: data));
        index.AddEntry(new LayerIndexEntry("/stable", InodeType.File, 420, Size: (ulong)data.Length, InlineData: data));
        index.AddEntry(new LayerIndexEntry("/same-bytes", InodeType.File, 420, Size: (ulong)data.Length, InlineData: data));
        var lower = (LayerSuperBlock)layerType.CreateFileSystem(devices, memory).ReadSuper(layerType, 0, "", new LayerMountOptions { Index = index });
        var upper = (TmpfsSuperBlock)tmpType.CreateFileSystem(devices, memory).ReadSuper(tmpType, 0, "", null);
        var upperDir = new Dentry(FsName.FromString("upper"), null, upper.Root, upper);
        var workDir = new Dentry(FsName.FromString("work"), null, upper.Root, upper);
        Assert.Equal(0, upper.Root.Inode!.Mkdir(upperDir, 493, 0, 0));
        Assert.Equal(0, upper.Root.Inode.Mkdir(workDir, 493, 0, 0));
        var overlay = (OverlaySuperBlock)overlayType.CreateFileSystem(devices, memory).ReadSuper(overlayType, 0, "", new OverlayMountOptions { Lower = lower, Upper = upper, UpperRoot = upperDir });
        var root = overlay.Root.Inode!;
        var removed = root.Lookup("removed")!;
        Assert.Equal(0, root.Unlink(removed.Name.Bytes));
        Assert.Null(root.Lookup("removed"));
        var dir = root.Lookup("dir")!;
        overlay.MarkOpaque(new InodeKey(dir.Inode!.Dev, dir.Inode.Ino));
        var created = new Dentry(FsName.FromString("created"), null, overlay.Root, overlay);
        Assert.Equal(0, root.Create(created, 420, 0, 0));
        using var opened = new LinuxFile(new PathLocation(root.Lookup("stable")!, new Mount(overlay, overlay.Root)),
            FileFlags.O_RDONLY) { Position = 3 };
        var capture = new FileGraphCaptureContext(_ => "/stable");
        int description = capture.Capture(opened);
        var state = OverlayCheckpoint.Capture(overlay);
        state = System.Text.Json.JsonSerializer.Deserialize<OverlayCheckpoint>(System.Text.Json.JsonSerializer.Serialize(state))!;
        using var restored = state.Restore([lower], overlayType, tmpType, devices, memory);
        Assert.Null(restored.SuperBlock.Root.Inode!.Lookup("removed"));
        Assert.NotNull(restored.SuperBlock.Root.Inode.Lookup("created"));
        Assert.NotNull(restored.Upper.SuperBlock.Root.Inode!.Lookup("work"));
        Assert.NotNull(restored.Upper.SuperBlock.Root.Inode.Lookup("upper")!.Inode!.Lookup("created"));
        Assert.Null(restored.SuperBlock.Root.Inode.Lookup("dir")!.Inode!.Lookup("hidden"));
        var destination = new Mount(restored.SuperBlock, restored.SuperBlock.Root);
        var restoredRoot = restored.SuperBlock.Root.Inode;
        using (var graph = new FileGraphRestoreContext(capture.Snapshot,
                   entry => new PathLocation(restoredRoot.Lookup(entry.GuestPath[1..])!, destination)))
        using (var file = graph.GetOwnedReference(description))
        {
            Assert.Equal(3, file.Position);
            Assert.IsType<OverlayInode>(file.OpenedInode);
        }
        using (var graph = new FileGraphRestoreContext(capture.Snapshot,
                   _ => new PathLocation(restoredRoot.Lookup("same-bytes")!, destination)))
            Assert.Throws<InvalidDataException>(() => graph.GetOwnedReference(description));
        // The upper also contains the 0/0 character-device whiteout.
        foreach (var record in state.Directories) record.Whiteouts.Clear();
        using var encoded = state.Restore([lower], overlayType, tmpType, devices, memory);
        Assert.Null(encoded.SuperBlock.Root.Inode!.Lookup("removed"));
        data[0] ^= 1;
        Assert.Throws<InvalidDataException>(() => state.Restore([lower], overlayType, tmpType, devices, memory));
    }
}
