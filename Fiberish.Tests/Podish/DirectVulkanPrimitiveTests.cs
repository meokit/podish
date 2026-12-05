using Podish.Core.Graphics;
using Xunit;

namespace Fiberish.Tests.Podish;

public sealed class DirectVulkanPrimitiveTests
{
    [Fact]
    public void NativePortabilityGateOnlyAffectsTriangleFan()
    {
        Assert.True(DirectVulkanPrimitives.Supported(3, false));
        Assert.True(DirectVulkanPrimitives.Supported(4, false));
        Assert.False(DirectVulkanPrimitives.Supported(5, false));
        Assert.True(DirectVulkanPrimitives.Supported(5, true));
        Assert.False(DirectVulkanPrimitives.Supported(6, true));
        Assert.False(DirectVulkanPrimitives.Supported(0, true));
        Assert.False(DirectVulkanPrimitives.Supported(1, true));
        Assert.True(DirectVulkanPrimitives.Supported(0, true, true, true));
        Assert.True(DirectVulkanPrimitives.Supported(1, true, true, true));
        Assert.True(DirectVulkanPrimitives.Supported(2, true, true, true)); // adjacency is not enabled
    }

    [Theory]
    [InlineData(0u, 1u, true)]
    [InlineData(0u, 0u, false)]
    [InlineData(1u, 4u, true)]
    [InlineData(1u, 3u, false)]
    [InlineData(2u, 3u, true)]
    [InlineData(2u, 1u, false)]
    [InlineData(3u, 3u, true)]
    [InlineData(3u, 4u, false)]
    [InlineData(3u, 6u, true)]
    [InlineData(4u, 2u, false)]
    [InlineData(4u, 4u, true)]
    [InlineData(5u, 4u, true)]
    public void CountsFollowTheReviewedTopologyDomain(uint topology, uint count, bool valid)
        => Assert.Equal(valid, DirectVulkanPrimitives.ValidCount(topology, count));

    [Theory]
    [InlineData(0u, false)]
    [InlineData(1u, false)]
    [InlineData(2u, true)]
    [InlineData(3u, false)]
    [InlineData(4u, true)]
    [InlineData(5u, true)]
    public void CoreRestartIsLimitedToReviewedStripAndFanTopologies(uint topology, bool supported)
    {
        Assert.Equal(supported, DirectVulkanPrimitives.RestartSupported(topology));
        Assert.Equal(supported, DirectVulkanPrimitives.ValidCount(topology, 1, restart: true));
    }
}
