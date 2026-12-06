#if PODISH_NATIVE_VULKAN
using Fiberish.Core;

namespace Podish.Core.Graphics;

internal sealed unsafe partial class DirectVulkanDevice
{
    private const uint ComputeStage = 0x800, ShaderRead = 0x20, ShaderWrite = 0x40;
    private sealed partial class Device
    {
        internal nint CreateComputePipeline, DispatchCompute;
    }

    private static bool InitializeCompute(Session s, Device d)
    {
        d.CreateComputePipeline = DeviceProc(s, d.Handle, "vkCreateComputePipelines\0"u8);
        d.DispatchCompute = DeviceProc(s, d.Handle, "vkCmdDispatch\0"u8);
        return d.CreateComputePipeline != 0 && d.DispatchCompute != 0;
    }

    private int CreateComputePipeline(Session s, Device d, FiberTask task, ReadOnlySpan<ulong> f)
    {
        if ((uint)f[3] != 1 || f[5] != 0) return InitializationFailed;
        ulong cache = 0;
        if (f[2] != 0)
        {
            if (!GetGraphics(d, f[2], GraphicsKind.Cache, out var obj)) return InitializationFailed;
            cache = obj.Handle;
        }
        Span<byte> info = stackalloc byte[96]; Read(task, f[4], info);
        ulong layoutToken = U64(info, 72);
        uint flags = U32(info, 16);
        if (!Header(info, 29) || (flags != 0 && (flags != DispatchBaseFlag || !d.DeviceGroupEnabled)) || U64(info, 80) != 0 || unchecked((int)U32(info, 88)) != -1 ||
            !GetGraphics(d, layoutToken, GraphicsKind.Layout, out var layout) ||
            !ReadStage(d, task, info.Slice(24, 48), 32, out var name, out var shader) || (shader!.Storages.Length == 0 && shader.StorageImages is not { Length: > 0 }) ||
            !layout.PushCoverage.Covers(DirectVulkanPushCoverage.ForStages(32, shader.PushMask))) return InitializationFailed;
        foreach (var resource in shader.Storages)
            if (!ShaderDescriptorCompatible(d, layout, resource.Address, resource.DeclaredCount, 7, 32)) return InitializationFailed;
        foreach (var resource in shader.StorageImages ?? [])
            if (!ShaderDescriptorCompatible(d, layout, resource.Address, 1, 3, 32)) return InitializationFailed;
        foreach (var resource in shader.Uniforms)
            if (!ShaderDescriptorCompatible(d, layout, resource.Address, resource.DeclaredCount, 6, 32)) return InitializationFailed;
        foreach (var texture in shader.Samples)
            if (!ShaderDescriptorCompatible(d, layout, texture.Image, texture.ImageCount,
                texture.Sampler.HasValue ? 2u : 1u, 32) ||
                texture.Sampler is { } sampler && !ShaderDescriptorCompatible(d, layout, sampler, 1, 0, 32))
                return InitializationFailed;
        Put64(info, 72, layout.Handle);
        WriteToken(task, f[6], 0);
        ulong token = Token((uint)s.Token), handle = 0;
        int rc;
        fixed (byte* p = info, entry = name)
        {
            PutPointer(info, 56, entry);
            rc = ((delegate* unmanaged<nint, ulong, uint, void*, void*, ulong*, int>)d.CreateComputePipeline)
                (d.Handle, cache, 1, p, null, &handle);
        }
        if (rc != Success)
        {
            if (handle != 0) DestroyGraphicsNative(d, GraphicsKind.ComputePipeline, handle);
            return rc;
        }
        return SaveGraphics(d, task, token, f[6], GraphicsKind.ComputePipeline, handle, layoutToken, 0,
            0, 0, shader, uniform: shader.Uniforms, storage: shader.Storages, pushCoverage: DirectVulkanPushCoverage.ForStages(32, shader.PushMask), dispatchBase: flags == DispatchBaseFlag, textureSamples: shader.Samples);
    }

    private static bool CanComputeRecord(Device d, CommandBuffer c) => (d.QueueFlags & 2) != 0 &&
        c.State == CommandState.Recording && c.NativeRecording && !c.InRenderScope && c.ImageOperations < MaxCommandOperations;

    private static int BindComputePipeline(Device d, CommandBuffer c, ulong token)
    {
        if (!CanComputeRecord(d, c) || !GetGraphics(d, token, GraphicsKind.ComputePipeline, out var pipeline)) return Poison(c);
        ((delegate* unmanaged<nint, uint, ulong, void>)d.BindPipeline)(c.Handle, 1, pipeline.Handle);
        c.BoundCompute = token; UseGraphics(c, token); c.ImageOperations++;
        return Success;
    }

