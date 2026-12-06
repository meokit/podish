#if PODISH_NATIVE_VULKAN
using Fiberish.Core;

namespace Podish.Core.Graphics;

internal sealed unsafe partial class DirectVulkanDevice
{
    private const ulong SampledRead2 = 0x100000000UL, StorageRead2 = 0x200000000UL, StorageWrite2 = 0x400000000UL;
    private const ulong IndexInput2 = 0x1000000000UL, VertexInput2 = 0x2000000000UL;

    // Only enabled stages/accesses of the existing graphics/compute/transfer
    // domain. In particular, high sync2 bits are never silently truncated.
    private static bool ValidStageAccess2(Device d, ulong stage, ulong access)
    {
        ulong allowedStages = TopStage | TransferStages2 | HostStage | AllCommands2 | 0x2000UL;
        if ((d.QueueFlags & 1) != 0)
            allowedStages |= 0x2UL | 0x4UL | 0x8UL | 0x80UL | ColorStage | DepthStage | IndexInput2 | VertexInput2;
        else if ((d.QueueFlags & 2) != 0) allowedStages |= 0x2UL;
        if ((d.QueueFlags & 2) != 0) allowedStages |= ComputeStage;
        if ((stage & ~allowedStages) != 0 ||
            ((stage & (BlitStage2 | ResolveStage2)) != 0 && (d.QueueFlags & 1) == 0)) return false;
        ulong permitted = 0;
        bool all = (stage & AllCommands2) != 0;
        if (all || (stage & (TransferStage | CopyStage2 | ResolveStage2 | BlitStage2)) != 0)
            permitted |= TransferReadAccess | TransferWriteAccess;
        if ((stage & ClearStage2) != 0) permitted |= TransferWriteAccess;
        if ((stage & HostStage) != 0) permitted |= 0x6000UL;
        if ((d.QueueFlags & 1) != 0)
        {
            if (all || (stage & (0x4UL | IndexInput2)) != 0) permitted |= 2;
            if (all || (stage & (0x4UL | VertexInput2)) != 0) permitted |= 4;
            if (all || (stage & ColorStage) != 0) permitted |= 0x180UL;
            if (all || (stage & DepthStage) != 0) permitted |= DepthAccess;
        }
        if (all && (d.QueueFlags & 3) != 0 || (stage & (0x8UL | 0x80UL | ComputeStage)) != 0)
            permitted |= 8UL | 0x60UL | SampledRead2 | StorageRead2 | StorageWrite2;
        if (all && (d.QueueFlags & 3) != 0 || (stage & 2UL) != 0) permitted |= 1;
        return (access & ~permitted) == 0;
    }

    private static bool ValidBarrier2(Device d, ReadOnlySpan<byte> b) =>
        ValidStageAccess2(d, U64(b, 16), U64(b, 24)) && ValidStageAccess2(d, U64(b, 32), U64(b, 40));

    private static bool LayoutStage2(Device d, ulong stage, ulong access, uint expectedStage, uint expectedAccess)
    {
        if (expectedStage == TopStage && expectedAccess == 0) return access == 0 && stage is 0 or TopStage;
        if (expectedStage == TransferStage)
            return stage != 0 && (stage & ~TransferStages2) == 0 && access == expectedAccess;
        if (expectedStage == ComputeStage && expectedAccess == (ShaderRead | ShaderWrite))
            return stage == ComputeStage && access != 0 && (access & ~((ulong)(ShaderRead | ShaderWrite) | StorageRead2 | StorageWrite2)) == 0;
        if (expectedStage == 0x80 && expectedAccess == 0x20)
            return SampledScope(d, stage) && access is 0x20 or SampledRead2;
        return stage == expectedStage && access == expectedAccess;
    }

