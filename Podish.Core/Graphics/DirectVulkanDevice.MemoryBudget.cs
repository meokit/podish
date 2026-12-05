#if PODISH_NATIVE_VULKAN
using Fiberish.Core;

namespace Podish.Core.Graphics;

internal sealed unsafe partial class DirectVulkanDevice
{
    private static void WriteMemoryProperties(Session s, FiberTask task, nint physical, ulong output)
    {
        Span<byte> memory = stackalloc byte[520];
        s.PhysicalProfiles[physical].NativeMemoryProperties.CopyTo(memory);
        // This virtual device cannot allocate the entire physical heap.
        // Report its bounded accessible size, not current free bytes or a
        // reservation. Shared container/device quotas can still cause OOM.
        uint heaps = U32(memory, 260);
        for (int i = 0; i < heaps; i++)
            Put64(memory, 264 + i * 16, Math.Min(U64(memory, 264 + i * 16), DirectVulkanMemoryBudget.DeviceByteCap));
        Write(task, output, memory);
    }
}
#endif
