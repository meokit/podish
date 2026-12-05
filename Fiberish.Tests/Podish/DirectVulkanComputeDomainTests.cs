using Podish.Core.Graphics;
using Xunit;

namespace Fiberish.Tests.Podish;

public sealed class DirectVulkanComputeDomainTests
{
    [Theory]
    [InlineData(3u, 1u, 1u, true)]
    [InlineData(8u, 1u, 1u, true)]
    [InlineData(9u, 1u, 1u, false)]
    [InlineData(1u, 2u, 1u, false)]
    [InlineData(0u, 1u, 1u, false)]
    [InlineData(1u, 1u, 2u, false)]
    [InlineData(uint.MaxValue, 1u, 1u, false)]
    public void GlobalXRangeAndInjectivity(uint x, uint y, uint z, bool valid)
    {
        var domain = new DirectVulkanComputeDomain(new(8, 1, 1), [new(new(true, 1, 0), 64)]);
        Assert.Equal(valid, domain.Allows(x, y, z));
        Assert.False((domain with { Arrays = [new(new(true, 1, 0), 7)] }).Allows(1, 1, 1));
    }

    [Fact]
    public void WideWorkgroupUsesReviewedArrayAndDispatchDomainOnly()
    {
        var wide = new DirectVulkanComputeWorkgroup(16, 8, 1);
        Assert.True(wide.FitsNative(128, 16, 8, 1));
        Assert.False(wide.FitsNative(64, 16, 8, 1));
        Assert.False(wide.FitsNative(128, 16, 4, 1));
        var domain = new DirectVulkanComputeDomain(wide, [new(new(true, 1, 32), 256)]);
        Assert.True(domain.Allows(2, 1, 1));
        Assert.False(domain.Allows(1, 2, 1)); // 256 invocations, but indices exceed the array
        Assert.False(domain.Allows(3, 1, 1)); // total cap
        Assert.False((domain with { HasImages = true }).Allows(1, 1, 1)); // old image cap
        Assert.False((domain with { Workgroup = new(4, 4, 1) }).Allows(2, 3, 1)); // small shape cap
    }

    [Fact]
    public void FlattenedGridUsesActualWidthHeightAndAllArrayLengths()
    {
        var domain = new DirectVulkanComputeDomain(new(4, 4, 1), [new(new(true, 1, 8), 64)]);
        Assert.True(domain.Allows(2, 2, 1));
        Assert.True(domain.Allows(1, 1, 1)); // sparse rows remain bounded
        Assert.False(domain.Allows(3, 1, 1)); // overlapping row indices
        Assert.False(domain.Allows(2, 3, 1)); // invocation/array extent
        Assert.False((domain with { Arrays = [.. domain.Arrays, new(new(true, 1, 8), 32)] }).Allows(2, 2, 1));
        var local = new DirectVulkanComputeDomain(new(4, 4, 1), [new(new(false, 1, 4), 64)]);
        Assert.True(local.Allows(1, 1, 1));
        Assert.False(local.Allows(2, 1, 1));
        Assert.False(local.Allows(1, 2, 1));
    }

    [Fact]
    public void AffineExpressionsUseMatchingBuiltinScopeAndBoundedCoefficients()
    {
        var x = new DirectVulkanComputeIndex(true, 1, 0);
        var y = new DirectVulkanComputeIndex(true, 0, 1);
        Assert.True(y.TryScale(8, out var scaled));
        Assert.True(DirectVulkanComputeIndex.TryAdd(x, scaled, out var index));
        Assert.Equal(new(true, 1, 8), index);
        Assert.False(DirectVulkanComputeIndex.TryAdd(x, y with { Global = false }, out _));
        Assert.False(y.TryScale(uint.MaxValue, out _));
        Assert.False(y.TryScale(0, out _));
        Assert.False(DirectVulkanComputeIndex.TryAdd(x, new(true, 64, 0), out _));
        Assert.False(DirectVulkanComputeIndex.TryAdd(x, x, out var doubleX) && doubleX.IsLinear);
    }

    [Fact]
    public void WorkgroupShapesRespectNativeDimensionsAndLimits()
    {
        var shape = new DirectVulkanComputeWorkgroup(4, 4, 1);
        Assert.True(shape.FitsNative(16, 8, 4, 1));
        Assert.False(shape.FitsNative(8, 8, 4, 1));
        Assert.False(shape.FitsNative(16, 8, 2, 1));
        Assert.False(new DirectVulkanComputeWorkgroup(8, 8, 1).FitsNative(1024, 1024, 1024, 1024));
        var single = new DirectVulkanComputeDomain(new(1, 1, 1), []);
        Assert.True(single.Allows(1, 1, 1));
        Assert.False(single.Allows(2, 1, 1));
    }
}