    private static int RecordSync2(Device d, CommandBuffer c, FiberTask task, ReadOnlySpan<ulong> f)
    {
        if (!d.Sync2Enabled || !CanRecord(d, c)) return Poison(c);
        switch ((DirectVulkanOperation)f[0])
        {
            case DirectVulkanOperation.CmdPipelineBarrier2: return PipelineBarrier2(d, c, task, f[2]);
            case DirectVulkanOperation.CmdSetEvent2: return RecordSetEvent2(d, c, task, f[2], f[3]);
            case DirectVulkanOperation.CmdResetEvent2: return RecordResetEvent2(d, c, f[2], f[3]);
            case DirectVulkanOperation.CmdWaitEvents2: return RecordWaitEvents2(d, c, task, (uint)f[2], f[3], f[4]);
            case DirectVulkanOperation.CmdWriteTimestamp2:
                ulong stage = f[2];
                uint query = (uint)f[4];
                if (stage == 0 || (stage & (stage - 1)) != 0 || (stage & HostStage) != 0 ||
                    !ValidStageAccess2(d, stage, 0) || c.QueryActions.Count >= MaxQueryActions ||
                    !TrySync(d, f[3], SyncKind.QueryPool, out var pool) || pool.QueryType != 2 || !QueryRange(pool, query, 1))
                    return Poison(c);
                ((delegate* unmanaged<nint, ulong, ulong, uint, void>)d.WriteTimestamp2)(c.Handle, stage, pool.Handle, query);
                c.QueryActions.Add(new(f[3], query, 1, QueryActionKind.Timestamp));
                return Success;
            default: return Poison(c);
        }
    }

