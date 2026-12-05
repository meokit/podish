using System.Buffers.Binary;

namespace Podish.Core.Graphics;

// Draw-time policy is independent of native pointers and driver handles.
// The caller must obtain these bytes from the authoritative coherent
// allocation and publish the identical snapshot before native submit.
internal static class DirectVulkanVertexRange
{
    private const uint MaxOrdinaryDrawInstances = 16;

    internal static bool InstanceRange(uint first, uint count, bool requiresInstanceZero) =>
        count is > 0 and <= MaxOrdinaryDrawInstances &&
        first < DirectVulkanPhysicalProfile.VertexElementsCap &&
        count <= DirectVulkanPhysicalProfile.VertexElementsCap - first &&
        (!requiresInstanceZero || count == 1 && first == 0);

    internal static bool TryIndexRange(ReadOnlySpan<byte> bytes, uint type, uint count,
        int vertexOffset, uint maxIndex, uint vertexLimit, out uint first, out uint last, bool primitiveRestart = false)
    {
        first = uint.MaxValue; last = 0;
        if (type > 1 || count == 0 || count > DirectVulkanPhysicalProfile.IndexElementsCap ||
            vertexLimit == 0 || vertexLimit > DirectVulkanPhysicalProfile.VertexElementsCap ||
            bytes.Length != count * (type == 0 ? 2 : 4))
            return false;

        for (int i = 0; i < count; i++)
        {
            uint value = type == 0 ? BinaryPrimitives.ReadUInt16LittleEndian(bytes[(i * 2)..]) :
                BinaryPrimitives.ReadUInt32LittleEndian(bytes[(i * 4)..]);
            // The fixed core restart value is recognized at its actual index
            // width before signed base-vertex arithmetic or max-index checks.
            if (primitiveRestart && value == (type == 0 ? ushort.MaxValue : uint.MaxValue)) continue;
            long vertex = (long)value + vertexOffset;
            if (value > maxIndex || vertex < 0 || vertex >= vertexLimit) return false;
            first = Math.Min(first, (uint)vertex);
            last = Math.Max(last, (uint)vertex);
        }
        return true;
    }

    // Same allocation, two validated index ranges. Comparing only their
    // common bytes makes repeated and partially overlapping draws legal.
    internal static bool SnapshotsAgree(ulong offset, ReadOnlySpan<byte> bytes,
        ulong otherOffset, ReadOnlySpan<byte> other)
    {
        if (offset > otherOffset) return SnapshotsAgree(otherOffset, other, offset, bytes);
        ulong distance = otherOffset - offset;
        if (distance >= (ulong)bytes.Length) return true;
        int overlap = Math.Min(bytes.Length - (int)distance, other.Length);
        return bytes.Slice((int)distance, overlap).SequenceEqual(other[..overlap]);
    }
}
