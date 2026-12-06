#if PODISH_NATIVE_VULKAN
using Fiberish.Core;
using System.Numerics;

namespace Podish.Core.Graphics;

internal sealed unsafe partial class DirectVulkanDevice
{
    private static readonly byte[] MultiviewName = "VK_KHR_multiview\0"u8.ToArray();

    private sealed partial class Session
    {
        internal Dictionary<nint, NativeMultiviewCapability>? MultiviewCapabilities;
    }

    private sealed partial class Device
    {
        internal NativeMultiviewCapability MultiviewCapability;
        internal bool MultiviewEnabled => MultiviewCapability.Path != NativeMultiviewPath.None;
    }

    private NativeMultiviewCapability NativeMultiview(Session s, nint physical)
    {
        // Shader module validation is indispensable for the actual supported
        // ViewIndex domain. A host feature alone never enables the guest.
        if (_shaderValidator == null || (s.InstanceExtensions & GuestExtension.Properties2) == 0) return default;
        s.MultiviewCapabilities ??= [];
        if (s.MultiviewCapabilities.TryGetValue(physical, out var capability)) return capability;
        var properties = s.PhysicalProfiles[physical].NativeProperties;
        uint physicalApi = U32(properties, 0);
        nint features = Proc(s.Instance, "vkGetPhysicalDeviceFeatures2\0"u8);
        if (features == 0 || s.Properties2 == 0) return default;
        bool extension = Math.Min(s.NativeApi, physicalApi) < Version11 &&
            HasNativeDeviceExtension(s.Instance, physical, MultiviewName);
        if (Math.Min(s.NativeApi, physicalApi) < Version11 && !extension) return default;

        Span<byte> featureRoot = stackalloc byte[240], feature = stackalloc byte[32];
        InitHeader(featureRoot, 1000059000); InitHeader(feature, 1000053001);
        fixed (byte* r = featureRoot, n = feature)
        {
            PutPointer(featureRoot, 8, n);
            ((delegate* unmanaged<nint, void*, void>)features)(physical, r);
        }
        Span<byte> propertyRoot = stackalloc byte[840], node = stackalloc byte[24];
        InitHeader(propertyRoot, 1000059001); InitHeader(node, 1000053002);
        fixed (byte* r = propertyRoot, n = node)
        {
            PutPointer(propertyRoot, 8, n);
            ((delegate* unmanaged<nint, void*, void>)s.Properties2)(physical, r);
        }
        // Verify real color and depth/stencil array attachment capacity in
        // the supported native formats and profile, not just maxViewCount.
        Span<byte> format = stackalloc byte[32];
        uint layers = ImageFormat(s.PhysicalProfiles[physical], s.ImageFormatProperties, physical,
            ColorAttachment | TransferSource | TransferDestination, 0, format) == Success ? U32(format, 16) : 0;
        uint depthLayers = ImageFormat(s.PhysicalProfiles[physical], s.ImageFormatProperties, physical, DepthAttachment | TransferDestination, 0, format, DepthStencil)
            == Success ? U32(format, 16) : 0;
        capability = DirectVulkanCapabilityPolicy.Multiview(s.NativeApi, physicalApi, extension,
            U32(feature, 16) == 1, U32(node, 16), U32(node, 20),
            Math.Min(Math.Min(layers, depthLayers), U32(properties, 312)));
        s.MultiviewCapabilities.Add(physical, capability);
        return capability;
    }

    // VkRenderPassMultiviewCreateInfo has no dispatchable handles.
    // Snapshot the reviewed bounded arrays into host stack storage.
    private static bool ReadMultiviewPass(Device d, FiberTask task, ulong address, uint subpassCount,
        uint dependencyCount, Span<byte> node, Span<uint> masks, Span<int> offsets, Span<uint> correlations,
        out uint union)
    {
        union = 0;
        if (!d.MultiviewEnabled ||
            !ReadPromotedInput(task, address, DirectVulkanStruct.RenderPassMultiviewCreateInfo, node)) return false;
        uint sc = U32(node, 16), dc = U32(node, 32), cc = U32(node, 48);
        if ((sc != 0 && sc != subpassCount) || (dc != 0 && dc != dependencyCount) || cc > correlations.Length) return false;
        if (sc != 0) Read(task, U64(node, 24), System.Runtime.InteropServices.MemoryMarshal.AsBytes(masks[..(int)sc]));
        if (dc != 0) Read(task, U64(node, 40), System.Runtime.InteropServices.MemoryMarshal.AsBytes(offsets[..(int)dc]));
        if (cc != 0) Read(task, U64(node, 56), System.Runtime.InteropServices.MemoryMarshal.AsBytes(correlations[..(int)cc]));
        return ValidRenderPassViews(d, masks[..(int)sc], offsets[..(int)dc], correlations[..(int)cc], out union);
    }