    private static int PipelineBarrier2(Device d, CommandBuffer c, FiberTask task, ulong address)
    {
        if (!CanImageRecord(d, c)) return Poison(c);
        Span<byte> info = stackalloc byte[64], memories = stackalloc byte[MaxSyncBatch * 48],
            buffers = stackalloc byte[MaxSyncBatch * 80], imageBytes = stackalloc byte[96];
        if (!ReadPromotedInput(task, address, DirectVulkanStruct.DependencyInfo, info) || !GroupDependencyFlags(d, U32(info, 16)))
            return Poison(c);
        uint mc = U32(info, 20), bc = U32(info, 32), ic = U32(info, 48);
        if (mc > MaxSyncBatch || bc > MaxSyncBatch || ic > 1) return Poison(c);
        for (int i = 0; i < mc; i++)
        {
            var b = memories.Slice(i * 48, 48);
            if (!ReadPromotedInput(task, GuestOffset(U64(info, 24), (ulong)i * 48), DirectVulkanStruct.MemoryBarrier2, b) ||
                !ValidBarrier2(d, b)) return Poison(c);
        }
        for (int i = 0; i < bc; i++)
        {
            var b = buffers.Slice(i * 80, 80);
            if (!ReadPromotedInput(task, GuestOffset(U64(info, 40), (ulong)i * 80), DirectVulkanStruct.BufferMemoryBarrier2, b) ||
                !ValidBarrier2(d, b) || U32(b, 48) != IgnoredFamily || U32(b, 52) != IgnoredFamily ||
                !d.Buffers.TryGetValue(U64(b, 56), out var buffer) ||
                !d.Allocations.TryGetValue(buffer.MemoryToken, out var allocation) ||
                !RangeLength(buffer.Size, U64(b, 64), U64(b, 72), out ulong length) ||
                !Contains(allocation.Size, buffer.MemoryOffset + U64(b, 64), length) ||
                !TrackBoundBuffer(c, U64(b, 56))) return Poison(c);
            c.BarrierRanges.Add(new(U64(b, 56), buffer.MemoryToken, buffer.MemoryOffset + U64(b, 64), length));
            Put64(b, 56, buffer.Handle); Put64(b, 72, length);
        }
        if (ic == 1)
        {
            var b = imageBytes;
            if (!ReadPromotedInput(task, U64(info, 56), DirectVulkanStruct.ImageMemoryBarrier2, b) ||
                !ValidBarrier2(d, b) || U32(b, 56) != IgnoredFamily || U32(b, 60) != IgnoredFamily ||
                !d.Images.TryGetValue(U64(b, 64), out var image) || !image.Bound || !ReadImageSelection(b[72..], image, out var selected))
                return Poison(c);
            uint old = U32(b, 48), next = U32(b, 52);
            // Present is a private Android layout translated by the existing
            // acquired-image semantic helper, never a native WSI layout.
            if (old == PresentLayout || next == PresentLayout)
            {
                if (mc != 0 || bc != 0) return Poison(c);
                bool release = next == PresentLayout;
                uint other = release ? old : next;
                if (!LayoutAccess(other, out uint stage, out uint access, out _) ||
                    !LayoutStage2(d, release ? U64(b, 16) : U64(b, 32), release ? U64(b, 24) : U64(b, 40), stage, access) ||
                    (release ? U64(b, 40) != 0 || U64(b, 32) is not (0 or 0x2000) :
                        U64(b, 24) != 0 || U64(b, 16) is not (0 or TopStage))) return Poison(c);
                Span<byte> legacy = stackalloc byte[72]; InitHeader(legacy, 45);
                Put32(legacy, 16, release ? access : 0); Put32(legacy, 20, release ? 0 : access);
                Put32(legacy, 24, old); Put32(legacy, 28, next);
                Put32(legacy, 32, IgnoredFamily); Put32(legacy, 36, IgnoredFamily);
                Put64(legacy, 40, U64(b, 64)); b.Slice(72, 20).CopyTo(legacy[48..]);
                Span<ulong> args = stackalloc ulong[4]; args.Clear();
                args[2] = release ? stage : TopStage; args[3] = release ? 0x2000u : stage;
                return NativePresentBarrier(d, c, image, U64(b, 64), legacy, args);
            }
            if ((!d.Maintenance2Enabled || DepthOnlyFormat(image.Format)) && (MixedDepthLayout(old) || MixedDepthLayout(next)) || !LayoutAccess(old, out uint ss, out uint sa, out uint su) ||
                !LayoutAccess(next, out uint ds, out uint da, out uint du) ||
                next == Undefined || (old == next && !AttachmentDepthLayout(old)) ||
                !LayoutStage2(d, U64(b, 16), U64(b, 24), ss, sa) && !ExtendedAttachmentScope(d, old, U64(b, 16), U64(b, 24)) ||
                !LayoutStage2(d, U64(b, 32), U64(b, 40), ds, da) && !ExtendedAttachmentScope(d, next, U64(b, 32), U64(b, 40)) ||
                (image.Usage & (su | du)) != (su | du)) return Poison(c);
            if (!TrackImageSelection(d, c, image, U64(b, 64), old, selected, next: next)) return Poison(c);
            if (old == GeneralLayout) Put64(b, 24, ShaderRead | ShaderWrite);
            if (next == GeneralLayout) Put64(b, 40, ShaderRead | ShaderWrite);
            if (old == ShaderReadLayout) Put64(b, 16, SampledStages(d));
            if (next == ShaderReadLayout) Put64(b, 32, SampledStages(d));
            if (old == ColorLayout) Put64(b, 24, 0x180u);
            if (next == ColorLayout) Put64(b, 40, 0x180u);
            if (ResolveDepthBarrier(d, old)) { Put64(b, 16, ResolveDepthStage); Put64(b, 24, ResolveDepthAccess); }
            if (ResolveDepthBarrier(d, next)) { Put64(b, 32, ResolveDepthStage); Put64(b, 40, ResolveDepthAccess); }
            Put64(b, 64, image.Handle); WriteImageSelection(b[72..], image, selected);
        }
        fixed (byte* p = info, m = memories, b = buffers, i = imageBytes)
        {
            PutPointer(info, 24, mc == 0 ? null : m);
            PutPointer(info, 40, bc == 0 ? null : b);
            PutPointer(info, 56, ic == 0 ? null : i);
            ((delegate* unmanaged<nint, void*, void>)d.Barrier2)(c.Handle, p);
        }
        c.ImageOperations++;
        return Success;
    }

    private static bool ReadEventDependency2(Device d, FiberTask task, ulong address, Span<byte> info, Span<byte> barrier,
        bool set, out EventDependency2 dependency)
    {
        dependency = default;
        if (!ReadPromotedInput(task, address, DirectVulkanStruct.DependencyInfo, info) ||
            U32(info, 16) != 0 || U32(info, 20) != 1 || U32(info, 32) != 0 || U32(info, 48) != 0 ||
            !ReadPromotedInput(task, U64(info, 24), DirectVulkanStruct.MemoryBarrier2, barrier) ||
            !ValidBarrier2(d, barrier)) return false;
        ulong src = U64(barrier, 16), dst = U64(barrier, 32);
        if (src == 0 || dst == 0 || (src & HostStage) != 0 && (set || src != HostStage) ||
            (dst & HostStage) != 0) return false;
        dependency = new(src, U64(barrier, 24), dst, U64(barrier, 40));
        // Empty arrays must have no guest pointer even if count is zero.
        Put64(info, 40, 0); Put64(info, 56, 0);
        return true;
    }

