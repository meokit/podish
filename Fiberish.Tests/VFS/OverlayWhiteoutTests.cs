using Fiberish.Core;
using Fiberish.VFS;
using Xunit;

namespace Fiberish.Tests.VFS;

public sealed class OverlayWhiteoutTests
{
    [Fact]
    public void SnapshotPreservesRawBytesAndTracksOnlyLiveDirectories()
    {
        using var markers = new NativeOverlayWhiteouts();
        var key = new InodeKey(7, ulong.MaxValue);
        var other = new InodeKey(8, ulong.MaxValue);
        byte[] raw = [0xff, 0x7f];
        markers.Set(key, raw, true);
        markers.Set(key, raw, true);
        markers.Set(key, "x"u8, true);
        markers.MarkOpaque(other);
        var snapshot = markers.Names(key);
        Assert.Equal(2, snapshot.Count);
        Assert.Contains(FsName.FromBytes(raw), snapshot);
        Assert.Empty(markers.Names(other));
        Assert.Throws<ArgumentException>(() => markers.Set(other, "x/y"u8, true));
        Assert.Throws<NotSupportedException>(() => markers.AssertCovered([key]));
        markers.AssertCovered([key, other]);
        markers.ForgetDirectory(other);
        markers.Set(key, raw, false);
        markers.Set(key, "x"u8, false);
        markers.AssertCovered([]);
        Assert.Equal(2, snapshot.Count);
    }

    [Fact]
    public void OpaqueUpperHidesLowerChildrenOfSameNamedDirectory()
    {
        using var runtime = KernelRuntime.BootstrapBare(false, null, null, initializeVdso: false);
        var devices = runtime.Syscalls.DeviceNumbers;
        var memory = runtime.MemoryContext;
        var index = new LayerIndex();
        index.AddEntry(new LayerIndexEntry("/dir/hidden", InodeType.File, 420));
        var lower = new LayerFileSystem(devices, memory).ReadSuper(new FileSystemType { Name = "layerfs" },
            0, "", new LayerMountOptions { Index = index });
        var upper = new Tmpfs(devices, memory).ReadSuper(new FileSystemType { Name = "tmpfs" }, 0, "", null);
        var root = upper.Root.Inode!;
        var dir = new Dentry(FsName.FromString("dir"), null, upper.Root, upper);
        Assert.Equal(0, root.Mkdir(dir, 493, 0, 0));
        var marker = new Dentry(FsName.FromString(".wh..wh..opq"), null, upper.Root, upper);
        Assert.Equal(0, root.Create(marker, 420, 0, 0));
        var overlay = new OverlayFileSystem(devices, memory).ReadSuper(new FileSystemType { Name = "overlay" },
            0, "", new OverlayMountOptions { Lower = lower, Upper = upper });
        var visible = overlay.Root.Inode!;
        var child = visible.Lookup("dir")!.Inode!;
        Assert.Null(child.Lookup("hidden"));
        Assert.DoesNotContain(child.GetEntries(), entry => entry.Name == FsName.FromString("hidden"));
        Assert.DoesNotContain(visible.GetEntries(), entry => entry.Name == marker.Name);
    }
}
