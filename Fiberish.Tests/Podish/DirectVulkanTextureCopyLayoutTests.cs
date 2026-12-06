using Podish.Core.Graphics;
using Xunit;

namespace Fiberish.Tests.Podish;

public sealed class DirectVulkanTextureCopyLayoutTests
{
    [Theory]
    [InlineData(7u, 5u, 1u, 8ul, 12u, 8u, true, 40ul)]
    [InlineData(7u, 5u, 2u, 8ul, 12u, 12u, true, 112ul)]
    [InlineData(7u, 5u, 1u, 0ul, 0u, 0u, false, 32ul)]
    [InlineData(3u, 2u, 1u, 56ul, 0u, 0u, true, 8ul)]
    [InlineData(1u, 1u, 3u, 0ul, 0u, 0u, false, 24ul)]
    public void Etc2EdgesAndPaddedRows(uint width, uint height, uint layers, ulong offset,
        uint row, uint imageHeight, bool upload, ulong expected)
    {
        Assert.True(DirectVulkanTextureCopyLayout.TryFootprint(147, width, height, layers, offset, row, imageHeight, upload, out var bytes));
        Assert.Equal(expected, bytes);
    }

    [Theory]
    [InlineData(4ul, 0u, 0u, true)]
    [InlineData(0ul, 6u, 0u, true)]
    [InlineData(0ul, 9u, 0u, true)]
    [InlineData(0ul, 8u, 4u, true)]
    [InlineData(0ul, 8u, 9u, true)]
    [InlineData(0ul, 12u, 8u, false)]
    [InlineData(0ul, 4294967292u, 0u, true)]
    [InlineData(18446744073709551608ul, 0u, 0u, true)]
    public void RejectsMisalignedOrUnrepresentableEtc2Footprints(ulong offset, uint row, uint imageHeight, bool upload)
    {
        Assert.False(DirectVulkanTextureCopyLayout.TryFootprint(147, 7, 5, 1, offset, row, imageHeight, upload, out _));
    }

    [Theory]
    [InlineData(147u, 4u, 4u, 8u)]
    [InlineData(148u, 4u, 4u, 8u)]
    [InlineData(149u, 4u, 4u, 8u)]
    [InlineData(150u, 4u, 4u, 8u)]
    [InlineData(151u, 4u, 4u, 16u)]
    [InlineData(152u, 4u, 4u, 16u)]
    [InlineData(153u, 4u, 4u, 8u)]
    [InlineData(154u, 4u, 4u, 8u)]
    [InlineData(155u, 4u, 4u, 16u)]
    [InlineData(156u, 4u, 4u, 16u)]
    [InlineData(157u, 4u, 4u, 16u)]
    [InlineData(158u, 4u, 4u, 16u)]
    [InlineData(159u, 5u, 4u, 16u)]
    [InlineData(160u, 5u, 4u, 16u)]
    [InlineData(161u, 5u, 5u, 16u)]
    [InlineData(162u, 5u, 5u, 16u)]
    [InlineData(163u, 6u, 5u, 16u)]
    [InlineData(164u, 6u, 5u, 16u)]
    [InlineData(165u, 6u, 6u, 16u)]
    [InlineData(166u, 6u, 6u, 16u)]
    [InlineData(167u, 8u, 5u, 16u)]
    [InlineData(168u, 8u, 5u, 16u)]
    [InlineData(169u, 8u, 6u, 16u)]
    [InlineData(170u, 8u, 6u, 16u)]
    [InlineData(171u, 8u, 8u, 16u)]
    [InlineData(172u, 8u, 8u, 16u)]
    [InlineData(173u, 10u, 5u, 16u)]
    [InlineData(174u, 10u, 5u, 16u)]
    [InlineData(175u, 10u, 6u, 16u)]
    [InlineData(176u, 10u, 6u, 16u)]
    [InlineData(177u, 10u, 8u, 16u)]
    [InlineData(178u, 10u, 8u, 16u)]
    [InlineData(179u, 10u, 10u, 16u)]
    [InlineData(180u, 10u, 10u, 16u)]
    [InlineData(181u, 12u, 10u, 16u)]
    [InlineData(182u, 12u, 10u, 16u)]
    [InlineData(183u, 12u, 12u, 16u)]
    [InlineData(184u, 12u, 12u, 16u)]
    public void ReviewedCompressedFormatExactBlockSizes(uint format, uint width, uint height, uint bytes)
    {
        Assert.True(DirectVulkanTextureCopyLayout.TryLayout(format, out var layout));
        Assert.Equal((width, height, bytes), (layout.Width, layout.Height, layout.Bytes));
        Assert.True(layout.Compressed);
        Assert.True(DirectVulkanTextureCopyLayout.TryFootprint(format, 2 * width - 1, height + 1, 1, bytes,
            3 * width, 2 * height, true, out var padded));
        Assert.Equal((ulong)bytes * 5, padded);
        Assert.True(DirectVulkanTextureCopyLayout.TryFootprint(format, width - 1, height - 1, 1, bytes, 0, 0, false, out var edge));
        Assert.Equal((ulong)bytes, edge);
        Assert.False(DirectVulkanTextureCopyLayout.TryFootprint(format, width - 1, height - 1, 1, bytes / 2, 0, 0, true, out _));
    }

