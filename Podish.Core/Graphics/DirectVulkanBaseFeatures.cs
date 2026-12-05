using System.Buffers.Binary;

namespace Podish.Core.Graphics;

// Reviewed subset of the fixed LP64 VkPhysicalDeviceFeatures ABI.
// Only supported bits are queried, advertised and enabled; all other
// fields remain zero, independent of what the native driver implements.
internal readonly record struct DirectVulkanBaseFeatures(bool RobustBufferAccess, bool IndependentBlend)
{
    internal const int Size = 220, RobustOffset = 0, IndependentBlendOffset = 12;

    private static uint Read(ReadOnlySpan<byte> bytes, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(bytes[offset..]);

    internal static DirectVulkanBaseFeatures FromNative(ReadOnlySpan<byte> native) =>
        new(Read(native, RobustOffset) == 1, Read(native, IndependentBlendOffset) == 1);

    internal void Write(Span<byte> bytes)
    {
        bytes.Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(bytes[RobustOffset..], RobustBufferAccess ? 1u : 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes[IndependentBlendOffset..], IndependentBlend ? 1u : 0u);
    }

    internal static bool TryRequest(ReadOnlySpan<byte> guest, DirectVulkanBaseFeatures available,
        out DirectVulkanBaseFeatures requested)
    {
        requested = default;
        if (guest.Length != Size || Read(guest, RobustOffset) > 1 || Read(guest, IndependentBlendOffset) > 1 ||
            guest.Slice(4, 8).IndexOfAnyExcept((byte)0) >= 0 ||
            guest[16..].IndexOfAnyExcept((byte)0) >= 0)
            return false;
        var value = FromNative(guest);
        if (value.RobustBufferAccess && !available.RobustBufferAccess ||
            value.IndependentBlend && !available.IndependentBlend) return false;
        requested = value;
        return true;
    }
}
