#if PODISH_NATIVE_VULKAN
using System.Diagnostics;
using Fiberish.Core;
using Fiberish.Native;
using Microsoft.Extensions.Logging;

namespace Podish.Core.Graphics;

internal sealed partial class DirectVulkanDevice
{
    private sealed class PendingWait : ITaskAsyncRegistration
    {
        private readonly object _gate = new();
        private readonly KernelScheduler _scheduler;
        private readonly AsyncWaitQueue _changed;
        private readonly CancellationTokenSource _cancel = new();
        private int? _result;
        internal PendingWait(KernelScheduler scheduler, bool deferCancel)
        { _scheduler = scheduler; _changed = new(scheduler); _deferCancel = deferCancel; }
        private readonly bool _deferCancel;
        internal CancellationToken Cancellation => _cancel.Token;
        public bool IsActive { get { lock (_gate) return _result == null; } }
        internal void Complete(int rc)
        {
            lock (_gate)
            {
                if (_result != null) return;
                _result = rc;
                if (_scheduler.IsSchedulerThread) _changed.Set();
                else _scheduler.ScheduleFromAnyThread(_changed.Set);
            }
        }
        public void Cancel() { _cancel.Cancel(); if (!_deferCancel) Complete(InitializationFailed); }
        public void Dispose() => Cancel();
        internal async ValueTask<int> FinishAsync(FiberTask task, ulong address)
        {
            TaskAsyncOperationHandle? cleanup = null;
            try
            {
                if (task.TryEnterAsyncOperation(null, out cleanup) && cleanup != null && cleanup.TryAddRegistration(this))
                {
                    while (IsActive)
                    {
                        AwaitResult waited = await SchedulerUtils.WaitAny(task, _changed);
                        if (waited != AwaitResult.Completed)
                        {
                            Cancel();
                            while (IsActive && _deferCancel && !task.IsRetiring) await _changed.WaitAsync(task);
                            break;
                        }
                    }
                }
                else Cancel();
                if (task.IsRetiring) return -(int)Errno.EINTR;
                int rc;
                lock (_gate) rc = _result ?? InitializationFailed;
                try { Write64(task, address, Result(rc)); return 0; }
                catch (GuestTransferException ex) { return -(int)ex.Errno; }
            }
            finally { cleanup?.TryCompleteWithoutScheduling(); Dispose(); }
        }
    }

    private Action Hold(CallContext c)
    {
        var held = c.PinnedHandles();
        lock (_lifecycleGate)
        {
            foreach (var h in held) h.Pins++;
            c.Session.Active++;
        }
        return () =>
        {
            lock (_lifecycleGate)
            {
                foreach (var h in held) h.Pins--;
                c.Session.Active--;
                ScheduleCleanup(c.Session);
            }
        };
    }

    private static bool RecordingCommand(PassthroughVulkanGenerated.Command command) =>
        command.Dispatch == "CommandBuffer" &&
        (command.Canonical.StartsWith("vkCmd", StringComparison.Ordinal) ||
            command.Canonical is "vkBeginCommandBuffer" or "vkEndCommandBuffer") &&
        command.Canonical is not ("vkCmdPushDescriptorSetWithTemplate" or "vkCmdPushDescriptorSetWithTemplate2");

    // Native recording can be parallel even though the SMP kernel owns
    // ioctl dispatch. The prepared graph lives in pinned pooled slabs until
    // the exact native invocation returns. There is no submission FIFO.
    private PendingWait StartRecording(CallContext c, ReadOnlySpan<ulong> arguments)
    {
        nint function = c.Resolve(c.Command, arguments);
        if (function == 0) throw new VkFailure(FeatureNotPresent);
        ulong[] native = new ulong[arguments.Length];
        for (int i = 0; i < native.Length; i++) native[i] = c.Prepare(c.Command, i, arguments);
        if (!c.DetachedRecordingSafe) throw new VkFailure(InitializationFailed);
        var pending = new PendingWait(c.Task.CommonKernel, true);
        lock (_lifecycleGate) c.Session.Active++;
        _ = Task.Run(() =>
        {
            int result = InitializationFailed;
            try
            {
                int active = Interlocked.Increment(ref _recordingActive);
                int peak;
                while (active > (peak = Volatile.Read(ref _recordingPeak)))
                    if (Interlocked.CompareExchange(ref _recordingPeak, active, peak) == peak) break;
                try { result = unchecked((int)PassthroughVulkanGenerated.InvokeNative(c.Command.Op, function, native)); }
                finally { Interlocked.Decrement(ref _recordingActive); }
            }
            catch (Exception ex) { _logger.LogWarning(ex, "Vulkan recording invocation failed"); }
            finally
            {
                c.Dispose(); EndCall(c.Session);
                pending.Complete(result);
            }
        });
        return pending;
    }