    private static bool ValidRenderPassViews(Device d, ReadOnlySpan<uint> masks, ReadOnlySpan<int> offsets,
        ReadOnlySpan<uint> correlations, out uint union)
    {
        union = 0;
        uint allowed = d.MultiviewEnabled ? (1u << (int)d.MultiviewCapability.ViewCount) - 1 : 0;
        foreach (uint mask in masks)
        {
            if ((mask & ~allowed) != 0 || (mask == 0) != (masks[0] == 0)) return false;
            union |= mask;
        }
        // The existing dependency domain supports same-view ordering only.
        foreach (int offset in offsets) if (offset != 0) return false;
        uint correlated = 0;
        foreach (uint mask in correlations)
        {
            if (mask == 0 || (mask & ~union) != 0 || (mask & correlated) != 0) return false;
            correlated |= mask;
        }
        return true;
    }

    private static bool FullViewMaskCovered(uint layers, uint mask) => layers is > 0 and <= 32 &&
        mask == (layers == 32 ? uint.MaxValue : (1u << (int)layers) - 1);

    private static bool AttachmentViewCompatible(Image image, GraphicsObject view, uint layers, uint mask)
    {
        var selected = view.ViewSelection;
        if (selected.Levels != 1 || view.ViewType is not (1 or 5) || DepthOnlyFormat(image.Format) && (layers != 1 || mask != 0)) return false;
        if (mask == 0)
            return selected.Layers == layers && (layers == 1 || view.ViewType == 5 && image.Imported == null &&
                image.Tiling == 0 && image.Samples == 1);
        // Multiview remains the previously verified full-array view domain.
        // Its view count is independent of ordinary framebuffer layers.
        return layers == 1 && image.Imported == null && image.Tiling == 0 && selected.Layer == 0 &&
            selected.Layers == image.Layers && (32 - BitOperations.LeadingZeroCount(mask)) <= image.Layers;
    }

    // Each active layer gets an exact tracked ImageUse. Native ordinary
    // rendering touches the framebuffer's view range, while multiview
    // affects only selected view indices. LOAD/clear and depth readiness
    // are validated before any native begin/resolve.
    private static ImageUse[]? StartAttachmentUses(Device d, CommandBuffer c, Image image, ulong token,
        GraphicsObject view, uint layers, uint mask, uint initial, uint activeLayout, bool load, bool depthReady = false, bool markRendered = true)
    {
        if (!AttachmentViewCompatible(image, view, layers, mask)) return null;
        var uses = new ImageUse[mask == 0 ? layers : (uint)BitOperations.PopCount(mask)];
        int cursor = 0;
        for (uint layer = 0; layer < view.ViewSelection.Layers; layer++)
        {
            if (mask != 0 && (layer >= 32 || (mask & (1u << (int)layer)) == 0)) continue;
            var use = UseImage(d, c, image, token, initial, image.Subresource(view.ViewSelection.Mip, view.ViewSelection.Layer + layer));
            if (use == null || use.Rendered || load && !use.Defined || depthReady && !use.DepthReady) return null;
            if (markRendered) use.Rendered = true;
            use.Layout = activeLayout;
            uses[cursor++] = use;
        }
        return cursor == uses.Length ? uses : null;
    }

    private const uint MaxMultiviewDrawInstances = 16;
    private static bool ValidDrawInstances(Device d, GraphicsObject pipeline, uint instances, uint first)
    {
        if (pipeline.ViewMask == 0)
        {
            // Attribute-driven ordinary instance fetch with core divisor 1.
            // Keep procedural vertex array proofs and multiview separate.
            if (pipeline.Vertex == null) return instances == 1 && first == 0;
            return DirectVulkanVertexRange.InstanceRange(first, instances, pipeline.RequiresInstanceZero);
        }
        return d.MultiviewEnabled && instances is > 0 and <= MaxMultiviewDrawInstances &&
            (ulong)first + instances - 1 <= d.MultiviewCapability.InstanceIndex &&
            (!pipeline.RequiresInstanceZero || instances == 1 && first == 0);
    }
}
#endif
