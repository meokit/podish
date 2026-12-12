using Fiberish.Core;
using Fiberish.Syscalls;
using Fiberish.VFS;
using Xunit;

namespace Fiberish.Tests.VFS;

public sealed class DirectoryCheckpointTests
{
    private static LayerIndex MakeIndex()
    {
        var index = new LayerIndex();
        index.AddEntry(new LayerIndexEntry("/base", InodeType.Directory, 493));
        index.AddEntry(new LayerIndexEntry("/alias", InodeType.Directory, 493));
        return index;
    }

    private static LayerSuperBlock Layer(KernelRuntime runtime, LayerIndex index)
    {
        var type = FileSystemRegistry.Get("layerfs")!;
        return (LayerSuperBlock)type.CreateFileSystem(runtime.Syscalls.DeviceNumbers, runtime.Syscalls.MemoryContext)
            .ReadSuper(type, 0, "", new LayerMountOptions { Index = index });
    }

    private static void MountRoot(KernelRuntime runtime, SuperBlock sb, string type) =>
        runtime.Syscalls.MountRoot(sb, new SyscallManager.RootMountOptions { FsType = type, Source = type });

    private static void Alias(KernelRuntime runtime)
    {
        var root = runtime.Syscalls.RootMount!;
        var baseDir = root.Root.Inode!.Lookup("base")!;
        var point = root.Root.Inode.Lookup("alias")!;
        var alias = new Mount(root.SB, baseDir) { FsType = root.FsType, Source = root.Source };
        runtime.Syscalls.RegisterMount(alias, root, point);
    }

    private static PathLocation Resolve(KernelRuntime runtime, byte[] path) => runtime.Syscalls.PathWalker.PathWalk(path, path.Length);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OverlayDirectoriesRestoreIdentityThroughBindAlias(bool pathOnly)
    {
        using var source = KernelRuntime.BootstrapBare(false, null, null, initializeVdso: false);
        var index = MakeIndex(); var lower = Layer(source, index);
        var tmpType = FileSystemRegistry.Get("tmpfs")!; var overlayType = FileSystemRegistry.Get("overlay")!;
        var upper = tmpType.CreateFileSystem(source.Syscalls.DeviceNumbers, source.Syscalls.MemoryContext).ReadSuper(tmpType, 0, "", null);
        var overlay = (OverlaySuperBlock)overlayType.CreateFileSystem(source.Syscalls.DeviceNumbers, source.Syscalls.MemoryContext)
            .ReadSuper(overlayType, 0, "", new OverlayMountOptions { Lower = lower, Upper = upper });
        MountRoot(source, overlay, "overlay"); Alias(source);
        var upperOnly = new Dentry(FsName.FromString("newdir"), null, overlay.Root, overlay);
        Assert.Equal(0, overlay.Root.Inode!.Mkdir(upperOnly, 493, 0, 0));
        var location = Resolve(source, "/alias"u8.ToArray());
        using var opened = new LinuxFile(location, pathOnly ? FileFlags.O_PATH : FileFlags.O_RDONLY);
        var checkpoint = OverlayCheckpoint.Capture(overlay);
        var identity = checkpoint.CaptureOpenDirectory(opened, "/alias"u8.ToArray(), p => Resolve(source, p));
        Assert.Null(identity.UpperInodeId); Assert.Single(identity.Lowers);
        using var sourceUpper = new LinuxFile(Resolve(source, "/newdir"u8.ToArray()), pathOnly ? FileFlags.O_PATH : FileFlags.O_RDONLY);
        var upperIdentity = checkpoint.CaptureOpenDirectory(sourceUpper, "/newdir"u8.ToArray(), p => Resolve(source, p));
        Assert.NotNull(upperIdentity.UpperInodeId); Assert.Empty(upperIdentity.Lowers);
        using var sourceRoot = new LinuxFile(Resolve(source, "/"u8.ToArray()), pathOnly ? FileFlags.O_PATH : FileFlags.O_RDONLY);
        var rootIdentity = checkpoint.CaptureOpenDirectory(sourceRoot, "/"u8.ToArray(), p => Resolve(source, p));
        Assert.NotNull(rootIdentity.UpperInodeId); Assert.Single(rootIdentity.Lowers);
        opened.Position = 1;
        Assert.Throws<NotSupportedException>(() => checkpoint.CaptureOpenDirectory(opened, "/alias"u8.ToArray(), p => Resolve(source, p)));
        opened.Position = 0;
        using var target = KernelRuntime.BootstrapBare(false, null, null, initializeVdso: false);
        var targetLower = Layer(target, index);
        checkpoint = System.Text.Json.JsonSerializer.Deserialize<OverlayCheckpoint>(System.Text.Json.JsonSerializer.Serialize(checkpoint))!;
        identity = System.Text.Json.JsonSerializer.Deserialize<OverlayCheckpointDirectoryIdentity>(System.Text.Json.JsonSerializer.Serialize(identity))!;
        using var staged = checkpoint.Restore([targetLower], overlayType, tmpType, target.Syscalls.DeviceNumbers, target.Syscalls.MemoryContext);
        MountRoot(target, staged.SuperBlock, "overlay"); Alias(target);
        var reopened = Resolve(target, identity.GuestPath);
        using var file = new LinuxFile(reopened, pathOnly ? FileFlags.O_PATH : FileFlags.O_RDONLY);
        staged.VerifyOpenDirectory(file, identity, p => Resolve(target, p));
        using var targetUpper = new LinuxFile(Resolve(target, "/newdir"u8.ToArray()), pathOnly ? FileFlags.O_PATH : FileFlags.O_RDONLY);
        staged.VerifyOpenDirectory(targetUpper, upperIdentity, p => Resolve(target, p));
        using var targetRoot = new LinuxFile(Resolve(target, "/"u8.ToArray()), pathOnly ? FileFlags.O_PATH : FileFlags.O_RDONLY);
        staged.VerifyOpenDirectory(targetRoot, rootIdentity, p => Resolve(target, p));
        identity.Lowers[0].Path = "/alias";
        Assert.Throws<InvalidDataException>(() => staged.VerifyOpenDirectory(file, identity, p => Resolve(target, p)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ImmutableLayerDirectoryValidatesPathAndBindMount(bool pathOnly)
    {
        using var source = KernelRuntime.BootstrapBare(false, null, null, initializeVdso: false);
        var index = MakeIndex(); MountRoot(source, Layer(source, index), "layerfs"); Alias(source);
        using var opened = new LinuxFile(Resolve(source, "/alias"u8.ToArray()), pathOnly ? FileFlags.O_PATH : FileFlags.O_RDONLY);
        var record = LayerDirectoryCheckpoint.Capture(opened, "/alias"u8.ToArray(), p => Resolve(source, p), OverlayCheckpoint.LayerDigest);
        using var target = KernelRuntime.BootstrapBare(false, null, null, initializeVdso: false);
        MountRoot(target, Layer(target, index), "layerfs"); Alias(target);
        using var reopened = new LinuxFile(Resolve(target, record.GuestPath), pathOnly ? FileFlags.O_PATH : FileFlags.O_RDONLY);
        record.Verify(reopened, p => Resolve(target, p), OverlayCheckpoint.LayerDigest);
        record.LayerPath = "/alias";
        Assert.Throws<InvalidDataException>(() => record.Verify(reopened, p => Resolve(target, p), OverlayCheckpoint.LayerDigest));
    }
}