    private PendingWait StartWait(CallContext c, Func<CancellationToken, int> work, bool deferCancel = true)
    {
        var pending = new PendingWait(c.Task.CommonKernel, deferCancel);
        var done = Hold(c);
        _ = Task.Factory.StartNew(() =>
        {
            using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(c.Session.Cancel.Token, pending.Cancellation);
            int result = InitializationFailed;
            try { result = work(cancelled.Token); }
            catch (Exception ex) { _logger.LogWarning(ex, "Native Vulkan asynchronous wait failed"); }
            finally { done(); pending.Complete(result); }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        return pending;
    }

    private static int PollWait(Func<ulong, int> wait, ulong timeout, CancellationToken cancel)
    {
        long start = Stopwatch.GetTimestamp();
        while (!cancel.IsCancellationRequested)
        {
            ulong elapsed = (ulong)(Stopwatch.GetElapsedTime(start).TotalMilliseconds * 1_000_000);
            if (timeout != ulong.MaxValue && elapsed >= timeout) return Timeout;
            ulong slice = timeout == ulong.MaxValue ? 10_000_000ul : Math.Min(10_000_000ul, timeout - elapsed);
            int rc = wait(slice);
            if (rc != Timeout) return rc;
        }
        return InitializationFailed;
    }

    private unsafe bool TryBeginWait(CallContext c, ReadOnlySpan<ulong> a, out PendingWait? pending, out ulong result)
    {
        pending = null; result = 0;
        string command = c.Command.Canonical;
        if (command is not ("vkWaitForFences" or "vkWaitSemaphores" or "vkQueueWaitIdle" or "vkDeviceWaitIdle" or "vkAcquireImageANDROID"))
            return false;
        c.Begin(a);
        if (command == "vkAcquireImageANDROID")
        {
            result = AcquireNativeImage(c, a, out pending);
            return true;
        }
        nint proc = c.Resolve(c.Command, a);
        if (proc == 0) { result = Result(FeatureNotPresent); return true; }
        nint device = c.Device!.Native;
        Func<ulong, int> wait;
        ulong timeout;
        if (command == "vkWaitForFences")
        {
            uint count = checked((uint)a[1]); if (count > 65536) throw new OutOfMemoryException();
            var fences = new ulong[count];
            for (uint i = 0; i < count; i++)
                fences[i] = (ulong)c.Pin(Read64(c.Task, checked(a[2] + i * 8ul)), "VkFence", c.Device).Native;
            uint all = (uint)a[3]; timeout = a[4];
            wait = ns =>
            {
                fixed (ulong* f = fences)
                    return ((delegate* unmanaged<nint, uint, ulong*, uint, ulong, int>)proc)(device, count, f, all, ns);
            };
        }
        else if (command == "vkWaitSemaphores")
        {
            ulong info = a[1]; timeout = a[2];
            if (Read64(c.Task, info + 8) != 0) { result = Result(FeatureNotPresent); return true; }
            uint flags = Read32(c.Task, info + 16), count = Read32(c.Task, info + 20);
            if (count > 65536) throw new OutOfMemoryException();
            var sems = new ulong[count]; var values = new ulong[count];
            ulong p = Read64(c.Task, info + 24), v = Read64(c.Task, info + 32);
            for (uint i = 0; i < count; i++)
            {
                sems[i] = (ulong)c.Pin(Read64(c.Task, checked(p + i * 8ul)), "VkSemaphore", c.Device).Native;
                values[i] = Read64(c.Task, checked(v + i * 8ul));
            }
            wait = ns =>
            {
                byte* ci = stackalloc byte[40]; new Span<byte>(ci, 40).Clear();
                *(uint*)ci = 1000207004; *(uint*)(ci + 16) = flags; *(uint*)(ci + 20) = count;
                fixed (ulong* s = sems, val = values)
                {
                    *(nint*)(ci + 24) = (nint)s; *(nint*)(ci + 32) = (nint)val;
                    return ((delegate* unmanaged<nint, void*, ulong, int>)proc)(device, ci, ns);
                }
            };
        }
        else
        {
            // Queue/device idle have no timeout parameter. The worker owns
            // the native handle until this call actually returns, even if
            // the guest receives a signal or closes its descriptor.
            nint native = c.Root!.Native;
            pending = StartWait(c, _ =>
            {
                if (command == "vkQueueWaitIdle")
                    lock (c.Device!.QueueLocks.GetOrAdd(native, _ => new object())) return ((delegate* unmanaged<nint, int>)proc)(native);
                return ((delegate* unmanaged<nint, int>)proc)(native);
            }, deferCancel: false);
            return true;
        }
        int fast = wait(0);
        if (fast != Timeout || timeout == 0) { result = Result(fast); return true; }
        pending = StartWait(c, cancel => PollWait(wait, timeout, cancel));
        return true;
    }

    private unsafe void CleanupSession(Session s)
    {
        try
        {
            Handle[] devices;
            lock (_lifecycleGate) devices = s.Objects.Where(h => h.Kind == "VkDevice").ToArray();
            foreach (var d in devices)
            {
                nint wait = DeviceProc(d, "vkDeviceWaitIdle");
                var idle = Task.Factory.StartNew(() => ((delegate* unmanaged<nint, int>)wait)(d.Native),
                    CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                if (!idle.Wait(TimeSpan.FromSeconds(3)) || idle.Result is not (0 or -4))
                {
                    lock (_lifecycleGate) s.Quarantined = true;
                    _logger.LogWarning("Vulkan device quarantined: native work did not retire");
                    return; // retain every native object and backing
                }
                _logger.LogInformation("Vulkan native device idle retirement result {Result}", idle.Result);
                Handle[] resources;
                lock (_lifecycleGate) resources = s.Objects.Where(h => h.Device == d && h != d).ToArray();
                foreach (var h in resources.OrderBy(h => CleanupOrder(h.Kind)))
                    DestroyRemaining(h);
                ((delegate* unmanaged<nint, void*, void>)RequireProc(d, "vkDestroyDevice"))(d.Native, null);
                Retire(d);
            }
            if (s.Instance != null)
            {
                DetachValidation(s);
                ((delegate* unmanaged<nint, void*, void>)Proc(s.Instance.Native, "vkDestroyInstance"))(s.Instance.Native, null);
                Retire(s.Instance);
                FreeValidationCookie(s);
                s.Instance = null;
            }
            _logger.LogInformation("Vulkan session native work retired; remaining resources destroyed");
            lock (_lifecycleGate)
            {
                foreach (var h in s.Objects.ToArray()) Retire(h);
                _sessions.Remove(s);
            }
        }
        catch (Exception ex) { lock (_lifecycleGate) s.Quarantined = true; _logger.LogWarning(ex, "Vulkan teardown quarantined"); }
    }
    private static int CleanupOrder(string kind) => kind switch
    {
        "VkCommandBuffer" or "VkDescriptorSet" or "VkQueue" => 0,
        "VkCommandPool" or "VkDescriptorPool" => 1,
        "VkFramebuffer" or "VkPipeline" => 2,
        "VkImageView" or "VkBufferView" => 3,
        "VkImage" or "VkBuffer" => 5,
        "VkDeviceMemory" => 6,
        _ => 4
    };
    private unsafe void DestroyRemaining(Handle h)
    {
        if (h.Kind is "VkCommandBuffer" or "VkDescriptorSet") return; // native pool owns the child
        if (h.Kind == "VkQueue") { Retire(h); return; }
        Handle d = h.Device!;
        if (h.Kind == "VkDeviceMemory")
        {
            UnmapAllocation(h, null, false);
            ((delegate* unmanaged<nint, ulong, void*, void>)RequireProc(d, "vkFreeMemory"))(d.Native, (ulong)h.Native, null);
            AllocationOf(h).File?.Close();
        }
        else if (h.Data is NativeImage image) DestroyNativeResources(d, h.Native, image);
        else
        {
            nint destroy = DeviceProc(d, "vkDestroy" + h.Kind[2..]);
            if (destroy == 0)
                foreach (var command in PassthroughVulkanGenerated.Commands.Values)
                    if (command.Canonical == "vkDestroy" + h.Kind[2..] && (destroy = DeviceProc(d, command.Name)) != 0) break;
            if (destroy == 0) throw new InvalidOperationException($"Cannot retire {h.Kind}");
            ((delegate* unmanaged<nint, ulong, void*, void>)destroy)(d.Native, (ulong)h.Native, null);
        }
        Retire(h);
    }
}
#endif
