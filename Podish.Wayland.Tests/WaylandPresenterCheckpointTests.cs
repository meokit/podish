using Podish.Cli.Wayland;
using Fiberish.Core;
using Fiberish.VFS;
using Podish.Display;
using Xunit;

namespace Podish.Wayland.Tests;

public sealed class WaylandPresenterCheckpointTests
{
    [Fact]
    public void RetainedPixelsMatchUploadedBytesAfterSourceChanges()
    {
        using var runtime = KernelRuntime.BootstrapBare(false, null, null, initializeVdso: false);
        var sb = runtime.Syscalls.MemfdSuperBlock;
        var inode = sb.AllocInode();
        inode.Type = InodeType.File;
        using var file = new LinuxFile(new Dentry("frame", inode, sb.Root, sb), FileFlags.O_RDWR, runtime.Syscalls.AnonMount);
        byte[] original = [1, 2, 3, 4, 5, 6, 7, 8];
        Assert.Equal(8, inode.WriteFromHost(null, file, original, 0));
        using var texture = new RecordingTexture();
        var frame = new WaylandShmFrame(7, 1, file, 0, 2, 1, 8, WlShmFormat.Argb8888);
        byte[] retained = WaylandSdlDisplayHost.UpdateTexture(texture, frame);
        Assert.Equal(8, inode.WriteFromHost(null, file, new byte[8], 0));
        Assert.Equal(original, retained);
        Assert.Equal(original, texture.Pixels);
    }

    [Fact]
    public void RetainedUploadDoesNotRequirePaddingAfterFinalRow()
    {
        using var runtime = KernelRuntime.BootstrapBare(false, null, null, initializeVdso: false);
        var sb = runtime.Syscalls.MemfdSuperBlock;
        var inode = sb.AllocInode();
        inode.Type = InodeType.File;
        using var file = new LinuxFile(new Dentry("frame", inode, sb.Root, sb), FileFlags.O_RDWR, runtime.Syscalls.AnonMount);
        byte[] bytes = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12];
        Assert.Equal(bytes.Length, inode.WriteFromHost(null, file, bytes, 0));
        using var texture = new RecordingTexture();
        var frame = new WaylandShmFrame(7, 1, file, 0, 1, 2, 8, WlShmFormat.Argb8888);
        var retained = WaylandSdlDisplayHost.UpdateTexture(texture, frame);
        Assert.Equal(bytes.Concat(new byte[4]), retained);
        Assert.Equal(retained, texture.Pixels);
    }

    private sealed class RecordingTexture : IDisplayTexture
    {
        public int Width => 2;
        public int Height => 1;
        public DisplayPixelFormat Format => DisplayPixelFormat.Argb8888;
        public byte[] Pixels { get; private set; } = [];
        public void Update(ReadOnlySpan<byte> pixels, int pitch) => Pixels = pixels.ToArray();
        public void Update(DisplayRect rect, ReadOnlySpan<byte> pixels, int pitch) => Pixels = pixels.ToArray();
        public void Dispose() { }
    }
    [Fact]
    public void RestoredScenesKeepBoundsAndQueueLeaseFreePixelUploads()
    {
        var commands = new List<WaylandDisplayCommand>();
        using var presenter = new WaylandSdlFramePresenter(new WaylandDesktopOptions(320, 200), commands.Add);
        var bounds = new WaylandSurfaceBounds(12, 34, 2, 1);
        var frame = new WaylandPresenterSurfaceCheckpoint(7, 2, 1, 8, WlShmFormat.Argb8888,
            [1, 2, 3, 4, 5, 6, 7, 8], bounds, null, default, false, WaylandSceneLayer.Window, false);
        presenter.RestoreCheckpoint(new WaylandPresenterCheckpoint(1, [frame], 9));
        Assert.True(presenter.TryGetSurfaceBounds(7, out var actual));
        Assert.Equal(bounds, actual);
        var command = Assert.Single(commands);
        Assert.Equal(WaylandDisplayCommandKind.RestoreSurface, command.Kind);
        Assert.Same(frame, command.RestoredSurface);
        Assert.Null(command.SharedMemoryFile);
        Assert.Equal(0UL, command.Frame.LeaseToken);
        Assert.Equal(10UL, presenter.ScheduleFrame());
        Assert.Throws<InvalidOperationException>(() => presenter.RestoreCheckpoint(new WaylandPresenterCheckpoint(1, [frame])));
    }

    [Fact]
    public async Task LostGpuSceneRemainsNonInteractiveUntilARealNewFrame()
    {
        var commands = new List<WaylandDisplayCommand>();
        using var presenter = new WaylandSdlFramePresenter(new WaylandDesktopOptions(320, 200), commands.Add);
        var bounds = new WaylandSurfaceBounds(12, 34, 2, 1);
        var frame = new WaylandPresenterSurfaceCheckpoint(7, 2, 1, 8, WlShmFormat.Argb8888,
            [], bounds, null, default, false, WaylandSceneLayer.Window, false, LostGpu: true);
        presenter.RestoreCheckpoint(new WaylandPresenterCheckpoint(1, [frame]));
        Assert.False(presenter.TryGetSurfaceAt(12, 34, out _));
        Assert.True(presenter.TryGetSurfaceBounds(7, out var actual));
        Assert.Equal(bounds, actual);
        Assert.True(Assert.Single(commands).RestoredSurface!.LostGpu);
        using var runtime = KernelRuntime.BootstrapBare(false, null, null, initializeVdso: false);
        var sb = runtime.Syscalls.MemfdSuperBlock;
        var inode = sb.AllocInode(); inode.Type = InodeType.File;
        using var file = new LinuxFile(new Dentry("new-frame", inode, sb.Root, sb), FileFlags.O_RDWR, runtime.Syscalls.AnonMount);
        await presenter.PresentSurfaceAsync(7, new WaylandShmFrame(7, 1, file, 0, 2, 1, 8, WlShmFormat.Argb8888));
        Assert.False(presenter.TryGetSurfaceAt(12, 34, out _));
        presenter.MarkSurfaceReady(7);
        Assert.True(presenter.TryGetSurfaceAt(12, 34, out _));
        Assert.Equal(WaylandDisplayCommandKind.PresentSurface, commands[^1].Kind);
    }
}
