#if PODISH_NATIVE_VULKAN
using System.Buffers;
using System.Runtime.InteropServices;
using Fiberish.Core;

namespace Podish.Core.Graphics;

internal sealed unsafe partial class DirectVulkanDevice
{
    private const uint VertexUsage = 128, IndexUsage = 64;
    private const int MaxIndexedDraws = 4;
    private readonly record struct VertexBinding(uint Binding, uint Stride, uint FirstByte, uint EndByte, uint Alignment, uint Rate);
    private sealed record VertexLayout(VertexBinding[] Bindings, uint AttributeCount)
    {
        internal bool HasInstanceRate => Bindings.Any(binding => binding.Rate == 1);
    }
    private readonly record struct BoundVertexBuffer(ulong Token, ulong Offset);
    private readonly record struct VertexFetch(ResourceRange Range, uint Stride, uint Extent);
    private readonly record struct IndexRead(ResourceRange Range, uint Type, uint Count, int VertexOffset,
        uint VertexLimit, VertexFetch[] Fetches, bool PrimitiveRestart);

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

    private static bool ReadVertexLayout(Device d, FiberTask task, ReadOnlySpan<byte> info,
        ReadOnlySpan<DirectVulkanShaderValidator.InterfaceVariable> required, Span<byte> binding, Span<byte> attribute,
        out VertexLayout? layout)
    {
        layout = null;
        if (!CreateHeader(info, 19)) return false;
        uint bindings = U32(info, 20), attributes = U32(info, 32);
        if (required.IsEmpty) return bindings == 0 && attributes == 0;
        if (bindings == 0 || bindings > d.Profile.VertexBindings || attributes != required.Length ||
            attributes > d.Profile.VertexAttributes) return false;
        Read(task, U64(info, 24), binding[..((int)bindings * 12)]);
        Read(task, U64(info, 40), attribute[..((int)attributes * 16)]);
        Span<uint> strides = stackalloc uint[(int)DirectVulkanPhysicalProfile.VertexBindingCap];
        Span<uint> first = stackalloc uint[strides.Length], end = stackalloc uint[strides.Length], align = stackalloc uint[strides.Length], rates = stackalloc uint[strides.Length];
        strides.Clear(); first.Fill(uint.MaxValue); end.Clear(); align.Clear(); rates.Clear();
        for (int i = 0; i < bindings; i++)
        {
            var b = binding.Slice(i * 12, 12);
            uint index = U32(b, 0), stride = U32(b, 4), rate = U32(b, 8);
            if (index >= d.Profile.VertexBindings || strides[(int)index] != 0 || rate > 1 ||
                stride == 0 || stride > d.Profile.VertexStride) return false;
            strides[(int)index] = stride; rates[(int)index] = rate;
        }
        uint locations = 0;
        for (int i = 0; i < attributes; i++)
        {
            var a = attribute.Slice(i * 16, 16);
            uint location = U32(a, 0), index = U32(a, 4), offset = U32(a, 12);
            if (location >= d.Profile.VertexAttributes || (locations & (1u << (int)location)) != 0 ||
                index >= d.Profile.VertexBindings ||
                !DirectVulkanVertexFormats.TryGet(U32(a, 8), out var format, out uint formatBit) ||
                (d.VertexFormatFeatures & formatBit) == 0 ||
                offset % format.Alignment != 0 || offset > d.Profile.VertexAttributeOffset ||
                strides[(int)index] % format.Alignment != 0 ||
                strides[(int)index] < format.Bytes || offset > strides[(int)index] - format.Bytes) return false;
            bool matched = false;
            foreach (var input in required)
                if (input.Location == location && input.Components == format.Components) { matched = true; break; }
            if (!matched) return false;
            locations |= 1u << (int)location;
            first[(int)index] = Math.Min(first[(int)index], offset);
            end[(int)index] = Math.Max(end[(int)index], offset + format.Bytes);
            align[(int)index] = Math.Max(align[(int)index], format.Alignment);
        }
        var result = new VertexBinding[bindings];
        int cursor = 0;
        for (uint i = 0; i < strides.Length; i++)
        {
            if (strides[(int)i] == 0) continue;
            if (end[(int)i] == 0) return false; // unused bindings stay outside this profile
            result[cursor++] = new(i, strides[(int)i], first[(int)i], end[(int)i], align[(int)i], rates[(int)i]);
        }
        layout = new(result, attributes);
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
        uint first = (uint)f[2], count = (uint)f[3];
        if (!CanGraphicsRecord(d, c) || count == 0 || first >= d.Profile.VertexBindings ||
            count > d.Profile.VertexBindings - first) return Poison(c);
        Span<ulong> tokens = stackalloc ulong[(int)count], offsets = stackalloc ulong[(int)count], handles = stackalloc ulong[(int)count];
        Read(task, f[4], MemoryMarshal.AsBytes(tokens)); Read(task, f[5], MemoryMarshal.AsBytes(offsets));
        for (int i = 0; i < count; i++)
        {
            if (!BindableBuffer(d, tokens[i], offsets[i], VertexUsage, out var buffer) ||
                !TrackBoundBuffer(c, tokens[i])) return Poison(c);
            handles[i] = buffer.Handle;
        }
        fixed (ulong* h = handles, o = offsets)
            ((delegate* unmanaged<nint, uint, uint, ulong*, ulong*, void>)d.BindVertexBuffers)(c.Handle, first, count, h, o);
        for (int i = 0; i < count; i++) c.BoundVertices[first + (uint)i] = new(tokens[i], offsets[i]);
        c.ImageOperations++;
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

    private static bool RecordVertexBindingRead(Device d, CommandBuffer c, VertexBinding binding, uint first, uint count)
    {
        var bound = c.BoundVertices[binding.Binding];
        if (count == 0 || bound.Offset % binding.Alignment != 0 ||
            !TryResourceRange(d, bound.Token, bound.Offset + (ulong)first * binding.Stride + binding.FirstByte,
                (ulong)(count - 1) * binding.Stride + binding.EndByte - binding.FirstByte, VertexUsage, out _, out var read))
            return false;
        c.ShaderReads.Add(read); c.Transfers.Add(new Transfer(read, null));
        return true;
    }

    private static bool RecordVertexRead(Device d, CommandBuffer c, GraphicsObject pipeline, uint first = 0, uint count = 3,
        uint firstInstance = 0, uint instances = 1)
    {
        if (pipeline.Vertex is not { } vertex) return first == 0 && count == 3;
        if (count == 0 || first >= DirectVulkanPhysicalProfile.VertexElementsCap ||
            count > DirectVulkanPhysicalProfile.VertexElementsCap - first ||
            !DirectVulkanCommandBudget.CanAddResources(c.Transfers.Count, vertex.Bindings.Length)) return false;
        foreach (var binding in vertex.Bindings)
            if (!RecordVertexBindingRead(d, c, binding, binding.Rate == 1 ? firstInstance : first,
                    binding.Rate == 1 ? instances : count)) return false;
        return true;
    }

    private static int DrawIndexedTriangle(Device d, CommandBuffer c, uint indices, uint instances,
        uint firstIndex, int vertexOffset, uint firstInstance)
    {
        if (!CanGraphicsRecord(d, c) || !c.InRenderScope || c.BoundPipeline == 0 ||
            indices > DirectVulkanPhysicalProfile.IndexElementsCap || c.IndexReads.Count >= MaxIndexedDraws ||
            !GetGraphics(d, c.BoundPipeline, GraphicsKind.Pipeline, out var pipeline) || !DirectVulkanPrimitives.ValidCount(pipeline.Topology, indices, pipeline.PrimitiveRestart) || !ValidDrawInstances(d, pipeline, instances, firstInstance) || pipeline.Vertex == null || !DynamicDrawReady(d, c, pipeline) || !PushReady(c, pipeline))
            return Poison(c);
        if (!RecordIndexedResources(d, c, pipeline, firstIndex, indices, vertexOffset, firstInstance, instances)) return Poison(c);
        ((delegate* unmanaged<nint, uint, uint, uint, int, uint, void>)d.DrawIndexed)
            (c.Handle, indices, instances, firstIndex, vertexOffset, firstInstance);
        c.ImageOperations++;
        return Success;
    }

    private static bool RecordIndexedResources(Device d, CommandBuffer c, GraphicsObject pipeline,
        uint firstIndex, uint count = 3, int vertexOffset = 0, uint firstInstance = 0, uint instances = 1)
    {
        if (c.IndexReads.Count >= MaxIndexedDraws || pipeline.Vertex is not { } vertex || count == 0 || count > DirectVulkanPhysicalProfile.IndexElementsCap ||
            !DirectVulkanCommandBudget.CanAddResources(c.Transfers.Count, vertex.Bindings.Length + 1)) return false;
        ulong width = c.IndexType == 0 ? 2UL : 4UL;
        if (!TryResourceRange(d, c.BoundIndex, c.IndexOffset + (ulong)firstIndex * width, count * width,
                IndexUsage, out _, out var index)) return false;

        // Establish the common safe vertex capacity across every bound
        // stream. Indices may change before submission; retain this bounded
        // envelope for lifetimes and conflicting GPU-write checks, but only
        // upload the actual indexed vertex range after snapshot validation.
        uint limit = DirectVulkanPhysicalProfile.VertexElementsCap;
        foreach (var binding in vertex.Bindings)
        {
            if (binding.Rate == 1) continue;
            var bound = c.BoundVertices[binding.Binding];
            if (bound.Offset % binding.Alignment != 0 || !BindableBuffer(d, bound.Token, bound.Offset, VertexUsage, out var buffer) ||
                binding.EndByte > buffer.Size - bound.Offset) return false;
            limit = (uint)Math.Min(limit, 1 + (buffer.Size - bound.Offset - binding.EndByte) / binding.Stride);
        }
        var fetches = new VertexFetch[vertex.Bindings.Count(binding => binding.Rate == 0)];
        int fetchIndex = 0;
        foreach (var binding in vertex.Bindings)
        {
            // Instance-rate fetches depend on firstInstance/instanceCount,
            // not on any values in the index buffer. Retain and stage their
            // exact ordinary range for this draw independently.
            if (binding.Rate == 1)
            {
                if (!RecordVertexBindingRead(d, c, binding, firstInstance, instances)) return false;
                continue;
            }
            var bound = c.BoundVertices[binding.Binding];
            uint extent = binding.EndByte - binding.FirstByte;
            if (!TryResourceRange(d, bound.Token, bound.Offset + binding.FirstByte,
                    (ulong)(limit - 1) * binding.Stride + extent, VertexUsage, out _, out var read)) return false;
            fetches[fetchIndex++] = new(read, binding.Stride, extent);
            c.ShaderReads.Add(read); c.Transfers.Add(new Transfer(read, null, IndexedVertex: true));
        }
        c.ShaderReads.Add(index); c.Transfers.Add(new Transfer(index, null));
        if (!RecordGraphicsDescriptorReads(d, c, pipeline)) return false;
        c.IndexReads.Add(new(index, c.IndexType, count, vertexOffset, limit, fetches, pipeline.PrimitiveRestart));
        return true;
    }

    private readonly record struct IndexSnapshot(Mapping Map, ulong Delta, int Offset, uint Min, uint Max);

    private static bool ValidateIndexSnapshots(Device d, CommandBuffer command, FiberTask task)
    {
        var indices = command.IndexReads;
        if (indices.Count == 0) return true;
        // The aggregate snapshot is bounded by the number of indexed draws
        // and the per-draw count/width caps, never by an unchecked guest size.
        int total = 0;
        foreach (var index in indices) total = checked(total + (int)index.Range.Length);
        var snapshots = new IndexSnapshot[indices.Count];
        byte[] rental = ArrayPool<byte>.Shared.Rent(total);
        try
        {
            int cursor = 0;
            for (int i = 0; i < indices.Count; i++)
            {
                var index = indices[i];
                var range = index.Range;
                Span<byte> bytes = rental.AsSpan(cursor, (int)range.Length);
                if (!TryCoherentSnapshot(d, task, range, bytes, out var map, out ulong delta) ||
                    !DirectVulkanVertexRange.TryIndexRange(bytes, index.Type, index.Count,
                        index.VertexOffset, d.Profile.MaxDrawIndex, index.VertexLimit, out uint min, out uint max, index.PrimitiveRestart)) return false;
                // Two draws can legitimately use the same or overlapping
                // index data, possibly through different buffer handles.
                // If the guest changes overlapping bytes during snapshots,
                // there is no single checked native payload: reject rather
                // than let a later upload invalidate the earlier proof.
                for (int j = 0; j < i; j++)
                {
                    var prior = indices[j].Range;
                    if (RangesOverlap(range, prior) &&
                        !DirectVulkanVertexRange.SnapshotsAgree(range.Offset, bytes,
                            prior.Offset, rental.AsSpan(snapshots[j].Offset, (int)prior.Length))) return false;
                }
                snapshots[i] = new(map, delta, cursor, min, max);
                cursor += bytes.Length;
            }

            // All draws have been checked. Upload the actual per-draw
            // fetched envelopes first; publish every validated index
            // snapshot last, including when vertex data aliases an index.
            for (int i = 0; i < indices.Count; i++)
            {
                var snapshot = snapshots[i];
                if (snapshot.Min == uint.MaxValue) continue; // all restart markers, no vertex fetch
                foreach (var fetch in indices[i].Fetches)
                {
                    var actual = new ResourceRange(fetch.Range.BufferToken, fetch.Range.MemoryToken,
                        fetch.Range.Offset + (ulong)snapshot.Min * fetch.Stride,
                        (ulong)(snapshot.Max - snapshot.Min) * fetch.Stride + fetch.Extent);
                    if (!ValidResource(d, actual)) return false;
                    if (TryMappedIntersection(d, actual, out var mapping, out ulong offset, out ulong length))
                        Upload(task, mapping, offset, length);
                }
            }
            for (int i = 0; i < indices.Count; i++)
            {
                var snapshot = snapshots[i];
                int length = (int)indices[i].Range.Length;
                rental.AsSpan(snapshot.Offset, length).CopyTo(
                    new Span<byte>((byte*)snapshot.Map.HostAddress + (nint)snapshot.Delta, length));
            }
            return true;
        }
        finally { ArrayPool<byte>.Shared.Return(rental, clearArray: true); }
    }
}
#endif
