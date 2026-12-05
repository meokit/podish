#if PODISH_NATIVE_VULKAN
using System.Buffers.Binary;
using Fiberish.Core;
using Fiberish.Native;

namespace Podish.Core.Graphics;

internal sealed partial class DirectVulkanDevice
{
    // Only managed state survives the suspension. The consumed sync-file
    // retains its completion object, not a guest fd or native pointer.
    // Vulkan owner gate protects the reservation and revalidation, but
    // is never held across the scheduler wait.
    private sealed class PendingAcquire(DirectVulkanDevice owner, KernelScheduler scheduler,
        Session session, ulong deviceToken, Device device, ulong imageToken, ImportedImage image,
        ulong semaphoreToken, ulong fenceToken, VirtualGpuFence ready, SharedGpuEpochs.WriteEpoch? write) : ITaskAsyncRegistration
    {
        internal readonly Session Session = session;
        internal readonly Device Device = device;
        internal readonly ulong DeviceToken = deviceToken, ImageToken = imageToken,
            SemaphoreToken = semaphoreToken, FenceToken = fenceToken, Epoch = image.Epoch;
        internal readonly ImportedImage Image = image;
        internal readonly VirtualGpuFence Ready = ready;
        internal SharedGpuEpochs.WriteEpoch? Write = write;
        internal readonly AsyncWaitQueue Canceled = new(scheduler);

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
        CancelNativeAcquires(device);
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
                // A client may retain the last displayed buffer forever. Bound
                // the wait for a reserved backing rather than deadlocking an
                // acquire that must be followed by a different surface commit.
                var timer = pending.Write is { Ready.Signaled: false }
                    ? task.CommonKernel.ScheduleTimer(10_000, pending.Cancel) : null;
                try
                {
                    waited = pending.Ready.Signaled ? AwaitResult.Completed :
                        await SchedulerUtils.WaitAny(task, pending.Ready.Ready, pending.Canceled);
                }
                finally { timer?.Cancel(); }
            }

            lock (_gate)
            {
                int rc = pending.Device.Lost ? DeviceLost : InitializationFailed;
                if (ReferenceEquals(pending.Image.PendingAcquire, pending))
                {
                    pending.Image.PendingAcquire = null;
                    // Resolve the exact original session, device, image
                    // identity and epoch again. All native handles are
                    // looked up only now; no guest frame re-read.
                    if (waited == AwaitResult.Completed && pending.Ready.Signaled &&
                        !_disposed && !task.IsRetiring && _sessions.Contains(pending.Session) &&
                        ReferenceEquals(pending.Session.Owner, task.Process) && pending.Session.Arena?.Valid == true &&
                        pending.Session.Devices.TryGetValue(pending.DeviceToken, out var device) &&
                        ReferenceEquals(device, pending.Device) && pending.Image.Epoch == pending.Epoch)
                    {
                        rc = ValidateNativeAcquire(device, pending.ImageToken, pending.SemaphoreToken, pending.FenceToken,
                            out var image, out ulong signal, out ulong fence);
                        if (rc == Success)
                        {
                            if (ReferenceEquals(image, pending.Image))
                            {
                                var writeEpoch = pending.Write;
                                pending.Write = null;
                                rc = CompleteNativeAcquire(device, pending.Image, pending.SemaphoreToken, signal, fence, writeEpoch);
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
