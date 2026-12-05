namespace Podish.Core.Graphics;

// The scalar type of all reviewed inputs is float32. Native vertex fetch
// converts normalized integers to those shader values; their byte extent
// and component alignment are independent of the SPIR-V vector width.
internal readonly record struct DirectVulkanVertexFormat(uint Format, uint Components, uint Bytes, uint Alignment);

internal static class DirectVulkanVertexFormats
{
    private static readonly DirectVulkanVertexFormat[] Formats =
    [
        new(103, 2, 8, 4),  // VK_FORMAT_R32G32_SFLOAT
        new(106, 3, 12, 4), // VK_FORMAT_R32G32B32_SFLOAT
        new(109, 4, 16, 4), // VK_FORMAT_R32G32B32A32_SFLOAT
        new(37, 4, 4, 1),   // VK_FORMAT_R8G8B8A8_UNORM
        new(38, 4, 4, 1),   // VK_FORMAT_R8G8B8A8_SNORM
        new(9, 1, 1, 1),    // VK_FORMAT_R8_UNORM
        new(77, 2, 4, 2),   // VK_FORMAT_R16G16_UNORM
    ];
    internal static ReadOnlySpan<DirectVulkanVertexFormat> All => Formats;

    internal static bool TryGet(uint format, out DirectVulkanVertexFormat description, out uint bit)
    {
        for (int i = 0; i < Formats.Length; i++)
            if (Formats[i].Format == format)
            {
                description = Formats[i]; bit = 1u << i; return true;
            }
        description = default; bit = 0; return false;
    }
}
