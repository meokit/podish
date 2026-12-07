using Fiberish.VFS;
using Podish.Core.Graphics;
using Xunit;

namespace Fiberish.Tests.Podish;

public sealed class NativeEglOpaqueConfigAndGlesTests
{
    // EGL config values in HostGlLibrary's query order. EGL_ALPHA_SIZE=0
    // is a minimum choose filter; exact native attributes must be checked.
    private static int[] Profile() => [8, 8, 8, 0, 24, 8, 24, 0, 0, 1, 0x44];

    [Fact]
    public void TrueRgb888Es3PbufferIsEligible()
    {
        Assert.True(HostGlLibrary.IsOpaqueEs3Pbuffer(Profile()));
    }

    [Theory]
    [InlineData(0, 5)] // RGB565, not RGB888
    [InlineData(1, 6)]
    [InlineData(2, 5)]
    [InlineData(3, 8)] // a real alpha channel must never be hidden
    [InlineData(4, 16)] // guest promises depth24
    [InlineData(5, 0)] // guest promises stencil8
    [InlineData(6, 32)] // not the exact RGB888 buffer class
    [InlineData(7, 4)] // multisampled default framebuffer
    [InlineData(8, 1)]
    [InlineData(9, -1)]
    [InlineData(10, -1)]
    [InlineData(9, 4)] // window-only, cannot create this pbuffer
    [InlineData(10, 4)] // GLES2 only
    [InlineData(10, 0x40)] // cannot use the advertised GLES2 profile
    public void IncompatibleNativeConfigIsNotAdvertised(int attribute, int value)
    {
        var profile = Profile();
        profile[attribute] = value;
        Assert.False(HostGlLibrary.IsOpaqueEs3Pbuffer(profile));
    }

    [Fact]
    public void AdditionalNativeRenderableBitsDoNotChangeOpaquePbufferEligibility()
    {
        var profile = Profile();
        profile[10] |= 0x9; // desktop GL and ES1 do not affect our ES2/ES3 subset
        Assert.True(HostGlLibrary.IsOpaqueEs3Pbuffer(profile));
        Assert.False(HostGlLibrary.IsOpaqueEs3Pbuffer(profile.AsSpan(0, 10)));
    }
    [Theory]
    [InlineData(true, 1, 2, DrmScanoutBuffer.Abgr8888)]
    [InlineData(false, 1, 1, DrmScanoutBuffer.Abgr8888)]
    [InlineData(false, 5, 5, DrmScanoutBuffer.Argb8888)]
    public void OpaquePgr1UsesRgbxMetadataAndVerifiedCopyByteOrder(
        bool opaque, uint visual, uint format, uint expected)
    {
        Assert.True(AngleDevice.TryAndroidProducerCopyFormat(opaque, visual, format, out uint copy));
        Assert.Equal(expected, copy);
    }

    [Theory]
    [InlineData(true, 1, 1)]
    [InlineData(true, 1, 5)]
    [InlineData(true, 5, 2)]
    [InlineData(false, 1, 2)]
    [InlineData(false, 5, 2)]
    [InlineData(false, 2, 2)]
    [InlineData(false, 1, 5)]
    public void ConfigAndPgr1FormatCannotBeMixed(bool opaque, uint visual, uint format)
    {
        Assert.False(AngleDevice.TryAndroidProducerCopyFormat(opaque, visual, format, out uint copy));
        Assert.Equal(0u, copy);
    }
}
