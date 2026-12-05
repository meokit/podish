#if PODISH_NATIVE_VULKAN
using System.Buffers.Binary;
using Fiberish.Core;
using Fiberish.Native;

namespace Podish.Core.Graphics;

internal sealed partial class DirectVulkanDevice
{
    private interface IPendingVulkanIoctl
    {
        ValueTask<int> FinishAsync(FiberTask task, ulong address);
    }

    // Only managed state survives the suspension. The consumed sync-file
    // retains its completion object, not a guest fd or native pointer.
    // Vulkan owner gate protects the reservation and revalidation, but
    // is never held across the scheduler wait.
    private sealed class PendingAcquire(DirectVulkanDevice owner, KernelScheduler scheduler,
        Session session, ulong deviceToken, Device device, ulong imageToken, ImportedImage image,
        ulong semaphoreToken, ulong fenceToken, VirtualGpuFence ready, SharedGpuEpochs.WriteEpoch? write) : ITaskAsyncRegistration, IPendingVulkanIoctl
    {
        internal readonly Session Session = session;
        internal readonly Device Device = device;
        internal readonly ulong DeviceToken = deviceToken, ImageToken = imageToken,
            SemaphoreToken = semaphoreToken, FenceToken = fenceToken, Epoch = image.Epoch;
        internal readonly ImportedImage Image = image;
        internal readonly VirtualGpuFence Ready = ready;
        internal SharedGpuEpochs.WriteEpoch? Write = write;
        internal readonly AsyncWaitQueue Canceled = new(scheduler);

        public ValueTask<int> FinishAsync(FiberTask task, ulong address) => owner.FinishPendingAcquireAsync(this, task, address);

        public bool IsActive { get { lock (owner._gate) return ReferenceEquals(Image.PendingAcquire, this); } }
        public void Cancel() { lock (owner._gate) CancelLocked(); }
        public void Dispose() => Cancel();

        internal void CancelLocked()
        {
            if (!ReferenceEquals(Image.PendingAcquire, this)) return;
            Image.PendingAcquire = null;
            Write?.Dispose(); Write = null;
            if (scheduler.IsSchedulerThread) Canceled.Set();
            else scheduler.ScheduleFromAnyThread(Canceled.Set);
        }
    }

    private static void CancelNativeAcquires(Device device)
    {
        foreach (var image in device.Images.Values)
            image.Imported?.PendingAcquire?.CancelLocked();
    }

    private static void MarkDeviceLost(Device device)
    {
        device.Lost = true;
        CancelUnsubmitted(device);
        if (!device.ExtensionQueueBusy) StopRetirementTimer(device);
        CancelDeferredWaits(device, DeviceLost);
        CancelNativeAcquires(device);
        CancelTimelineWaits(device, DeviceLost);
    }

    // Only called with the owner gate held. A native handle is never
    // captured across either wait.
    private bool CanResumeNativeAcquireLocked(PendingAcquire pending, FiberTask task) =>
        ReferenceEquals(pending.Image.PendingAcquire, pending) &&
        !_disposed && !task.IsRetiring && !pending.Device.Lost && !pending.Device.Pending &&
        _sessions.Contains(pending.Session) && ReferenceEquals(pending.Session.Owner, task.Process) &&
        pending.Session.Arena?.Valid == true &&
        pending.Session.Devices.TryGetValue(pending.DeviceToken, out var device) &&
        ReferenceEquals(device, pending.Device) &&
        device.Images.TryGetValue(pending.ImageToken, out var image) &&
        ReferenceEquals(image.Imported, pending.Image) && pending.Image.Epoch == pending.Epoch;

    private static async ValueTask<AwaitResult> WaitNativeAcquireDependency(PendingAcquire pending,
        FiberTask task, VirtualGpuFence ready)
    {
        if (ready.Signaled) return AwaitResult.Completed;
        // A guest may never signal its fence, or may keep its last displayed
        // buffer forever. Bound each stage without blocking the scheduler.
        var timer = task.CommonKernel.ScheduleTimer(10_000, pending.Cancel);
        try { return await SchedulerUtils.WaitAny(task, ready.Ready, pending.Canceled); }
        finally { timer.Cancel(); }
    }

    private async ValueTask<int> FinishPendingAcquireAsync(PendingAcquire pending, FiberTask task, ulong address)
    {
        TaskAsyncOperationHandle? cleanup = null;
        AwaitResult waited = AwaitResult.Interrupted;
        try
        {
            // Retirement may drop the suspended continuation; register a
            // separate cleanup to remove the reservation in that case.
            if (task.TryEnterAsyncOperation(null, out cleanup) && cleanup != null &&
                cleanup.TryAddRegistration(pending))
            {
                if (pending.Write == null)
                {
                    // Wait for the guest dependency first, without preventing
                    // an earlier legitimate surface commit from acquiring its
                    // consumer lease. Guest readiness is not write authority.
                    waited = await WaitNativeAcquireDependency(pending, task, pending.Ready);
                    if (waited == AwaitResult.Completed && pending.Ready.Signaled)
                    {
                        lock (_gate)
                        {
                            if (CanResumeNativeAcquireLocked(pending, task))
                                pending.Write = pending.Image.Lease.ReserveWrite(task.CommonKernel);
                        }
                    }
                }

                // Only after guest readiness is the backing reservation
                // installed. Wait for actual GUI/GPU retirement separately.
                VirtualGpuFence? retirement;
                lock (_gate) retirement = pending.Write?.Ready;
                waited = retirement != null
                    ? await WaitNativeAcquireDependency(pending, task, retirement)
                    : AwaitResult.Interrupted;
            }

            lock (_gate)
            {
                int rc = pending.Device.Lost ? DeviceLost : InitializationFailed;
                if (ReferenceEquals(pending.Image.PendingAcquire, pending))
                {
                    bool valid = CanResumeNativeAcquireLocked(pending, task);
                    pending.Image.PendingAcquire = null;
                    // Resolve the exact original session, device, image
                    // identity and epoch again. All native handles are
                    // looked up only now; no guest frame re-read.
                    if (waited == AwaitResult.Completed && pending.Ready.Signaled && valid &&
                        pending.Write is { Ready.Signaled: true } writeEpoch)
                    {
                        var device = pending.Device;
                        rc = ValidateNativeAcquire(device, pending.ImageToken, pending.SemaphoreToken, pending.FenceToken,
                            out var image, out ulong signal, out ulong fence);
                        if (rc == Success)
                        {
                            if (ReferenceEquals(image, pending.Image))
                            {
                                pending.Write = null;
                                rc = CompleteNativeAcquire(device, device.Images[pending.ImageToken], pending.Image, pending.SemaphoreToken, signal, fence, writeEpoch);
                            }
                            else rc = InitializationFailed;
                        }
                        rc = Track(device, rc);
                    }
                    pending.Write?.Dispose(); pending.Write = null;
                }

                if (task.IsRetiring) return -(int)Errno.EINTR;
                Span<byte> result = stackalloc byte[8];
                BinaryPrimitives.WriteUInt64LittleEndian(result, unchecked((ulong)(long)rc));
                try { Write(task, address, result); return 0; }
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
