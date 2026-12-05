using System.Buffers.Binary;
using Podish.Core.Graphics;
using Xunit;

namespace Fiberish.Tests.Podish;

public sealed class DirectVulkanPhysicalProfileTests
{
    private static void Put(Span<byte> data, int offset, uint value) =>
        BinaryPrimitives.WriteUInt32LittleEndian(data[offset..], value);
    private static uint Get(ReadOnlySpan<byte> data, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);

    internal static DirectVulkanPhysicalProfile Profile(uint nativeCount = 4096, ulong allocationSize = 1UL << 30,
        uint nativeSide = 4096, uint nativeLayers = 256, uint slots = 1024, ulong heapSize = 1UL << 30,
        uint colors = 8, uint fragmentOutputs = 8, uint combinedOutputs = 4096, uint framebufferLayers = 256)
    {
        Span<byte> properties = stackalloc byte[824], memory = stackalloc byte[520];
        properties.Clear(); memory.Clear();
        Put(properties, 0, (1u << 22) | (1u << 12));
        foreach (int offset in new[] {300, 308, 576, 580, 660, 664}) Put(properties, offset, nativeSide);
        Put(properties, 424, 32); Put(properties, 428, 32); Put(properties, 432, 2047); Put(properties, 436, 2048); Put(properties, 556, uint.MaxValue); Put(properties, 440, 128); Put(properties, 496, 128);
        Put(properties, 360, 32); Put(properties, 500, fragmentOutputs); Put(properties, 508, combinedOutputs); Put(properties, 688, colors); Put(properties, 312, nativeLayers); Put(properties, 668, framebufferLayers); Put(properties, 328, 256); Put(properties, 332, nativeCount);
        Put(properties, 740, 0x3f800000); Put(properties, 744, BitConverter.SingleToUInt32Bits(511));
        Put(properties, 748, 0x3f800000); Put(properties, 752, 0x3f800000);
        Put(properties, 316, uint.MaxValue); Put(properties, 320, uint.MaxValue); Put(properties, 324, uint.MaxValue);
        Put(memory, 0, 1); Put(memory, 4, 7); Put(memory, 260, 1);
        BinaryPrimitives.WriteUInt64LittleEndian(memory[264..], heapSize);
        Assert.True(DirectVulkanPhysicalProfile.TryCreate(properties, memory, slots, allocationSize, out var profile));
        properties.Clear(); memory.Clear(); // profile owns independent immutable snapshots
        return profile;
    }

    [Fact]
    public void HigherNativeLimitsDoNotRaiseDefaultGuestLimits()
    {
        var profile = Profile();
        Assert.True(profile.NativePointOne && profile.NativeLineOne);
        Assert.Equal(0x3f800000u, Get(profile.GuestProperties, 744));
        Assert.Equal(0x3f800000u, Get(profile.GuestProperties, 752));
        Assert.Equal(4096u, profile.NativeAllocationCount);
        Assert.Equal(2048u, profile.AllocationCount);
        Assert.Equal(2048u, profile.ImageSide);
        Assert.Equal(512u, profile.CubeSide);
        Assert.Equal(profile.CubeSide, Get(profile.GuestProperties, 308));
        Assert.Equal(256u, profile.ArrayLayers);
        Assert.Equal(256u, profile.FramebufferLayers);
        Assert.Equal(1024u, profile.DescriptorSlots);
        Assert.Equal(4u, profile.DescriptorSets);
        Assert.Equal(8u, profile.ColorAttachments);
        Assert.Equal(16u, profile.VertexAttributes); Assert.Equal(16u, profile.VertexBindings);
        Assert.Equal(2047u, profile.VertexAttributeOffset); Assert.Equal(2048u, profile.VertexStride); Assert.Equal(1023u, profile.MaxDrawIndex);
        Assert.Equal(64u, profile.VertexOutputComponents); Assert.Equal(64u, profile.FragmentInputComponents);
        Assert.Equal(32UL * 1024 * 1024, profile.AllocationBytes);
        Assert.Equal(16UL * 1024 * 1024, profile.BufferBytes);
        Assert.Equal(2048u, Get(profile.GuestProperties, 332));
        Assert.Equal(4096u, Get(profile.NativeProperties, 332));
        Assert.Equal((uint)profile.BufferBytes, Get(profile.GuestProperties, 324));
        Assert.Equal((uint)(profile.BufferBytes / 4), Get(profile.GuestProperties, 316));
        Assert.Equal(1UL << 30, profile.MemoryTypes[0].HeapSize);
    }

