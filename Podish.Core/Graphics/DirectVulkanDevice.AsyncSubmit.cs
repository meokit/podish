#if PODISH_NATIVE_VULKAN
using Fiberish.Core;
using Microsoft.Extensions.Logging;

namespace Podish.Core.Graphics;

internal sealed unsafe partial class DirectVulkanDevice
{
    private const int MaxDeferredSubmits = 16;
    private sealed record DeferredSubmit(CommandBuffer? Command, ulong Fence,
        ulong[] WaitTokens, ulong[] WaitValues, ulong[] WaitStages,
        ulong[] SignalTokens, ulong[] SignalValues, ulong[] SignalStages, bool Sync2, ResourceRange[] Resources, DeferredImageUse[] Images, ulong[] Graphics, DescriptorSet[] DescriptorSets, bool ExplicitGroup, bool ReadyGraphics)
    {
        internal ulong NativeFence;
        internal bool Submitted, ObservedNotReady, ConcurrentObserved;
        internal ulong Sequence;
        // Disjoint allocation identity, not just distinct object tokens:
        // aliased buffers/images cannot overlap native submissions.
        internal ulong[] AllocationTokens = [];
        internal uint GraphicsDomain => Command!.ReadyGraphicsDomain | (Fence == 0 ? 4u : 0u);
    }

    private readonly record struct DeferredImageUse(ulong Token, ulong MemoryToken, Image Image, int Subresource, uint Layout, bool Defined);

    private sealed partial class Device
    {
        internal readonly Queue<DeferredSubmit> DeferredSubmits = new();
        internal System.Threading.Timer? RetirementTimer;
        internal bool DeferredClosing;
        internal Session? DeferredCloseSession;
        internal ulong DeferredCloseToken;
        internal long RetirementGeneration;
        internal bool DeferredUnknown;
        internal uint ObservedGraphicsNotReady, ObservedGraphicsRetirement;
        internal ulong NextDeferredSequence;
        internal uint ObservedNativePairs;
        internal bool ExtensionQueueBusy => DeferredSubmits.Count != 0;
    }

