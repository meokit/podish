#if PODISH_NATIVE_VULKAN
namespace Podish.Core.Graphics;

internal sealed unsafe partial class DirectVulkanDevice
{
    private sealed partial class Session
    {
        internal Dictionary<nint, DirectVulkanPhysicalProfile> PhysicalProfiles = [];
    }

    private sealed partial class Device
    {
        internal DirectVulkanPhysicalProfile Profile = null!;
    }

    private static bool ReadPhysicalProfile(Session s, nint physical, out DirectVulkanPhysicalProfile profile)
    {
        // Native core floor is Vulkan 1.1; maintenance3 properties are
        // available even if the guest does not enable that KHR extension.
        Span<byte> root = stackalloc byte[840], maintenance = stackalloc byte[32], memory = stackalloc byte[520];
        InitHeader(root, 1000059001); InitHeader(maintenance, 1000168000); memory.Clear();
        fixed (byte* r = root, m = maintenance, p = memory)
        {
            PutPointer(root, 8, m);
            ((delegate* unmanaged<nint, void*, void>)s.Properties2)(physical, r);
            ((delegate* unmanaged<nint, void*, void>)s.Memory)(physical, p);
        }
        return DirectVulkanPhysicalProfile.TryCreate(root[16..], memory, U32(maintenance, 16), U64(maintenance, 24), out profile);
    }
}
#endif
