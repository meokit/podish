#if PODISH_NATIVE_VULKAN
namespace Podish.Core.Graphics;

internal sealed unsafe partial class DirectVulkanDevice
{
    private sealed partial class Session
    {
        internal readonly Dictionary<nint, bool> RobustCapabilities = [];
    }

    private sealed partial class Device
    {
        internal bool RobustBufferAccess;
    }

    private static bool NativeRobustBufferAccess(Session s, nint physical)
    {
        if (s.RobustCapabilities.TryGetValue(physical, out bool supported)) return supported;
        Span<byte> native = stackalloc byte[220];
        native.Clear();
        fixed (byte* p = native)
            ((delegate* unmanaged<nint, void*, void>)s.Features)(physical, p);
        supported = U32(native, 0) == 1;
        s.RobustCapabilities.Add(physical, supported);
        return supported;
    }

    private static void GuestBaseFeatures(Session s, nint physical, Span<byte> features)
    {
        features.Clear();
        Put32(features, 0, NativeRobustBufferAccess(s, physical) ? 1u : 0u);
    }

    private static bool ReadBaseFeatureRequest(Session s, nint physical, ReadOnlySpan<byte> features, out bool robust)
    {
        robust = U32(features, 0) == 1;
        return U32(features, 0) <= 1 && features[4..].IndexOfAnyExcept((byte)0) < 0 &&
            (!robust || NativeRobustBufferAccess(s, physical));
    }

    // Robustness is not an ownership grant. For the bounded static shader
    // profile, permit a short descriptor only if the entire declared block is
    // inside a small, exclusively dedicated, ordinary emulator-owned buffer.
    // Stage the entire buffer because core robustness need not return zero or
    // discard every out-of-range access. Never infer any extra accessible
    // memory from the feature bit or from native memory alignment.
    private static bool TryRobustRange(Device d, ulong token, ulong offset, ulong descriptorRange,
        ulong minimum, uint usage, out ResourceRange range)
    {
        range = default;
        return d.RobustBufferAccess && offset == 0 && descriptorRange != 0 &&
            (descriptorRange & 15) == 0 && d.Buffers.TryGetValue(token, out var buffer) &&
            minimum <= buffer.Size && buffer.Size <= 4096 && (buffer.Size & 15) == 0 &&
            TryResourceRange(d, token, 0, buffer.Size, usage, out _, out range) &&
            d.Allocations.TryGetValue(range.MemoryToken, out var memory) &&
            memory.DedicatedToken == token && !memory.ImageOnly;
    }
}
#endif
