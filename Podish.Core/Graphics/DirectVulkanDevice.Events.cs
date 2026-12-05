#if PODISH_NATIVE_VULKAN
using Fiberish.Core;

namespace Podish.Core.Graphics;

internal sealed unsafe partial class DirectVulkanDevice
{
    private const int EventSet = 3, EventReset = 4, MaxEventActions = 32;
    private const uint EventGpuStages = TopStage | TransferStage | 0x2000u;
    private const uint EventHostAccess = 0x6000u; // HOST_READ | HOST_WRITE
    private enum EventActionKind : byte { Set, Reset, Wait }
    private readonly record struct EventDependency2(ulong SrcStage, ulong SrcAccess, ulong DstStage, ulong DstAccess);
    private readonly record struct EventAction(EventActionKind Kind, ulong Token, ulong Stage,
        ulong[]? WaitTokens = null, EventDependency2? Dependency2 = null);

    private sealed partial class Device
    {
        internal nint CmdSetEvent, CmdResetEvent, CmdWaitEvents;
    }

    private static bool InitializeEvents(Session s, Device d)
    {
        d.CmdSetEvent = DeviceProc(s, d.Handle, "vkCmdSetEvent\0"u8);
        d.CmdResetEvent = DeviceProc(s, d.Handle, "vkCmdResetEvent\0"u8);
        d.CmdWaitEvents = DeviceProc(s, d.Handle, "vkCmdWaitEvents\0"u8);
        return d.CmdSetEvent != 0 && d.CmdResetEvent != 0 && d.CmdWaitEvents != 0;
    }

    private static int HostEvent(Device d, SyncObject ev, DirectVulkanOperation operation)
    {
        var status = (delegate* unmanaged<nint, ulong, int>)d.GetEventStatus;
        if (operation == DirectVulkanOperation.GetEventStatus) return status(d.Handle, ev.Handle);
        if (operation == DirectVulkanOperation.ResetEvent)
        {
            int rc = ((delegate* unmanaged<nint, ulong, int>)d.ResetEvent)(d.Handle, ev.Handle);
            if (rc == Success) { ev.EventStage = 0; ev.EventDependency = null; }
            return rc;
        }
        // A host set on a previously GPU-signaled event may have ambiguous
        // source-stage provenance. Preserve the real host call, but require
        // a reset and fresh signal before accepting a GPU wait on it.
        int before = status(d.Handle, ev.Handle);
        if (before is not (EventSet or EventReset)) return before;
        int result = ((delegate* unmanaged<nint, ulong, int>)d.SetEvent)(d.Handle, ev.Handle);
        if (result == Success)
        {
            ev.EventStage = before == EventReset || ev.EventStage == HostStage ? HostStage : 0;
            ev.EventDependency = null;
        }
        return result;
    }

    private static int RecordSetResetEvent(Device d, CommandBuffer c, ReadOnlySpan<ulong> f)
    {
        bool set = f[0] == (ulong)DirectVulkanOperation.CmdSetEvent;
        ulong token = f[2]; uint stage = (uint)f[3];
        if (!CanRecord(d, c) || c.EventActions.Count >= MaxEventActions || stage == 0 ||
            (stage & ~EventGpuStages) != 0 || !TrySync(d, token, SyncKind.Event, out var ev)) return Poison(c);
        // Bound the supported event state machine to one transition
        // per event per command; waits may follow a set.
        foreach (var action in c.EventActions)
            if (action.Token == token && action.Kind != EventActionKind.Wait ||
                !set && action.Dependency2 != null && action.WaitTokens?.Contains(token) == true)
                return Poison(c);
        ((delegate* unmanaged<nint, ulong, uint, void>)(set ? d.CmdSetEvent : d.CmdResetEvent))
            (c.Handle, ev.Handle, stage);
        c.EventActions.Add(new(set ? EventActionKind.Set : EventActionKind.Reset, token, stage));
        return Success;
    }

