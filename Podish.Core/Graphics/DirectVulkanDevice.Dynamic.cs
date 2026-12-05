#if PODISH_NATIVE_VULKAN
using Fiberish.Core;

namespace Podish.Core.Graphics;

internal sealed unsafe partial class DirectVulkanDevice
{
    private const uint DynamicViewport = 1, DynamicScissor = 2, DynamicLineWidth = 4, DynamicBlendConstants = 16;

    private sealed partial class Device
    {
        internal nint SetViewport, SetScissor, SetLineWidth, SetBlendConstants;
    }

    private static bool InitializeDynamic(Session s, Device d)
    {
        d.SetViewport = DeviceProc(s, d.Handle, "vkCmdSetViewport\0"u8);
        d.SetScissor = DeviceProc(s, d.Handle, "vkCmdSetScissor\0"u8);
        d.SetLineWidth = DeviceProc(s, d.Handle, "vkCmdSetLineWidth\0"u8);
        d.SetBlendConstants = DeviceProc(s, d.Handle, "vkCmdSetBlendConstants\0"u8);
        return d.SetBlendConstants != 0 && d.SetViewport != 0 && d.SetScissor != 0 && d.SetLineWidth != 0;
    }

    private static bool ReadDynamicState(FiberTask task, ulong address, Span<byte> info, Span<byte> states, out uint mask)
    {
        mask = 0;
        info.Clear(); states.Clear();
        if (address == 0) return true;
        Read(task, address, info);
        uint count = U32(info, 20);
        if (!CreateHeader(info, 27) || count is 0 or > 4) return false;
        Read(task, U64(info, 24), states[..((int)count * 4)]);
        for (int i = 0; i < count; i++)
        {
            uint state = U32(states, 4 * i);
            if (state is not (0 or 1 or 2 or 4) || (mask & (1u << (int)state)) != 0) return false;
            mask |= 1u << (int)state;
        }
        InitHeader(info, 27); Put32(info, 20, count);
        return true;
    }

    // Restricted viewport: finite integer-valued positive dimensions,
    // no negative-height extension or depth range beyond Vulkan 1.0.
    private static bool ViewportBounds(ReadOnlySpan<byte> b, out uint right, out uint bottom)
    {
        right = bottom = 0;
        float x = F32(b, 0), y = F32(b, 4), w = F32(b, 8), h = F32(b, 12);
        if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(w) || !float.IsFinite(h) ||
            x < 0 || y < 0 || w < 1 || h < 1 || x + w > MaxImageSide || y + h > MaxImageSide ||
            x != MathF.Truncate(x) || y != MathF.Truncate(y) || w != MathF.Truncate(w) || h != MathF.Truncate(h) ||
            F32(b, 16) != 0 || F32(b, 20) != 1) return false;
        right = (uint)(x + w); bottom = (uint)(y + h);
        return true;
    }

    private static bool ScissorBounds(ReadOnlySpan<byte> b, out uint right, out uint bottom)
    {
        right = bottom = 0;
        uint x = U32(b, 0), y = U32(b, 4), w = U32(b, 8), h = U32(b, 12);
        if (w == 0 || h == 0 || (ulong)x + w > MaxImageSide || (ulong)y + h > MaxImageSide) return false;
        right = x + w; bottom = y + h;
        return true;
    }

    private static int SetViewportOrScissor(Device d, CommandBuffer c, FiberTask task, ReadOnlySpan<ulong> f, bool viewport)
    {
        if (!CanGraphicsRecord(d, c) || (uint)f[2] != 0 || (uint)f[3] != 1) return Poison(c);
        Span<byte> b = stackalloc byte[viewport ? 24 : 16];
        Read(task, f[4], b);
        if (!(viewport ? ViewportBounds(b, out uint right, out uint bottom) : ScissorBounds(b, out right, out bottom)))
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

    private static bool DynamicDrawReady(Device d, CommandBuffer c, GraphicsObject pipeline)
    {
        uint mask = pipeline.DynamicMask;
        if ((c.DynamicSet & mask) != mask ||
            !GetGraphics(d, c.ActiveFramebuffer, GraphicsKind.Framebuffer, out var frame)) return false;
        return ((mask & DynamicViewport) == 0 || c.ViewportRight <= frame.Width && c.ViewportBottom <= frame.Height) &&
            ((mask & DynamicScissor) == 0 || c.ScissorRight <= frame.Width && c.ScissorBottom <= frame.Height);
    }
}
#endif