    // Ordinary object mutation is admitted by the per-object pending
    // validators. Shared backing, complex extension state and unrelated
    // mutable command domains remain excluded while this FIFO is active.
    private static bool AsyncDeviceOperationAllowed(ulong operation) =>
        (DirectVulkanOperation)operation is DirectVulkanOperation.DestroyDevice or
        DirectVulkanOperation.GetSemaphoreCounterValue or DirectVulkanOperation.SignalSemaphore or
        DirectVulkanOperation.WaitSemaphores or DirectVulkanOperation.GetFenceStatus or
        DirectVulkanOperation.WaitForFences or DirectVulkanOperation.DeviceWaitIdle or
        DirectVulkanOperation.GetDeviceQueue or DirectVulkanOperation.TrimCommandPool or DirectVulkanOperation.CreateImage or
        DirectVulkanOperation.DestroyImage or DirectVulkanOperation.GetImageMemoryRequirements or
        DirectVulkanOperation.GetImageMemoryRequirements2 or DirectVulkanOperation.GetImageSparseMemoryRequirements or
        DirectVulkanOperation.GetImageSparseMemoryRequirements2 or DirectVulkanOperation.GetImageSubresourceLayout or
        DirectVulkanOperation.BindImageMemory or DirectVulkanOperation.BindImageMemory2 or DirectVulkanOperation.CreateBuffer or
        DirectVulkanOperation.DestroyBuffer or DirectVulkanOperation.GetBufferMemoryRequirements or
        DirectVulkanOperation.GetBufferMemoryRequirements2 or DirectVulkanOperation.AllocateMemory or
        DirectVulkanOperation.FreeMemory or DirectVulkanOperation.BindBufferMemory or
        DirectVulkanOperation.BindBufferMemory2 or DirectVulkanOperation.MapMemory or
        DirectVulkanOperation.UnmapMemory or DirectVulkanOperation.MapMemory2 or DirectVulkanOperation.UnmapMemory2 or
        DirectVulkanOperation.FlushMappedMemoryRanges or DirectVulkanOperation.InvalidateMappedMemoryRanges or
        DirectVulkanOperation.CreateCommandPool or DirectVulkanOperation.DestroyCommandPool or
        DirectVulkanOperation.ResetCommandPool or DirectVulkanOperation.AllocateCommandBuffers or
        DirectVulkanOperation.FreeCommandBuffers or DirectVulkanOperation.CreateFence or
        DirectVulkanOperation.DestroyFence or DirectVulkanOperation.ResetFences or
        DirectVulkanOperation.CreateSemaphore or DirectVulkanOperation.DestroySemaphore or
        DirectVulkanOperation.CreateImageView or DirectVulkanOperation.DestroyImageView or
        DirectVulkanOperation.CreateShaderModule or DirectVulkanOperation.DestroyShaderModule or
        DirectVulkanOperation.CreateRenderPass or DirectVulkanOperation.DestroyRenderPass or
        DirectVulkanOperation.CreateFramebuffer or DirectVulkanOperation.DestroyFramebuffer or
        DirectVulkanOperation.CreatePipelineLayout or DirectVulkanOperation.DestroyPipelineLayout or
        DirectVulkanOperation.CreateGraphicsPipelines or DirectVulkanOperation.DestroyPipeline or
        DirectVulkanOperation.CreateSampler or DirectVulkanOperation.DestroySampler or
        DirectVulkanOperation.CreateDescriptorSetLayout or DirectVulkanOperation.DestroyDescriptorSetLayout or
        DirectVulkanOperation.CreateDescriptorPool or DirectVulkanOperation.DestroyDescriptorPool or
        DirectVulkanOperation.ResetDescriptorPool or DirectVulkanOperation.AllocateDescriptorSets or
        DirectVulkanOperation.FreeDescriptorSets or DirectVulkanOperation.UpdateDescriptorSets;

    private static bool DeferredTransferOperation(ulong operation) =>
        (DirectVulkanOperation)operation is DirectVulkanOperation.BeginCommandBuffer or
        DirectVulkanOperation.EndCommandBuffer or DirectVulkanOperation.ResetCommandBuffer or DirectVulkanOperation.CmdSetDeviceMask or
        DirectVulkanOperation.CmdFillBuffer or DirectVulkanOperation.CmdUpdateBuffer or
        DirectVulkanOperation.CmdCopyBuffer or DirectVulkanOperation.CmdCopyBuffer2 or
        DirectVulkanOperation.CmdPipelineBarrier or DirectVulkanOperation.CmdPipelineBarrier2 or
        DirectVulkanOperation.CmdClearColorImage or DirectVulkanOperation.CmdClearDepthStencilImage or
        DirectVulkanOperation.CmdCopyImageToBuffer or DirectVulkanOperation.CmdCopyBufferToImage or
        DirectVulkanOperation.CmdCopyImage or DirectVulkanOperation.CmdBlitImage or DirectVulkanOperation.CmdResolveImage or
        DirectVulkanOperation.CmdCopyImageToBuffer2 or DirectVulkanOperation.CmdCopyBufferToImage2 or
        DirectVulkanOperation.CmdCopyImage2 or DirectVulkanOperation.CmdBlitImage2 or DirectVulkanOperation.CmdResolveImage2;

    private static bool AsyncCommandOperationAllowed(ulong operation) =>
        DeferredTransferOperation(operation) || (DirectVulkanOperation)operation is
        DirectVulkanOperation.CmdBeginRenderPass or DirectVulkanOperation.CmdEndRenderPass or
        DirectVulkanOperation.CmdBeginRendering or DirectVulkanOperation.CmdEndRendering or
        DirectVulkanOperation.CmdBindPipeline or DirectVulkanOperation.CmdBindDescriptorSets or
        DirectVulkanOperation.CmdBindVertexBuffers or DirectVulkanOperation.CmdDraw;

