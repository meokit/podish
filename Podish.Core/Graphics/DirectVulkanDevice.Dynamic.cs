#if PODISH_NATIVE_VULKAN
using Fiberish.Core;

namespace Podish.Core.Graphics;

internal sealed unsafe partial class DirectVulkanDevice
{
    private const uint DynamicViewport = 1, DynamicScissor = 2, DynamicLineWidth = 4, DynamicDepthBias = 8, DynamicBlendConstants = 16, DynamicStencilCompare = 64,
        DynamicStencilWrite = 128, DynamicStencilReference = 256;

    private sealed partial class Device
    {
        internal nint SetViewport, SetScissor, SetLineWidth, SetBlendConstants, SetDepthBias, SetDepthBounds, SetStencilCompare, SetStencilWrite, SetStencilReference;
    }

    private static bool InitializeDynamic(Session s, Device d)
    {
        d.SetViewport = DeviceProc(s, d.Handle, "vkCmdSetViewport\0"u8);
        d.SetScissor = DeviceProc(s, d.Handle, "vkCmdSetScissor\0"u8);
        d.SetLineWidth = DeviceProc(s, d.Handle, "vkCmdSetLineWidth\0"u8);
        d.SetBlendConstants = DeviceProc(s, d.Handle, "vkCmdSetBlendConstants\0"u8);
        d.SetDepthBias = DeviceProc(s, d.Handle, "vkCmdSetDepthBias\0"u8);
        d.SetDepthBounds = DeviceProc(s, d.Handle, "vkCmdSetDepthBounds\0"u8);
        d.SetStencilCompare = DeviceProc(s, d.Handle, "vkCmdSetStencilCompareMask\0"u8);
        d.SetStencilWrite = DeviceProc(s, d.Handle, "vkCmdSetStencilWriteMask\0"u8);
        d.SetStencilReference = DeviceProc(s, d.Handle, "vkCmdSetStencilReference\0"u8);
        return d.SetDepthBias != 0 && d.SetDepthBounds != 0 && d.SetStencilCompare != 0 && d.SetStencilWrite != 0 &&
            d.SetStencilReference != 0 && d.SetBlendConstants != 0 && d.SetViewport != 0 && d.SetScissor != 0 && d.SetLineWidth != 0;
    }

    private static bool ReadDynamicState(FiberTask task, ulong address, Span<byte> info, Span<byte> states, out uint mask)
    {
        mask = 0;
        info.Clear(); states.Clear();
        if (address == 0) return true;
        Read(task, address, info);
        uint count = U32(info, 20);
        if (!CreateHeader(info, 27) || count is 0 or > 8) return false;
        Read(task, U64(info, 24), states[..((int)count * 4)]);
        for (int i = 0; i < count; i++)
        {
            uint state = U32(states, 4 * i);
            if (state > 8 || state == 5 || (mask & (1u << (int)state)) != 0) return false;
            mask |= 1u << (int)state;
        }
        InitHeader(info, 27); Put32(info, 20, count);
        return true;
    }

