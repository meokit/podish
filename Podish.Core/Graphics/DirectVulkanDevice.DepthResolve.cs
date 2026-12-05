#if PODISH_NATIVE_VULKAN
using Fiberish.Core;

namespace Podish.Core.Graphics;

internal sealed unsafe partial class DirectVulkanDevice
{
    private static readonly byte[] DepthResolveName = "VK_KHR_depth_stencil_resolve\0"u8.ToArray();

    private sealed partial class Session
    {
        internal Dictionary<nint, NativeDepthResolveCapability>? DepthResolveCapabilities;
    }

    private sealed partial class Device
    {
        internal NativeDepthResolveCapability DepthResolveCapability;
    }

    private NativeDepthResolveCapability NativeDepthResolve(Session s, nint physical)
    {
        if (NativeRenderPass2(s, physical) == NativeRenderPass2Path.None) return default;
        s.DepthResolveCapabilities ??= [];
        if (s.DepthResolveCapabilities.TryGetValue(physical, out var capability)) return capability;
        Span<byte> properties = stackalloc byte[824]; properties.Clear();
        fixed (byte* p = properties) ((delegate* unmanaged<nint, void*, void>)s.Properties)(physical, p);
        uint api = U32(properties, 0);
        bool extension = Math.Min(api, s.NativeApi) < Version12 && HasNativeDeviceExtension(s.Instance, physical, DepthResolveName);
        if (Math.Min(api, s.NativeApi) < Version12 && !extension) return default;
        Span<byte> root = stackalloc byte[840], node = stackalloc byte[32];
        InitHeader(root, 1000059001); InitHeader(node, 1000199000);
        fixed (byte* r = root, n = node)
        {
            PutPointer(root, 8, n);
            ((delegate* unmanaged<nint, void*, void>)s.Properties2)(physical, r);
        }
        Span<byte> format = stackalloc byte[32];
        bool samples = ImageFormat(s.ImageFormatProperties, physical, DepthAttachment | TransferDestination, 0, format, DepthStencil) == Success &&
            (U32(format, 20) & 4) != 0 &&
            ImageFormat(s.ImageFormatProperties, physical, ColorAttachment, 0, format) == Success && (U32(format, 20) & 4) != 0;
        capability = DirectVulkanCapabilityPolicy.DepthResolve(s.NativeApi, api, extension,
            U32(node, 16), U32(node, 20), U32(node, 24) == 1, U32(node, 28) == 1, samples);
        s.DepthResolveCapabilities.Add(physical, capability);
        return capability;
    }
}
#endif
