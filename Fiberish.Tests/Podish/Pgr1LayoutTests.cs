using Podish.Core.Graphics;
using System.Buffers.Binary;
using Xunit;

namespace Fiberish.Tests.Podish;

public sealed class Pgr1LayoutTests
{
    [Theory]
    [InlineData(1u, 3u, 16384u, 256u, 16384u)]
    [InlineData(65u, 19u, 16384u, 512u, 16384u)]
    [InlineData(37u, 129u, 16384u, 256u, 49152u)]
    [InlineData(101u, 7u, 4096u, 512u, 4096u)]
    [InlineData(4096u, 2048u, 16384u, 16384u, 33554432u)]
    public void CanonicalLayout(uint width, uint height, uint alignment, uint pitch, uint size)
    {
        Assert.True(Pgr1Layout.TryCalculate(width, height, alignment, out uint actualPitch, out uint actualSize));
        Assert.Equal(pitch, actualPitch);
        Assert.Equal(size, actualSize);
    }

    [Theory]
    [InlineData(0u, 1u, 16384u)]
    [InlineData(1u, 0u, 16384u)]
    [InlineData(4097u, 1u, 16384u)]
    [InlineData(4096u, 4096u, 16384u)]
    [InlineData(1u, 1u, 0u)]
    [InlineData(1u, 1u, 1000u)]
    public void InvalidLayout(uint width, uint height, uint alignment) =>
        Assert.False(Pgr1Layout.TryCalculate(width, height, alignment, out _, out _));

    [Theory]
    [InlineData(1u)]
    [InlineData(2u)]
    [InlineData(5u)]
    public void NativeHandleParserChecksAllCanonicalFields(uint format)
    {
        uint[] words = [12, 1, 8, 42, 0x50475231, 37, 129, format, 64, 256, 0, 49152];
        byte[] handle = new byte[Pgr1Layout.NativeHandleSize];
        for (int i = 0; i < words.Length; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(handle.AsSpan(i * 4), words[i]);
        Assert.True(Pgr1Layout.TryParse(handle, 16384, out var parsed));
        Assert.Equal(new Pgr1Metadata(42, 37, 129, format, 64, 256, 0, 49152), parsed);
        Assert.False(Pgr1Layout.TryParse(handle.AsSpan(0, 47), 16384, out _));
        // Different format is allowed only if a real transport format;
        // implementation-defined requests are normalized by allocation.
        int[] invalid = [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11];
        uint[] invalidValues = [0, 2, 9, uint.MaxValue, 0, 4097, 0, 0x22, 65, 260, 4, 16384];
        for (int i = 0; i < invalid.Length; i++)
        {
            int word = invalid[i];
            BinaryPrimitives.WriteUInt32LittleEndian(handle.AsSpan(word * 4), invalidValues[i]);
            Assert.False(Pgr1Layout.TryParse(handle, 16384, out _));
            BinaryPrimitives.WriteUInt32LittleEndian(handle.AsSpan(word * 4), words[word]);
        }
        Assert.Equal(Pgr1Layout.Rgba8888, Pgr1Layout.NormalizeFormat(0x22));
        Assert.Equal(0u, Pgr1Layout.NormalizeFormat(4));
    }
}
