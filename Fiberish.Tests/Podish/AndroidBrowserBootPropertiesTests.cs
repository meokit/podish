using System.Text;
using Fiberish.Core;
using Fiberish.VFS;
using Podish.Core;
using Xunit;

namespace Fiberish.Tests.Podish;

public sealed class AndroidBrowserBootPropertiesTests
{
    [Theory]
    [InlineData("ro.build.id=TEST\n", 5, "ro.build.id=TEST\nro.hw_timeout_multiplier=5\n")]
    [InlineData("# comment\r\nro.hw_timeout_multiplier = 3\nro.other=x\nro.hw_timeout_multiplier=9", 1,
        "# comment\r\nro.other=x\nro.hw_timeout_multiplier=1\n")]
    public void ChangesOnlyThisMergedEntry(string original, int multiplier, string expected)
    {
        const string path = "/system/build.prop";
        var bytes = Encoding.UTF8.GetBytes(original);
        var entry = new LayerIndexEntry(path, InodeType.File, 384, 0, 0,
            (ulong)bytes.Length, MTime: DateTime.UnixEpoch, InlineData: bytes, DataOffset: 123, BlobDigest: "digest");
        var index = new LayerIndex();
        var untouched = new LayerIndex();
        index.AddEntry(entry);
        untouched.AddEntry(entry);

        AndroidBrowserBootProperties.ApplyTimeoutMultiplier(index, new InMemoryLayerContentProvider(), multiplier);

        Assert.True(index.TryGetEntry(path, out var changed));
        Assert.Equal(expected, Encoding.UTF8.GetString(changed.InlineData!));
        Assert.Equal((ulong)changed.InlineData!.Length, changed.Size);
        Assert.Equal(entry.Mode, changed.Mode);
        Assert.Equal(entry.Uid, changed.Uid);
        Assert.Equal(entry.Gid, changed.Gid);
        Assert.Equal(entry.MTime, changed.MTime);
        Assert.Equal(-1, changed.DataOffset);
        Assert.Empty(changed.BlobDigest);
        Assert.True(untouched.TryGetEntry(path, out var unchanged));
        Assert.Equal(original, Encoding.UTF8.GetString(unchanged.InlineData!));
        Assert.Equal(123, unchanged.DataOffset);
        Assert.Single(index.GetChildren("/system"));
    }

    [Theory]
    [InlineData(false, "qemu.hw.mainkeys = 0\nro.other=x\nro.hw_timeout_multiplier=5\n")]
    [InlineData(true, "ro.other=x\nro.hw_timeout_multiplier=5\nqemu.hw.mainkeys=1\n")]
    public void HostNavigationOnlyOverridesTheBrowserProductProperty(bool hostNavigation, string expected)
    {
        var index = new LayerIndex();
        var data = Encoding.UTF8.GetBytes("qemu.hw.mainkeys = 0\nro.other=x\n");
        const string path = "/system/build.prop";
        index.AddEntry(new LayerIndexEntry(path, InodeType.File, 384, Size: (ulong)data.Length, InlineData: data));
        AndroidBrowserBootProperties.ApplyTimeoutMultiplier(index, new InMemoryLayerContentProvider(), 5, hostNavigation);
        Assert.True(index.TryGetEntry(path, out var changed));
        Assert.Equal(expected, Encoding.UTF8.GetString(changed.InlineData!));
    }

    [Fact]
    public void LeavesANonAndroidImageUntouched()
    {
        // Synthetic browser fixtures have no /system/build.prop: there is no Android
        // boot property to scale, and the wire smoke must still boot.
        var index = new LayerIndex();
        index.AddEntry(new LayerIndexEntry("/init", InodeType.File, 493, Size: 1,
            MTime: DateTime.UnixEpoch, InlineData: [0x7f], DataOffset: 0, BlobDigest: "digest"));
        AndroidBrowserBootProperties.ApplyTimeoutMultiplier(index, new InMemoryLayerContentProvider(), 5);
        Assert.False(index.TryGetEntry("/system/build.prop", out _));
        Assert.True(index.TryGetEntry("/init", out _));
    }

    [Fact]
    public void RejectsAnUnreadableBuildProp()
    {
        var index = new LayerIndex();
        var provider = new InMemoryLayerContentProvider();
        index.AddEntry(new LayerIndexEntry("/system/build.prop", InodeType.File, 384, Size: 10));
        Assert.Throws<ContainerConfigurationException>(() => AndroidBrowserBootProperties.ApplyTimeoutMultiplier(index, provider, 5));
    }
}
