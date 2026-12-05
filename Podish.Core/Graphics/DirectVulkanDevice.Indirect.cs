#if PODISH_NATIVE_VULKAN
using Fiberish.Core;

namespace Podish.Core.Graphics;

internal sealed unsafe partial class DirectVulkanDevice
{
    private const uint IndirectUsage = 0x100, IndirectStage = 2, IndirectReadAccess = 1;
    private enum IndirectKind : byte { Draw, Indexed, Dispatch }
    private readonly record struct IndirectRead(ResourceRange Range, IndirectKind Kind);

    private sealed partial class Device
    {
        internal nint DrawIndirect, DrawIndexedIndirect, DispatchIndirect;
    }

    private static bool InitializeIndirect(Session s, Device d)
    {
        d.DrawIndirect = DeviceProc(s, d.Handle, "vkCmdDrawIndirect\0"u8);
        d.DrawIndexedIndirect = DeviceProc(s, d.Handle, "vkCmdDrawIndexedIndirect\0"u8);
        d.DispatchIndirect = DeviceProc(s, d.Handle, "vkCmdDispatchIndirect\0"u8);
        return d.DrawIndirect != 0 && d.DrawIndexedIndirect != 0 && d.DispatchIndirect != 0;
    }

    private static bool RecordIndirectRange(Device d, CommandBuffer c, ulong token, ulong offset,
        IndirectKind kind, out Buffer buffer)
    {
        buffer = null!;
        uint length = kind == IndirectKind.Dispatch ? 12u : kind == IndirectKind.Indexed ? 20u : 16u;
        if (c.Indirect != null || !DirectVulkanCommandBudget.CanAddResources(c.Transfers.Count, 1) || (offset & 3) != 0 ||
            !TryResourceRange(d, token, offset, length, IndirectUsage, out buffer, out var read)) return false;
        c.Indirect = new(read, kind);
        c.ShaderReads.Add(read); c.Transfers.Add(new Transfer(read, null));
        return true;
    }

    private static int RecordDrawIndirect(Device d, CommandBuffer c, ulong token, ulong offset,
        uint count, uint stride, bool indexed)
    {
        uint size = indexed ? 20u : 16u;
        if (!CanGraphicsRecord(d, c) || !c.InRenderScope || count != 1 ||
            (stride != 0 && (stride < size || (stride & 3) != 0)) ||
            !GetGraphics(d, c.BoundPipeline, GraphicsKind.Pipeline, out var pipeline) || pipeline.Topology != DirectVulkanPrimitives.TriangleList || !DynamicDrawReady(d, c, pipeline) || !PushReady(c, pipeline))
            return Poison(c);
        // One indirect command with the same proved draw domain as direct
        // execution. Indexed indirect has firstIndex=0; validate actual
        // index contents and indirect payload at submit, not recording.
        if (!(indexed ? RecordIndexedResources(d, c, pipeline, 0) :
                RecordVertexRead(d, c, pipeline) && RecordGraphicsDescriptorReads(d, c, pipeline)) ||
            !RecordIndirectRange(d, c, token, offset, indexed ? IndirectKind.Indexed : IndirectKind.Draw, out var buffer))
            return Poison(c);
        // A legal one-draw stride is ignored by Vulkan. Normalize to the
        // actual command struct size instead of trusting unused guest bits.
        ((delegate* unmanaged<nint, ulong, ulong, uint, uint, void>)(indexed ? d.DrawIndexedIndirect : d.DrawIndirect))
            (c.Handle, buffer.Handle, offset, 1, size);
        c.ImageOperations++;
        return Success;
    }

    private static int RecordDispatchIndirect(Device d, CommandBuffer c, ulong token, ulong offset)
    {
        if (!GetGraphics(d, c.BoundCompute, GraphicsKind.ComputePipeline, out var pipeline) ||
            pipeline.Shader?.ComputeDomain is not { Multi: false } || !RecordComputeResources(d, c) ||
            !RecordIndirectRange(d, c, token, offset, IndirectKind.Dispatch, out var buffer)) return Poison(c);
        ((delegate* unmanaged<nint, ulong, ulong, void>)d.DispatchIndirect)(c.Handle, buffer.Handle, offset);
        ComputeBarrier(d, c); c.ImageOperations++;
        return Success;
    }

    // Only an existing native mapping of this exact owned allocation plus
    // emulator-owned DONTFORK staging qualifies. Neither the guest pointer
    // nor a host pointer obtained from the guest is ever dereferenced as
    // native memory. The caller validates the bytes before native upload.
    private static bool TryCoherentSnapshot(Device d, FiberTask task, ResourceRange range,
        Span<byte> snapshot, out Mapping mapping, out ulong delta)
    {
        mapping = null!; delta = 0;
        if ((ulong)snapshot.Length != range.Length || !ValidResource(d, range) ||
            !d.Allocations.TryGetValue(range.MemoryToken, out var memory) || !memory.Coherent ||
            memory.Map is not { } map || range.Offset < map.Offset ||
            !Contains(map.Length, range.Offset - map.Offset, range.Length)) return false;
        CheckMapping(task, map, range.Offset, range.Length);
        delta = range.Offset - map.Offset;
        Read(task, map.GuestAddress + delta, snapshot);
        mapping = map;
        return true;
    }

    private static bool ValidateIndirectSnapshot(Device d, CommandBuffer c, FiberTask task)
    {
        if (c.Indirect is not { } indirect) return true;
        Span<byte> snapshot = stackalloc byte[(int)indirect.Range.Length];
        if (!TryCoherentSnapshot(d, task, indirect.Range, snapshot, out var map, out ulong delta)) return false;
        bool valid = indirect.Kind switch
        {
            IndirectKind.Dispatch => U32(snapshot, 0) == 1 && U32(snapshot, 4) == 1 && U32(snapshot, 8) == 1,
            IndirectKind.Draw => U32(snapshot, 0) == 3 && U32(snapshot, 4) == 1 &&
                U32(snapshot, 8) == 0 && U32(snapshot, 12) == 0,
            IndirectKind.Indexed => U32(snapshot, 0) == 3 && U32(snapshot, 4) == 1 &&
                U32(snapshot, 8) == 0 && U32(snapshot, 12) == 0 && U32(snapshot, 16) == 0,
            _ => false
        };
        if (!valid) return false;
        // All other uploads are complete and the exact index/indirect
        // ranges cannot overlap. The owner gate prevents guest flush or
        // device mutation before the native queue completes.
        snapshot.CopyTo(new Span<byte>((byte*)map.HostAddress + (nint)delta, snapshot.Length));
        return true;
    }
}
#endif
