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
        Assert.False(DirectVulkanPrimitives.Supported(6, true)); // adjacency is not enabled
    }

    [Theory]
    [InlineData(3u, 3u, true)]
    [InlineData(3u, 4u, false)]
    [InlineData(3u, 6u, true)]
    [InlineData(4u, 2u, false)]
    [InlineData(4u, 4u, true)]
    [InlineData(5u, 4u, true)]
    public void CountsFollowTheReviewedTopologyDomain(uint topology, uint count, bool valid)
        => Assert.Equal(valid, DirectVulkanPrimitives.ValidCount(topology, count));
}
