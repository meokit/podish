#if PODISH_NATIVE_VULKAN
using Fiberish.Core;

namespace Podish.Core.Graphics;

internal sealed unsafe partial class DirectVulkanDevice
{
    private sealed partial class Device
    {
        internal nint PushConstants;
    }

    private static bool InitializePush(Session s, Device d)
    {
        d.PushConstants = DeviceProc(s, d.Handle, "vkCmdPushConstants\0"u8);
        return d.PushConstants != 0;
    }

    private static bool PushReady(CommandBuffer c, GraphicsObject pipeline) =>
        c.PushState.Ready(pipeline.ParentA, pipeline.PushCoverage);

    private static int RecordPushConstants(Device d, CommandBuffer c, FiberTask task, ReadOnlySpan<ulong> f)
    {
        ulong token = f[2]; uint stages = (uint)f[3], offset = (uint)f[4], size = (uint)f[5];
        if (c.State != CommandState.Recording || !c.NativeRecording || c.ImageOperations >= MaxCommandOperations ||
            !GetGraphics(d, token, GraphicsKind.Layout, out var layout) ||
            (stages & 0x11u) != 0 && (d.QueueFlags & 1) == 0 ||
            (stages & 32u) != 0 && ((d.QueueFlags & 2) == 0 || c.InRenderScope) ||
            !DirectVulkanPushCoverage.TryWords(offset, size, d.Profile.PushBytes, out uint words) ||
            !layout.PushCoverage.AllowsWrite(stages, words))
            return Poison(c);
        Span<byte> bytes = stackalloc byte[(int)size]; Read(task, f[6], bytes);
        fixed (byte* p = bytes)
            ((delegate* unmanaged<nint, ulong, uint, uint, uint, void*, void>)d.PushConstants)
                (c.Handle, layout.Handle, stages, offset, size, p);
        // Stage-local validity; retain untouched stages even if a
        // different exact layout identity is used for another stage.
        c.PushState.Record(token, stages, words);
        UseGraphics(c, token); c.ImageOperations++;
        return Success;
    }
}
#endif
