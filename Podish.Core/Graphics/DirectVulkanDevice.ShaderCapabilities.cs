#if PODISH_NATIVE_VULKAN
namespace Podish.Core.Graphics;

internal sealed unsafe partial class DirectVulkanDevice
{
    private sealed partial class Device
    {
        internal ShaderTarget ShaderTarget;
        internal bool SubgroupBasic;
    }

    private static NativeSubgroupCapability NativeSubgroup(Session s, nint physical)
    {
        // The native core 1.1 query is never exposed as a guest core name
        // while the guest core version remains 1.0.
        if (s.NativeApi < Version11) return default;
        Span<byte> root = stackalloc byte[840], node = stackalloc byte[32];
        InitHeader(root, 1000059001);
        InitHeader(node, 1000094000);
        fixed (byte* r = root, n = node)
        {
            PutPointer(root, 8, n);
            ((delegate* unmanaged<nint, void*, void>)s.Properties2)(physical, r);
        }
        if (U32(root, 16) < Version11) return default;
        return new NativeSubgroupCapability(U32(node, 16), U32(node, 20), U32(node, 24));
    }
}
#endif
