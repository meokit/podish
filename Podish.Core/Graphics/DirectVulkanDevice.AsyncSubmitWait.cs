#if PODISH_NATIVE_VULKAN
using System.Buffers.Binary;
using System.Diagnostics;
using Fiberish.Core;
using Fiberish.Native;

namespace Podish.Core.Graphics;

internal sealed partial class DirectVulkanDevice
{
    private sealed partial class Device
    {
        internal readonly List<PendingDeferredWait> DeferredWaits = [];
    }

    private sealed class PendingDeferredWait(DirectVulkanDevice owner, KernelScheduler scheduler, Device device,
        ulong[] fences, bool all, long started, ulong timeout) : ITaskAsyncRegistration, IPendingVulkanIoctl
    {
        internal readonly Device Device = device;
        internal readonly ulong[] Fences = fences;
        internal readonly bool All = all;
        internal readonly long Started = started;
        internal readonly ulong TimeoutNs = timeout;
        internal readonly AsyncWaitQueue Changed = new(scheduler);
        internal int? Result;
        internal Fiberish.Core.Timer? Timer;
        public bool IsActive { get { lock (owner._gate) return Result == null; } }
        public void Cancel() { lock (owner._gate) CompleteLocked(InitializationFailed); }
        public void Dispose() => Cancel();
        public ValueTask<int> FinishAsync(FiberTask task, ulong address) => owner.FinishDeferredWaitAsync(this, task, address);
        internal void CancelTimerLocked()
        {
            if (Timer is not { } timer) return;
            Timer = null;
            timer.Cancel();
            timer.Callback = null;
        }
        internal void CompleteLocked(int result)
        {
            if (Result != null) return;
            Result = result;
            CancelTimerLocked();
            Device.DeferredWaits.Remove(this);
            if (scheduler.IsSchedulerThread) Changed.Set();
            else scheduler.ScheduleFromAnyThread(Changed.Set);
        }
    }

    private static int PollDeferredWait(Device d, ReadOnlySpan<ulong> tokens, bool all)
    {
        if (d.Lost) return DeviceLost;
        if (tokens.Length == 0) return d.ExtensionQueueBusy ? NotReady : Success;
        int ready = 0;
        foreach (ulong token in tokens)
        {
            if (!TrySync(d, token, SyncKind.Fence, out var fence)) return InitializationFailed;
            int status = DeferredFenceStatus(d, token, fence);
            if (status == Success) ready++;
            else if (status != NotReady) return status;
        }
        return (all ? ready == tokens.Length : ready != 0) ? Success : NotReady;
    }

    private static unsafe int DeferredFenceStatus(Device d, ulong token, SyncObject fence)
    {
        foreach (var queued in d.DeferredSubmits)
            if (queued.Fence == token) return NotReady;
        return ((delegate* unmanaged<nint, ulong, int>)d.GetFenceStatus)(d.Handle, fence.Handle);
    }

    private static void NotifyDeferredWaits(Device d)
    {
        for (int i = d.DeferredWaits.Count - 1; i >= 0; i--)
        {
            var pending = d.DeferredWaits[i];
            int result = TimelineRemainingMs(pending.Started, pending.TimeoutNs) == 0
                ? Timeout : PollDeferredWait(d, pending.Fences, pending.All);
            if (result != NotReady) pending.CompleteLocked(result);
        }
    }

    private static void CancelDeferredWaits(Device d, int result)
    {
        while (d.DeferredWaits.Count != 0) d.DeferredWaits[^1].CompleteLocked(result);
    }

    private bool TryPrepareDeferredWait(Session s, FiberTask task, ReadOnlySpan<ulong> f, bool allowPending,
        out int result, out IPendingVulkanIoctl? pending)
    {
        pending = null; result = InitializationFailed;
        var op = (DirectVulkanOperation)f[0];
        Device? d;
        ulong token = f[1];
        if (op == DirectVulkanOperation.QueueWaitIdle)
            d = s.Devices.Values.FirstOrDefault(candidate => candidate.QueueToken == token);
        else if (op is DirectVulkanOperation.DeviceWaitIdle or DirectVulkanOperation.WaitForFences)
            s.Devices.TryGetValue(f[1], out d);
        else return false;
        if (d == null || !d.ExtensionQueueBusy) return false;
        Span<ulong> tokens = stackalloc ulong[MaxSyncBatch], handles = stackalloc ulong[MaxSyncBatch];
        uint count = 0; bool all = true; ulong timeout = ulong.MaxValue;
        if (op == DirectVulkanOperation.WaitForFences)
        {
            count = (uint)f[2];
            if (count == 0 || f[4] > 1 || !TranslateSyncArray(d, task, f[3], count, SyncKind.Fence, tokens, handles))
                return true;
            all = f[4] != 0; timeout = f[5];
        }
        long started = Stopwatch.GetTimestamp();
        result = PollDeferredWait(d, tokens[..(int)count], all);
        if (result != NotReady) return true;
        if (timeout == 0) { result = Timeout; return true; }
        if (count != 0)
        {
            foreach (ulong fence in tokens[..(int)count])
                if (!d.DeferredSubmits.Any(item => item.Fence == fence) &&
                    DeferredFenceStatus(d, fence, d.SyncObjects[fence]) == NotReady)
                { result = FeatureNotPresent; return true; }
        }
        if (!allowPending || d.DeferredWaits.Count >= MaxSyncObjects) { result = FeatureNotPresent; return true; }
        var wait = new PendingDeferredWait(this, task.CommonKernel, d, tokens[..(int)count].ToArray(), all, started, timeout);
        d.DeferredWaits.Add(wait);
        pending = wait; result = Success;
        return true;
    }

    private async ValueTask<int> FinishDeferredWaitAsync(PendingDeferredWait pending, FiberTask task, ulong address)
    {
        TaskAsyncOperationHandle? cleanup = null;
        try
        {
            if (task.TryEnterAsyncOperation(null, out cleanup) && cleanup != null && cleanup.TryAddRegistration(pending))
            {
                while (true)
                {
                    lock (_gate)
                    {
                        if (pending.Result != null) break;
                        long delay = TimelineRemainingMs(pending.Started, pending.TimeoutNs);
                        if (delay == 0) { pending.CompleteLocked(Timeout); break; }
                        pending.Changed.Reset();
                        if (delay > 0) pending.Timer = task.CommonKernel.ScheduleTimer(delay, pending.Changed.Set);
                    }
                    AwaitResult waited;
                    try { waited = await SchedulerUtils.WaitAny(task, pending.Changed); }
                    finally { lock (_gate) pending.CancelTimerLocked(); }
                    if (waited != AwaitResult.Completed) { pending.Cancel(); break; }
                }
            }
            lock (_gate)
            {
                if (pending.Result == null) pending.CompleteLocked(InitializationFailed);
                if (task.IsRetiring) return -(int)Errno.EINTR;
                Span<byte> reply = stackalloc byte[8];
                BinaryPrimitives.WriteUInt64LittleEndian(reply, unchecked((ulong)(long)pending.Result!.Value));
                try { Write(task, address, reply); return 0; }
                catch (GuestTransferException ex) { return -(int)ex.Errno; }
            }
        }
        finally { cleanup?.TryCompleteWithoutScheduling(); pending.Dispose(); }
    }
}
#endif