    // Restricted viewport: finite integer-valued dimensions, negative
    // height only when native maintenance1 was enabled for this device.
    private static bool ViewportBounds(DirectVulkanPhysicalProfile profile, ReadOnlySpan<byte> b, bool negativeHeight, out uint right, out uint bottom)
    {
        right = bottom = 0;
        float x = F32(b, 0), y = F32(b, 4), w = F32(b, 8), h = F32(b, 12);
        if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(w) || !float.IsFinite(h) ||
            x < 0 || y < 0 || w < 1 || h == 0 || (h < 0 && !negativeHeight) ||
            x + w > profile.ViewportWidth || MathF.Min(y, y + h) < 0 || MathF.Max(y, y + h) > profile.ViewportHeight ||
            x != MathF.Truncate(x) || y != MathF.Truncate(y) || w != MathF.Truncate(w) || h != MathF.Truncate(h) ||
            F32(b, 16) != 0 || F32(b, 20) != 1) return false;
        right = (uint)(x + w); bottom = (uint)MathF.Max(y, y + h);
        return true;
    }

    private static bool ScissorBounds(DirectVulkanPhysicalProfile profile, ReadOnlySpan<byte> b, out uint right, out uint bottom)
    {
        right = bottom = 0;
        uint x = U32(b, 0), y = U32(b, 4), w = U32(b, 8), h = U32(b, 12);
        if (w == 0 || h == 0 || (ulong)x + w > profile.FramebufferWidth || (ulong)y + h > profile.FramebufferHeight) return false;
        right = x + w; bottom = y + h;
        return true;
    }

    private static int SetViewportOrScissor(Device d, CommandBuffer c, FiberTask task, ReadOnlySpan<ulong> f, bool viewport)
    {
        if (!CanGraphicsRecord(d, c) || (uint)f[2] != 0 || (uint)f[3] != 1) return Poison(c);
        Span<byte> b = stackalloc byte[viewport ? 24 : 16];
        Read(task, f[4], b);
        if (!(viewport ? ViewportBounds(d.Profile, b, d.Maintenance1Enabled, out uint right, out uint bottom) : ScissorBounds(d.Profile, b, out right, out bottom)))
            return Poison(c);
        fixed (byte* p = b)
            ((delegate* unmanaged<nint, uint, uint, void*, void>)(viewport ? d.SetViewport : d.SetScissor))(c.Handle, 0, 1, p);
        if (viewport)
        {
            c.ViewportRight = right; c.ViewportBottom = bottom; c.DynamicSet |= DynamicViewport;
        }
        else
        {
            c.ScissorRight = right; c.ScissorBottom = bottom; c.DynamicSet |= DynamicScissor;
        }
        c.ImageOperations++;
        return Success;
    }

    private static int SetLineWidth(Device d, CommandBuffer c, ulong bits)
    {
        float width = BitConverter.UInt32BitsToSingle((uint)bits);
        // wideLines is not enabled. A plain core width of 1 is genuinely
        // forwarded to the host command buffer (AAPCS64 float register).
        if (!CanGraphicsRecord(d, c) || width != 1) return Poison(c);
        ((delegate* unmanaged<nint, float, void>)d.SetLineWidth)(c.Handle, width);
        c.DynamicSet |= DynamicLineWidth; c.ImageOperations++;
        return Success;
    }

    private static int SetBlendConstants(Device d, CommandBuffer c, FiberTask task, ulong address)
    {
        if (!CanGraphicsRecord(d, c)) return Poison(c);
        Span<byte> values = stackalloc byte[16]; Read(task, address, values);
        if (!ColorValue(values)) return Poison(c);
        fixed (byte* p = values)
            ((delegate* unmanaged<nint, void*, void>)d.SetBlendConstants)(c.Handle, p);
        c.DynamicSet |= DynamicBlendConstants; c.ImageOperations++;
        return Success;
    }

    private static bool ValidDepthBias(float constant, float clamp, float slope) =>
        float.IsFinite(constant) && MathF.Abs(constant) <= 65536 && clamp == 0 &&
        float.IsFinite(slope) && MathF.Abs(slope) <= 65536;

    private static int SetDepthBias(Device d, CommandBuffer c, ReadOnlySpan<ulong> f)
    {
        float constant = BitConverter.UInt32BitsToSingle((uint)f[2]), clamp = BitConverter.UInt32BitsToSingle((uint)f[3]),
            slope = BitConverter.UInt32BitsToSingle((uint)f[4]);
        if (!CanGraphicsRecord(d, c) || !ValidDepthBias(constant, clamp, slope)) return Poison(c);
        ((delegate* unmanaged<nint, float, float, float, void>)d.SetDepthBias)(c.Handle, constant, clamp, slope);
        c.DynamicSet |= DynamicDepthBias; c.ImageOperations++;
        return Success;
    }

    private static int SetDepthBounds(Device d, CommandBuffer c, ReadOnlySpan<ulong> f)
    {
        float min = BitConverter.UInt32BitsToSingle((uint)f[2]), max = BitConverter.UInt32BitsToSingle((uint)f[3]);
        // The core setter itself requires no depthBounds feature; actual
        // bounds testing remains disabled in all pipeline creation.
        if (!CanGraphicsRecord(d, c) || !float.IsFinite(min) || !float.IsFinite(max) || min < 0 || max > 1 || min > max)
            return Poison(c);
        ((delegate* unmanaged<nint, float, float, void>)d.SetDepthBounds)(c.Handle, min, max);
        c.ImageOperations++;
        return Success;
    }

    private static int SetStencil(Device d, CommandBuffer c, ReadOnlySpan<ulong> f)
    {
        // Identical front/back values, 8-bit stencil domain.
        if (!CanGraphicsRecord(d, c) || (uint)f[2] != 3 || (uint)f[3] > 255) return Poison(c);
        var (proc, mask) = (DirectVulkanOperation)f[0] switch
        {
            DirectVulkanOperation.CmdSetStencilCompareMask => (d.SetStencilCompare, DynamicStencilCompare),
            DirectVulkanOperation.CmdSetStencilWriteMask => (d.SetStencilWrite, DynamicStencilWrite),
            _ => (d.SetStencilReference, DynamicStencilReference)
        };
        ((delegate* unmanaged<nint, uint, uint, void>)proc)(c.Handle, 3, (uint)f[3]);
        c.DynamicSet |= mask; c.ImageOperations++;
        return Success;
    }

    private static bool DynamicDrawReady(Device d, CommandBuffer c, GraphicsObject pipeline)
    {
        uint mask = pipeline.DynamicMask;
        if ((c.DynamicSet & mask) != mask ||
            !ScopeExtent(d, c, out uint width, out uint height)) return false;
        return ((mask & DynamicViewport) == 0 || c.ViewportRight <= width && c.ViewportBottom <= height) &&
            ((mask & DynamicScissor) == 0 || c.ScissorRight <= width && c.ScissorBottom <= height);
    }
}
#endif