    [Fact]
    public void LowerNativeLimitsAlsoConstrainCreationProfile()
    {
        var profile = Profile(nativeCount: 28, allocationSize: 8UL * 1024 * 1024,
            nativeSide: 512, nativeLayers: 4, slots: 8);
        Assert.Equal(12u, profile.AllocationCount);
        Assert.Equal(512u, profile.ImageSide);
        Assert.Equal(512u, profile.ViewportWidth);
        Assert.Equal(512u, profile.FramebufferHeight);
        Assert.Equal(4u, profile.ArrayLayers);
        Assert.Equal(4u, profile.FramebufferLayers);
        Assert.Equal(8u, profile.DescriptorSlots);
        Assert.Equal(8UL * 1024 * 1024, profile.AllocationBytes);
        Assert.Equal(profile.AllocationBytes, profile.BufferBytes);
        Assert.Equal(profile.ImageSide, Get(profile.GuestProperties, 300));
        Assert.Equal(profile.ArrayLayers, Get(profile.GuestProperties, 312));
    }

    [Theory]
    [InlineData(1u, 1u, 1u)]
    [InlineData(32u, 8u, 4u)]
    public void DynamicBufferDescriptorsAreBoundedByNativeAndReviewedCount(uint native, uint expected, uint expectedStorage)
    {
        var original = Profile();
        var props = original.NativeProperties.ToArray();
        Put(props, 396, 64); Put(props, 400, native); Put(props, 404, 64); Put(props, 408, native);
        Assert.True(DirectVulkanPhysicalProfile.TryCreate(props, original.NativeMemoryProperties, 1024, 1UL << 30, out var profile));
        Assert.Equal(expected, profile.DynamicUniforms);
        Assert.Equal(expected, Get(profile.GuestProperties, 400));
        Assert.Equal(expectedStorage, profile.DynamicStorages);
        Assert.Equal(expectedStorage, Get(profile.GuestProperties, 408));
        Assert.Equal(native, Get(profile.NativeProperties, 400));
    }

    [Theory]
    [InlineData(1024u, 1024u, 2u, 8u, 8u, 1u)]
    [InlineData(1024u, 4u, 4u, 16u, 4u, 4u)]
    [InlineData(4u, 1024u, 1024u, 1u, 1u, 1u)]
    [InlineData(1024u, 1024u, 1024u, 128u, 16u, 8u)]
    [InlineData(64u, 1024u, 1024u, 16u, 8u, 4u)]
    public void ComputeLocalSizeCapsRemainBoundedByNativeProperties(
        uint nativeInvocations, uint nativeX, uint nativeY, uint invocations, uint x, uint y)
    {
        var original = Profile();
        var props = original.NativeProperties.ToArray();
        Put(props, 528, nativeInvocations); Put(props, 532, nativeX); Put(props, 536, nativeY); Put(props, 540, 64);
        Assert.True(DirectVulkanPhysicalProfile.TryCreate(props, original.NativeMemoryProperties, 1024, 1UL << 30, out var profile));
        Assert.Equal(invocations, Get(profile.GuestProperties, 528));
        Assert.Equal(x, Get(profile.GuestProperties, 532));
        Assert.Equal(y, Get(profile.GuestProperties, 536));
        Assert.Equal(1u, Get(profile.GuestProperties, 540));
        Assert.Equal(nativeInvocations, Get(profile.NativeProperties, 528));
    }

