using System.Buffers.Binary;
using Podish.Core.Graphics;
using Xunit;

namespace Fiberish.Tests.Podish;

public sealed class DirectVulkanVertexRangeTests
{
    [Fact]
    public void ActualIndexRangeIncludesSignedBaseVertexAndSparseIndices()
    {
        byte[] data = [5,0,3,0,4,0,5,0,4,0,3,0];
        Assert.True(DirectVulkanVertexRange.TryIndexRange(data, 0, 6, -1, 1023, 8, out uint first, out uint last));
        Assert.Equal(2u, first);
        Assert.Equal(4u, last);
        Assert.True(DirectVulkanVertexRange.TryIndexRange(data, 0, 6, 1, 1023, 8, out first, out last));
        Assert.Equal(4u, first);
        Assert.Equal(6u, last);
    }

    [Fact]
    public void ActualRangeRespectsAllStreamCapacityAndSnapshotWidth()
    {
        byte[] data = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(data, 1);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), 7);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(8), 3);
        Assert.True(DirectVulkanVertexRange.TryIndexRange(data, 1, 3, 0, 1023, 8, out uint first, out uint last));
        Assert.Equal(1u, first); Assert.Equal(7u, last);
        Assert.False(DirectVulkanVertexRange.TryIndexRange(data, 1, 3, 0, 1023, 7, out _, out _));
        Assert.False(DirectVulkanVertexRange.TryIndexRange(data, 1, 3, -2, 1023, 8, out _, out _));
        Assert.False(DirectVulkanVertexRange.TryIndexRange(data.AsSpan(0, 8), 1, 3, 0, 1023, 8, out _, out _));
        Assert.False(DirectVulkanVertexRange.TryIndexRange(data, 1, 3, 0, 6, 8, out _, out _));
    }

    [Fact]
    public void OverlappingDrawSnapshotsMustDescribeOneConsistentPayload()
    {
        byte[] first = [1,2,3,4,5,6];
        Assert.True(DirectVulkanVertexRange.SnapshotsAgree(16, first, 16, first));
        Assert.True(DirectVulkanVertexRange.SnapshotsAgree(16, first, 20, [5,6,7,8]));
        Assert.True(DirectVulkanVertexRange.SnapshotsAgree(20, [5,6,7,8], 16, first));
        Assert.True(DirectVulkanVertexRange.SnapshotsAgree(16, first, 32, [9,9]));
        Assert.False(DirectVulkanVertexRange.SnapshotsAgree(16, first, 20, [5,7,7,8]));
        Assert.False(DirectVulkanVertexRange.SnapshotsAgree(16, first, 16, [1,2,3,4,5,7]));
    }

    [Fact]
    public void OrdinaryInstanceRangeKeepsAggregateProofAndCaps()
    {
        Assert.True(DirectVulkanVertexRange.InstanceRange(2, 3, false));
        Assert.True(DirectVulkanVertexRange.InstanceRange(1008, 16, false));
        Assert.False(DirectVulkanVertexRange.InstanceRange(1009, 16, false));
        Assert.False(DirectVulkanVertexRange.InstanceRange(0, 17, false));
        Assert.False(DirectVulkanVertexRange.InstanceRange(uint.MaxValue, 1, false));
        Assert.False(DirectVulkanVertexRange.InstanceRange(2, 3, true));
        Assert.False(DirectVulkanVertexRange.InstanceRange(0, 2, true));
        Assert.True(DirectVulkanVertexRange.InstanceRange(0, 1, true));
    }

    [Fact]
    public void CoreRestartMarkersDoNotEnterSignedBaseVertexRange()
    {
        byte[] u16 = [255,255,3,0,4,0,255,255,255,255,5,0,255,255];
        Assert.True(DirectVulkanVertexRange.TryIndexRange(u16, 0, 7, -1, 1023, 8, out uint first, out uint last, true));
        Assert.Equal(2u, first); Assert.Equal(4u, last);
        Assert.False(DirectVulkanVertexRange.TryIndexRange(u16, 0, 7, -1, 1023, 8, out _, out _));
        byte[] u32 = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(u32, uint.MaxValue);
        BinaryPrimitives.WriteUInt32LittleEndian(u32.AsSpan(4), 5);
        BinaryPrimitives.WriteUInt32LittleEndian(u32.AsSpan(8), 3);
        BinaryPrimitives.WriteUInt32LittleEndian(u32.AsSpan(12), uint.MaxValue);
        Assert.True(DirectVulkanVertexRange.TryIndexRange(u32, 1, 4, -1, 1023, 8, out first, out last, true));
        Assert.Equal(2u, first); Assert.Equal(4u, last);
        Assert.False(DirectVulkanVertexRange.TryIndexRange(u32, 1, 4, -1, 3, 8, out _, out _, true));
        byte[] markers = [255,255,255,255];
        Assert.True(DirectVulkanVertexRange.TryIndexRange(markers, 0, 2, int.MinValue, 1023, 8, out first, out last, true));
        Assert.Equal(uint.MaxValue, first); Assert.Equal(0u, last);
    }
}
