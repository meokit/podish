#if PODISH_NATIVE_VULKAN
using System.Buffers.Binary;
using Fiberish.Core;

namespace Podish.Core.Graphics;

internal sealed unsafe partial class DirectVulkanDevice
{
    private const uint VertexFloat2 = 103, VertexUsage = 128, IndexUsage = 64;
    private readonly record struct VertexLayout(uint Stride, uint AttributeOffset);
    private readonly record struct IndexRead(ResourceRange Range, uint Type);

    private sealed partial class Device
    {
        internal nint BindVertexBuffers, BindIndexBuffer, DrawIndexed;
    }

    private static bool InitializeVertex(Session s, Device d)
    {
        d.BindVertexBuffers = DeviceProc(s, d.Handle, "vkCmdBindVertexBuffers\0"u8);
        d.BindIndexBuffer = DeviceProc(s, d.Handle, "vkCmdBindIndexBuffer\0"u8);
        d.DrawIndexed = DeviceProc(s, d.Handle, "vkCmdDrawIndexed\0"u8);
        return d.BindVertexBuffers != 0 && d.BindIndexBuffer != 0 && d.DrawIndexed != 0;
    }

    private static bool ReadVertexLayout(Device d, FiberTask task, ReadOnlySpan<byte> info, bool required,
        Span<byte> binding, Span<byte> attribute, out VertexLayout? layout)
    {
        layout = null;
        if (!CreateHeader(info, 19)) return false;
        if (!required) return U32(info, 20) == 0 && U32(info, 32) == 0;
        if (U32(info, 20) != 1 || U32(info, 32) != 1 || (d.VertexFormatFeatures & 0x40u) == 0) return false;
        Read(task, U64(info, 24), binding); Read(task, U64(info, 40), attribute);
        uint stride = U32(binding, 4), offset = U32(attribute, 12);
        // Single per-vertex binding and single float2 attribute, location
        // zero, conservative stride/offset inside the device's core minima.
        if (U32(binding, 0) != 0 || U32(binding, 8) != 0 || stride is < 8 or > 256 || (stride & 3) != 0 ||
            U32(attribute, 0) != 0 || U32(attribute, 4) != 0 || U32(attribute, 8) != VertexFloat2 ||
            (offset & 3) != 0 || offset > stride - 8) return false;
        layout = new(stride, offset);
        return true;
    }

    private static bool BindableBuffer(Device d, ulong token, ulong offset, uint usage, out Buffer buffer)
    {
        buffer = null!;
        if (!d.Buffers.TryGetValue(token, out var found) || offset >= found.Size || (found.Usage & usage) == 0 ||
            !d.Allocations.ContainsKey(found.MemoryToken)) return false;
        buffer = found;
        return true;
    }

    private static bool TrackBoundBuffer(CommandBuffer c, ulong token)
    {
        if (c.UsedBoundBuffers.Contains(token)) return true;
        if (c.UsedBoundBuffers.Count >= MaxBuffers) return false;
        c.UsedBoundBuffers.Add(token); return true;
    }

    private static int BindVertexBuffer(Device d, CommandBuffer c, FiberTask task, ReadOnlySpan<ulong> f)
    {
        if (!CanGraphicsRecord(d, c) || (uint)f[2] != 0 || (uint)f[3] != 1) return Poison(c);
        Span<byte> b = stackalloc byte[8]; Read(task, f[4], b); ulong token = U64(b, 0);
        Read(task, f[5], b); ulong offset = U64(b, 0);
        if ((offset & 3) != 0 || !BindableBuffer(d, token, offset, VertexUsage, out var buffer) ||
            !TrackBoundBuffer(c, token)) return Poison(c);
        ulong handle = buffer.Handle;
        ((delegate* unmanaged<nint, uint, uint, ulong*, ulong*, void>)d.BindVertexBuffers)(c.Handle, 0, 1, &handle, &offset);
        c.BoundVertex = token; c.VertexOffset = offset; c.ImageOperations++;
        return Success;
    }

