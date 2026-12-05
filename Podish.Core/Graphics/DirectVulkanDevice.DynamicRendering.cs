#if PODISH_NATIVE_VULKAN
using Fiberish.Core;

namespace Podish.Core.Graphics;

internal sealed unsafe partial class DirectVulkanDevice
{
    private static readonly byte[] DynamicRenderingName = "VK_KHR_dynamic_rendering\0"u8.ToArray();

    private sealed partial class Session
    {
        internal Dictionary<nint, NativeDynamicRenderingPath>? DynamicRenderingCapabilities;
        internal bool? AnyDynamicRendering;
    }

    private sealed partial class Device
    {
        internal nint BeginRendering, EndRendering;
        internal bool DynamicRenderingEnabled => BeginRendering != 0;
    }

    private NativeDynamicRenderingPath NativeDynamicRendering(Session s, nint physical)
    {
        // The guest Vulkan 1.0 extension dependency chain is mandatory.
        if (NativeDepthResolve(s, physical).Path == NativeDepthResolvePath.None) return NativeDynamicRenderingPath.None;
        s.DynamicRenderingCapabilities ??= [];
        if (s.DynamicRenderingCapabilities.TryGetValue(physical, out var path)) return path;
        Span<byte> properties = stackalloc byte[824]; properties.Clear();
        fixed (byte* p = properties) ((delegate* unmanaged<nint, void*, void>)s.Properties)(physical, p);
        uint api = U32(properties, 0);
        bool extension = Math.Min(api, s.NativeApi) < Version13 && HasNativeDeviceExtension(s.Instance, physical, DynamicRenderingName);
        if (Math.Min(api, s.NativeApi) < Version13 && !extension) return NativeDynamicRenderingPath.None;
        nint features = Proc(s.Instance, "vkGetPhysicalDeviceFeatures2\0"u8);
        if (features == 0) return NativeDynamicRenderingPath.None;
        Span<byte> root = stackalloc byte[240], node = stackalloc byte[24];
        InitHeader(root, 1000059000); InitHeader(node, 1000044003);
        fixed (byte* r = root, n = node)
        {
            PutPointer(root, 8, n);
            ((delegate* unmanaged<nint, void*, void>)features)(physical, r);
        }
        path = DirectVulkanCapabilityPolicy.DynamicRendering(s.NativeApi, api, extension, U32(node, 16) == 1);
        s.DynamicRenderingCapabilities.Add(physical, path);
        return path;
    }

    private bool AnyDynamicRendering(Session s)
    {
        if (s.AnyDynamicRendering is bool known) return known;
        var enumerate = (delegate* unmanaged<nint, uint*, nint*, int>)s.Enumerate;
        uint count = 0;
        if (enumerate(s.Instance, &count, null) != Success || count is 0 or > MaxPhysicalDevices) return false;
        Span<nint> physical = stackalloc nint[(int)count];
        uint capacity = count;
        fixed (nint* p = physical)
            if (enumerate(s.Instance, &count, p) != Success || count > capacity) return false;
        bool available = false;
        foreach (nint device in physical[..(int)count])
            if (NativeDynamicRendering(s, device) != NativeDynamicRenderingPath.None) { available = true; break; }
        return (s.AnyDynamicRendering = available).Value;
    }

    private static bool InitializeDynamicRendering(Session s, Device d, NativeDynamicRenderingPath path)
    {
        bool core = path == NativeDynamicRenderingPath.Core;
        d.BeginRendering = DeviceProc(s, d.Handle, core ? "vkCmdBeginRendering\0"u8 : "vkCmdBeginRenderingKHR\0"u8);
        d.EndRendering = DeviceProc(s, d.Handle, core ? "vkCmdEndRendering\0"u8 : "vkCmdEndRenderingKHR\0"u8);
        return d.BeginRendering != 0 && d.EndRendering != 0;
    }

    // No synthetic guest/native render-pass or framebuffer handles.
    private sealed record DynamicScope(uint Width, uint Height, uint Samples, uint ViewMask, bool HasDepth, bool ColorStored, ImageUse? ColorResolve);

    private static bool ReadDynamicPipeline(Device d, FiberTask task, ulong address, Span<byte> node,
        out uint viewMask, out bool hasDepth)
    {
        viewMask = 0; hasDepth = false;
        if (!d.DynamicRenderingEnabled || !ReadPromotedInput(task, address, DirectVulkanStruct.PipelineRenderingCreateInfo, node) ||
            U32(node, 20) != 1 || ReadCount(task, U64(node, 24)) != Rgba8 ||
            U32(node, 32) != U32(node, 36) || U32(node, 32) is not (0 or DepthStencil)) return false;
        viewMask = U32(node, 16); hasDepth = U32(node, 32) == DepthStencil;
        return ValidRenderPassViews(d, [viewMask], [], [], out _);
    }

