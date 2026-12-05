using Podish.Core.Graphics;
using Xunit;

namespace Fiberish.Tests.Podish;

public sealed class DirectVulkanComputeFlowTests
{
    [Fact]
    public void JoinRetainsOnlyFactsProvenOnBothPaths()
    {
        var flow = new DirectVulkanComputeFlow();
        var global = new DirectVulkanComputeIndex(true, 1, 0);
        var local = new DirectVulkanComputeIndex(false, 1, 0);
        var indices = new Dictionary<uint, DirectVulkanComputeIndex> { [10] = global, [11] = global };
        var coords = new Dictionary<uint, bool> { [20] = true };
        Assert.True(flow.Label(1, indices, coords));
        Assert.True(flow.SelectionMerge(4, 0));
        Assert.True(flow.Conditional(2, 3, indices, coords));
        Assert.True(flow.Label(2, indices, coords));
        indices[10] = local; coords.Remove(20);
        Assert.True(flow.Branch(4, indices, coords));
        Assert.True(flow.Label(3, indices, coords));
        Assert.Equal(global, indices[10]); Assert.True(coords[20]);
        Assert.True(flow.Branch(4, indices, coords));
        Assert.True(flow.Label(4, indices, coords));
        Assert.False(indices.ContainsKey(10));
        Assert.Equal(global, indices[11]);
        Assert.Empty(coords);
        Assert.True(flow.Return());
        Assert.True(flow.Complete);
    }

    [Fact]
    public void SingleExitAndForwardReachableBlocksAreRequired()
    {
        var indices = new Dictionary<uint, DirectVulkanComputeIndex>();
        var coords = new Dictionary<uint, bool>();
        var flow = new DirectVulkanComputeFlow();
        Assert.True(flow.Label(1, indices, coords));
        Assert.True(flow.Branch(2, indices, coords));
        Assert.True(flow.Label(2, indices, coords));
        Assert.False(flow.Branch(1, indices, coords));
        Assert.False(flow.Conditional(3, 4, indices, coords)); // no structured selection
        Assert.True(flow.Return());
        Assert.True(flow.Complete);
        Assert.False(flow.Return());
        Assert.False(flow.Label(9, indices, coords)); // unreachable
    }

    [Fact]
    public void IncompleteSelectionCannotBeAccepted()
    {
        var indices = new Dictionary<uint, DirectVulkanComputeIndex>();
        var coords = new Dictionary<uint, bool>();
        var flow = new DirectVulkanComputeFlow();
        Assert.True(flow.Label(1, indices, coords));
        Assert.True(flow.SelectionMerge(4, 0));
        Assert.True(flow.Conditional(2, 3, indices, coords));
        Assert.True(flow.Label(2, indices, coords));
        Assert.True(flow.Return());
        Assert.False(flow.Complete);
    }
}
