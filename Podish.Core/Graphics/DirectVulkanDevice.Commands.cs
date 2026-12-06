#if PODISH_NATIVE_VULKAN
using System.Runtime.InteropServices;
using System.Buffers;
using Fiberish.Core;
using Fiberish.Native;

namespace Podish.Core.Graphics;

internal sealed unsafe partial class DirectVulkanDevice
{
    private const int DeviceLost = -4;
    private const int MaxPools = 8, MaxCommands = 32;
    private const int MaxCommandOperations = DirectVulkanCommandBudget.OperationCap;
    private const uint TransferSource = 1, TransferDestination = 2;
    private const uint ResetCommandBufferBit = 2, OneTimeSubmitBit = 1;
    private const uint TransferStage = 0x1000, HostStage = 0x4000;
    private const uint TransferReadAccess = 0x800, TransferWriteAccess = 0x1000, HostReadAccess = 0x2000;

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct CommandPoolInfo
    {
        [FieldOffset(0)] public uint SType;
        [FieldOffset(16)] public uint Flags;
        [FieldOffset(20)] public uint Family;
    }

    [StructLayout(LayoutKind.Explicit, Size = 32)]
    private struct CommandAllocateInfo
    {
        [FieldOffset(0)] public uint SType;
        [FieldOffset(16)] public ulong Pool;
        [FieldOffset(24)] public uint Level;
        [FieldOffset(28)] public uint Count;
    }

