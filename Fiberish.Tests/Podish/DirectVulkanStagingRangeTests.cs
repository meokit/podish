using Podish.Core.Graphics;
using Xunit;

namespace Fiberish.Tests.Podish;

public sealed class DirectVulkanStagingRangeTests
{
    [Fact]
    public void ValidUnalignedMappingHasExactBoundedChunks()
    {
        const ulong pageStart = 0x10000, guestStart = pageStart + 31, nativeStart = 0x20000;
        const ulong mapOffset = 31, mappingLength = 3 * 256 * 1024 + 19;
        Assert.True(DirectVulkanStagingRange.TryResolve(mapOffset, mappingLength, guestStart, pageStart,
            mappingLength + 4096, nativeStart, mapOffset + 7, mappingLength - 9, out var range));
        Assert.Equal(guestStart + 7, range.GuestAddress);
        Assert.Equal(7UL, range.NativeOffset);
        Assert.Equal(mappingLength - 9, range.Length);
        ulong total = 0;
        int chunks = 0;
        while (total < range.Length)
        {
            int size = DirectVulkanStagingRange.NextChunk(range.Length - total);
            Assert.InRange(size, 1, DirectVulkanStagingRange.ChunkBytes);
            total += (uint)size; chunks++;
        }
        Assert.Equal(4, chunks);
        Assert.Equal(range.Length, total);
    }

    [Fact]
    public void MappingAndAreaBoundsAreCheckedBeforeTransfer()
    {
        Assert.False(DirectVulkanStagingRange.TryResolve(32, 4096, 0x10020, 0x10000, 4096, 0x20000, 32, 1, out _));
        Assert.False(DirectVulkanStagingRange.TryResolve(32, 4096, 0x10020, 0x10000, 8192, 0x20000, 31, 1, out _));
        Assert.False(DirectVulkanStagingRange.TryResolve(32, 4096, 0x10020, 0x10000, 8192, 0x20000, 32, 4097, out _));
        Assert.False(DirectVulkanStagingRange.TryResolve(ulong.MaxValue - 4, 8, 0x10020, 0x10000, 8192,
            0x20000, ulong.MaxValue - 4, 1, out _));
        Assert.False(DirectVulkanStagingRange.TryResolve(32, 4096, 0x10020, 0x10000, 8192,
            ulong.MaxValue - 128, 32, 1, out _));
        Assert.True(DirectVulkanStagingRange.TryResolve(32, 4096, 0x10020, 0x10000, 8192, 0x20000,
            32 + 4096, 0, out var empty));
        Assert.Equal(0UL, empty.Length);
    }
}
