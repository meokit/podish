using Podish.Core.Graphics;
using Xunit;

namespace Fiberish.Tests.Podish;

public sealed class DirectVulkanVertexFormatTests
{
    [Theory]
    [InlineData(9u, 1u, 1u, 1u)]
    [InlineData(103u, 2u, 8u, 4u)]
    [InlineData(106u, 3u, 12u, 4u)]
    [InlineData(109u, 4u, 16u, 4u)]
    [InlineData(37u, 4u, 4u, 1u)]
    [InlineData(38u, 4u, 4u, 1u)]
    [InlineData(77u, 2u, 4u, 2u)]
    public void ReviewedFormatsReflectNativeComponentAlignmentAndByteExtent(uint format,
        uint components, uint bytes, uint alignment)
    {
        Assert.True(DirectVulkanVertexFormats.TryGet(format, out var info, out uint bit));
        Assert.Equal(new DirectVulkanVertexFormat(format, components, bytes, alignment), info);
        Assert.NotEqual(0u, bit);
    }

    [Fact]
    public void ActualNativeSupportBitsArePerFormatNotPerShaderVectorWidth()
    {
        uint bits = 0;
        foreach (var format in DirectVulkanVertexFormats.All)
        {
            Assert.True(DirectVulkanVertexFormats.TryGet(format.Format, out _, out var bit));
            Assert.Equal(0u, bits & bit);
            bits |= bit;
        }
        // Integer rather than normalized or float inputs are not exposed.
        Assert.False(DirectVulkanVertexFormats.TryGet(41, out _, out var unsupported));
        Assert.Equal(0u, unsupported);
    }
}
