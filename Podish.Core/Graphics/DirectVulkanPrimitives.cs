namespace Podish.Core.Graphics;

// Core VkPrimitiveTopology values. The current profile admits only
// reviewed complete primitive domains; no geometry/tessellation adjacency.
internal static class DirectVulkanPrimitives
{
    internal const uint PointList = 0, LineList = 1, LineStrip = 2, TriangleList = 3, TriangleStrip = 4, TriangleFan = 5;

    internal static bool Supported(uint topology, bool nativeTriangleFan, bool nativeLineOne = false, bool nativePointOne = false) =>
        topology switch
        {
            PointList => nativePointOne,
            LineList or LineStrip => nativeLineOne,
            TriangleList or TriangleStrip => true,
            TriangleFan => nativeTriangleFan,
            _ => false
        };

    internal static bool RestartSupported(uint topology) => topology is LineStrip or TriangleStrip or TriangleFan;

    // Indexed restart splits assembly at each marker. Empty and incomplete
    // segments are legal native semantics and do not imply vertex fetches.
    internal static bool ValidCount(uint topology, uint count, bool restart = false) =>
        restart ? RestartSupported(topology) && count != 0 : topology switch
    {
        PointList => count >= 1,
        LineList => count >= 2 && count % 2 == 0,
        LineStrip => count >= 2,
        TriangleList => count >= 3 && count % 3 == 0,
        TriangleStrip or TriangleFan => count >= 3,
        _ => false
    };
}