    private static int RejectDeferredCommand(CommandBuffer command)
    {
        // Void command operations must never be silently dropped into a
        // recording that later appears executable. A pending command is
        // immutable, even if guest attempts an unsupported command on it.
        if (command.State == CommandState.Recording) command.State = CommandState.Invalid;
        return FeatureNotPresent;
    }

    // Pending refs are immutable snapshots of validated native recording
    // identities. All accesses occur under the existing owner gate; FIFO
    // length and command ranges are bounded, so no refcount can underflow.
    private static bool PendingBuffer(Device d, ulong token)
    {
        foreach (var item in d.DeferredSubmits)
            foreach (var range in item.Resources)
                if (range.BufferToken == token) return true;
        return false;
    }

    private static bool PendingMemory(Device d, ulong token)
    {
        foreach (var item in d.DeferredSubmits)
        {
            foreach (var range in item.Resources)
                if (range.MemoryToken == token) return true;
            foreach (var use in item.Images)
                if (use.MemoryToken == token) return true;
        }
        return false;
    }

    private static bool PendingGraphics(Device d, ulong token)
    {
        foreach (var item in d.DeferredSubmits)
            if (item.Graphics.AsSpan().Contains(token)) return true;
        return false;
    }

    private static bool PendingDescriptorSet(Device d, DescriptorSet set)
    {
        foreach (var item in d.DeferredSubmits)
            if (Array.IndexOf(item.DescriptorSets, set) >= 0) return true;
        return false;
    }

    private static bool PendingDescriptorPool(Device d, ulong pool)
    {
        foreach (var item in d.DeferredSubmits)
            foreach (var set in item.DescriptorSets)
                if (set.Pool == pool) return true;
        return false;
    }

    private static bool PendingImage(Device d, ulong token)
    {
        foreach (var item in d.DeferredSubmits)
            foreach (var use in item.Images)
                if (use.Token == token) return true;
        return false;
    }

    private static (uint Layout, bool Defined) ProjectImage(Device d, Image image, ulong token, int subresource = -1)
    {
        var state = image.State(subresource);
        uint layout = state.Layout;
        bool defined = state.Defined;
        // Project only admitted work. Retired entries have already
        // committed actual state to the image; subsequent snapshots are
        // replayed in FIFO order, including commands not yet dispatched.
        foreach (var item in d.DeferredSubmits)
            foreach (var use in item.Images)
                if (use.Token == token && use.Subresource == subresource)
                {
                    layout = use.Layout;
                    defined = use.Defined;
                }
        return (layout, defined);
    }

    private static DeferredImageUse[] DeferredImages(Device d, CommandBuffer? command)
    {
        if (command == null) return [];
        var result = new DeferredImageUse[command.UsedImages.Count];
        for (int i = 0; i < result.Length; i++)
        {
            var use = command.UsedImages[i];
            var image = d.Images[use.Token];
            result[i] = new(use.Token, image.MemoryToken, image, use.Subresource, use.Layout, use.Defined);
        }
        return result;
    }
    private static bool PendingPool(Device d, ulong token)
    {
        foreach (var item in d.DeferredSubmits)
            if (item.Command?.PoolToken == token) return true;
        return false;
    }

    private static bool PendingSync(Device d, ulong token)
    {
        foreach (var item in d.DeferredSubmits)
            if (item.Fence == token || Array.IndexOf(item.WaitTokens, token) >= 0 ||
                Array.IndexOf(item.SignalTokens, token) >= 0) return true;
        return false;
    }

    private static bool PendingFenceWait(Device d, ulong token)
    {
        foreach (var wait in d.DeferredWaits)
            if (Array.IndexOf(wait.Fences, token) >= 0) return true;
        return false;
    }

