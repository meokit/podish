using Podish.Core.Graphics;
using Xunit;

namespace Fiberish.Tests.Podish;

public sealed class DirectVulkanWorkgroupMemoryTests
{
    [Fact]
    public void AWriteIsNotVisibleToOtherInvocationsUntilBarrier()
    {
        var shared = new DirectVulkanWorkgroupArrayState();
        Assert.False(shared.TryRead());
        Assert.True(shared.TryWrite());
        Assert.False(shared.TryRead());
        Assert.False(shared.Defined);
        shared.Barrier();
        Assert.True(shared.Defined);
        Assert.True(shared.TryRead());
        Assert.False(shared.TryWrite());
        shared.Barrier();
        Assert.True(shared.TryWrite());
        Assert.False(shared.TryRead());
        shared.Barrier();
        Assert.True(shared.TryRead());
    }

    [Fact]
    public void PingPongArraysUseIndependentPhases()
    {
        var a = new DirectVulkanWorkgroupArrayState();
        var b = new DirectVulkanWorkgroupArrayState();
        Assert.True(a.TryWrite());
        a.Barrier(); b.Barrier();
        Assert.True(a.TryRead());
        Assert.True(b.TryWrite());
        Assert.False(b.TryRead());
        a.Barrier(); b.Barrier();
        Assert.True(b.TryRead());
        Assert.True(a.TryWrite());
        Assert.False(a.TryRead());
    }

    [Fact]
    public void OnlyBijectionOfLocalInvocationsMayWriteSharedCells()
    {
        var line = new DirectVulkanComputeWorkgroup(8, 1, 1);
        var tile = new DirectVulkanComputeWorkgroup(4, 4, 1);
        var wide = new DirectVulkanComputeWorkgroup(16, 8, 1);
        Assert.True(DirectVulkanWorkgroupArrayState.IsLaneIndex(line, new(false, 1, 0)));
        Assert.True(DirectVulkanWorkgroupArrayState.IsLaneIndex(tile, new(false, 1, 4)));
        Assert.False(DirectVulkanWorkgroupArrayState.IsLaneIndex(tile, new(false, 1, 0)));
        Assert.False(DirectVulkanWorkgroupArrayState.IsLaneIndex(tile, new(false, 1, 8)));
        Assert.False(DirectVulkanWorkgroupArrayState.IsLaneIndex(line, new(true, 1, 0)));
        Assert.False(DirectVulkanWorkgroupArrayState.IsLaneIndex(line, new(false, 0, 0)));
        Assert.True(DirectVulkanWorkgroupArrayState.IsLaneIndex(wide, new(false, 1, 16)));
        Assert.False(DirectVulkanWorkgroupArrayState.IsLaneIndex(wide, new(false, 1, 8)));
        Assert.Equal(128u, DirectVulkanWorkgroupArrayState.ByteCap(tile));
        Assert.Equal(1024u, DirectVulkanWorkgroupArrayState.ByteCap(wide));
    }
}
