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
        var properties = s.PhysicalProfiles[physical].NativeProperties;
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
        if (EnsurePhysicalDevices(s) != Success) return false;
        bool available = false;
        foreach (nint device in s.PhysicalDevices!)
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
    private sealed record DynamicScope(uint Width, uint Height, uint Samples, uint ViewMask, uint DepthFormat, uint Layers, uint[] Formats)
    { internal bool HasDepth => DepthFormat != 0; }

    private static bool ReadDynamicPipeline(Device d, FiberTask task, ulong address, Span<byte> node, Span<uint> formats,
        out uint viewMask, out uint depthFormat, out uint colorCount)
    {
        viewMask = colorCount = depthFormat = 0;
        if (!d.DynamicRenderingEnabled || !ReadPromotedInput(task, address, DirectVulkanStruct.PipelineRenderingCreateInfo, node) ||
            U32(node, 20) == 0 || U32(node, 20) > d.Profile.ColorAttachments ||
            U32(node, 32) != 0 && !DepthFormat(U32(node, 32)) || U32(node, 36) != (U32(node, 32) == DepthStencil ? DepthStencil : 0u)) return false;
        viewMask = U32(node, 16); depthFormat = U32(node, 32);
        if (DepthOnlyFormat(depthFormat) && viewMask != 0) return false;
        colorCount = U32(node, 20);
        if (colorCount > 1 && viewMask != 0) return false;
        Read(task, U64(node, 24), System.Runtime.InteropServices.MemoryMarshal.AsBytes(formats[..(int)colorCount]));
        foreach (uint format in formats[..(int)colorCount]) if (!OrdinaryColorFormat(format)) return false;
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
        uint width, uint height, uint layers, uint viewMask, uint format, out GraphicsObject view, out Image image)
    {
        view = null!; image = null!;
        if (!ReadPromotedInput(task, address, DirectVulkanStruct.RenderingAttachmentInfo, attachment) ||
            !GetGraphics(d, U64(attachment, 16), GraphicsKind.View, out var found) ||
            found.Width != width || found.Height != height ||
            !d.Images.TryGetValue(found.ParentA, out var actual) || (format == 0 ? !OrdinaryColorFormat(actual.Format) : format == uint.MaxValue ? !DepthFormat(actual.Format) : actual.Format != format) ||
            !actual.Bound || !AttachmentViewCompatible(actual, found, layers, viewMask) || actual.Tiling != 0 ||
            (found.ViewUsage & (format == 0 ? ColorAttachment : DepthAttachment)) == 0 ||
            (actual.Usage & TransientAttachment) != 0 || actual.Imported != null) return false;
        view = found; image = actual; return true;
    }

    private static bool ReadRenderingResolve(Device d, CommandBuffer c, Span<byte> attachment,
        Image source, ulong sourceToken, uint layers, uint mask, uint layout, out ImageUse[]? uses)
    {
        uses = null;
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
            !AttachmentViewCompatible(image, view, layers, mask) || (image.Usage & TransientAttachment) != 0 ||
            (view.ViewUsage & (DepthFormat(source.Format) ? DepthAttachment : ColorAttachment)) == 0) return false;
        bool depth = DepthFormat(source.Format);
        uses = StartAttachmentUses(d, c, image, view.ParentA, view, layers, mask, layout, layout,
            depth, depthReady: depth, markRendered: false);
        if (uses == null) return false;
        Put64(attachment, 32, view.Handle); UseGraphics(c, token);
        return true;
    }

    private static int BeginDynamicRender(Device d, CommandBuffer c, FiberTask task, ulong address)
    {
        if (!d.DynamicRenderingEnabled || !CanGraphicsRecord(d, c) || c.Level != 0 || c.InRenderScope) return Poison(c);
        Span<byte> root = stackalloc byte[72], depth = stackalloc byte[72], stencil = stackalloc byte[72];
        if (!ReadChainedInput(task, address, DirectVulkanStruct.RenderingInfo, root) ||
            U32(root, 16) != 0 || U32(root, 20) != 0 || U32(root, 24) != 0 || U32(root, 36) == 0 || U32(root, 36) > d.Profile.FramebufferLayers ||
            U32(root, 44) == 0 || U32(root, 44) > d.Profile.ColorAttachments || U64(root, 56) == 0 && U64(root, 64) != 0) return Poison(c);
        uint width = U32(root, 28), height = U32(root, 32), mask = U32(root, 40), colorCount = U32(root, 44), layers = U32(root, 36);
        if (mask != 0 && (colorCount > 1 || layers != 1)) return Poison(c);
        Span<byte> colors = stackalloc byte[(int)colorCount * 72];
        if (width > d.Profile.FramebufferWidth || height > d.Profile.FramebufferHeight) return Poison(c);
        Span<byte> group = stackalloc byte[32], groupRect = stackalloc byte[16];
        bool hasGroup = U64(root, 8) != 0;
        if (hasGroup && !ReadGroupRenderBegin(d, task, U64(root, 8), group, groupRect, width, height)) return Poison(c);
        if (!ValidRenderPassViews(d, [mask], [], [], out _)) return Poison(c);
        uint samples = 0;
        var formats = new uint[colorCount];
        for (int i = 0; i < colorCount; i++)
        {
            var color = colors.Slice(i * 72, 72);
            if (!ReadRenderingView(d, task, GuestOffset(U64(root, 48), (ulong)i * 72), color, width, height, layers, mask, 0,
                    out var colorView, out var colorImage) ||
                U32(color, 24) != ColorLayout || U32(color, 44) > 1 || U32(color, 48) > 1 ||
                U32(color, 44) == 1 && !ColorValue(color[52..68], colorImage.Format) ||
                (colorCount > 1 || layers > 1) && (colorImage.Samples != 1 || U32(color, 28) != 0)) return Poison(c);
            formats[i] = colorImage.Format;
            if (i == 0) samples = colorImage.Samples;
            else if (samples != colorImage.Samples) return Poison(c);
            bool load = U32(color, 44) == 0, stored = U32(color, 48) == 0;
            ulong token = U64(color, 16);
            for (int prior = 0; prior < i; prior++)
                if (c.ActiveColors[prior].Uses[0].Token == colorView.ParentA) return Poison(c);
            var uses = StartAttachmentUses(d, c, colorImage, colorView.ParentA, colorView, layers, mask,
                ColorLayout, ColorLayout, load);
            if (uses == null) return Poison(c);
            if (U32(color, 28) is not (0 or 2) ||
                !ReadRenderingResolve(d, c, color, colorImage, colorView.ParentA, layers, mask, ColorLayout, out var resolves))
                return Poison(c);
            if (resolves != null) foreach (var resolve in resolves) resolve.Rendered = true;
            c.ActiveColors[i] = new(uses, ColorLayout, stored, resolves);
            UseGraphics(c, token);
            Put64(color, 16, colorView.Handle);
            if (load) color[52..].Clear();
        }
        c.ActiveColorCount = (int)colorCount;
        bool hasDepth = U64(root, 56) != 0;
        uint depthFormat = 0; bool hasStencil = false;
        if (hasDepth)
        {
            if (!ReadRenderingView(d, task, U64(root, 56), depth, width, height, layers, mask, uint.MaxValue, out var depthView, out var depthImage) ||
                depthImage.Samples != samples || U32(depth, 24) != DepthLayout ||
                U32(depth, 44) != 0 || U32(depth, 48) != 0) return Poison(c);
            depthFormat = depthImage.Format; hasStencil = depthFormat == DepthStencil;
            if (hasStencil)
            {
                if (!ReadRenderingView(d, task, U64(root, 64), stencil, width, height, layers, mask, DepthStencil, out _, out _) ||
                    U64(depth, 16) != U64(stencil, 16) || U32(stencil, 24) != DepthLayout ||
                    U32(stencil, 44) != 0 || U32(stencil, 48) != 0) return Poison(c);
            }
            else if (U64(root, 64) != 0 || mask != 0) return Poison(c);
            else stencil.Clear();
            if (StartAttachmentUses(d, c, depthImage, depthView.ParentA, depthView, layers, mask,
                DepthLayout, DepthLayout, true, depthReady: true) == null) return Poison(c);
            uint depthMode = U32(depth, 28), stencilMode = U32(stencil, 28);
            if ((depthMode != 0 || stencilMode != 0) &&
                (!(hasStencil ? d.DepthResolveCapability.Supports(depthMode, stencilMode) :
                    d.DepthResolveCapability.SupportsDepthOnly(depthMode, stencilMode)) ||
                 depthMode != 0 && stencilMode != 0 && U64(depth, 32) != U64(stencil, 32))) return Poison(c);
            // Identical depth/stencil resolve target may be used by both
            // aspects; acquire its ImageUse once, then mark it rendered.
            if (!ReadRenderingResolve(d, c, depth, depthImage, depthView.ParentA, layers, mask, DepthLayout, out var depthResolve) ||
                !ReadRenderingResolve(d, c, stencil, depthImage, depthView.ParentA, layers, mask, DepthLayout, out var stencilResolve))
                return Poison(c);
            if (depthResolve != null) foreach (var resolve in depthResolve) resolve.Rendered = true;
            if (stencilResolve != null) foreach (var resolve in stencilResolve) resolve.Rendered = true;
            UseGraphics(c, U64(depth, 16));
            Put64(depth, 16, depthView.Handle); Put64(stencil, 16, depthView.Handle);
            depth[52..].Clear(); stencil[52..].Clear();
        }
        if (c.ReadyGraphicsScope || hasGroup || colorCount != 1 || mask != 0 ||
            layers != 1 || samples != 1 || hasDepth || formats[0] != Rgba8 || c.ActiveColors[0].Resolves != null)
            c.DeferredGraphicsOnly = false;
        else
        {
            c.ReadyGraphicsScope = true;
            c.ReadyGraphicsDomain |= 2u;
        }
        fixed (byte* r = root, col = colors, ds = depth, st = stencil, g = group, rect = groupRect)
        {
            Put64(root, 8, 0);
            if (hasGroup) { PutPointer(group, 24, U32(group, 20) == 0 ? null : rect); PutPointer(root, 8, g); }
            PutPointer(root, 48, col); PutPointer(root, 56, hasDepth ? ds : null); PutPointer(root, 64, hasStencil ? st : null);
            ((delegate* unmanaged<nint, void*, void>)d.BeginRendering)(c.Handle, r);
        }
        c.Rendering = new(width, height, samples, mask, depthFormat, layers, formats);
        c.BoundPipeline = 0; c.ImageOperations++;
        return Success;
    }

    private static int EndDynamicRender(Device d, CommandBuffer c)
    {
        if (!d.DynamicRenderingEnabled || !CanGraphicsRecord(d, c) || c.Rendering is not { } scope ||
            c.ActiveColorCount == 0 || c.ActiveQuery != 0) return Poison(c);
        ((delegate* unmanaged<nint, void>)d.EndRendering)(c.Handle);
        EndColorScope(c);
        c.Rendering = null; c.BoundPipeline = 0; c.ImageOperations++;
        return Success;
    }
}
#endif