    private static ResourceRange[] DeferredResources(Device d, CommandBuffer? command, bool readyGraphics)
    {
        if (command == null) return [];
        int count = command.BarrierRanges.Count + (readyGraphics ? command.UsedBoundBuffers.Count : 0);
        foreach (var transfer in command.Transfers)
            count += (transfer.Read != null ? 1 : 0) + (transfer.Write != null ? 1 : 0);
        var refs = new ResourceRange[count];
        int i = 0;
        foreach (var transfer in command.Transfers)
        {
            if (transfer.Read is { } read) refs[i++] = read;
            if (transfer.Write is { } write) refs[i++] = write;
        }
        command.BarrierRanges.CopyTo(refs, i);
        i += command.BarrierRanges.Count;
        // A native vertex bind retains the object even if a particular
        // stream was rebound before draw or not used by the shader. Full
        // bound-buffer references are lifetime-only, not GPU read ranges.
        if (readyGraphics)
            foreach (ulong token in command.UsedBoundBuffers)
            {
                var buffer = d.Buffers[token];
                refs[i++] = new ResourceRange(token, buffer.MemoryToken, buffer.MemoryOffset, buffer.Size);
            }
        return refs;
    }

    private static bool AsyncQueueOperationAllowed(ulong operation) =>
        (DirectVulkanOperation)operation is DirectVulkanOperation.QueueSubmit or
        DirectVulkanOperation.QueueSubmit2 or DirectVulkanOperation.QueueWaitIdle;

    private static int FutureWait(Device d, ReadOnlySpan<ulong> tokens, ReadOnlySpan<ulong> values, out bool future)
    {
        future = false;
        for (int i = 0; i < tokens.Length; i++)
        {
            var sem = d.SyncObjects[tokens[i]];
            if (sem.Kind != SyncKind.TimelineSemaphore) continue;
            int rc = TimelineCounter(d, sem, out ulong current);
            if (rc != Success) return rc;
            future |= current < values[i];
        }
        return Success;
    }

    private static bool ValidDeferredCommand(Device d, CommandBuffer? c, bool readyGraphics = false)
    {
        if (c == null) return !readyGraphics;
        if (c.Level != 0 || c.State != CommandState.Executable || c.NativeRecording ||
            c.ExecutedSecondary != null || c.QueryActions.Count != 0 || c.EventActions.Count != 0 ||
            c.ComputeRecorded || c.IndexReads.Count != 0 || c.Indirect != null ||
            !readyGraphics && c.UsedBoundBuffers.Any(token => !c.BarrierRanges.Any(range => range.BufferToken == token)))
            return false;
        if (readyGraphics)
        {
            if (!c.DeferredGraphicsOnly || !c.ReadyGraphicsScope || !c.UsedImages.Any(use => use.Rendered))
                return false;
            foreach (ulong token in c.UsedGraphics)
                if (!d.Graphics.ContainsKey(token)) return false;
            foreach (var set in c.UsedDescriptorSets)
                if (!d.DescriptorSets.Values.Contains(set)) return false;
            // The synchronous path excludes intra-command writes overlapping
            // statically reflected shader reads. Preserve that same contract.
            if (!ValidateShaderReadRanges(c)) return false;
            foreach (ulong token in c.UsedBoundBuffers)
                if (!d.Buffers.TryGetValue(token, out var buffer) ||
                    !ValidResource(d, new ResourceRange(token, buffer.MemoryToken, buffer.MemoryOffset, buffer.Size)) ||
                    d.Allocations[buffer.MemoryToken].Map != null) return false;
        }
        else if (!c.DeferredTransferOnly || c.UsedGraphics.Count != 0 ||
            c.UsedDescriptorSets.Count != 0 || c.ShaderReads.Count != 0) return false;
        // No guest mappings, native imported backing, or CPU-side indexed/
        // indirect snapshots in flight. Every GPU buffer range is retained.
        foreach (var transfer in c.Transfers)
        {
            if (transfer.Read is { } read && (!ValidResource(d, read) || d.Allocations[read.MemoryToken].Map != null) ||
                transfer.Write is { } write && (!ValidResource(d, write) || d.Allocations[write.MemoryToken].Map != null))
                return false;
        }
        foreach (var range in c.BarrierRanges)
            if (!ValidResource(d, range) || d.Allocations[range.MemoryToken].Map != null) return false;
        foreach (var use in c.UsedImages)
        {
            if (!d.Images.TryGetValue(use.Token, out var image) || image.Imported != null ||
                !d.Allocations.TryGetValue(image.MemoryToken, out var memory) || memory.Map != null ||
                !readyGraphics && use.Rendered) return false;
            var projected = ProjectImage(d, image, use.Token, use.Subresource);
            if (use.InitialLayout != Undefined &&
                (use.InitialLayout != projected.Layout || use.InitialDefined != projected.Defined)) return false;
        }
        return true;
    }

