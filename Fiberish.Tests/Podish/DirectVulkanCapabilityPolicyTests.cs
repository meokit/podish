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
}
