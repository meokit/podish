using System.Buffers.Binary;
using Podish.Core.Graphics;
using Xunit;

namespace Fiberish.Tests.Podish;

public sealed class DirectVulkanBaseFeaturesTests
{
    [Fact]
    public void OnlyReviewedNativeBitsCanBeAdvertised()
    {
        byte[] native = new byte[DirectVulkanBaseFeatures.Size];
        for (int i = 0; i < native.Length; i += 4)
            BinaryPrimitives.WriteUInt32LittleEndian(native.AsSpan(i), 1);
        var available = DirectVulkanBaseFeatures.FromNative(native);
        Assert.True(available.RobustBufferAccess);
        Assert.True(available.IndependentBlend);
        available.Write(native);
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(native));
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(native.AsSpan(12)));
        Assert.All(native.AsSpan(4, 8).ToArray(), b => Assert.Equal(0, b));
        Assert.All(native.AsSpan(16).ToArray(), b => Assert.Equal(0, b));
    }

    [Fact]
    public void IndependentBlendIsEnabledOnlyWhenRequestedAndAvailable()
    {
        byte[] guest = new byte[DirectVulkanBaseFeatures.Size];
        var host = new DirectVulkanBaseFeatures(true, true);
        Assert.True(DirectVulkanBaseFeatures.TryRequest(guest, host, out var requested));
        Assert.Equal(default, requested);
        new DirectVulkanBaseFeatures(false, true).Write(guest);
        Assert.False(DirectVulkanBaseFeatures.TryRequest(guest, new(true, false), out _));
        Assert.True(DirectVulkanBaseFeatures.TryRequest(guest, host, out requested));
        Assert.False(requested.RobustBufferAccess);
        Assert.True(requested.IndependentBlend);
        new DirectVulkanBaseFeatures(true, false).Write(guest);
        Assert.True(DirectVulkanBaseFeatures.TryRequest(guest, host, out requested));
        Assert.True(requested.RobustBufferAccess);
        Assert.False(requested.IndependentBlend);
    }

    [Fact]
    public void UnknownOrNonBooleanBaseFeaturesAreRejected()
    {
        byte[] guest = new byte[DirectVulkanBaseFeatures.Size];
        var host = new DirectVulkanBaseFeatures(true, true);
        BinaryPrimitives.WriteUInt32LittleEndian(guest.AsSpan(12), 2);
        Assert.False(DirectVulkanBaseFeatures.TryRequest(guest, host, out _));
        guest.AsSpan().Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(guest.AsSpan(4), 1);
        Assert.False(DirectVulkanBaseFeatures.TryRequest(guest, host, out _));
    }
}