    private static bool CanDeferReadyGraphics(Device d, CommandBuffer? command, int waits, int signals, bool explicitGroup = false) =>
        waits == 0 && signals == 0 && !explicitGroup && command is { ReadyGraphicsScope: true } &&
        !d.Images.Values.Any(image => image.Imported != null) && ValidDeferredCommand(d, command, readyGraphics: true);

    private static bool ValidateDeferredValue(Device d, ulong token, ulong value, bool signal, bool hostSignal)
    {
        foreach (var item in d.DeferredSubmits)
        {
            int w = Array.IndexOf(item.WaitTokens, token), s = Array.IndexOf(item.SignalTokens, token);
            if (w >= 0 && ValueDifference(item.WaitValues[w], value) > d.MaxTimelineDifference ||
                s >= 0 && (ValueDifference(item.SignalValues[s], value) > d.MaxTimelineDifference ||
                    signal && (hostSignal ? value >= item.SignalValues[s] : value <= item.SignalValues[s])))
                return false;
        }
        return true;
    }

    private int AdmitDeferred(Device d, CommandBuffer? command, ulong fence,
        ReadOnlySpan<ulong> waitTokens, ReadOnlySpan<ulong> waitValues, ReadOnlySpan<ulong> waitStages,
        ReadOnlySpan<ulong> signalTokens, ReadOnlySpan<ulong> signalValues, ReadOnlySpan<ulong> signalStages, bool sync2, bool explicitGroup = false, bool readyGraphics = false)
    {
        if (readyGraphics && (waitTokens.Length != 0 || signalTokens.Length != 0 || explicitGroup) ||
            d.DeferredSubmits.Count >= MaxDeferredSubmits || !ValidDeferredCommand(d, command, readyGraphics) ||
            d.Images.Values.Any(image => image.Imported != null))
            return FeatureNotPresent;
        foreach (ulong token in waitTokens)
            if (d.SyncObjects[token].Kind != SyncKind.TimelineSemaphore) return FeatureNotPresent;
        foreach (ulong token in signalTokens)
            if (d.SyncObjects[token].Kind != SyncKind.TimelineSemaphore) return FeatureNotPresent;
        foreach (var item in d.DeferredSubmits)
            if (fence != 0 && item.Fence == fence) return InitializationFailed;
        var record = new DeferredSubmit(command, fence, waitTokens.ToArray(), waitValues.ToArray(), waitStages.ToArray(),
            signalTokens.ToArray(), signalValues.ToArray(), signalStages.ToArray(), sync2, DeferredResources(d, command, readyGraphics), DeferredImages(d, command),
            command?.UsedGraphics.ToArray() ?? [], command?.UsedDescriptorSets.ToArray() ?? [], explicitGroup, readyGraphics);
        record.Sequence = ++d.NextDeferredSequence;
        if (readyGraphics)
            record.AllocationTokens = record.Resources.Select(range => range.MemoryToken)
                .Concat(record.Images.Select(use => use.MemoryToken)).Distinct().ToArray();
        // Allocate the retirement capability before admitting native work.
        // A timer allocation failure cannot strand an already-submitted
        // native command. Future-only queues keep this timer disarmed.
        if (d.RetirementTimer == null)
        {
            d.DeferredSubmits.EnsureCapacity(MaxDeferredSubmits);
            CreateRetirementTimer(d);
        }
        d.DeferredSubmits.Enqueue(record);
        if (command != null) command.State = CommandState.Pending;
        PumpDeferred(d);
        return d.Lost ? DeviceLost : Success;
    }