    private static bool ScopeExtent(Device d, CommandBuffer c, out uint width, out uint height)
    {
        if (c.Rendering is { } rendering) { width = rendering.Width; height = rendering.Height; return true; }
        if (GetGraphics(d, c.ActiveFramebuffer, GraphicsKind.Framebuffer, out var frame))
        { width = frame.Width; height = frame.Height; return true; }
        width = height = 0; return false;
    }

    private static bool ReadRenderingView(Device d, FiberTask task, ulong address, Span<byte> attachment,
        uint width, uint height, uint viewMask, uint format, out GraphicsObject view, out Image image)
    {
        view = null!; image = null!;
        if (!ReadPromotedInput(task, address, DirectVulkanStruct.RenderingAttachmentInfo, attachment) ||
            !GetGraphics(d, U64(attachment, 16), GraphicsKind.View, out var found) ||
            found.Width != width || found.Height != height ||
            !d.Images.TryGetValue(found.ParentA, out var actual) || actual.Format != format ||
            !actual.Bound || !MultiviewAttachment(actual, viewMask) || actual.Tiling != 0 ||
            (found.ViewUsage & (format == Rgba8 ? ColorAttachment : DepthAttachment)) == 0 ||
            (actual.Usage & TransientAttachment) != 0 || actual.Imported != null) return false;
        view = found; image = actual; return true;
    }

    private static bool ReadRenderingResolve(Device d, CommandBuffer c, Span<byte> attachment,
        Image source, ulong sourceToken, uint mask, uint layout, out ImageUse? use)
    {
        use = null;
        if (U32(attachment, 28) == 0)
        {
            // Ignored when resolveMode is NONE. Never pass arbitrary guest
            // handle/unused layout contents through to the driver.
            Put64(attachment, 32, 0); Put32(attachment, 40, 0);
            return true;
        }
        ulong token = U64(attachment, 32);
        if (source.Samples != 4 || U32(attachment, 40) != layout ||
            !GetGraphics(d, token, GraphicsKind.View, out var view) || view.ParentA == sourceToken ||
            view.Width != source.Width || view.Height != source.Height ||
            !d.Images.TryGetValue(view.ParentA, out var image) || image.Format != source.Format || image.Samples != 1 ||
            !image.Bound || image.Tiling != 0 || image.Imported != null || image.Layers != source.Layers ||
            !MultiviewAttachment(image, mask) || (image.Usage & TransientAttachment) != 0 ||
            (view.ViewUsage & (source.Format == Rgba8 ? ColorAttachment : DepthAttachment)) == 0) return false;
        use = UseImage(d, c, image, view.ParentA, layout);
        if (use == null || use.Rendered || source.Format == DepthStencil && (!use.Defined || !use.DepthReady))
            return false;
        Put64(attachment, 32, view.Handle); UseGraphics(c, token);
        return true;
    }

