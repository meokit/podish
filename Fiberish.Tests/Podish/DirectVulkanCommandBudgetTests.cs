using Podish.Core.Graphics;
using Xunit;

namespace Fiberish.Tests.Podish;

public sealed class DirectVulkanCommandBudgetTests
{
    [Fact]
    public void OneDrawMayTrackSixteenStreamsIndexAndShaderResources()
    {
        Assert.True(DirectVulkanCommandBudget.CanAddResources(0, 16 + 1 + 8));
        Assert.True(DirectVulkanCommandBudget.CanAddResources(25 * 3, 25));
        Assert.True(DirectVulkanCommandBudget.CanAddTransfers(0, 100, 16));
        Assert.False(DirectVulkanCommandBudget.CanAddResources(116, 13));
    }

    [Fact]
    public void MetadataCannotIncreaseTransferOrComputeOperationRows()
    {
        Assert.True(DirectVulkanCommandBudget.CanAddTransfers(15, 32, 1));
        Assert.False(DirectVulkanCommandBudget.CanAddTransfers(16, 32, 1));
        Assert.False(DirectVulkanCommandBudget.CanAddTransfers(0, 128, 1));
        Assert.True(DirectVulkanCommandBudget.CanAddCompute(0, 0, 73));
        Assert.True(DirectVulkanCommandBudget.CanAddCompute(127, 127, 1));
        Assert.False(DirectVulkanCommandBudget.CanAddCompute(128, 128, 1));
        Assert.False(DirectVulkanCommandBudget.CanAddCompute(127, 73, 2));
        Assert.False(DirectVulkanCommandBudget.CanAddResources(-1, 1));
        Assert.False(DirectVulkanCommandBudget.CanAddResources(0, int.MaxValue));
    }
}