    private static bool RecordComputeResources(Device d, CommandBuffer c)
    {
        if (!CanComputeRecord(d, c) || c.ComputeRecorded ||
            !GetGraphics(d, c.BoundCompute, GraphicsKind.ComputePipeline, out var pipeline) ||
            (pipeline.Storages.Length == 0 && pipeline.Shader?.StorageImages is not { Length: > 0 }) || !PushReady(c, pipeline)) return false;
        c.ComputeStart = c.Transfers.Count;
        foreach (var uniform in pipeline.Uniforms)
        {
            if (!DirectVulkanCommandBudget.CanAddCompute(c.Transfers.Count, c.Transfers.Count - c.ComputeStart, 1) || !UniformRange(d, c, pipeline, true, uniform, out var read)) return false;
            c.Transfers.Add(new Transfer(read, null));
        }
        foreach (var storage in pipeline.Storages)
        {
            if (!TryBoundDescriptor(d, c, pipeline, true, storage.Address, storage.DeclaredCount, 7, 32, out var reference) ||
                !DirectVulkanCommandBudget.CanAddCompute(c.Transfers.Count, c.Transfers.Count - c.ComputeStart, storage.Accesses.Length)) return false;
            if (storage.MinimumBytes > reference.Range)
            {
                if (!storage.RobustEligible || !TryRobustRange(d, reference.A, reference.Offset, reference.Range,
                        storage.MinimumBytes, 32, out var robust)) return false;
                c.Transfers.Add(new Transfer(robust, robust));
                continue;
            }
            foreach (var access in storage.Accesses)
            {
                if (!TryResourceRange(d, reference.A, reference.Offset + access.Offset, access.Length, 32, out _, out var range))
                    return false;
                // Preserve conditional writes and track exact reflected members.
                c.Transfers.Add(new Transfer(range, access.Write ? range : null));
            }
        }
        // Reject overlapping descriptor write ranges; even the injective
        // per-array compute profile does not prove distinct resources alias safely.
        for (int i = c.ComputeStart; i < c.Transfers.Count; i++)
            for (int j = c.ComputeStart; j < i; j++)
            {
                var a = c.Transfers[i]; var b = c.Transfers[j];
                if (a.Write is { } aw && b.Read is { } br && RangesOverlap(aw, br) ||
                    b.Write is { } bw && a.Read is { } ar && RangesOverlap(bw, ar)) return false;
            }
        if (!RecordTextureReads(d, c, pipeline, compute: true)) return false;
        c.ComputeCount = c.Transfers.Count - c.ComputeStart; c.ComputeRecorded = true;
        return true;
    }

    private static void ComputeBarrier(Device d, CommandBuffer c)
    {
        var barrier = new MemoryBarrier
        {
            SType = 46, SourceAccess = ShaderRead | ShaderWrite,
            DestinationAccess = ShaderRead | ShaderWrite | TransferReadAccess | TransferWriteAccess | HostReadAccess | IndirectReadAccess |
                ((d.QueueFlags & 1) != 0 ? 0xEu : 0u)
        };
        ((delegate* unmanaged<nint, uint, uint, uint, uint, MemoryBarrier*, uint, void*, uint, void*, void>)d.Barrier)
            (c.Handle, ComputeStage, ComputeStage | TransferStage | HostStage | IndirectStage |
                ((d.QueueFlags & 1) != 0 ? 0x8Cu : 0u), 0, 1, &barrier, 0, null, 0, null);
    }

    private static int RecordDispatch(Device d, CommandBuffer c, uint x, uint y, uint z)
    {
        // The validator's reviewed workgroup and array index metadata
        // must prove bounds and injectivity for this exact native dispatch.
        if (!GetGraphics(d, c.BoundCompute, GraphicsKind.ComputePipeline, out var pipeline) ||
            pipeline.Shader?.ComputeDomain is not { } domain || !domain.Allows(x, y, z) ||
            x > d.MaxDispatchX || y > d.MaxDispatchY || z > d.MaxDispatchZ ||
            !RecordComputeResources(d, c) || !RecordStorageImages(d, c, pipeline, x, y)) return Poison(c);
        ((delegate* unmanaged<nint, uint, uint, uint, void>)d.DispatchCompute)(c.Handle, x, y, z);
        ComputeBarrier(d, c); c.ImageOperations++;
        return Success;
    }

    private static bool RangesOverlap(ResourceRange a, ResourceRange b) =>
        a.MemoryToken == b.MemoryToken && Overlap(a.Offset, a.Length, b.Offset, b.Length);

    private static bool ValidateComputeRanges(CommandBuffer c)
    {
        // One bounded dispatch. Do not allow other commands in the same
        // recording to alias a compute read/write interval with a GPU writer.
        for (int i = c.ComputeStart; i < c.ComputeStart + c.ComputeCount; i++)
            for (int j = 0; j < c.Transfers.Count; j++)
            {
                if (j >= c.ComputeStart && j < c.ComputeStart + c.ComputeCount) continue;
                var compute = c.Transfers[i]; var other = c.Transfers[j];
                if (compute.Read is { } a && other.Write is { } w && RangesOverlap(a, w) ||
                    compute.Write is { } b && other.Read is { } r && RangesOverlap(b, r)) return false;
            }
        return true;
    }
}
#endif
