using Fiberish.VFS;
using Podish.Core;
using Xunit;

namespace Fiberish.Tests.Podish;

public sealed class AndroidSoftwareDisplayTests
{
    private const string Image = "http://127.0.0.1:8080/fixture/image.json";

    private static LayerIndexEntry Entry(string path, InodeType type = InodeType.File) =>
        new(path, type, 420);

    [Fact]
    public void Hwc_PresentOnArm64_Passes()
    {
        AndroidSoftwareDisplay.RequireHwc(
            [Entry("/system/build.prop"), Entry("./vendor/lib64/hw/hwcomposer.podish.so")],
            "arm64", Image);
    }

    [Fact]
    public void MissingHwc_FailsWithPathAndFixBeforeInit()
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            AndroidSoftwareDisplay.RequireHwc([Entry("/system/build.prop")], "arm64", Image));
        Assert.Contains(AndroidSoftwareDisplay.HwcGuestPath, error.Message);
        Assert.Contains("build-wayland-hwc.sh", error.Message);
        Assert.Contains(Image, error.Message);
    }

    [Fact]
    public void HwcAsDirectory_IsRejected()
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            AndroidSoftwareDisplay.RequireHwc(
                [Entry("/vendor/lib64/hw/hwcomposer.podish.so", InodeType.Directory)],
                "arm64", Image));
        Assert.Contains("not a regular file", error.Message);
    }

    [Fact]
    public void NonArm64Image_IsRejectedAsAnAbiMismatch()
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            AndroidSoftwareDisplay.RequireHwc(
                [Entry("/vendor/lib64/hw/hwcomposer.podish.so")], "x86_64", Image));
        Assert.Contains("arm64", error.Message);
        Assert.Contains("x86_64", error.Message);
    }
}
