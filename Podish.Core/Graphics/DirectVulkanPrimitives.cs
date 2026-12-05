namespace Podish.Core.Graphics;

// Core VkPrimitiveTopology values. The current profile admits only
// reviewed complete primitive domains; no geometry/tessellation adjacency.
internal static class DirectVulkanPrimitives
{
    internal const uint TriangleList = 3, TriangleStrip = 4, TriangleFan = 5;

    internal static bool Supported(uint topology, bool nativeTriangleFan) =>
        topology is TriangleList or TriangleStrip || topology == TriangleFan && nativeTriangleFan;

    internal static bool ValidCount(uint topology, uint count) => topology switch
    {
        TriangleList => count >= 3 && count % 3 == 0,
        TriangleStrip or TriangleFan => count >= 3,
        _ => false
    };
}