    private static int NativeDeferredSubmit(Device d, DeferredSubmit item)
    {
        ulong fence = 0;
        if (item.Fence == 0)
        {
            var ci = new SyncCreateInfo { SType = 8 };
            int rc = ((delegate* unmanaged<nint, SyncCreateInfo*, void*, ulong*, int>)d.CreateFence)(d.Handle, &ci, null, &fence);
            if (rc != Success) return rc;
            if (fence == 0) return InitializationFailed;
        }
        else fence = d.SyncObjects[item.Fence].Handle;
        item.NativeFence = fence;
        int wc = item.WaitTokens.Length, sc = item.SignalTokens.Length;
        nint cmd = item.Command?.Handle ?? 0;
        int result;
        if (!item.Sync2)
        {
            ulong* wh = stackalloc ulong[wc], sh = stackalloc ulong[sc];
            uint* ws = stackalloc uint[wc];
            for (int i = 0; i < wc; i++) { wh[i] = d.SyncObjects[item.WaitTokens[i]].Handle; ws[i] = (uint)item.WaitStages[i]; }
            for (int i = 0; i < sc; i++) sh[i] = d.SyncObjects[item.SignalTokens[i]].Handle;
            Span<byte> extension = stackalloc byte[48], group = stackalloc byte[64];
            uint* wi = stackalloc uint[wc], si = stackalloc uint[sc];
            new Span<uint>(wi, wc).Clear(); new Span<uint>(si, sc).Clear();
            uint mask = 1;
            InitHeader(extension, (uint)DirectVulkanStruct.TimelineSemaphoreSubmitInfo);
            fixed (byte* e = extension, g = group)
            fixed (ulong* w = item.WaitValues, s = item.SignalValues)
            {
                Put32(extension, 16, (uint)wc); Put32(extension, 32, (uint)sc);
                PutPointer(extension, 24, w); PutPointer(extension, 40, s);
                var info = new SubmitInfo { SType = 4, Next = wc != 0 || sc != 0 ? e : null, Count = cmd == 0 ? 0u : 1u,
                    Commands = cmd == 0 ? null : &cmd, WaitCount = (uint)wc, WaitSemaphores = wh, WaitStages = ws,
                    SignalCount = (uint)sc, SignalSemaphores = sh };
                if (item.ExplicitGroup)
                {
                    NativeGroupSubmit(group, (uint)wc, info.Count, (uint)sc, wi, &mask, si, info.Next);
                    info.Next = g;
                }
                result = ((delegate* unmanaged<nint, uint, void*, ulong, int>)d.QueueSubmit)(d.Queue, 1, &info, fence);
            }
        }
        else
        {
            Span<byte> info = stackalloc byte[64], command = stackalloc byte[32],
                waits = stackalloc byte[wc * 48], signals = stackalloc byte[sc * 48];
            InitHeader(info, (uint)DirectVulkanStruct.SubmitInfo2);
            InitHeader(command, (uint)DirectVulkanStruct.CommandBufferSubmitInfo);
            Put64(command, 16, (ulong)cmd); Put32(command, 24, 1);
            for (int i = 0; i < wc; i++)
                WriteDeferredSemaphore(waits.Slice(i * 48, 48), d.SyncObjects[item.WaitTokens[i]].Handle, item.WaitValues[i], item.WaitStages[i]);
            for (int i = 0; i < sc; i++)
                WriteDeferredSemaphore(signals.Slice(i * 48, 48), d.SyncObjects[item.SignalTokens[i]].Handle, item.SignalValues[i], item.SignalStages[i]);
            fixed (byte* p = info, c = command, w = waits, s = signals)
            {
                Put32(info, 20, (uint)wc); PutPointer(info, 24, wc == 0 ? null : w);
                Put32(info, 32, cmd == 0 ? 0u : 1u); PutPointer(info, 40, cmd == 0 ? null : c);
                Put32(info, 48, (uint)sc); PutPointer(info, 56, sc == 0 ? null : s);
                result = ((delegate* unmanaged<nint, uint, void*, ulong, int>)d.QueueSubmit2)(d.Queue, 1, p, fence);
            }
        }
        if (result == Success) item.Submitted = true;
        else if (item.Fence == 0) DestroyNativeSync(d, SyncKind.Fence, fence);
        return result;
    }

