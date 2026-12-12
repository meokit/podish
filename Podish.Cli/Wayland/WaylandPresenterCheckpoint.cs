using Podish.Wayland;

namespace Podish.Cli.Wayland;

internal sealed record WaylandPresenterSurfaceCheckpoint(ulong SceneSurfaceId, int Width, int Height, int Stride,
    WlShmFormat Format, byte[] Pixels, WaylandSurfaceBounds Bounds, WaylandSurfaceMapping? Mapping,
    WaylandDecorationSceneState Decoration, bool Hidden, WaylandSceneLayer Layer, bool AutoCentered, bool LostGpu = false);

internal sealed record WaylandPresenterCheckpoint(int Version, WaylandPresenterSurfaceCheckpoint[] Surfaces, ulong FrameSequence = 0);