    private static int BindIndex(Device d, CommandBuffer c, ulong token, ulong offset, uint type)
    {
        if (!CanGraphicsRecord(d, c) || type > 1 || offset % (type == 0 ? 2UL : 4UL) != 0 ||
            !BindableBuffer(d, token, offset, IndexUsage, out var buffer) || !TrackBoundBuffer(c, token))
            return Poison(c);
        ((delegate* unmanaged<nint, ulong, ulong, uint, void>)d.BindIndexBuffer)(c.Handle, buffer.Handle, offset, type);
        c.BoundIndex = token; c.IndexOffset = offset; c.IndexType = type; c.ImageOperations++;
        return Success;
    }

    private static bool RecordVertexRead(Device d, CommandBuffer c, GraphicsObject pipeline)
    {
        if (pipeline.Vertex is not { } vertex) return true;
        if (c.Transfers.Count >= MaxTransfers ||
            !TryResourceRange(d, c.BoundVertex, c.VertexOffset + vertex.AttributeOffset,
                2UL * vertex.Stride + 8, VertexUsage, out _, out var read)) return false;
        c.ShaderReads.Add(read); c.Transfers.Add(new Transfer(read, null));
        return true;
    }

    private static int DrawIndexedTriangle(Device d, CommandBuffer c, uint indices, uint instances,
        uint firstIndex, int vertexOffset, uint firstInstance)
    {
        if (!CanGraphicsRecord(d, c) || !c.InRenderScope || c.BoundPipeline == 0 ||
            indices != 3 || vertexOffset != 0 || c.Indices != null ||
            !GetGraphics(d, c.BoundPipeline, GraphicsKind.Pipeline, out var pipeline) || !ValidDrawInstances(d, pipeline, instances, firstInstance) || pipeline.Vertex == null || !DynamicDrawReady(d, c, pipeline) || !PushReady(c, pipeline))
            return Poison(c);
        if (!RecordIndexedResources(d, c, pipeline, firstIndex)) return Poison(c);
        ((delegate* unmanaged<nint, uint, uint, uint, int, uint, void>)d.DrawIndexed)
            (c.Handle, indices, instances, firstIndex, vertexOffset, firstInstance);
        c.ImageOperations++;
        return Success;
    }

    private static bool RecordIndexedResources(Device d, CommandBuffer c, GraphicsObject pipeline, uint firstIndex)
    {
        if (c.Indices != null || pipeline.Vertex == null) return false;
        ulong width = c.IndexType == 0 ? 2UL : 4UL;
        if (!TryResourceRange(d, c.BoundIndex, c.IndexOffset + (ulong)firstIndex * width, 3 * width,
                IndexUsage, out _, out var read) || !RecordVertexRead(d, c, pipeline) ||
            !RecordGraphicsDescriptorReads(d, c, pipeline) || c.Transfers.Count >= MaxTransfers) return false;
        c.Indices = new(read, c.IndexType);
        c.ShaderReads.Add(read); c.Transfers.Add(new Transfer(read, null));
        return true;
    }

    private static bool ValidateIndexSnapshot(Device d, CommandBuffer command, FiberTask task)
    {
        if (command.Indices is not { } index) return true;
        var range = index.Range;
        // The actual GPU-visible indices must be in [0,2], not merely an
        // in-bounds index buffer. One indexed triangle per command, exact
        // coherent mapped interval; no GPU writer to this interval in the
        // command (the ShaderReads/Transfers overlap check).
        Span<byte> snapshot = stackalloc byte[(int)range.Length];
        if (!TryCoherentSnapshot(d, task, range, snapshot, out var map, out ulong delta)) return false;
        for (int i = 0; i < 3; i++)
        {
            uint value = index.Type == 0 ? BinaryPrimitives.ReadUInt16LittleEndian(snapshot[(i * 2)..]) :
                U32(snapshot, i * 4);
            if (value > 2) return false;
        }
        // Upload the SAME checked snapshot after all other coherent uploads.
        // A concurrent guest write cannot race validation against a second
        // read of staging. Host address is the mapped range for this allocation.
        snapshot.CopyTo(new Span<byte>((byte*)map.HostAddress + (nint)delta, snapshot.Length));
        return true;
    }
}
#endif
