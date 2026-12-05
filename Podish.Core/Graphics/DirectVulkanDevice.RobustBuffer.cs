#if PODISH_NATIVE_VULKAN
namespace Podish.Core.Graphics;

internal sealed unsafe partial class DirectVulkanDevice
{
    private sealed partial class Session
    {
        internal readonly Dictionary<nint, DirectVulkanBaseFeatures> BaseCapabilities = [];
    }

    private sealed partial class Device
    {
        internal bool RobustBufferAccess, IndependentBlend;
    }

    private static DirectVulkanBaseFeatures NativeBaseFeatures(Session s, nint physical)
    {
        if (s.BaseCapabilities.TryGetValue(physical, out var supported)) return supported;
        Span<byte> native = stackalloc byte[DirectVulkanBaseFeatures.Size];
        native.Clear();
        fixed (byte* p = native)
            ((delegate* unmanaged<nint, void*, void>)s.Features)(physical, p);
        supported = DirectVulkanBaseFeatures.FromNative(native);
        s.BaseCapabilities.Add(physical, supported);
        return supported;
    }

    private static void GuestBaseFeatures(Session s, nint physical, Span<byte> features) =>
        NativeBaseFeatures(s, physical).Write(features);

    private static bool ReadBaseFeatureRequest(Session s, nint physical, ReadOnlySpan<byte> features,
        out DirectVulkanBaseFeatures requested) =>
        DirectVulkanBaseFeatures.TryRequest(features, NativeBaseFeatures(s, physical), out requested);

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
