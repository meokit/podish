#if PODISH_NATIVE_VULKAN
using Fiberish.Core;

namespace Podish.Core.Graphics;

internal sealed unsafe partial class DirectVulkanDevice
{
    // Vulkan 1.0 minimum maxPushConstantsSize, regardless of native limit.
    private const uint MaxPushBytes = 128;
    private sealed partial class Device
    {
        internal nint PushConstants;
    }

    private static bool InitializePush(Session s, Device d)
    {
        d.PushConstants = DeviceProc(s, d.Handle, "vkCmdPushConstants\0"u8);
        return d.PushConstants != 0;
    }

    private static bool CompatiblePush(GraphicsObject layout, uint bytes, uint stages) =>
        bytes == 0 || bytes <= layout.PushBytes && (layout.PushStages & stages) == stages;

    private static uint PushWords(uint offset, uint size)
    {
        int count = (int)(size / 4);
        return (count == 32 ? uint.MaxValue : (1u << count) - 1) << (int)(offset / 4);
    }

    private static bool PushReady(CommandBuffer c, GraphicsObject pipeline) =>
        pipeline.PushBytes == 0 || c.PushLayout == pipeline.ParentA &&
            (c.PushMask & PushWords(0, pipeline.PushBytes)) == PushWords(0, pipeline.PushBytes);

    private static int RecordPushConstants(Device d, CommandBuffer c, FiberTask task, ReadOnlySpan<ulong> f)
    {
        ulong token = f[2]; uint stages = (uint)f[3], offset = (uint)f[4], size = (uint)f[5];
        if (c.State != CommandState.Recording || !c.NativeRecording || c.ImageOperations >= MaxTransfers ||
            !GetGraphics(d, token, GraphicsKind.Layout, out var layout) || stages == 0 || stages != layout.PushStages ||
            (stages & 0x11u) != 0 && (d.QueueFlags & 1) == 0 ||
            (stages & 32u) != 0 && ((d.QueueFlags & 2) == 0 || c.ActiveFramebuffer != 0) ||
            size == 0 || ((offset | size) & 3) != 0 || offset > layout.PushBytes || size > layout.PushBytes - offset)
            return Poison(c);
        Span<byte> bytes = stackalloc byte[(int)size]; Read(task, f[6], bytes);
        fixed (byte* p = bytes)
            ((delegate* unmanaged<nint, ulong, uint, uint, uint, void*, void>)d.PushConstants)
                (c.Handle, layout.Handle, stages, offset, size, p);
        // Exact layout identity (not guessing compatibility of different
        // objects). A layout change invalidates the conservative coverage.
        if (c.PushLayout != token) { c.PushMask = 0; c.PushLayout = token; }
        c.PushMask |= PushWords(offset, size);
        UseGraphics(c, token); c.ImageOperations++;
        return Success;
    }
}
#endif
