using Podish.Core.Graphics;
using Xunit;

namespace Fiberish.Tests.Podish;

public sealed class DirectVulkanCapabilityPolicyTests
{
    private static uint Api(int minor) => (1u << 22) | ((uint)minor << 12);
    [Theory]
    [InlineData(0, 4, true, 74)] // Lowered requirements/map/copy only.
    [InlineData(4, 0, true, 74)]
    [InlineData(1, 4, true, 206)] // Native bind & maintenance3, no driver properties.
    [InlineData(4, 1, true, 206)]
    [InlineData(3, 4, true, 222)]
    [InlineData(4, 4, true, 222)]
    [InlineData(4, 4, false, 14)] // Not even native 1.4 satisfies guest dependency.
    [InlineData(0, 0, false, 10)]
    public void NativeApiAndGuestDependencyAreIndependent(int instance, int physical, bool properties2, uint expected)
    {
        var extensions = DirectVulkanCapabilityPolicy.DeviceExtensions(Api(instance), Api(physical),
            properties2 ? GuestExtension.Properties2 : GuestExtension.None);
        Assert.Equal(expected, (uint)extensions);
    }

    [Theory]
    [InlineData(3, 4, false, true, 1)] // Actual native core path, no KHR required.
    [InlineData(4, 3, false, true, 1)]
    [InlineData(2, 4, true, true, 2)] // Native instance limits core qualification.
    [InlineData(4, 2, true, true, 2)]
    [InlineData(2, 4, false, true, 0)] // No actual extension and too low for core.
    [InlineData(3, 4, true, false, 0)] // Feature bit is required even with core/extension.
    [InlineData(2, 2, true, false, 0)]
    public void Synchronization2RequiresActualFeatureAndCoreOrExtension(int instance,
        int physical, bool extension, bool feature, int expected)
    {
        Assert.Equal(expected, (int)DirectVulkanCapabilityPolicy.Sync2(Api(instance), Api(physical), extension, feature));
    }
}