    private static void WriteDeferredSemaphore(Span<byte> bytes, ulong handle, ulong value, ulong stage)
    {
        InitHeader(bytes, (uint)DirectVulkanStruct.SemaphoreSubmitInfo);
        Put64(bytes, 16, handle); Put64(bytes, 24, value); Put64(bytes, 32, stage);
    }

    private static void StopRetirementTimer(Device d)
    {
        d.RetirementGeneration++;
        d.RetirementTimer?.Dispose();
        d.RetirementTimer = null;
    }

    private void CreateRetirementTimer(Device d)
    {
        long generation = ++d.RetirementGeneration;
        d.RetirementTimer = new System.Threading.Timer(_ =>
        {
            lock (_gate)
            {
                if (d.RetirementTimer == null || d.RetirementGeneration != generation) return;
                PumpDeferred(d);
            }
        }, null, System.Threading.Timeout.Infinite, System.Threading.Timeout.Infinite);
    }

    private static void ScheduleRetirement(Device d)
    {
        // Created before admission, and disposed only after the FIFO drains.
        d.RetirementTimer!.Change(d.DeferredClosing ? 16 : 1, System.Threading.Timeout.Infinite);
    }

    private static void CancelUnsubmitted(Device d)
    {
        // Retain the entire native-submitted prefix, even on owner close
        // or device loss. Unknown completion must quarantine every such
        // object's native lifetime, not just the first fence.
        int count = d.DeferredSubmits.Count;
        for (int i = 0; i < count; i++)
        {
            var entry = d.DeferredSubmits.Dequeue();
            if (entry.Submitted) d.DeferredSubmits.Enqueue(entry);
            else if (entry.Command != null) entry.Command.State = CommandState.Invalid;
        }
    }

    private void ObserveGraphicsNotReady(Device d, DeferredSubmit item)
    {
        if (!item.ReadyGraphics) return;
        item.ObservedNotReady = true;
        uint domain = item.GraphicsDomain, bit = 1u << (int)domain;
        if ((d.ObservedGraphicsNotReady & bit) != 0) return;
        d.ObservedGraphicsNotReady |= bit;
        _logger.LogInformation("Direct Vulkan ready graphics native fence NOT_READY; retirement scheduled (queue {QueueToken}) domain={Domain}", d.QueueToken, domain);
    }

