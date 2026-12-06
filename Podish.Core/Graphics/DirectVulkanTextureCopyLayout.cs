namespace Podish.Core.Graphics;

// VkBufferImageCopy footprint for reviewed whole-mip copies. Row length and
// image height are in texels, while row/slice strides are in complete blocks.
// A final edge block is present even when the mip is smaller than one block.
internal static class DirectVulkanTextureCopyLayout
{
    internal const uint Rgba8 = 37, Rgba8Srgb = 43, Bgra8 = 44, Bgra8Srgb = 50, Rgba16Float = 97,
        Etc2Rgb8 = 147; // VK_FORMAT_ETC2_R8G8B8_UNORM_BLOCK

    // Explicit reviewed format inventory; never infer support from adjacent
    // enum values or the presence of a native compression-family feature.
    internal readonly record struct FormatLayout(uint Format, uint Width, uint Height, uint Bytes)
    {
        internal bool Compressed => Width != 1 || Height != 1;
    }
    private static readonly FormatLayout[] ExtraLayouts =
    [
        new(Rgba8Srgb, 1, 1, 4), new(Bgra8, 1, 1, 4), new(Bgra8Srgb, 1, 1, 4), new(Rgba16Float, 1, 1, 8),
        new(147, 4, 4, 8),  // ETC2 RGB8 UNORM
        new(148, 4, 4, 8),  // ETC2 RGB8 sRGB
        new(149, 4, 4, 8),  // ETC2 RGB8 A1 UNORM
        new(150, 4, 4, 8),  // ETC2 RGB8 A1 sRGB
        new(151, 4, 4, 16), // ETC2 RGBA8 UNORM
        new(152, 4, 4, 16), // ETC2 RGBA8 sRGB
        new(153, 4, 4, 8),  // EAC R11 UNORM
        new(154, 4, 4, 8),  // EAC R11 SNORM
        new(155, 4, 4, 16), // EAC RG11 UNORM
        new(156, 4, 4, 16), // EAC RG11 SNORM
        new(157, 4, 4, 16), // ASTC 4x4 UNORM
        new(158, 4, 4, 16), // ASTC 4x4 sRGB
        new(159, 5, 4, 16), // ASTC 5x4 UNORM
        new(160, 5, 4, 16), // ASTC 5x4 sRGB
        new(161, 5, 5, 16), // ASTC 5x5 UNORM
        new(162, 5, 5, 16), // ASTC 5x5 sRGB
        new(163, 6, 5, 16), // ASTC 6x5 UNORM
        new(164, 6, 5, 16), // ASTC 6x5 sRGB
        new(165, 6, 6, 16), // ASTC 6x6 UNORM
        new(166, 6, 6, 16), // ASTC 6x6 sRGB
        new(167, 8, 5, 16), // ASTC 8x5 UNORM
        new(168, 8, 5, 16), // ASTC 8x5 sRGB
        new(169, 8, 6, 16), // ASTC 8x6 UNORM
        new(170, 8, 6, 16), // ASTC 8x6 sRGB
        new(171, 8, 8, 16), // ASTC 8x8 UNORM
        new(172, 8, 8, 16), // ASTC 8x8 sRGB
        new(173, 10, 5, 16), // ASTC 10x5 UNORM
        new(174, 10, 5, 16), // ASTC 10x5 sRGB
        new(175, 10, 6, 16), // ASTC 10x6 UNORM
        new(176, 10, 6, 16), // ASTC 10x6 sRGB
        new(177, 10, 8, 16), // ASTC 10x8 UNORM
        new(178, 10, 8, 16), // ASTC 10x8 sRGB
        new(179, 10, 10, 16), // ASTC 10x10 UNORM
        new(180, 10, 10, 16), // ASTC 10x10 sRGB
        new(181, 12, 10, 16), // ASTC 12x10 UNORM
        new(182, 12, 10, 16), // ASTC 12x10 sRGB
        new(183, 12, 12, 16), // ASTC 12x12 UNORM
        new(184, 12, 12, 16), // ASTC 12x12 sRGB
    ];
    internal static ReadOnlySpan<FormatLayout> ExtraFormats => ExtraLayouts;
    internal static bool TryLayout(uint format, out FormatLayout layout)
    {
        if (format == Rgba8) { layout = new(Rgba8, 1, 1, 4); return true; }
        foreach (var candidate in ExtraFormats)
            if (candidate.Format == format) { layout = candidate; return true; }
        layout = default; return false;
    }
    internal static bool IsTexture(uint format) => TryLayout(format, out _);
    internal static bool IsCompressed(uint format) => TryLayout(format, out var layout) && layout.Compressed;

    // Same-format image copy regions. Nonzero offsets must be block
    // aligned; a short terminal block is legal only at the mip edge.
    internal static bool TryRegion(uint format, uint mipWidth, uint mipHeight,
        uint x, uint y, uint width, uint height, out bool whole)
    {
        whole = false;
        if (!TryLayout(format, out var layout) || width == 0 || height == 0 ||
            x >= mipWidth || y >= mipHeight || width > mipWidth - x || height > mipHeight - y ||
            x % layout.Width != 0 || y % layout.Height != 0 ||
            width % layout.Width != 0 && width != mipWidth - x ||
            height % layout.Height != 0 && height != mipHeight - y)
            return false;
        whole = x == 0 && y == 0 && width == mipWidth && height == mipHeight;
        return true;
    }

    internal static bool TryFootprint(uint format, uint width, uint height, uint layers,
        ulong offset, uint rowLength, uint imageHeight, bool upload, out ulong length)
    {
        length = 0;
        if (!TryLayout(format, out var layout)) return false;
        uint blockWidth = layout.Width, blockHeight = layout.Height, bytes = layout.Bytes;
        if (width == 0 || height == 0 || layers == 0 || offset % bytes != 0 ||
            // Padded uploads are safe because all addressed bytes are staged.
            // Padded downloads would need per-row write tracking to preserve
            // untouched guest padding; keep those tightly packed.
            (!layout.Compressed || !upload) && (rowLength != 0 || imageHeight != 0) ||
            rowLength != 0 && (rowLength < width || rowLength % blockWidth != 0) ||
            imageHeight != 0 && (imageHeight < height || imageHeight % blockHeight != 0))
            return false;
        static ulong Blocks(uint texels, uint block) => ((ulong)texels + block - 1) / block;
        ulong columns = Blocks(width, blockWidth), rows = Blocks(height, blockHeight);
        try
        {
            ulong pitch = checked(Blocks(rowLength == 0 ? width : rowLength, blockWidth) * bytes);
            if (pitch > int.MaxValue) return false;
            ulong slice = checked(pitch * Blocks(imageHeight == 0 ? height : imageHeight, blockHeight));
            length = checked((layers - 1) * slice + (rows - 1) * pitch + columns * bytes);
            if (length <= ulong.MaxValue - offset) return true;
            length = 0; return false;
        }
        catch (OverflowException) { length = 0; return false; }
    }
}
