namespace Podish.Core.Graphics;

// Arithmetic only: never turns a guest address into a native pointer. The
// caller additionally verifies the exact staging VMA identity and prepares
// the guest pages before each transfer.
internal readonly record struct DirectVulkanStagingRange(ulong GuestAddress, ulong NativeOffset, ulong Length)
{
    internal const int ChunkBytes = 256 * 1024;

    internal static bool TryResolve(ulong mappingOffset, ulong mappingLength, ulong guestBase,
        ulong areaStart, ulong areaLength, ulong nativeBase, ulong offset, ulong length,
        out DirectVulkanStagingRange range)
    {
        range = default;
        if (mappingLength == 0 || nativeBase == 0 || guestBase == 0 ||
            areaStart > ulong.MaxValue - areaLength ||
            mappingOffset > ulong.MaxValue - mappingLength ||
            guestBase < areaStart || guestBase - areaStart > areaLength ||
            mappingLength > areaLength - (guestBase - areaStart) ||
            nativeBase > ulong.MaxValue - mappingLength || mappingLength > (ulong)nint.MaxValue ||
            offset < mappingOffset)
            return false;
        ulong delta = offset - mappingOffset;
        if (delta > mappingLength || length > mappingLength - delta) return false;
        range = new(guestBase + delta, delta, length);
        return true;
    }

    internal static int NextChunk(ulong remaining) => (int)Math.Min((ulong)ChunkBytes, remaining);
}
