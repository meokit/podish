#if PODISH_NATIVE_VULKAN
using Fiberish.Core;

namespace Podish.Core.Graphics;

internal sealed unsafe partial class DirectVulkanDevice
{
    private static void InvalidateSecondaryReferences(Device d, CommandBuffer secondary)
    {
        if (secondary.Level != 1) return;
        foreach (var primary in d.Commands.Values)
            if (ReferenceEquals(primary.ExecutedSecondary, secondary)) primary.State = CommandState.Invalid;
    }

    private static bool ValidateSecondary(Device d, CommandBuffer primary) =>
        primary.ExecutedSecondary is not { } secondary ||
        d.Commands.TryGetValue(primary.ExecutedSecondaryToken, out var live) && ReferenceEquals(live, secondary) &&
        secondary.Level == 1 && secondary.State == CommandState.Executable && !secondary.NativeRecording;

    private static int ExecuteSecondary(Session s, Device d, CommandBuffer primary, FiberTask task, ReadOnlySpan<ulong> f)
    {
        if (!CanGraphicsRecord(d, primary) || primary.Level != 0 || primary.ActiveFramebuffer == 0 ||
            primary.SubpassContents != 1 || primary.ActiveQuery != 0 || (uint)f[2] != 1 ||
            primary.ExecutedSecondary != null) return Poison(primary);
        Span<byte> bytes = stackalloc byte[8]; Read(task, f[3], bytes);
        if (!ResolveDispatchable(s, task, DirectVulkanDispatchKind.CommandBuffer, U64(bytes, 0), out ulong token) ||
            !d.Commands.TryGetValue(token, out var secondary) || secondary.Level != 1 ||
            secondary.State != CommandState.Executable || secondary.NativeRecording ||
            secondary.ActiveFramebuffer != primary.ActiveFramebuffer || secondary.ActiveSubpass != primary.ActiveSubpass ||
            secondary.UsedGraphics.Count + primary.UsedGraphics.Count > MaxGraphicsObjects)
            return Poison(primary);
        // No SIMULTANEOUS_USE. Keep the reference exclusive until the
        // other primary is actually reset/begun/freed, even if bridge-side
        // rejection has already marked its native recording invalid.
        foreach (var other in d.Commands.Values)
            if (!ReferenceEquals(other, primary) && ReferenceEquals(other.ExecutedSecondary, secondary)) return Poison(primary);
        foreach (ulong graphics in secondary.UsedGraphics)
            if (!d.Graphics.ContainsKey(graphics)) return Poison(primary);
        nint native = secondary.Handle;
        ((delegate* unmanaged<nint, uint, nint*, void>)d.ExecuteCommands)(primary.Handle, 1, &native);
        primary.ExecutedSecondaryToken = token; primary.ExecutedSecondary = secondary;
        foreach (ulong graphics in secondary.UsedGraphics) UseGraphics(primary, graphics);
        // Vulkan primary binding state is undefined after secondary
        // execution. Retain historical resource references, but require
        // fresh state if a later inline subpass uses them.
        primary.BoundPipeline = primary.BoundSetLayout = 0; Array.Clear(primary.BoundSets); Array.Clear(primary.BoundDynamicOffsets);
        Array.Clear(primary.BoundVertices);
        primary.BoundIndex = primary.IndexOffset = 0;
        primary.IndexType = 0;
        primary.DynamicSet = primary.ViewportRight = primary.ViewportBottom = primary.ScissorRight = primary.ScissorBottom = 0;
        primary.PushState = default;
        primary.BoundCompute = primary.BoundComputeLayout = 0; Array.Clear(primary.BoundComputeSets); Array.Clear(primary.BoundComputeDynamicOffsets);
        primary.ImageOperations++;
        return Success;
    }
}
#endif