    private static int BeginDynamicRender(Device d, CommandBuffer c, FiberTask task, ulong address)
    {
        if (!d.DynamicRenderingEnabled || !CanGraphicsRecord(d, c) || c.Level != 0 || c.InRenderScope) return Poison(c);
        Span<byte> root = stackalloc byte[72], color = stackalloc byte[72], depth = stackalloc byte[72], stencil = stackalloc byte[72];
        if (!ReadChainedInput(task, address, DirectVulkanStruct.RenderingInfo, root) ||
            U32(root, 16) != 0 || U32(root, 20) != 0 || U32(root, 24) != 0 || U32(root, 36) != 1 ||
            U32(root, 44) != 1 || (U64(root, 56) == 0) != (U64(root, 64) == 0)) return Poison(c);
        uint width = U32(root, 28), height = U32(root, 32), mask = U32(root, 40);
        Span<byte> group = stackalloc byte[32], groupRect = stackalloc byte[16];
        bool hasGroup = U64(root, 8) != 0;
        if (hasGroup && !ReadGroupRenderBegin(d, task, U64(root, 8), group, groupRect, width, height)) return Poison(c);
        if (!ValidRenderPassViews(d, [mask], [], [], out _) ||
            !ReadRenderingView(d, task, U64(root, 48), color, width, height, mask, Rgba8, out var colorView, out var colorImage) ||
            U32(color, 24) != ColorLayout || U32(color, 44) > 1 || U32(color, 48) > 1 ||
            U32(color, 44) == 1 && !ColorValue(color[52..68])) return Poison(c);
        bool colorLoad = U32(color, 44) == 0, colorStored = U32(color, 48) == 0;
        ulong colorToken = U64(color, 16);
        var colorUse = UseImage(d, c, colorImage, colorView.ParentA, ColorLayout);
        if (colorUse == null || colorUse.Rendered || colorLoad && !colorUse.Defined) return Poison(c);
        if (U32(color, 28) is not (0 or 2) ||
            !ReadRenderingResolve(d, c, color, colorImage, colorView.ParentA, mask, ColorLayout, out var colorResolve))
            return Poison(c);
        if (colorResolve != null) colorResolve.Rendered = true;
        bool hasDepth = U64(root, 56) != 0;
        if (hasDepth)
        {
            if (!ReadRenderingView(d, task, U64(root, 56), depth, width, height, mask, DepthStencil, out var depthView, out var depthImage) ||
                !ReadRenderingView(d, task, U64(root, 64), stencil, width, height, mask, DepthStencil, out _, out _) ||
                U64(depth, 16) != U64(stencil, 16) || depthImage.Samples != colorImage.Samples ||
                U32(depth, 24) != DepthLayout || U32(stencil, 24) != DepthLayout ||
                U32(depth, 44) != 0 || U32(depth, 48) != 0 || U32(stencil, 44) != 0 || U32(stencil, 48) != 0) return Poison(c);
            var depthUse = UseImage(d, c, depthImage, depthView.ParentA, DepthLayout);
            if (depthUse == null || !depthUse.Defined || !depthUse.DepthReady || depthUse.Rendered) return Poison(c);
            uint depthMode = U32(depth, 28), stencilMode = U32(stencil, 28);
            if ((depthMode != 0 || stencilMode != 0) &&
                (!d.DepthResolveCapability.Supports(depthMode, stencilMode) ||
                 depthMode != 0 && stencilMode != 0 && U64(depth, 32) != U64(stencil, 32))) return Poison(c);
            // Identical depth/stencil resolve target may be used by both
            // aspects; acquire its ImageUse once, then mark it rendered.
            if (!ReadRenderingResolve(d, c, depth, depthImage, depthView.ParentA, mask, DepthLayout, out var depthResolve) ||
                !ReadRenderingResolve(d, c, stencil, depthImage, depthView.ParentA, mask, DepthLayout, out var stencilResolve))
                return Poison(c);
            if (depthResolve != null) depthResolve.Rendered = true;
            if (stencilResolve != null) stencilResolve.Rendered = true;
            depthUse.Rendered = true; UseGraphics(c, U64(depth, 16));
            Put64(depth, 16, depthView.Handle); Put64(stencil, 16, depthView.Handle);
            depth[52..].Clear(); stencil[52..].Clear();
        }
        Put64(color, 16, colorView.Handle);
        if (colorLoad) color[52..].Clear();
        fixed (byte* r = root, col = color, ds = depth, st = stencil, g = group, rect = groupRect)
        {
            Put64(root, 8, 0);
            if (hasGroup) { PutPointer(group, 24, U32(group, 20) == 0 ? null : rect); PutPointer(root, 8, g); }
            PutPointer(root, 48, col); PutPointer(root, 56, hasDepth ? ds : null); PutPointer(root, 64, hasDepth ? st : null);
            ((delegate* unmanaged<nint, void*, void>)d.BeginRendering)(c.Handle, r);
        }
        colorUse.Rendered = true;
        UseGraphics(c, colorToken); c.ActiveImage = colorUse;
        c.Rendering = new(width, height, colorImage.Samples, mask, hasDepth, colorStored, colorResolve);
        c.BoundPipeline = 0; c.ImageOperations++;
        return Success;
    }

    private static int EndDynamicRender(Device d, CommandBuffer c)
    {
        if (!d.DynamicRenderingEnabled || !CanGraphicsRecord(d, c) || c.Rendering is not { } scope ||
            c.ActiveImage == null || c.ActiveQuery != 0) return Poison(c);
        ((delegate* unmanaged<nint, void>)d.EndRendering)(c.Handle);
        uint fullMask = (1u << (int)d.Images[c.ActiveImage.Token].Layers) - 1;
        c.ActiveImage.Defined = scope.ColorStored && (scope.ViewMask == 0 || scope.ViewMask == fullMask || c.ActiveImage.Defined);
        if (scope.ColorResolve is { } resolved)
            resolved.Defined = scope.ViewMask == 0 || scope.ViewMask == fullMask || resolved.Defined;
        c.Rendering = null; c.ActiveImage = null; c.BoundPipeline = 0; c.ImageOperations++;
        return Success;
    }
}
#endif
