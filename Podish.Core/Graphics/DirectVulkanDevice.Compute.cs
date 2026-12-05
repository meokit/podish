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
            !ReadStage(d, task, info.Slice(24, 48), 32, out var name, out var shader) || shader!.Storage is not { } storage ||
            !d.DescriptorLayouts.TryGetValue(layout.ParentA, out var descriptorLayout) ||
            !descriptorLayout.Find(storage.Binding, 0, 1, out var binding) || binding.Count != 1 ||
            binding.Type != 7 || (binding.Stages & 32) == 0 ||
            !CompatiblePush(layout, shader.PushBytes, 32)) return InitializationFailed;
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
            0, 0, null, storage: storage, pushBytes: shader.PushBytes, pushStages: 32, dispatchBase: flags == DispatchBaseFlag);
    }

    private static bool CanComputeRecord(Device d, CommandBuffer c) => (d.QueueFlags & 2) != 0 &&
        c.State == CommandState.Recording && c.NativeRecording && !c.InRenderScope && c.ImageOperations < MaxTransfers;

    private static int BindComputePipeline(Device d, CommandBuffer c, ulong token)
    {
        if (!CanComputeRecord(d, c) || !GetGraphics(d, token, GraphicsKind.ComputePipeline, out var pipeline)) return Poison(c);
        ((delegate* unmanaged<nint, uint, ulong, void>)d.BindPipeline)(c.Handle, 1, pipeline.Handle);
        c.BoundCompute = token; UseGraphics(c, token); c.ImageOperations++;
        return Success;
    }

    private static bool RecordComputeResources(Device d, CommandBuffer c)
    {
        if (!CanComputeRecord(d, c) || c.ComputeCount != 0 ||
            !GetGraphics(d, c.BoundCompute, GraphicsKind.ComputePipeline, out var pipeline) ||
            pipeline.Storage is not { } storage || !PushReady(c, pipeline) || c.BoundComputeLayout != pipeline.ParentA ||
            !d.DescriptorSets.TryGetValue(c.BoundComputeSet, out var set) ||
            !set.Layout.Find(storage.Binding, 0, 1, out var binding) || binding.Type != 7 ||
            c.Transfers.Count + storage.Accesses.Length > MaxTransfers) return false;
        var reference = set.Slots[binding.Start];
        if (!reference.Initialized) return false;
        if (storage.MinimumBytes > reference.Range)
        {
            if (!storage.RobustEligible || !TryRobustRange(d, reference.A, reference.Offset, reference.Range, storage.MinimumBytes, 32, out var robust))
                return false;
            c.ComputeStart = c.Transfers.Count;
            c.Transfers.Add(new Transfer(robust, robust));
            c.ComputeCount = 1;
            return true;
        }

        c.ComputeStart = c.Transfers.Count;
        foreach (var access in storage.Accesses)
        {
            if (!TryResourceRange(d, reference.A, reference.Offset + access.Offset, access.Length, 32, out _, out var range))
                return false;
            // Even a conditionally written member starts with the existing
            // coherent guest bytes. Upload as read and download actual writes.
            c.Transfers.Add(new Transfer(range, access.Write ? range : null));
        }
        c.ComputeCount = storage.Accesses.Length;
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
        // One invocation by construction (shader LocalSize 1,1,1 and
        // dispatch 1,1,1). No storage races or unproved invocation indices.
        if (x != 1 || y != 1 || z != 1 || !RecordComputeResources(d, c)) return Poison(c);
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
