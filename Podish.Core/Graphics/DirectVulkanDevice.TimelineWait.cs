#if PODISH_NATIVE_VULKAN
using System.Buffers.Binary;
using System.Diagnostics;
using Fiberish.Core;
using Fiberish.Native;

namespace Podish.Core.Graphics;

internal sealed partial class DirectVulkanDevice
{
    // Timeout is measured from entry using native monotonic time. Timers
    // round UP to the scheduler's millisecond resolution, capped to avoid
    // overflow for extremely long finite Vk timeouts.
    private static long TimelineRemainingMs(long started, ulong timeout)
    {
        ulong ticks = (ulong)Math.Max(0, Stopwatch.GetTimestamp() - started);
        return DirectVulkanCapabilityPolicy.TimelineDelayMilliseconds(ticks, (ulong)Stopwatch.Frequency, timeout);
    }

    // No native wait, handle or guest pointer survives suspension. Tokens
    // are immutable, session/device are managed identity, revalidated on
    // every poll. The scheduler queue is only a wakeup, not GPU authority.
    private sealed class PendingTimelineWait(DirectVulkanDevice owner, KernelScheduler scheduler,
        Session session, ulong deviceToken, Device device, ulong[] tokens, ulong[] values,
        uint flags, long started, ulong timeout) : ITaskAsyncRegistration, IPendingVulkanIoctl
    {
        internal readonly Session Session = session;
        internal readonly ulong DeviceToken = deviceToken;
        internal readonly Device Device = device;
        internal readonly ulong[] Tokens = tokens, Values = values;
        internal readonly uint Flags = flags;
        internal readonly long Started = started;
        internal readonly ulong TimeoutNs = timeout;
        internal readonly AsyncWaitQueue Changed = new(scheduler);
        internal int? Result;
        internal Fiberish.Core.Timer? Timer;

        public bool IsActive { get { lock (owner._gate) return Result == null; } }
        public void Cancel() { lock (owner._gate) CompleteLocked(InitializationFailed); }
        public void Dispose() => Cancel();
        public ValueTask<int> FinishAsync(FiberTask task, ulong address) => owner.FinishTimelineWaitAsync(this, task, address);

        internal void Wake()
        {
            if (scheduler.IsSchedulerThread) Changed.Set();
            else scheduler.ScheduleFromAnyThread(Changed.Set);
        }

        internal void CancelTimerLocked()
        {
            if (Timer is not { } timer) return;
            Timer = null;
            timer.Cancel();
            // A canceled wheel entry may remain until its deadline. Drop
            // the captured managed wait/session even if its task retired.
            timer.Callback = null;
        }

        internal void CompleteLocked(int result)
        {
            if (Result != null) return;
            Result = result;
            CancelTimerLocked();
            Device.TimelineWaits.Remove(this);
            Wake();
        }
    }

    private static void CancelTimelineWaits(Device device, int result, ulong token = 0)
    {
        for (int i = device.TimelineWaits.Count - 1; i >= 0; i--)
        {
            var pending = device.TimelineWaits[i];
            if (token == 0 || pending.Tokens.Contains(token)) pending.CompleteLocked(result);
        }
    }

    private static void ExpireTimelineWaits(Device device)
    {
        for (int i = device.TimelineWaits.Count - 1; i >= 0; i--)
        {
            var pending = device.TimelineWaits[i];
            if (TimelineRemainingMs(pending.Started, pending.TimeoutNs) == 0) pending.CompleteLocked(Timeout);
        }
    }

    // Called only after a real native host signal or completed native
    // queue submission. Latch a satisfied wait now so scheduler latency
    // cannot turn earlier actual completion into a timeout.
    private static void NotifyTimelineWaits(Device device)
    {
        for (int i = device.TimelineWaits.Count - 1; i >= 0; i--)
        {
            var pending = device.TimelineWaits[i];
            if (TimelineRemainingMs(pending.Started, pending.TimeoutNs) == 0)
            {
                pending.CompleteLocked(Timeout);
                continue;
            }
            int result = PollTimelineWait(device, pending.Tokens, pending.Values, pending.Flags);
            if (result == DeviceLost) { MarkDeviceLost(device); return; }
            if (result != Timeout) pending.CompleteLocked(result);
        }
    }

    private bool LiveTimelineWaitLocked(PendingTimelineWait pending, FiberTask task) =>
        !_disposed && !task.IsRetiring && !pending.Device.Lost && !pending.Device.Pending &&
        _sessions.Contains(pending.Session) && ReferenceEquals(pending.Session.Owner, task.Process) &&
        (pending.Session.Mode == SessionMode.Token || pending.Session.Arena?.Valid == true) &&
        pending.Session.Devices.TryGetValue(pending.DeviceToken, out var device) &&
        ReferenceEquals(device, pending.Device);

    private async ValueTask<int> FinishTimelineWaitAsync(PendingTimelineWait pending, FiberTask task, ulong address)
    {
        TaskAsyncOperationHandle? cleanup = null;
        try
        {
            if (task.TryEnterAsyncOperation(null, out cleanup) && cleanup != null &&
                cleanup.TryAddRegistration(pending))
            {
                while (true)
                {
                    long delay;
                    lock (_gate)
                    {
                        if (pending.Result != null) break;
                        if (!LiveTimelineWaitLocked(pending, task))
                        {
                            pending.CompleteLocked(pending.Device.Lost ? DeviceLost : InitializationFailed);
                            break;
                        }
                        delay = TimelineRemainingMs(pending.Started, pending.TimeoutNs);
                        if (delay == 0)
                        {
                            pending.CompleteLocked(Timeout);
                            break;
                        }
                        int result = PollTimelineWait(pending.Device, pending.Tokens, pending.Values, pending.Flags);
                        if (result != Timeout)
                        {
                            if (result == DeviceLost) MarkDeviceLost(pending.Device);
                            else pending.CompleteLocked(result);
                            break;
                        }
                        pending.Changed.Reset();
                        // Install timer under the same gate as cancellation,
                        // so task retirement cannot leave a pending timer.
                        if (delay > 0) pending.Timer = task.CommonKernel.ScheduleTimer(delay, pending.Wake);
                    }
                    // No Vulkan owner gate across guest suspension.
                    AwaitResult waited;
                    try { waited = await SchedulerUtils.WaitAny(task, pending.Changed); }
                    finally { lock (_gate) pending.CancelTimerLocked(); }
                    if (waited != AwaitResult.Completed)
                    {
                        pending.Cancel();
                        break;
                    }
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
        finally
        {
            cleanup?.TryCompleteWithoutScheduling();
            pending.Dispose();
        }
    }
}
#endif