    private void TryDispatchIndependentGraphics(Device d, DeferredSubmit head)
    {
        if (d.Lost || d.DeferredClosing || !head.ReadyGraphics) return;
        // Exactly two native submissions at most, and only a ready,
        // allocation-disjoint graphics pair. No bypass of a queued
        // dependency, no shared/aliased allocation, no timeline or binary
        // projection. All objects remain reserved in the original FIFO.
        var entries = d.DeferredSubmits.GetEnumerator();
        if (!entries.MoveNext() || !entries.MoveNext()) return;
        var next = entries.Current;
        if (next.Submitted || !next.ReadyGraphics) return;
        foreach (ulong allocation in next.AllocationTokens)
            if (Array.IndexOf(head.AllocationTokens, allocation) >= 0) return;
        if (NativeDeferredSubmit(d, next) != Success)
        {
            MarkDeviceLost(d);
            return;
        }

        // Native evidence: query the second fence first, then the first.
        // Neither fence can be reset while pending, so two NOT_READY
        // observations in this order prove simultaneous native flight.
        uint pairBit = 1u << (int)head.GraphicsDomain;
        if ((d.ObservedNativePairs & pairBit) == 0 &&
            ((delegate* unmanaged<nint, ulong, int>)d.GetFenceStatus)(d.Handle, next.NativeFence) == NotReady &&
            ((delegate* unmanaged<nint, ulong, int>)d.GetFenceStatus)(d.Handle, head.NativeFence) == NotReady)
        {
            d.ObservedNativePairs |= pairBit;
            head.ConcurrentObserved = next.ConcurrentObserved = true;
            ObserveGraphicsNotReady(d, next);
            _logger.LogInformation("Direct Vulkan ready graphics two native fences NOT_READY (queue {QueueToken}) submissions={First},{Second} domain={Domain}",
                d.QueueToken, head.Sequence, next.Sequence, head.GraphicsDomain);
        }
    }

    private void PumpDeferred(Device d)
    {
        while (d.DeferredSubmits.TryPeek(out var item))
        {
            if (!item.Submitted)
            {
                if (d.Lost || d.DeferredClosing) { CancelUnsubmitted(d); break; }
                int ready = FutureWait(d, item.WaitTokens, item.WaitValues, out bool future);
                if (ready != Success) { MarkDeviceLost(d); CancelUnsubmitted(d); break; }
                if (future) break;
                int result = NativeDeferredSubmit(d, item);
                if (result != Success) { MarkDeviceLost(d); CancelUnsubmitted(d); break; }
            }
            int status = ((delegate* unmanaged<nint, ulong, int>)d.GetFenceStatus)(d.Handle, item.NativeFence);
            if (status == NotReady)
            {
                ObserveGraphicsNotReady(d, item);
                TryDispatchIndependentGraphics(d, item);
                ScheduleRetirement(d); break;
            }
            if (status != Success)
            {
                // Only a native DEVICE_LOST proves no later GPU accesses.
                if (status != DeviceLost) { d.DeferredUnknown = true; MarkDeviceLost(d); CancelUnsubmitted(d); break; }
                MarkDeviceLost(d);
            }
            if (item.Fence == 0) DestroyNativeSync(d, SyncKind.Fence, item.NativeFence);
            d.DeferredSubmits.Dequeue();
            if (status == Success && item.ConcurrentObserved)
                _logger.LogInformation("Direct Vulkan ready graphics concurrent item retired (queue {QueueToken}) submission={Sequence}", d.QueueToken, item.Sequence);
            if (status == Success && item.ReadyGraphics && item.ObservedNotReady)
            {
                uint domain = item.GraphicsDomain, bit = 1u << (int)domain;
                if ((d.ObservedGraphicsRetirement & bit) == 0)
                {
                    d.ObservedGraphicsRetirement |= bit;
                    _logger.LogInformation("Direct Vulkan ready graphics retired by actual native fence (queue {QueueToken}) domain={Domain}", d.QueueToken, domain);
                }
            }
            if (status == Success)
                foreach (var use in item.Images)
                {
                    use.Image.SetState(use.Subresource, use.Layout, use.Defined);
                }
            if (item.Command != null)
                item.Command.State = item.Command.OneTime || status != Success ? CommandState.Invalid : CommandState.Executable;
            NotifyTimelineWaits(d);
        }
        NotifyDeferredWaits(d);
        if (!d.ExtensionQueueBusy || d.DeferredUnknown) StopRetirementTimer(d);
        if (d.DeferredCloseSession is { } session && (!d.ExtensionQueueBusy || d.DeferredUnknown))
        {
            d.DeferredCloseSession = null;
            FinishDeferredClose(session, d.DeferredCloseToken, d);
        }
    }
}
#endif
