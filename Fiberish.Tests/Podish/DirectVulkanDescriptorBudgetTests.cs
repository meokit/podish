using System.Buffers.Binary;
using Podish.Core.Graphics;
using Xunit;

namespace Fiberish.Tests.Podish;

public sealed class DirectVulkanDescriptorBudgetTests
{
    private static DirectVulkanPhysicalProfile Profile(uint stageUniforms = 10000, uint uniformTotal = 10000,
        uint stageResources = 10000)
    {
        var original = DirectVulkanPhysicalProfileTests.Profile();
        var properties = original.NativeProperties.ToArray();
        for (int offset = 364; offset <= 420; offset += 4)
            BinaryPrimitives.WriteUInt32LittleEndian(properties.AsSpan(offset), 10000);
        BinaryPrimitives.WriteUInt32LittleEndian(properties.AsSpan(368), stageUniforms);
        BinaryPrimitives.WriteUInt32LittleEndian(properties.AsSpan(396), uniformTotal);
        BinaryPrimitives.WriteUInt32LittleEndian(properties.AsSpan(388), stageResources);
        Assert.True(DirectVulkanPhysicalProfile.TryCreate(properties, original.NativeMemoryProperties, 1024, 1UL << 30, out var result));
        return result;
    }

    [Fact]
    public void StaticAndDynamicUniformsShareStageAndAggregateLimits()
    {
        var profile = Profile(stageUniforms: 6, uniformTotal: 10);
        var budget = new DirectVulkanDescriptorBudget(profile);
        Assert.True(budget.Add(6, 4, 1));
        Assert.True(budget.Add(8, 2, 1));
        Assert.True(budget.Add(8, 4, 16));
        Assert.False(budget.Add(6, 1, 32));

        budget = new(profile);
        Assert.True(budget.Add(6, 6, 32));
        Assert.False(budget.Add(8, 1, 32));
        budget = new(profile);
        Assert.True(budget.Add(8, 6, 1));
        Assert.True(budget.Add(8, 2, 16));
        Assert.False(budget.Add(8, 1, 32));
    }

    [Fact]
    public void CombinedSamplerConsumesBothCategoriesButOneStageResource()
    {
        var profile = Profile(stageResources: 4);
        var budget = new DirectVulkanDescriptorBudget(profile);
        Assert.True(budget.Add(1, 3, 16));
        Assert.True(budget.Add(0, 45, 16));
        Assert.True(budget.FragmentColorsFit(1));
        Assert.False(budget.FragmentColorsFit(2));
        Assert.False(budget.Add(0, 1, 16));
        budget = new(profile);
        Assert.True(budget.Add(1, 4, 1));
        Assert.False(budget.Add(2, 1, 1)); // another resource, despite category capacity
    }

    [Fact]
    public void CombinedSamplerUsesIndependentNativeSamplerAndImageLimits()
    {
        var original = Profile();
        var props = original.NativeProperties.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(props.AsSpan(364), 4);
        BinaryPrimitives.WriteUInt32LittleEndian(props.AsSpan(376), 6);
        BinaryPrimitives.WriteUInt32LittleEndian(props.AsSpan(392), 9);
        BinaryPrimitives.WriteUInt32LittleEndian(props.AsSpan(412), 13);
        Assert.True(DirectVulkanPhysicalProfile.TryCreate(props, original.NativeMemoryProperties, 1024, 1UL << 30, out var profile));
        var budget = new DirectVulkanDescriptorBudget(profile);
        Assert.True(budget.Add(1, 4, 1));
        Assert.True(budget.Add(2, 2, 1));
        Assert.False(budget.Add(0, 1, 1));
        budget = new(profile);
        Assert.True(budget.Add(1, 4, 1));
        Assert.True(budget.Add(1, 4, 16));
        Assert.True(budget.Add(1, 1, 32));
        Assert.False(budget.Add(1, 1, 32));
        budget = new(profile);
        Assert.True(budget.Add(2, 6, 1));
        Assert.True(budget.Add(2, 6, 16));
        Assert.True(budget.Add(2, 1, 32));
        Assert.False(budget.Add(2, 1, 32));
    }

    [Fact]
    public void MultiStageBindingsCountOnceForAggregateButInEveryStage()
    {
        var profile = Profile(stageUniforms: 6, uniformTotal: 10);
        var budget = new DirectVulkanDescriptorBudget(profile);
        Assert.True(budget.Add(6, 6, 0x31));
        Assert.False(budget.Add(6, 1, 16));
        budget = new(profile);
        Assert.True(budget.Add(6, 6, 1 | 16));
        Assert.True(budget.Add(6, 4, 32)); // aggregate exactly ten, not sixteen
        Assert.False(budget.Add(6, 1, 32));
    }

    [Fact]
    public void StorageImagesRespectNativeStageAndAggregateCounts()
    {
        var profile = Profile();
        var budget = new DirectVulkanDescriptorBudget(profile);
        Assert.True(budget.Add(3, 4, 32));
        Assert.False(budget.Add(3, 1, 32));
        var native = profile.NativeProperties.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(native.AsSpan(380), 2);
        Assert.True(DirectVulkanPhysicalProfile.TryCreate(native, profile.NativeMemoryProperties, 1024, 1UL << 30, out var lower));
        budget = new(lower);
        Assert.True(budget.Add(3, 2, 32));
        Assert.False(budget.Add(3, 1, 32));
    }

    [Fact]
    public void InputAttachmentHasIndependentFragmentAndAggregateLimit()
    {
        var profile = Profile(stageResources: 5);
        var budget = new DirectVulkanDescriptorBudget(profile);
        Assert.True(budget.Add(10, 4, 16));
        Assert.True(budget.FragmentColorsFit(1));
        Assert.False(budget.FragmentColorsFit(2));
        Assert.False(budget.Add(10, 1, 16));
        Assert.False(new DirectVulkanDescriptorBudget(profile).Add(10, 1, 1));
        var native = profile.NativeProperties.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(native.AsSpan(384), 0);
        Assert.True(DirectVulkanPhysicalProfile.TryCreate(native, profile.NativeMemoryProperties, 1024, 1UL << 30, out var lower));
        Assert.False(new DirectVulkanDescriptorBudget(lower).Add(10, 1, 16));
    }

    [Fact]
    public void MixedStageResourceCountIsIndependentOfTypeTotals()
    {
        var budget = new DirectVulkanDescriptorBudget(Profile(stageResources: 128));
        Assert.True(budget.Add(6, 36, 32));
        Assert.True(budget.Add(6, 36, 32));
        Assert.True(budget.Add(7, 55, 32));
        Assert.True(budget.Add(7, 1, 32));
        Assert.False(budget.Add(7, 1, 32));
        budget = new(Profile(stageResources: 127));
        Assert.True(budget.Add(6, 72, 32));
        Assert.True(budget.Add(7, 55, 32));
        Assert.False(budget.Add(7, 1, 32));
    }

    [Fact]
    public void LargeSparseStorageArrayAndOutputRetainReviewedLayoutCapacity()
    {
        var budget = new DirectVulkanDescriptorBudget(Profile());
        Assert.True(budget.Add(7, 1024, 32));
        Assert.True(budget.Add(7, 1, 32));
        Assert.False(budget.Add(7, 1, 32));
        Assert.False(new DirectVulkanDescriptorBudget(Profile()).Add(7, uint.MaxValue, 32));
    }
}
