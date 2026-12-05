#if PODISH_NATIVE_VULKAN
namespace Podish.Core.Graphics;

internal sealed unsafe partial class DirectVulkanDevice
{
    private sealed partial class Device
    {
        internal ShaderTarget ShaderTarget;
        internal bool SubgroupBasic, Storage16;
    }

    private sealed partial class Session
    {
        internal readonly Dictionary<nint, bool> Storage16Capabilities = [], DrawParameterCapabilities = [], LayerCapabilities = [];
    }

    private bool NativeStorage16(Session s, nint physical)
    {
        // The guest extension requires Properties2 + storage-buffer class.
        // Production native API floor is 1.1, so no native KHR name needed.
        if ((s.InstanceExtensions & GuestExtension.Properties2) == 0 ||
            !DirectVulkanCapabilityPolicy.StorageBufferStorageClass(s.NativeApi, s.PhysicalProfiles[physical].NativeApi, _shaderValidator != null))
            return false;
        return NativeSingleFeature(s, physical, 1000083000, s.Storage16Capabilities);
    }

    private static readonly byte[] ShaderViewportIndexLayerName = "VK_EXT_shader_viewport_index_layer\0"u8.ToArray();

    private bool NativeShaderViewportIndexLayer(Session s, nint physical)
    {
        if (_shaderValidator == null) return false;
        if (!s.LayerCapabilities.TryGetValue(physical, out bool supported))
            s.LayerCapabilities.Add(physical, supported = HasNativeDeviceExtension(s.Instance, physical, ShaderViewportIndexLayerName));
        return supported;
    }

    private bool NativeDrawParameters(Session s, nint physical) =>
        DirectVulkanCapabilityPolicy.StorageBufferStorageClass(s.NativeApi, s.PhysicalProfiles[physical].NativeApi, _shaderValidator != null) &&
            NativeSingleFeature(s, physical, 1000063000, s.DrawParameterCapabilities);

    private bool NativeSingleFeature(Session s, nint physical, uint structureType, Dictionary<nint, bool> cache)
    {
        if (cache.TryGetValue(physical, out bool supported)) return supported;
        nint features = Proc(s.Instance, "vkGetPhysicalDeviceFeatures2\0"u8);
        if (features == 0) return false;
        Span<byte> root = stackalloc byte[240], node = stackalloc byte[32];
        InitHeader(root, 1000059000); InitHeader(node, structureType);
        fixed (byte* r = root, n = node)
        {
            PutPointer(root, 8, n);
            ((delegate* unmanaged<nint, void*, void>)features)(physical, r);
        }
        supported = U32(node, 16) == 1;
        cache.Add(physical, supported);
        return supported;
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