    private static int RecordWaitEvents(Device d, CommandBuffer c, FiberTask task, ReadOnlySpan<ulong> f)
    {
        uint count = (uint)f[2], srcStage = (uint)f[4], dstStage = (uint)f[5], barriers = (uint)f[6];
        if (!CanRecord(d, c) || c.EventActions.Count >= MaxEventActions ||
            count is 0 or > MaxSyncBatch || srcStage == 0 || (srcStage & ~(EventGpuStages | HostStage)) != 0 ||
            ((srcStage & HostStage) != 0 && srcStage != HostStage) ||
            dstStage != TransferStage || barriers > 1 || (uint)f[9] != 0 || (uint)f[11] != 0)
            return Poison(c);

        Span<ulong> tokens = stackalloc ulong[(int)count], handles = stackalloc ulong[(int)count];
        if (!TranslateSyncArray(d, task, f[3], count, SyncKind.Event, tokens, handles)) return Poison(c);
        MemoryBarrier barrier = default;
        if (barriers != 0)
        {
            Span<byte> b = stackalloc byte[24]; Read(task, f[8], b);
            uint source = U32(b, 16), destination = U32(b, 20);
            uint allowed = ((srcStage & TransferStage) != 0 ? TransferReadAccess | TransferWriteAccess : 0u) |
                ((srcStage & HostStage) != 0 ? EventHostAccess : 0u);
            if (!Header(b, 46) || (source & ~allowed) != 0 ||
                (destination & ~(TransferReadAccess | TransferWriteAccess)) != 0) return Poison(c);
            barrier = new MemoryBarrier { SType = 46, SourceAccess = source, DestinationAccess = destination };
        }
        // A sync2 set must pair with sync2 wait; known same-recording
        // provenance cannot be passed through the legacy native wait.
        foreach (ulong token in tokens)
            for (int j = c.EventActions.Count - 1; j >= 0; j--)
            {
                var previous = c.EventActions[j];
                if (previous.Token != token || previous.Kind == EventActionKind.Wait) continue;
                if (previous.Dependency2 != null) return Poison(c);
                break;
            }
        // Store a bounded immutable list for submit validation; the native
        // command only receives translated handles and stack-owned barrier.
        ulong[] snapshot = tokens.ToArray();
        fixed (ulong* events = handles)
            ((delegate* unmanaged<nint, uint, ulong*, uint, uint, uint, MemoryBarrier*, uint, void*, uint, void*, void>)d.CmdWaitEvents)
                (c.Handle, count, events, srcStage, dstStage, barriers, barriers == 0 ? null : &barrier, 0, null, 0, null);
        c.EventActions.Add(new(EventActionKind.Wait, 0, srcStage, snapshot));
        return Success;
    }

    private static int EventBefore(Device d, CommandBuffer c, int before, ulong token, out bool signaled, out ulong stage, out EventDependency2? dependency)
    {
        signaled = false; stage = 0; dependency = null;
        if (!TrySync(d, token, SyncKind.Event, out var ev)) return InitializationFailed;
        for (int j = before - 1; j >= 0; j--)
        {
            var action = c.EventActions[j];
            if (action.Token != token || action.Kind == EventActionKind.Wait) continue;
            signaled = action.Kind == EventActionKind.Set;
            stage = signaled ? action.Stage : 0;
            dependency = signaled ? action.Dependency2 : null;
            return Success;
        }
        int rc = ((delegate* unmanaged<nint, ulong, int>)d.GetEventStatus)(d.Handle, ev.Handle);
        if (rc == EventSet) { signaled = true; stage = ev.EventStage; dependency = ev.EventDependency; return Success; }
        return rc == EventReset ? Success : rc;
    }

    private static int ValidateEventActions(Device d, CommandBuffer c)
    {
        for (int i = 0; i < c.EventActions.Count; i++)
        {
            var action = c.EventActions[i];
            if (action.Kind == EventActionKind.Wait)
            {
                ulong stages = 0;
                foreach (ulong token in action.WaitTokens!)
                {
                    int rc = EventBefore(d, c, i, token, out bool signaled, out ulong stage, out EventDependency2? dependency);
                    if (rc != Success) return rc;
                    // Never wait for a future host call or later GPU set
                    // under the synchronous owner/queue lifetime gate.
                    if (!signaled || stage == 0) return InitializationFailed;
                    if (action.Dependency2 is { } wait)
                    {
                        if (stage == HostStage ? dependency != null || wait.SrcStage != HostStage : dependency != wait)
                            return InitializationFailed;
                    }
                    else if (dependency != null) return InitializationFailed;
                    stages |= stage;
                }
                if (stages != action.Stage) return InitializationFailed;
            }
            else
            {
                int rc = EventBefore(d, c, i, action.Token, out bool signaled, out _, out _);
                if (rc != Success) return rc;
                // Avoid ambiguous provenance from multiple sets without
                // reset. Legal repeated sets are outside this small slice.
                if (action.Kind == EventActionKind.Set && signaled) return InitializationFailed;
            }
        }
        return Success;
    }

    private static void CommitEventActions(Device d, CommandBuffer c)
    {
        foreach (var action in c.EventActions)
            if (action.Kind != EventActionKind.Wait)
            {
                var ev = d.SyncObjects[action.Token];
                ev.EventStage = action.Kind == EventActionKind.Set ? action.Stage : 0;
                ev.EventDependency = action.Kind == EventActionKind.Set ? action.Dependency2 : null;
            }
    }
}
#endif
