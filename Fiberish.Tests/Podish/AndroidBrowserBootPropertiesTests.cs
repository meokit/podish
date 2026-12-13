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

        AndroidBootProperties.ApplyTimeoutMultiplier(index, new InMemoryLayerContentProvider(), multiplier);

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
        AndroidBootProperties.ApplyTimeoutMultiplier(index, new InMemoryLayerContentProvider(), 5, hostNavigation);
        Assert.True(index.TryGetEntry(path, out var changed));
        Assert.Equal(expected, Encoding.UTF8.GetString(changed.InlineData!));
    }

    [Theory]
    [InlineData(1, 4)]
    [InlineData(7, 7)]
    public void NativeBootAppliesAFloorWithoutShorteningAnImageTimeout(int original, int expected)
    {
        var bytes = Encoding.UTF8.GetBytes($"ro.hw_timeout_multiplier={original}\n");
        var index = new LayerIndex();
        index.AddEntry(new LayerIndexEntry("/system/build.prop", InodeType.File, 420, 0, 0,
            (ulong)bytes.Length, MTime: DateTime.UnixEpoch, InlineData: bytes));
        AndroidBootProperties.ApplyTimeoutMultiplier(index, new InMemoryLayerContentProvider(), 4, preserveHigher: true);
        Assert.True(index.TryGetEntry("/system/build.prop", out var entry));
        Assert.Equal($"ro.hw_timeout_multiplier={expected}\n", Encoding.UTF8.GetString(entry.InlineData!));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("android.hardware.bluetooth@1.1-service.sim")]
    [InlineData("android.hardware.bluetooth-service.default")]
    public void OnlyNativeRedroidWithoutBluetoothHalDisablesBluetooth(string? service)
    {
        const string path = "/vendor/etc/permissions/podish-hardware.xml";
        var index = new LayerIndex();
        AndroidBootProperties.ConfigureNativeFeatures(index);
        Assert.False(index.TryGetEntry(path, out _));
        index.AddEntry(new LayerIndexEntry("/vendor/etc/permissions/redroid-removed-permissions.xml", InodeType.File, 420));
        if (service != null)
            index.AddEntry(new LayerIndexEntry("/vendor/bin/hw/" + service, InodeType.File, 493));
        AndroidBootProperties.ConfigureNativeFeatures(index);
        Assert.Equal(service == null, index.TryGetEntry(path, out var entry));
        if (service != null) return;
        var xml = System.Xml.Linq.XElement.Parse(Encoding.UTF8.GetString(entry!.InlineData!));
        Assert.Equal(new[] { "android.hardware.bluetooth", "android.hardware.bluetooth_le" },
            xml.Elements("unavailable-feature").Select(e => (string?)e.Attribute("name")));
        AndroidBootProperties.ConfigureNativeFeatures(index);
        Assert.True(index.TryGetEntry(path, out var existing));
        Assert.Same(entry, existing);
    }

    [Fact]
    public void LeavesANonAndroidImageUntouched()
    {
        // Synthetic browser fixtures have no /system/build.prop: there is no Android
        // boot property to scale, and the wire smoke must still boot.
        var index = new LayerIndex();
        index.AddEntry(new LayerIndexEntry("/init", InodeType.File, 493, Size: 1,
            MTime: DateTime.UnixEpoch, InlineData: [0x7f], DataOffset: 0, BlobDigest: "digest"));
        AndroidBootProperties.ApplyTimeoutMultiplier(index, new InMemoryLayerContentProvider(), 5);
        Assert.False(index.TryGetEntry("/system/build.prop", out _));
        Assert.True(index.TryGetEntry("/init", out _));
    }

    [Fact]
    public void RejectsAnUnreadableBuildProp()
    {
        var index = new LayerIndex();
        var provider = new InMemoryLayerContentProvider();
        index.AddEntry(new LayerIndexEntry("/system/build.prop", InodeType.File, 384, Size: 10));
        Assert.Throws<ContainerConfigurationException>(() => AndroidBootProperties.ApplyTimeoutMultiplier(index, provider, 5));
    }
}