    [StructLayout(LayoutKind.Explicit, Size = 32)]
    private struct CommandBeginInfo
    {
        [FieldOffset(0)] public uint SType;
        [FieldOffset(8)] public void* Next;
        [FieldOffset(16)] public uint Flags;
        [FieldOffset(24)] public void* Inheritance;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct BufferCopy
    {
        [FieldOffset(0)] public ulong SourceOffset;
        [FieldOffset(8)] public ulong DestinationOffset;
        [FieldOffset(16)] public ulong Size;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct MemoryBarrier
    {
        [FieldOffset(0)] public uint SType;
        [FieldOffset(16)] public uint SourceAccess;
        [FieldOffset(20)] public uint DestinationAccess;
    }

    [StructLayout(LayoutKind.Explicit, Size = 72)]
    private struct SubmitInfo
    {
        [FieldOffset(0)] public uint SType;
        [FieldOffset(8)] public void* Next;
        [FieldOffset(16)] public uint WaitCount;
        [FieldOffset(24)] public ulong* WaitSemaphores;
        [FieldOffset(32)] public uint* WaitStages;
        [FieldOffset(40)] public uint Count;
        [FieldOffset(48)] public nint* Commands;
        [FieldOffset(56)] public uint SignalCount;
        [FieldOffset(64)] public ulong* SignalSemaphores;
    }

    private sealed class CommandPool(ulong handle, uint flags)
    {
        internal readonly ulong Handle = handle;
        internal readonly uint Flags = flags;
    }

    private enum CommandState : byte { Initial, Recording, Executable, Invalid, Pending }

    // The recording captures only validated allocation intervals and opaque
    // tokens, not guest pointers or arbitrary native addresses.
    private readonly record struct ResourceRange(ulong BufferToken, ulong MemoryToken, ulong Offset, ulong Length);
    private readonly record struct Transfer(ResourceRange? Read, ResourceRange? Write, bool IndexedVertex = false);

    private sealed class CommandBuffer(nint handle, ulong poolToken, uint level)
    {
        internal readonly nint Handle = handle;
        internal readonly ulong PoolToken = poolToken;
        internal readonly uint Level = level;
        internal readonly List<QueryAction> QueryActions = new(MaxQueryActions);
        internal ulong ActiveQuery;
        internal uint ActiveQueryIndex;
        internal readonly List<EventAction> EventActions = new(MaxEventActions);
        internal readonly List<Transfer> Transfers = new(DirectVulkanCommandBudget.TransferRowCap);
        internal readonly List<ResourceRange> BarrierRanges = [];
        internal readonly List<ImageUse> UsedImages = new(MaxImages);
        internal int ImageOperations, TransferRows;
        internal readonly List<ulong> UsedGraphics = new(MaxGraphicsObjects);
        internal readonly List<DescriptorSet> UsedDescriptorSets = new(MaxDescriptorSets);
        internal readonly List<ResourceRange> ShaderReads = new(DirectVulkanCommandBudget.TransferRowCap);
        internal readonly ulong[] BoundSets = new ulong[DirectVulkanPhysicalProfile.DescriptorSetsCap],
            BoundComputeSets = new ulong[DirectVulkanPhysicalProfile.DescriptorSetsCap];
        internal readonly uint[]?[] BoundDynamicOffsets = new uint[DirectVulkanPhysicalProfile.DescriptorSetsCap][],
            BoundComputeDynamicOffsets = new uint[DirectVulkanPhysicalProfile.DescriptorSetsCap][];
        internal ulong BoundSetLayout, BoundCompute, BoundComputeLayout;
        internal int ComputeStart, ComputeCount;
        internal bool ComputeRecorded;
        internal DirectVulkanPushState PushState;
        internal readonly BoundVertexBuffer[] BoundVertices = new BoundVertexBuffer[DirectVulkanPhysicalProfile.VertexBindingCap];
        internal ulong BoundIndex, IndexOffset;
        internal uint IndexType;
        internal uint DynamicSet;
        internal uint ViewportRight, ViewportBottom, ScissorRight, ScissorBottom;
        internal readonly List<IndexRead> IndexReads = new(MaxIndexedDraws);
        internal IndirectRead? Indirect;
        internal readonly List<ulong> UsedBoundBuffers = new(MaxBuffers);
        internal ulong ActiveFramebuffer, BoundPipeline;
        internal DynamicScope? Rendering;
        internal bool InRenderScope => ActiveFramebuffer != 0 || Rendering != null;
        internal uint ActiveSubpass, SubpassContents;
        internal ulong ExecutedSecondaryToken;
        internal CommandBuffer? ExecutedSecondary;
        internal readonly ActiveColor[] ActiveColors = new ActiveColor[DirectVulkanPhysicalProfile.ColorAttachmentCap];
        internal int ActiveColorCount;
        internal CommandState State;
        internal uint ReadyGraphicsDomain;
        internal bool NativeRecording, OneTime, DeferredTransferOnly, DeferredGraphicsOnly, ReadyGraphicsScope, ActiveRenderPass2;
    }

    private sealed partial class Device
    {
        internal nint CreatePool, DestroyPool, ResetPool, AllocateCommands, FreeCommands;
        internal nint BeginCommand, EndCommand, ResetCommand, FillBuffer, CopyBuffer, UpdateBuffer, Barrier, QueueSubmit, ExecuteCommands;
        internal readonly Dictionary<ulong, CommandPool> Pools = [];
        internal readonly Dictionary<ulong, CommandBuffer> Commands = [];
    }

    // Keep the Vulkan 1.0 slice to graphics/compute families; transfer-only
    // queue fill support is not assumed (maintenance extensions are disabled).
    private static bool SupportsTransfer(Device d) => (d.QueueFlags & 3) != 0;

    private static bool InitializeCommands(Session s, Device d)
    {
        d.CreatePool = DeviceProc(s, d.Handle, "vkCreateCommandPool\0"u8);
        d.DestroyPool = DeviceProc(s, d.Handle, "vkDestroyCommandPool\0"u8);
        d.ResetPool = DeviceProc(s, d.Handle, "vkResetCommandPool\0"u8);
        d.AllocateCommands = DeviceProc(s, d.Handle, "vkAllocateCommandBuffers\0"u8);
        d.FreeCommands = DeviceProc(s, d.Handle, "vkFreeCommandBuffers\0"u8);
        d.BeginCommand = DeviceProc(s, d.Handle, "vkBeginCommandBuffer\0"u8);
        d.EndCommand = DeviceProc(s, d.Handle, "vkEndCommandBuffer\0"u8);
        d.ResetCommand = DeviceProc(s, d.Handle, "vkResetCommandBuffer\0"u8);
        d.FillBuffer = DeviceProc(s, d.Handle, "vkCmdFillBuffer\0"u8);
        d.CopyBuffer = DeviceProc(s, d.Handle, "vkCmdCopyBuffer\0"u8);
        d.UpdateBuffer = DeviceProc(s, d.Handle, "vkCmdUpdateBuffer\0"u8);
        d.Barrier = DeviceProc(s, d.Handle, "vkCmdPipelineBarrier\0"u8);
        d.QueueSubmit = DeviceProc(s, d.Handle, "vkQueueSubmit\0"u8);
        d.ExecuteCommands = DeviceProc(s, d.Handle, "vkCmdExecuteCommands\0"u8);
        return d.CreatePool != 0 && d.DestroyPool != 0 && d.ResetPool != 0 &&
            d.AllocateCommands != 0 && d.FreeCommands != 0 && d.BeginCommand != 0 &&
            d.EndCommand != 0 && d.ResetCommand != 0 && d.FillBuffer != 0 &&
            d.CopyBuffer != 0 && d.UpdateBuffer != 0 && d.Barrier != 0 && d.QueueSubmit != 0 && d.ExecuteCommands != 0;
    }

    private int DispatchPools(Session s, Device d, FiberTask task, ReadOnlySpan<ulong> f)
    {
        var op = (DirectVulkanOperation)f[0];
        switch (op)
        {
            case DirectVulkanOperation.CreateCommandPool:
                return d.Lost ? DeviceLost : CreatePool(s, d, task, f[2], f[3], f[4]);
            case DirectVulkanOperation.DestroyCommandPool:
                if (f[3] != 0) return InitializationFailed;
                if (f[2] == 0) return Success;
                if (PendingPool(d, f[2]) || !d.Pools.TryGetValue(f[2], out var pool)) return InitializationFailed;
                DestroyPool(d, f[2], pool);
                return Success;
            case DirectVulkanOperation.ResetCommandPool:
                return d.Lost ? DeviceLost : ResetPool(d, f[2], (uint)f[3]);
            case DirectVulkanOperation.AllocateCommandBuffers:
                return d.Lost ? DeviceLost : AllocateCommand(s, d, task, f[2], f[3]);
            case DirectVulkanOperation.FreeCommandBuffers:
                return FreeCommands(s, d, task, f[2], (uint)f[3], f[4]);
            default:
                return op is >= DirectVulkanOperation.CreateFence and <= DirectVulkanOperation.GetQueryPoolResults
                    ? DispatchSync(s, d, task, f) : DispatchImages(s, d, task, f);
        }
    }

    private int CreatePool(Session s, Device d, FiberTask task, ulong info, ulong allocator, ulong output)
    {
        if (allocator != 0 || d.Pools.Count >= MaxPools || !SupportsTransfer(d)) return InitializationFailed;
        Span<byte> bytes = stackalloc byte[24];
        Read(task, info, bytes);
        uint flags = U32(bytes, 16), family = U32(bytes, 20);
        if (U32(bytes, 0) != 39 || U64(bytes, 8) != 0 || (flags & ~3u) != 0 || family != d.QueueFamily)
            return InitializationFailed;
        WriteToken(task, output, 0);
        ulong token = Token((uint)s.Token);
        var ci = new CommandPoolInfo { SType = 39, Flags = flags, Family = family };
        ulong handle = 0;
        int rc = ((delegate* unmanaged<nint, CommandPoolInfo*, void*, ulong*, int>)d.CreatePool)
            (d.Handle, &ci, null, &handle);
        if (rc != Success) return rc;
        if (handle == 0) return InitializationFailed;
        try
        {
            d.Pools.Add(token, new CommandPool(handle, flags));
            WriteToken(task, output, token);
        }
        catch
        {
            d.Pools.Remove(token);
            ((delegate* unmanaged<nint, ulong, void*, void>)d.DestroyPool)(d.Handle, handle, null);
            throw;
        }
        return Success;
    }

    private static void DestroyPool(Device d, ulong token, CommandPool pool)
    {
        if (!d.Pools.Remove(token)) return;
        Span<ulong> removed = stackalloc ulong[MaxCommands];
        int count = 0;
        foreach (var pair in d.Commands)
            if (pair.Value.PoolToken == token) removed[count++] = pair.Key;
        foreach (ulong key in removed[..count])
        {
            InvalidateSecondaryReferences(d, d.Commands[key]);
            d.Commands.Remove(key);
        }
        // Public pool mutation checks pending reservations; close runs after native retirement.
        ((delegate* unmanaged<nint, ulong, void*, void>)d.DestroyPool)(d.Handle, pool.Handle, null);
    }

    private static void CloseCommandPools(Device d)
    {
        while (d.Pools.Count != 0)
        {
            var enumerator = d.Pools.GetEnumerator();
            if (!enumerator.MoveNext()) break;
            var pair = enumerator.Current;
            DestroyPool(d, pair.Key, pair.Value);
        }
    }

    private static void ClearCommand(CommandBuffer command)
    {
        command.Transfers.Clear();
        command.BarrierRanges.Clear();
        command.QueryActions.Clear();
        command.ActiveQuery = 0; command.ActiveQueryIndex = 0;
        command.EventActions.Clear();
        command.UsedImages.Clear();
        command.ImageOperations = command.TransferRows = 0;
        command.UsedGraphics.Clear();
        command.UsedDescriptorSets.Clear(); command.ShaderReads.Clear();
        Array.Clear(command.BoundSets); Array.Clear(command.BoundComputeSets);
        Array.Clear(command.BoundDynamicOffsets); Array.Clear(command.BoundComputeDynamicOffsets);
        command.BoundSetLayout = command.BoundCompute = command.BoundComputeLayout = 0;
        command.ComputeStart = command.ComputeCount = 0; command.ComputeRecorded = false;
        command.PushState = default;
        Array.Clear(command.BoundVertices);
        command.BoundIndex = command.IndexOffset = 0;
        command.IndexType = 0; command.IndexReads.Clear(); command.Indirect = null; command.UsedBoundBuffers.Clear();
        command.DynamicSet = command.ViewportRight = command.ViewportBottom = command.ScissorRight = command.ScissorBottom = 0;
        command.ActiveFramebuffer = command.BoundPipeline = 0;
        command.ActiveRenderPass2 = false; command.Rendering = null;
        command.ReadyGraphicsScope = command.DeferredGraphicsOnly = command.DeferredTransferOnly = false;
        command.ReadyGraphicsDomain = 0;
        command.ActiveSubpass = command.SubpassContents = 0;
        command.ExecutedSecondaryToken = 0; command.ExecutedSecondary = null;
        Array.Clear(command.ActiveColors); command.ActiveColorCount = 0;
        command.State = CommandState.Initial;
        command.NativeRecording = false;
        command.OneTime = false;
    }

    private static int ResetPool(Device d, ulong token, uint flags)
    {
        if ((flags & ~1u) != 0 || PendingPool(d, token) || !d.Pools.TryGetValue(token, out var pool)) return InitializationFailed;
        int rc = ((delegate* unmanaged<nint, ulong, uint, int>)d.ResetPool)(d.Handle, pool.Handle, flags);
        if (rc == Success)
            foreach (var command in d.Commands.Values)
                if (command.PoolToken == token)
                { InvalidateSecondaryReferences(d, command); ClearCommand(command); }
        return rc;
    }

    private int AllocateCommand(Session s, Device d, FiberTask task, ulong info, ulong output)
    {
        if (d.Commands.Count >= MaxCommands) return InitializationFailed;
        Span<byte> bytes = stackalloc byte[32];
        Read(task, info, bytes);
        ulong poolToken = U64(bytes, 16); uint level = U32(bytes, 24);
        if (U32(bytes, 0) != 40 || U64(bytes, 8) != 0 || level > 1 ||
            level == 1 && (d.QueueFlags & 1) == 0 ||
            U32(bytes, 28) != 1 || !d.Pools.TryGetValue(poolToken, out var pool))
            return InitializationFailed;
        WriteToken(task, output, 0);
        ulong token = Token((uint)s.Token);
        var ci = new CommandAllocateInfo { SType = 40, Pool = pool.Handle, Level = level, Count = 1 };
        nint handle = 0;
        int rc = ((delegate* unmanaged<nint, CommandAllocateInfo*, nint*, int>)d.AllocateCommands)
            (d.Handle, &ci, &handle);
        if (rc != Success) return rc;
        if (handle == 0) return InitializationFailed;
        try
        {
            d.Commands.Add(token, new CommandBuffer(handle, poolToken, level));
            WriteDispatchable(s, task, output, DirectVulkanDispatchKind.CommandBuffer, token);
        }
        catch
        {
            d.Commands.Remove(token);
            ((delegate* unmanaged<nint, ulong, uint, nint*, void>)d.FreeCommands)(d.Handle, pool.Handle, 1, &handle);
            throw;
        }
        return Success;
    }

    private static int FreeCommands(Session s, Device d, FiberTask task, ulong poolToken, uint count, ulong address)
    {
        if (count is 0 or > MaxCommands || !d.Pools.TryGetValue(poolToken, out var pool))
            return InitializationFailed;
        Span<ulong> tokens = stackalloc ulong[(int)count];
        Read(task, address, MemoryMarshal.AsBytes(tokens));
        Span<nint> handles = stackalloc nint[(int)count];
        for (int i = 0; i < tokens.Length; i++)
        {
            if (!ResolveDispatchable(s, task, DirectVulkanDispatchKind.CommandBuffer, tokens[i], out ulong token))
                return InitializationFailed;
            tokens[i] = token;
            if (tokens[..i].Contains(tokens[i]) ||
                !d.Commands.TryGetValue(tokens[i], out var command) || command.PoolToken != poolToken || command.State == CommandState.Pending)
                return InitializationFailed;
            handles[i] = command.Handle;
        }
        fixed (nint* pointer = handles)
            ((delegate* unmanaged<nint, ulong, uint, nint*, void>)d.FreeCommands)
                (d.Handle, pool.Handle, count, pointer);
        foreach (ulong token in tokens)
        {
            InvalidateSecondaryReferences(d, d.Commands[token]);
            d.Commands.Remove(token);
        }
        return Success;
    }

    private static int DispatchCommand(Session s, Device d, CommandBuffer command, FiberTask task, ReadOnlySpan<ulong> f)
    {
        if (d.Lost || d.Pending) return DeviceLost;
        if (command.State == CommandState.Pending) return InitializationFailed;
        var op = (DirectVulkanOperation)f[0];
        if (!DeferredTransferOperation(f[0])) command.DeferredTransferOnly = false;
        if (!AsyncCommandOperationAllowed(f[0]) ||
            (op is DirectVulkanOperation.CmdBindPipeline or DirectVulkanOperation.CmdBindDescriptorSets) && f[2] != 0)
            command.DeferredGraphicsOnly = false;
        // Secondary profile is a genuine inherited render pass draw,
        // intentionally excluding resource/descriptor/compute/event/query
        // or state commands. No nested secondary or implicit inheritance.
        if (command.Level == 1 && op is not (DirectVulkanOperation.BeginCommandBuffer or
            DirectVulkanOperation.EndCommandBuffer or DirectVulkanOperation.ResetCommandBuffer or
            DirectVulkanOperation.CmdBindPipeline or DirectVulkanOperation.CmdDraw or DirectVulkanOperation.CmdSetDeviceMask)) return Poison(command);
        if (command.Level == 0 && command.ActiveFramebuffer != 0 && command.SubpassContents == 1 &&
            op is not (DirectVulkanOperation.CmdExecuteCommands or DirectVulkanOperation.CmdNextSubpass or DirectVulkanOperation.CmdNextSubpass2 or
            DirectVulkanOperation.CmdEndRenderPass or DirectVulkanOperation.CmdEndRenderPass2 or DirectVulkanOperation.EndCommandBuffer or DirectVulkanOperation.ResetCommandBuffer))
            return Poison(command);
        switch (op)
        {
            case DirectVulkanOperation.CmdSetDeviceMask:
                return RecordDeviceMask(d, command, (uint)f[2]);
            case DirectVulkanOperation.CmdDispatchBase:
                return RecordDispatchBase(d, command, (uint)f[2], (uint)f[3], (uint)f[4],
                    (uint)f[5], (uint)f[6], (uint)f[8]);
            case DirectVulkanOperation.BeginCommandBuffer:
                int beginResult = Begin(d, command, task, f[2]);
                if (beginResult == Success) command.DeferredTransferOnly = command.DeferredGraphicsOnly = true;
                return beginResult;
            case DirectVulkanOperation.EndCommandBuffer:
                return End(d, command);
            case DirectVulkanOperation.ResetCommandBuffer:
                return ResetCommand(d, command, (uint)f[2]);
            case DirectVulkanOperation.CmdExecuteCommands:
                try { return ExecuteSecondary(s, d, command, task, f); }
                catch (GuestTransferException) { command.State = CommandState.Invalid; throw; }
            case DirectVulkanOperation.CmdSetEvent:
            case DirectVulkanOperation.CmdResetEvent:
                return RecordSetResetEvent(d, command, f);
            case DirectVulkanOperation.CmdWaitEvents:
                try { return RecordWaitEvents(d, command, task, f); }
                catch (GuestTransferException) { command.State = CommandState.Invalid; throw; }
            case DirectVulkanOperation.CmdBeginQuery:
            case DirectVulkanOperation.CmdEndQuery:
                return RecordOcclusion(d, command, f);
            case DirectVulkanOperation.CmdCopyQueryPoolResults:
                return RecordQueryCopy(d, command, f);
            case DirectVulkanOperation.CmdResetQueryPool:
            case DirectVulkanOperation.CmdWriteTimestamp:
                return RecordQuery(d, command, f);
            case DirectVulkanOperation.CmdFillBuffer:
                return RecordFill(d, command, f[2], f[3], f[4], (uint)f[5]);
            case DirectVulkanOperation.CmdUpdateBuffer:
                try { return RecordUpdate(d, command, task, f[2], f[3], f[4], f[5]); }
                catch (GuestTransferException) { command.State = CommandState.Invalid; throw; }
            case DirectVulkanOperation.CmdPipelineBarrier2:
            case DirectVulkanOperation.CmdSetEvent2:
            case DirectVulkanOperation.CmdResetEvent2:
            case DirectVulkanOperation.CmdWaitEvents2:
            case DirectVulkanOperation.CmdWriteTimestamp2:
                try { return RecordSync2(d, command, task, f); }
                catch (GuestTransferException) { command.State = CommandState.Invalid; throw; }
            case DirectVulkanOperation.CmdCopyBuffer2:
            case DirectVulkanOperation.CmdCopyImage2:
            case DirectVulkanOperation.CmdCopyBufferToImage2:
            case DirectVulkanOperation.CmdCopyImageToBuffer2:
            case DirectVulkanOperation.CmdBlitImage2:
            case DirectVulkanOperation.CmdResolveImage2:
                try { return RecordCopy2(d, command, task, f); }
                catch (GuestTransferException) { command.State = CommandState.Invalid; throw; }
            case DirectVulkanOperation.CmdCopyBuffer:
                try { return RecordCopy(d, command, task, f[2], f[3], (uint)f[4], f[5]); }
                catch (GuestTransferException)
                {
                    command.State = CommandState.Invalid;
                    throw;
                }
            default:
                try { return DispatchImageCommand(d, command, task, f); }
                catch (GuestTransferException) { command.State = CommandState.Invalid; throw; }
        }
    }

    private static int Begin(Device d, CommandBuffer command, FiberTask task, ulong address)
    {
        if (command.NativeRecording || !d.Pools.TryGetValue(command.PoolToken, out var pool) ||
            (command.State != CommandState.Initial && (pool.Flags & ResetCommandBufferBit) == 0))
            return InitializationFailed;
        Span<byte> bytes = stackalloc byte[32], inheritance = stackalloc byte[56];
        Read(task, address, bytes);
        uint flags = U32(bytes, 16);
        if (U32(bytes, 0) != 42) return InitializationFailed;
        Span<byte> group = stackalloc byte[24];
        bool explicitGroup = U64(bytes, 8) != 0;
        if (explicitGroup && (!d.DeviceGroupEnabled ||
            !ReadPromotedInput(task, U64(bytes, 8), DirectVulkanStruct.DeviceGroupCommandBufferBeginInfo, group) ||
            U32(group, 16) != 1)) return InitializationFailed;
        ulong frameToken = 0, passToken = 0, viewToken = 0; uint subpass = 0;
        if (command.Level == 0)
        {
            if ((flags & ~OneTimeSubmitBit) != 0 || U64(bytes, 24) != 0) return InitializationFailed;
        }
        else
        {
            // One native inherited framebuffer/subpass, no simultaneous
            // use, queries, extensions, or secondary transfer/compute.
            if (flags != 2) return InitializationFailed; // RENDER_PASS_CONTINUE
            Read(task, U64(bytes, 24), inheritance);
            passToken = U64(inheritance, 16); frameToken = U64(inheritance, 32); subpass = U32(inheritance, 24);
            if (!Header(inheritance, 41) || U32(inheritance, 40) != 0 || U32(inheritance, 44) != 0 ||
                U32(inheritance, 48) != 0 ||
                !GetGraphics(d, passToken, GraphicsKind.RenderPass, out var pass) || pass.ColorCount != 1 || pass.HasDepth || pass.ViewMask != 0 || subpass >= pass.SubpassCount ||
                !GetGraphics(d, frameToken, GraphicsKind.Framebuffer, out var frame) || frame.ParentA != passToken || frame.FrameLayers != 1 ||
                !GetGraphics(d, frame.ParentB, GraphicsKind.View, out _)) return InitializationFailed;
            viewToken = frame.ParentB;
            inheritance.Clear(); Put32(inheritance, 0, 41); Put64(inheritance, 16, pass.Handle);
            Put32(inheritance, 24, subpass); Put64(inheritance, 32, frame.Handle);
        }
        int rc;
        fixed (byte* ptr = inheritance, g = group)
        {
            var ci = new CommandBeginInfo { SType = 42, Next = explicitGroup ? g : null, Flags = flags, Inheritance = command.Level == 1 ? ptr : null };
            rc = ((delegate* unmanaged<nint, CommandBeginInfo*, int>)d.BeginCommand)(command.Handle, &ci);
        }
        // Native begin can implicitly reset the old executable secondary.
        InvalidateSecondaryReferences(d, command);
        ClearCommand(command);
        command.State = rc == Success ? CommandState.Recording : CommandState.Invalid;
        command.NativeRecording = rc == Success;
        command.OneTime = (flags & OneTimeSubmitBit) != 0;
        if (rc == Success && command.Level == 1)
        {
            command.ActiveFramebuffer = frameToken; command.ActiveSubpass = subpass;
            UseGraphics(command, passToken); UseGraphics(command, frameToken); UseGraphics(command, viewToken);
        }
        return rc;
    }

    private static int End(Device d, CommandBuffer command)
    {
        // A rejected void vkCmd* operation poisons recording. Do not end or
        // submit a native command stream that no longer matches the guest.
        if (command.State != CommandState.Recording || !command.NativeRecording || command.ActiveQuery != 0 ||
            (command.Level == 0 ? command.InRenderScope : command.ActiveFramebuffer == 0)) return InitializationFailed;
        int rc = ((delegate* unmanaged<nint, int>)d.EndCommand)(command.Handle);
        command.NativeRecording = false;
        command.State = rc == Success ? CommandState.Executable : CommandState.Invalid;
        return rc;
    }

    private static int ResetCommand(Device d, CommandBuffer command, uint flags)
    {
        if ((flags & ~1u) != 0 || !d.Pools.TryGetValue(command.PoolToken, out var pool) ||
            (pool.Flags & ResetCommandBufferBit) == 0) return InitializationFailed;
        int rc = ((delegate* unmanaged<nint, uint, int>)d.ResetCommand)(command.Handle, flags);
        if (rc == Success) { InvalidateSecondaryReferences(d, command); ClearCommand(command); }
        return rc;
    }

    private static void InvalidateBufferCommands(Device d, ulong token)
    {
        foreach (var command in d.Commands.Values)
        {
            if (command.UsedBoundBuffers.Contains(token)) command.State = CommandState.Invalid;
            foreach (var transfer in command.Transfers)
                if (transfer.Write?.BufferToken == token || transfer.Read?.BufferToken == token)
                {
                    command.State = CommandState.Invalid;
                    // Vulkan may itself invalidate a command buffer when a
                    // recorded resource is destroyed. Do not use it again.
                    break;
                }
        }
    }

    private static bool TryResourceRange(Device d, ulong token, ulong offset, ulong length,
        uint usage, out Buffer buffer, out ResourceRange range)
    {
        range = default;
        buffer = null!;
        if (!d.Buffers.TryGetValue(token, out var found) || (found.Usage & usage) == 0 ||
            !d.Allocations.TryGetValue(found.MemoryToken, out var memory) ||
            length == 0 || !Contains(found.Size, offset, length) ||
            found.MemoryOffset > memory.Size || !Contains(memory.Size - found.MemoryOffset, offset, length))
            return false;
        buffer = found;
        range = new ResourceRange(token, found.MemoryToken, found.MemoryOffset + offset, length);
        return true;
    }

    private static bool CanRecord(Device d, CommandBuffer command) =>
        SupportsTransfer(d) && command.State == CommandState.Recording && command.NativeRecording &&
        DirectVulkanCommandBudget.CanAddTransfers(command.TransferRows, command.Transfers.Count, 1) && !command.InRenderScope;

    private static int Poison(CommandBuffer command)
    {
        command.State = CommandState.Invalid;
        return InitializationFailed;
    }

    // Internal transfer/host dependency. Extra ordering is legal; it avoids
    // requiring arbitrary guest barrier masks/structures in this narrow API.
    private static void TransferBarrier(Device d, CommandBuffer command)
    {
        var barrier = new MemoryBarrier
        {
            SType = 46,
            SourceAccess = TransferReadAccess | TransferWriteAccess,
            DestinationAccess = TransferReadAccess | TransferWriteAccess | HostReadAccess | IndirectReadAccess |
                ((d.QueueFlags & 1) != 0 ? 0xEu : 0u) | // index, vertex attribute, uniform read
                ((d.QueueFlags & 2) != 0 ? 0x60u : 0u)
        };
        ((delegate* unmanaged<nint, uint, uint, uint, uint, MemoryBarrier*, uint, void*, uint, void*, void>)d.Barrier)
            (command.Handle, TransferStage, TransferStage | HostStage | IndirectStage |
                ((d.QueueFlags & 1) != 0 ? 0x8Cu : 0u) | ((d.QueueFlags & 2) != 0 ? ComputeStage : 0u), 0, 1, &barrier, 0, null, 0, null);
    }

    private static int RecordFill(Device d, CommandBuffer command, ulong token, ulong offset, ulong requested, uint data)
    {
        if (!CanRecord(d, command) || !d.Buffers.TryGetValue(token, out var buffer) || offset >= buffer.Size)
            return Poison(command);
        ulong length = requested == ulong.MaxValue ? (buffer.Size - offset) & ~3UL : requested;
        if (((offset | length) & 3UL) != 0 ||
            !TryResourceRange(d, token, offset, length, TransferDestination, out buffer, out var write))
            return Poison(command);
        ((delegate* unmanaged<nint, ulong, ulong, ulong, uint, void>)d.FillBuffer)
            (command.Handle, buffer.Handle, offset, length, data);
        TransferBarrier(d, command);
        command.Transfers.Add(new Transfer(null, write)); command.TransferRows++;
        return Success;
    }

    private static int RecordUpdate(Device d, CommandBuffer command, FiberTask task,
        ulong token, ulong offset, ulong length, ulong address)
    {
        if (!CanRecord(d, command) || length > 65536 || ((offset | length | address) & 3) != 0 ||
            !TryResourceRange(d, token, offset, length, TransferDestination, out var buffer, out var write))
            return Poison(command);
        byte[] storage = ArrayPool<byte>.Shared.Rent((int)length);
        try
        {
            var data = storage.AsSpan(0, (int)length);
            Read(task, address, data);
            // vkCmdUpdateBuffer copies the payload into the native command
            // recording, not a guest pointer retained until submission.
            fixed (byte* pointer = data)
                ((delegate* unmanaged<nint, ulong, ulong, ulong, void*, void>)d.UpdateBuffer)
                    (command.Handle, buffer.Handle, offset, length, pointer);
        }
        finally { ArrayPool<byte>.Shared.Return(storage, clearArray: true); }
        TransferBarrier(d, command);
        command.Transfers.Add(new Transfer(null, write)); command.TransferRows++;
        return Success;
    }

    private static int RecordCopy(Device d, CommandBuffer command, FiberTask task,
        ulong source, ulong destination, uint count, ulong regions)
    {
        if (!CanRecord(d, command) || count != 1) return Poison(command);
        Span<byte> bytes = stackalloc byte[24];
        Read(task, regions, bytes);
        return RecordCopyRegion(d, command, source, destination, bytes);
    }

    private static int RecordCopyRegion(Device d, CommandBuffer command, ulong source, ulong destination, ReadOnlySpan<byte> bytes)
    {
        if (!CanRecord(d, command)) return Poison(command);
        ulong sourceOffset = U64(bytes, 0), destinationOffset = U64(bytes, 8), length = U64(bytes, 16);
        if (((sourceOffset | destinationOffset | length) & 3UL) != 0 ||
            !TryResourceRange(d, source, sourceOffset, length, TransferSource, out var src, out var read) ||
            !TryResourceRange(d, destination, destinationOffset, length, TransferDestination, out var dst, out var write) ||
            (read.MemoryToken == write.MemoryToken && Overlap(read.Offset, read.Length, write.Offset, write.Length)))
            return Poison(command);
        var copy = new BufferCopy { SourceOffset = sourceOffset, DestinationOffset = destinationOffset, Size = length };
        ((delegate* unmanaged<nint, ulong, ulong, uint, BufferCopy*, void>)d.CopyBuffer)
            (command.Handle, src.Handle, dst.Handle, 1, &copy);
        TransferBarrier(d, command);
        command.Transfers.Add(new Transfer(read, write)); command.TransferRows++;
        return Success;
    }

    private int DispatchQueue(Session s, Device d, FiberTask task, ReadOnlySpan<ulong> f)
    {
        return (DirectVulkanOperation)f[0] switch
        {
            DirectVulkanOperation.QueueWaitIdle => WaitQueue(d),
            // No sparseBinding feature, no queue advertising SPARSE_BINDING,
            // no sparse-created resources. There is no valid call domain.
            // Reject before reading any nested bind arrays or passing handles.
            DirectVulkanOperation.QueueBindSparse => FeatureNotPresent,
            DirectVulkanOperation.QueueSignalReleaseImageANDROID => ReleaseNativeBuffer(d, task, f),
            DirectVulkanOperation.QueueSubmit2 => d.Lost || d.Pending ? DeviceLost : Submit2(s, d, task, f),
            DirectVulkanOperation.QueueSubmit => d.Lost || d.Pending ? DeviceLost : Submit(s, d, task, (uint)f[2], f[3], f[4]),
            _ => InitializationFailed
        };
    }

    private static bool ValidResource(Device d, ResourceRange range)
    {
        if (!d.Buffers.TryGetValue(range.BufferToken, out var buffer) ||
            buffer.MemoryToken != range.MemoryToken ||
            !d.Allocations.TryGetValue(range.MemoryToken, out var memory) ||
            range.Offset < buffer.MemoryOffset ||
            !Contains(buffer.Size, range.Offset - buffer.MemoryOffset, range.Length) ||
            !Contains(memory.Size, range.Offset, range.Length))
            return false;
        return true;
    }

    private static bool TryMappedIntersection(Device d, ResourceRange range, out Mapping mapping,
        out ulong offset, out ulong length)
    {
        mapping = null!;
        offset = length = 0;
        var memory = d.Allocations[range.MemoryToken];
        if (!memory.Coherent || memory.Map is not { } map) return false;
        if (!Contains(memory.Size, range.Offset, range.Length) || !Contains(memory.Size, map.Offset, map.Length))
            throw new GuestTransferException(Errno.EFAULT);
        ulong start = Math.Max(range.Offset, map.Offset);
        ulong end = Math.Min(range.Offset + range.Length, map.Offset + map.Length);
        if (start >= end) return false;
        mapping = map;
        offset = start;
        length = end - start;
        return true;
    }

    private int Submit(Session s, Device d, FiberTask task, uint count, ulong address, ulong fence)
    {
        if (count != 1 || !SupportsTransfer(d)) return InitializationFailed;
        int fenceResult = SubmitFence(d, fence, out ulong nativeFence);
        if (fenceResult != Success) return fenceResult;
        Span<byte> bytes = stackalloc byte[72];
        Read(task, address, bytes);
        if (U32(bytes, 0) != 4 || U32(bytes, 40) > 1) return InitializationFailed;
        uint waitCount = U32(bytes, 16), signalCount = U32(bytes, 56);
        if (waitCount > MaxSyncBatch || signalCount > MaxSyncBatch) return InitializationFailed;
        ulong* waitHandles = stackalloc ulong[MaxSyncBatch], signalHandles = stackalloc ulong[MaxSyncBatch];
        uint* waitStages = stackalloc uint[MaxSyncBatch];
        Span<ulong> waitTokens = stackalloc ulong[(int)waitCount], signalTokens = stackalloc ulong[(int)signalCount];
        Span<ulong> waitValues = stackalloc ulong[(int)waitCount], signalValues = stackalloc ulong[(int)signalCount];
        waitValues.Clear(); signalValues.Clear();
        Span<byte> timeline = stackalloc byte[48], group = stackalloc byte[64];
        if (!ReadSubmitChain(d, task, U64(bytes, 8), waitCount, U32(bytes, 40), signalCount,
            timeline, group, out bool hasTimeline, out bool hasGroup)) return InitializationFailed;
        int validation = ReadSubmitSemaphores(d, task, U64(bytes, 24), waitTokens,
            new Span<ulong>(waitHandles, (int)waitCount), waitValues, hasTimeline, U32(timeline, 16), U64(timeline, 24), true);
        if (validation != Success) return validation;
        validation = ReadSubmitSemaphores(d, task, U64(bytes, 64), signalTokens,
            new Span<ulong>(signalHandles, (int)signalCount), signalValues, hasTimeline, U32(timeline, 32), U64(timeline, 40), false);
        if (validation != Success) return validation;
        if (waitCount != 0)
            Read(task, U64(bytes, 32), MemoryMarshal.AsBytes(new Span<uint>(waitStages, (int)waitCount)));
        for (int i = 0; i < waitCount; i++)
            if (waitStages[i] == 0 || (waitStages[i] & ~(1u | TransferStage | 0x10000u)) != 0)
                return InitializationFailed;
        if (!ValidateSubmitOverlap(d, waitTokens, signalTokens, waitValues, signalValues)) return InitializationFailed;
        CommandBuffer? command = null;
        nint native = 0;
        if (U32(bytes, 40) != 0)
        {
            ulong commands = U64(bytes, 48);
            Read(task, commands, bytes[..8]);
            if (!ResolveDispatchable(s, task, DirectVulkanDispatchKind.CommandBuffer, U64(bytes, 0), out ulong token) ||
                !d.Commands.TryGetValue(token, out command)) return InitializationFailed;
            native = command.Handle;
        }
        int futureResult = FutureWait(d, waitTokens, waitValues, out bool future);
        if (futureResult != Success) return futureResult;
        bool readyGraphics = !future && CanDeferReadyGraphics(d, command, fence, (int)waitCount, (int)signalCount, hasGroup);
        if (future || d.ExtensionQueueBusy || readyGraphics)
        {
            Span<ulong> stages = stackalloc ulong[(int)waitCount];
            for (int i = 0; i < waitCount; i++) stages[i] = waitStages[i];
            return AdmitDeferred(d, command, fence, waitTokens, waitValues, stages, signalTokens, signalValues, [], false, hasGroup, readyGraphics);
        }
        var submit = new SubmitInfo
        {
            SType = 4, Count = command == null ? 0u : 1u, Commands = command == null ? null : &native,
            WaitCount = waitCount, WaitSemaphores = waitHandles, WaitStages = waitStages,
            SignalCount = signalCount, SignalSemaphores = signalHandles
        };
        uint* waitIndices = stackalloc uint[(int)waitCount], signalIndices = stackalloc uint[(int)signalCount];
        new Span<uint>(waitIndices, (int)waitCount).Clear(); new Span<uint>(signalIndices, (int)signalCount).Clear();
        uint commandMask = 1;
        fixed (byte* extension = timeline, g = group)
        fixed (ulong* w = waitValues, sig = signalValues)
        {
            if (hasTimeline)
            {
                Put32(timeline, 16, waitCount); Put32(timeline, 32, signalCount);
                PutPointer(timeline, 24, waitCount == 0 ? null : w);
                PutPointer(timeline, 40, signalCount == 0 ? null : sig);
                submit.Next = extension;
            }
            if (hasGroup)
            {
                NativeGroupSubmit(group, waitCount, submit.Count, signalCount, waitIndices, &commandMask, signalIndices, submit.Next);
                submit.Next = g;
            }
            return SubmitCommand(d, task, command, nativeFence, waitTokens, signalTokens, &submit, false);
        }
    }

    private static int SubmitFence(Device d, ulong fence, out ulong nativeFence)
    {
        nativeFence = 0;
        if (fence == 0) return Success;
        if (!TrySync(d, fence, SyncKind.Fence, out var obj)) return InitializationFailed;
        int status = ((delegate* unmanaged<nint, ulong, int>)d.GetFenceStatus)(d.Handle, obj.Handle);
        if (status != NotReady) return status == Success ? InitializationFailed : status;
        nativeFence = obj.Handle;
        return Success;
    }

    private static bool ValidateShaderReadRanges(CommandBuffer command)
    {
        foreach (var read in command.ShaderReads)
            foreach (var transfer in command.Transfers)
                if (transfer.Write is { } write && read.MemoryToken == write.MemoryToken &&
                    Overlap(read.Offset, read.Length, write.Offset, write.Length)) return false;
        return true;
    }

    private static int SubmitCommand(Device d, FiberTask task, CommandBuffer? command, ulong nativeFence,
        ReadOnlySpan<ulong> waitTokens, ReadOnlySpan<ulong> signalTokens, void* submit, bool sync2)
    {
        if (command != null)
        {
            if (command.Level != 0 || command.State != CommandState.Executable ||
                command.NativeRecording || !ValidateSecondary(d, command)) return InitializationFailed;

            if (!ValidateQueryActions(d, command)) return Poison(command);
            int eventResult = ValidateEventActions(d, command);
            if (eventResult != Success) { command.State = CommandState.Invalid; return eventResult; }
            foreach (ulong graphicsToken in command.UsedGraphics)
                if (!d.Graphics.ContainsKey(graphicsToken)) return Poison(command);
            foreach (var use in command.UsedImages)
                if (!d.Images.TryGetValue(use.Token, out var image) || !image.Bound ||
                    image.Imported is { } imported && (!imported.Acquired || imported.Epoch != use.Epoch) ||
                    (use.InitialLayout != Undefined && (image.State(use.Subresource) != new ImageState(use.InitialLayout, use.InitialDefined))))
                    return Poison(command);

            if (!ValidateShaderReadRanges(command) || !ValidateComputeRanges(command)) return Poison(command);

            // Validate all recorded resources and guest mapping identities before
            // entering the ordinary synchronous native submission path.
            foreach (var range in command.BarrierRanges)
                if (!ValidResource(d, range)) return Poison(command);
            foreach (var transfer in command.Transfers)
            {
                if ((transfer.Write is { } write && !ValidResource(d, write)) ||
                    (transfer.Read is { } read && !ValidResource(d, read)))
                    return Poison(command);
                if (transfer.Write is { } destination &&
                    TryMappedIntersection(d, destination, out var mapping, out ulong offset, out ulong length))
                    PrepareMapping(task, mapping, offset, length, true);
                if (transfer.Read is { } source &&
                    TryMappedIntersection(d, source, out mapping, out offset, out length))
                    PrepareMapping(task, mapping, offset, length, false);
            }

            // Coherent CPU writes required by GPU reads become available before
            // submit. Noncoherent allocations require explicit guest flush.
            foreach (var transfer in command.Transfers)
                if (!transfer.IndexedVertex && transfer.Read is { } read && !command.IndexReads.Any(index => index.Range == read) && command.Indirect?.Range != read &&
                    TryMappedIntersection(d, read, out var mapping, out ulong offset, out ulong length))
                    Upload(task, mapping, offset, length);

            if (command.Indirect is { } indirect && command.IndexReads.Any(index => RangesOverlap(index.Range, indirect.Range)) ||
                !ValidateIndexSnapshots(d, command, task) || !ValidateIndirectSnapshot(d, command, task)) return Poison(command);
        }
        int rc = ((delegate* unmanaged<nint, uint, void*, ulong, int>)(sync2 ? d.QueueSubmit2 : d.QueueSubmit))
            (d.Queue, 1, submit, nativeFence);
        if (rc != Success) return rc;
        // Synchronous subset: immediately wait on the real GPU queue.
        d.Pending = true;
        rc = WaitQueue(d);
        if (d.Pending) rc = WaitDevice(d);
        if (command != null && (command.OneTime || rc != Success)) command.State = CommandState.Invalid;
        if (rc != Success)
        {
            MarkDeviceLost(d);
            return rc;
        }

        foreach (ulong semaphore in waitTokens)
            if (d.SyncObjects[semaphore].Kind == SyncKind.Semaphore) d.SyncObjects[semaphore].Signaled = false;
        foreach (ulong semaphore in signalTokens)
            if (d.SyncObjects[semaphore].Kind == SyncKind.Semaphore) d.SyncObjects[semaphore].Signaled = true;
        if (command != null)
        {
            CommitQueryActions(d, command);
            CommitEventActions(d, command);
            foreach (var use in command.UsedImages)
            {
                var image = d.Images[use.Token];
                image.SetState(use.Subresource, use.Layout, use.Defined);
            }
        }
        // Latch actual completed timeline signals before staging readback.
        // Woken guest callers must reacquire the owner gate before replying.
        NotifyTimelineWaits(d);
        if (d.Lost) return DeviceLost;
        // Only transfer destinations are refreshed, never unrelated bytes.
        // This preserves newer CPU writes in disjoint coherent intervals.
        // Noncoherent memory remains unchanged until explicit invalidate.
        if (command != null)
            foreach (var transfer in command.Transfers)
                if (transfer.Write is { } write &&
                    TryMappedIntersection(d, write, out var mapping, out ulong offset, out ulong length))
                    Download(task, mapping, offset, length);
        return Success;
    }
}
#endif
