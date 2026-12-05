namespace Podish.Core.Graphics;

// VkBufferImageCopy footprint for reviewed whole-mip copies. Row length and
// image height are in texels, while row/slice strides are in complete blocks.
// A final edge block is present even when the mip is smaller than one block.
internal static class DirectVulkanTextureCopyLayout
{
    internal const uint Rgba8 = 37, Rgba8Srgb = 43, Bgra8 = 44, Bgra8Srgb = 50,
        Etc2Rgb8 = 147; // VK_FORMAT_ETC2_R8G8B8_UNORM_BLOCK
    internal static ReadOnlySpan<uint> ExtraFormats => [Rgba8Srgb, Bgra8, Bgra8Srgb, Etc2Rgb8];
    internal static bool IsTexture(uint format) => format == Rgba8 || ExtraFormats.Contains(format);
    internal static bool IsCompressed(uint format) => format == Etc2Rgb8;

    internal static bool TryFootprint(uint format, uint width, uint height, uint layers,
        ulong offset, uint rowLength, uint imageHeight, bool upload, out ulong length)
    {
        length = 0;
        bool compressed = IsCompressed(format);
        uint block = compressed ? 4u : 1u, bytes = compressed ? 8u : 4u;
        if (!IsTexture(format) ||
            width == 0 || height == 0 || layers == 0 || offset % bytes != 0 ||
            // Padded uploads are safe because all addressed bytes are staged.
            // Padded downloads would need per-row write tracking to preserve
            // untouched guest padding; keep those tightly packed.
            (!compressed || !upload) && (rowLength != 0 || imageHeight != 0) ||
            rowLength != 0 && (rowLength < width || rowLength % block != 0) ||
            imageHeight != 0 && (imageHeight < height || imageHeight % block != 0))
            return false;
        static ulong Blocks(uint texels, uint block) => ((ulong)texels + block - 1) / block;
        ulong columns = Blocks(width, block), rows = Blocks(height, block);
        try
        {
            ulong pitch = checked(Blocks(rowLength == 0 ? width : rowLength, block) * bytes);
            if (pitch > int.MaxValue) return false;
            ulong slice = checked(pitch * Blocks(imageHeight == 0 ? height : imageHeight, block));
            length = checked((layers - 1) * slice + (rows - 1) * pitch + columns * bytes);
            if (length <= ulong.MaxValue - offset) return true;
            length = 0; return false;
        }
        catch (OverflowException) { length = 0; return false; }
    }
}
