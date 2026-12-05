using Podish.Core.Graphics;
using Xunit;

namespace Fiberish.Tests.Podish;

public sealed class DirectVulkanPushCoverageTests
{
    [Fact]
    public void BoundedWordsValidateAlignmentAndFullRange()
    {
        Assert.True(DirectVulkanPushCoverage.TryWords(0, 128, 128, out var full));
        Assert.Equal(uint.MaxValue, full);
        Assert.True(DirectVulkanPushCoverage.TryWords(32, 16, 128, out var words));
        Assert.Equal(0xf00u, words);
        Assert.False(DirectVulkanPushCoverage.TryWords(2, 4, 128, out _));
        Assert.False(DirectVulkanPushCoverage.TryWords(128, 4, 128, out _));
        Assert.False(DirectVulkanPushCoverage.TryWords(uint.MaxValue - 3, 16, 128, out _));
        Assert.False(DirectVulkanPushCoverage.TryWords(0, 132, 132, out _));
    }

    [Fact]
    public void DistinctRangesRejectDuplicateStagesAndUncoveredWrites()
    {
        DirectVulkanPushCoverage empty = default;
        Assert.True(empty.TryAddRange(1, 0, 16, 128, out var vertex));
        Assert.True(vertex.TryAddRange(16, 32, 16, 128, out var both));
        Assert.Equal(new(0xfu, 0xf00u, 0u), both);
        Assert.False(both.TryAddRange(1, 64, 16, 128, out _));
        Assert.False(both.TryAddRange(2, 64, 16, 128, out _));
        Assert.True(both.AllowsWrite(1, 3));
        Assert.True(both.AllowsWrite(16, 0xf00));
        Assert.False(both.AllowsWrite(17, 0xf));
        Assert.False(both.AllowsWrite(16, 0xff0));
        Assert.True(both.Covers(new(3, 0x300, 0)));
        Assert.False(both.Covers(new(0xf, 0xf0, 0)));
    }

    [Fact]
    public void OverlapRequiresAllStagesAndEveryRequestedByte()
    {
        DirectVulkanPushCoverage empty = default;
        Assert.True(empty.TryAddRange(1, 0, 16, 128, out var vertex));
        Assert.True(vertex.TryAddRange(16, 0, 32, 128, out var both));
        Assert.False(both.AllowsWrite(1, 0xf));
        Assert.False(both.AllowsWrite(16, 0xf));
        Assert.True(both.AllowsWrite(17, 0xf));
        Assert.True(both.AllowsWrite(16, 0xf0));
        Assert.False(both.AllowsWrite(17, 0xff));
        Assert.False(both.AllowsWrite(16, 0xff));
    }

    [Fact]
    public void MatrixPushRequiresEveryWordAtNonzeroOffset()
    {
        DirectVulkanPushState state = default;
        DirectVulkanPushCoverage required = new(0xffff0, 0xf00000, 0);
        state.Record(5, 1, 0xff0);
        state.Record(5, 16, 0xf00000);
        Assert.False(state.Ready(5, required));
        state.Record(5, 1, 0xff000);
        Assert.True(state.Ready(5, required));
    }

    [Fact]
    public void StageValidityIsIncrementalAndLayoutLocalized()
    {
        DirectVulkanPushState state = default;
        DirectVulkanPushCoverage graphics = new(0xf, 0xf00, 0);
        Assert.False(state.Ready(11, graphics));
        state.Record(11, 1, 3);
        state.Record(11, 16, 0xf00);
        Assert.False(state.Ready(11, graphics));
        state.Record(11, 1, 0xc);
        Assert.True(state.Ready(11, graphics));
        state.Record(22, 32, 0xf);
        Assert.True(state.Ready(11, graphics));
        Assert.True(state.Ready(22, new(0, 0, 0xf)));
        state.Record(33, 1, 3);
        Assert.False(state.Ready(11, graphics));
        Assert.True(state.Ready(11, new(0, 0xf00, 0)));
        Assert.False(state.Ready(33, new(0xf, 0, 0)));
        state = default;
        Assert.False(state.Ready(11, graphics));
        Assert.True(state.Ready(11, default));
    }
}