    [Theory]
    [InlineData(64u, false, 64u)]
    [InlineData(32768u, false, 128u)]
    [InlineData(512u, true, 512u)]
    [InlineData(32768u, true, 1024u)]
    public void SharedComputeMemoryCapIntersectsNativeLimit(uint native, bool wide, uint expected)
    {
        var original = Profile();
        var props = original.NativeProperties.ToArray();
        Put(props, 512, native);
        if (wide) { Put(props, 528, 128); Put(props, 532, 16); Put(props, 536, 8); Put(props, 540, 1); }
        Assert.True(DirectVulkanPhysicalProfile.TryCreate(props, original.NativeMemoryProperties, 1024, 1UL << 30, out var profile));
        Assert.Equal(expected, Get(profile.GuestProperties, 512));
        Assert.Equal(native, Get(profile.NativeProperties, 512));
    }

    [Fact]
    public void VertexInputCountsIntersectNativeLimitsIndependently()
    {
        var original = Profile();
        var props = original.NativeProperties.ToArray();
        Put(props, 424, 8); Put(props, 428, 3); Put(props, 432, 256); Put(props, 436, 1024); Put(props, 440, 32); Put(props, 496, 28);
        Assert.True(DirectVulkanPhysicalProfile.TryCreate(props, original.NativeMemoryProperties, 1024, 1UL << 30, out var profile));
        Assert.Equal(8u, profile.VertexAttributes); Assert.Equal(3u, profile.VertexBindings);
        Assert.Equal(8u, Get(profile.GuestProperties, 424)); Assert.Equal(3u, Get(profile.GuestProperties, 428));
        Assert.Equal(256u, profile.VertexAttributeOffset); Assert.Equal(1024u, profile.VertexStride);
        Assert.Equal(256u, Get(profile.GuestProperties, 432)); Assert.Equal(1024u, Get(profile.GuestProperties, 436));
        Assert.Equal(32u, profile.VertexOutputComponents); Assert.Equal(28u, profile.FragmentInputComponents);
        Assert.Equal(32u, Get(profile.GuestProperties, 440)); Assert.Equal(28u, Get(profile.GuestProperties, 496));
    }

    [Fact]
    public void LowerNativeCubeLimitConstrainsProfileIndependently()
    {
        var original = Profile();
        var props = original.NativeProperties.ToArray();
        Put(props, 308, 128);
        Assert.True(DirectVulkanPhysicalProfile.TryCreate(props, original.NativeMemoryProperties, 1024, 1UL << 30, out var profile));
        Assert.Equal(2048u, profile.ImageSide);
        Assert.Equal(128u, profile.CubeSide);
        Assert.Equal(128u, Get(profile.GuestProperties, 308));
    }

    [Fact]
    public void NativeFramebufferLimitIsIndependentOfImageLayers()
    {
        var profile = Profile(nativeLayers: 16, framebufferLayers: 4);
        Assert.Equal(16u, profile.ArrayLayers);
        Assert.Equal(4u, profile.FramebufferLayers);
        Assert.Equal(4u, Get(profile.GuestProperties, 668));
    }

    [Theory]
    [InlineData(1u, 8u, 8u)]
    [InlineData(8u, 1u, 8u)]
    [InlineData(8u, 8u, 1u)]
    public void ColorAttachmentsIntersectAllNativeOutputLimits(uint colors, uint fragmentOutputs, uint combinedOutputs)
    {
        var profile = Profile(colors: colors, fragmentOutputs: fragmentOutputs, combinedOutputs: combinedOutputs);
        Assert.Equal(1u, profile.ColorAttachments);
        Assert.Equal(1u, Get(profile.GuestProperties, 688));
        Assert.Equal(1u, Get(profile.GuestProperties, 500));
    }

    [Fact]
    public void IncompleteNativeSnapshotIsRejected()
    {
        var good = Profile();
        Assert.False(DirectVulkanPhysicalProfile.TryCreate(good.NativeProperties, good.NativeMemoryProperties, 0, 1024, out _));
        Assert.False(DirectVulkanPhysicalProfile.TryCreate(good.NativeProperties, good.NativeMemoryProperties, 16, 0, out _));
        byte[] memory = good.NativeMemoryProperties.ToArray();
        Put(memory, 8, 1); // invalid heap index
        Assert.False(DirectVulkanPhysicalProfile.TryCreate(good.NativeProperties, memory, 16, 1024, out _));
    }
}