    [Fact]
    public void AstcEightByEightUsesItsOwnTexelAlignment()
    {
        Assert.True(DirectVulkanTextureCopyLayout.TryFootprint(171, 15, 9, 2, 16, 24, 24, true, out var bytes));
        Assert.Equal(224ul, bytes); // 144-byte layer stride plus 80-byte last footprint
        Assert.False(DirectVulkanTextureCopyLayout.TryFootprint(171, 15, 9, 1, 16, 20, 16, true, out _));
        Assert.False(DirectVulkanTextureCopyLayout.TryFootprint(171, 15, 9, 1, 16, 24, 12, true, out _));
        Assert.False(DirectVulkanTextureCopyLayout.TryLayout(133, out _)); // unreviewed BC1
        Assert.False(DirectVulkanTextureCopyLayout.TryLayout(1000066000, out _)); // optional ASTC HDR
    }

    [Theory]
    [InlineData(147u, 7u, 5u, 0u, 0u, 7u, 5u, true, true)]
    [InlineData(147u, 7u, 5u, 4u, 4u, 3u, 1u, true, false)]
    [InlineData(147u, 7u, 5u, 0u, 0u, 3u, 4u, false, false)]
    [InlineData(147u, 7u, 5u, 1u, 0u, 4u, 4u, false, false)]
    [InlineData(147u, 7u, 5u, 4u, 0u, 4u, 4u, false, false)]
    [InlineData(147u, 7u, 5u, uint.MaxValue, 0u, 4u, 4u, false, false)]
    [InlineData(147u, 3u, 2u, 0u, 0u, 3u, 2u, true, true)]
    [InlineData(171u, 15u, 9u, 8u, 8u, 7u, 1u, true, false)]
    [InlineData(171u, 15u, 9u, 4u, 8u, 8u, 1u, false, false)]
    public void SameFormatCopyRegionsRespectBlockAlignmentAndEdge(uint format, uint mipWidth, uint mipHeight,
        uint x, uint y, uint width, uint height, bool valid, bool whole)
    {
        Assert.Equal(valid, DirectVulkanTextureCopyLayout.TryRegion(format, mipWidth, mipHeight, x, y, width, height, out var full));
        Assert.Equal(whole, full);
    }

    [Fact]
    public void RectangularAstcSeparatesWidthAndHeightAlignment()
    {
        Assert.True(DirectVulkanTextureCopyLayout.TryFootprint(159, 9, 5, 2, 16, 15, 12, true, out var bytes));
        Assert.Equal(224ul, bytes);
        Assert.False(DirectVulkanTextureCopyLayout.TryFootprint(159, 9, 5, 1, 16, 12, 8, true, out _));
        Assert.False(DirectVulkanTextureCopyLayout.TryFootprint(159, 9, 5, 1, 16, 15, 10, true, out _));
        Assert.True(DirectVulkanTextureCopyLayout.TryRegion(159, 9, 5, 5, 4, 4, 1, out var whole));
        Assert.False(whole);
        Assert.False(DirectVulkanTextureCopyLayout.TryRegion(159, 9, 5, 4, 4, 5, 1, out _));
    }

    [Fact]
    public void LargeAstcRectangularAndSquareEdgesUseSeparateFootprints()
    {
        Assert.True(DirectVulkanTextureCopyLayout.TryFootprint(181, 23, 11, 2, 16, 36, 30, true, out var bytes));
        Assert.Equal(224ul, bytes);
        Assert.True(DirectVulkanTextureCopyLayout.TryRegion(181, 23, 11, 12, 10, 11, 1, out var full));
        Assert.False(full);
        Assert.False(DirectVulkanTextureCopyLayout.TryRegion(181, 23, 11, 12, 8, 11, 3, out _));
        Assert.True(DirectVulkanTextureCopyLayout.TryFootprint(184, 11, 6, 1, 16, 0, 0, false, out var edge));
        Assert.Equal(16ul, edge);
        Assert.False(DirectVulkanTextureCopyLayout.TryFootprint(184, 23, 13, 1, 16, 36, 30, true, out _));
    }

    [Fact]
    public void Float16RgbaFootprintUsesEightBytesAndCheckedRanges()
    {
        Assert.True(DirectVulkanTextureCopyLayout.TryLayout(97, out var layout));
        Assert.Equal((1u, 1u, 8u), (layout.Width, layout.Height, layout.Bytes));
        Assert.True(DirectVulkanTextureCopyLayout.TryFootprint(97, 7, 5, 2, 8, 0, 0, false, out var bytes));
        Assert.Equal(560ul, bytes);
        Assert.False(DirectVulkanTextureCopyLayout.TryFootprint(97, 7, 5, 2, 4, 0, 0, false, out _));
        Assert.False(DirectVulkanTextureCopyLayout.TryFootprint(97, 7, 5, 2, ulong.MaxValue - 7, 0, 0, true, out _));
    }

    [Fact]
    public void OrdinaryFormatsStayTightlyPacked()
    {
        Assert.True(DirectVulkanTextureCopyLayout.TryFootprint(50, 7, 5, 2, 4, 0, 0, false, out var bytes));
        Assert.Equal(280ul, bytes);
        Assert.False(DirectVulkanTextureCopyLayout.TryFootprint(50, 7, 5, 2, 4, 8, 8, true, out _));
    }
}