    private static bool CanEventTransition(CommandBuffer c, ulong token) =>
        c.EventActions.Count < MaxEventActions &&
        !c.EventActions.Any(a => a.Token == token && a.Kind != EventActionKind.Wait);

    private static int RecordSetEvent2(Device d, CommandBuffer c, FiberTask task, ulong token, ulong address)
    {
        Span<byte> info = stackalloc byte[64], barrier = stackalloc byte[48];
        if (!CanEventTransition(c, token) || !TrySync(d, token, SyncKind.Event, out var ev) ||
            !ReadEventDependency2(d, task, address, info, barrier, true, out var dep)) return Poison(c);
        fixed (byte* p = info, b = barrier)
        {
            PutPointer(info, 24, b);
            ((delegate* unmanaged<nint, ulong, void*, void>)d.SetEvent2)(c.Handle, ev.Handle, p);
        }
        c.EventActions.Add(new(EventActionKind.Set, token, dep.SrcStage, Dependency2: dep));
        return Success;
    }

    private static int RecordResetEvent2(Device d, CommandBuffer c, ulong token, ulong stage)
    {
        if (!CanEventTransition(c, token) || !TrySync(d, token, SyncKind.Event, out var ev) ||
            stage == 0 || (stage & HostStage) != 0 || !ValidStageAccess2(d, stage, 0)) return Poison(c);
        // Reject reset after a same-recording wait unless a separate ordering
        // contract is implemented. A completed earlier submit is safe.
        if (c.EventActions.Any(a => a.WaitTokens?.Contains(token) == true)) return Poison(c);
        ((delegate* unmanaged<nint, ulong, ulong, void>)d.ResetEvent2)(c.Handle, ev.Handle, stage);
        c.EventActions.Add(new(EventActionKind.Reset, token, stage));
        return Success;
    }

    private static int RecordWaitEvents2(Device d, CommandBuffer c, FiberTask task, uint count, ulong events, ulong dependencies)
    {
        if (count is 0 or > MaxSyncBatch || count > MaxEventActions - c.EventActions.Count) return Poison(c);
        Span<ulong> tokens = stackalloc ulong[(int)count], handles = stackalloc ulong[(int)count];
        if (!TranslateSyncArray(d, task, events, count, SyncKind.Event, tokens, handles)) return Poison(c);
        Span<byte> infos = stackalloc byte[(int)count * 64], barriers = stackalloc byte[(int)count * 48];
        Span<EventDependency2> dep = stackalloc EventDependency2[(int)count];
        for (int i = 0; i < count; i++)
        {
            if (!ReadEventDependency2(d, task, GuestOffset(dependencies, (ulong)i * 64),
                infos.Slice(i * 64, 64), barriers.Slice(i * 48, 48), false, out dep[i])) return Poison(c);
            // A prior recorded transition is already known. Never record
            // a mismatched GPU-event dependency into the native command.
            for (int j = c.EventActions.Count - 1; j >= 0; j--)
            {
                var previous = c.EventActions[j];
                if (previous.Token != tokens[i] || previous.Kind == EventActionKind.Wait) continue;
                if (previous.Kind != EventActionKind.Set || previous.Dependency2 != dep[i]) return Poison(c);
                break;
            }
        }
        fixed (byte* p = infos, b = barriers)
        fixed (ulong* h = handles)
        {
            for (int i = 0; i < count; i++) PutPointer(infos.Slice(i * 64, 64), 24, b + i * 48);
            ((delegate* unmanaged<nint, uint, ulong*, void*, void>)d.WaitEvents2)(c.Handle, count, h, p);
        }
        for (int i = 0; i < count; i++)
            c.EventActions.Add(new(EventActionKind.Wait, 0, dep[i].SrcStage, [tokens[i]], dep[i]));
        return Success;
    }
}
#endif
