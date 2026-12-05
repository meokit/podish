using Fiberish.Core;
using Fiberish.Native;
using Fiberish.VFS;
using Microsoft.Extensions.Logging;

namespace Podish.Core.Graphics;

internal sealed partial class AngleDevice
{
    // Native import ownership spans the slot lifetime; a write epoch spans
    // only a frame. The Vulkan and GL producers use the same arbitration.
    private sealed class LinearImport(HostGlLibrary library, LinuxFile file, SharedGpuPrimeLease lease, nint native, uint pitch, uint fourcc)
    {
        internal LinuxFile File { get; } = file;
        internal SharedGpuPrimeLease Lease { get; } = lease;
        internal nint Native { get; } = native;
        internal uint Pitch { get; } = pitch;
        internal uint Fourcc { get; } = fourcc;

        internal bool Retire()
        {
            // Dispose the shared lease (and any active write epoch) only
            // after native GPU retirement. Failed retirement quarantines it.
            if (!library.DestroyDrawLinear(Native))
            {
                library.RetainUnretiredImport(this);
                return false;
            }
            Lease.Dispose();
            File.Close();
            return true;
        }
    }

    private sealed class PendingLinearPresent(AngleDevice owner, KernelScheduler scheduler, Session session,
        Surface surface, Binding binding, LinearImport import, SharedGpuEpochs.WriteEpoch write) : ITaskAsyncRegistration
    {
        internal readonly Session Session = session;
        internal readonly Surface Surface = surface;
        internal readonly Binding Binding = binding;
        internal readonly LinearImport Import = import;
        internal readonly SharedGpuEpochs.WriteEpoch Write = write;
        internal readonly AsyncWaitQueue Canceled = new(scheduler);

        public bool IsActive
        {
            get { using (owner._angle.EnterDisplayLock()) return ReferenceEquals(Surface.PendingPresent, this); }
        }

        public void Cancel()
        {
            using (owner._angle.EnterDisplayLock()) CancelLocked();
        }

        public void Dispose() => Cancel();

        internal void CancelLocked()
        {
            if (!ReferenceEquals(Surface.PendingPresent, this)) return;
            Surface.PendingPresent = null;
            Write.Dispose();
            if (scheduler.IsSchedulerThread) Canceled.Set();
            else scheduler.ScheduleFromAnyThread(Canceled.Set);
        }
    }

    private void ReleaseLinearImports(Surface surface)
    {
        surface.PendingPresent?.CancelLocked();
        if (surface.LinearImports is not { } imports) return;
        int retired = 0;
        foreach (var import in imports.Values)
        {
            if (import.Retire()) retired++;
            else _logger.LogError("Host GL shared GPU import failed to retire; retaining its mapping and driver until process exit.");
        }
        _logger.LogDebug("Host GL retired {Count} shared GPU slot imports", retired);
        surface.LinearImports = null;
    }

    private int PrepareLinearPresent(Session session, FiberTask task, uint id, int fd, uint pitch, bool allowPending,
        out PendingLinearPresent? pending)
    {
        pending = null;
        if (!session.Surfaces.TryGetValue(id, out var surface) || surface.Kind != Wayland ||
            !session.Bindings.TryGetValue(task, out var binding) || binding.Draw != id)
            return -0x300D;
        var file = task.Process.Syscalls.PinFD(fd, task);
        if (file == null) return -0x300C;
        return PrepareLinearPresent(session, task, surface, binding, file, pitch, DrmScanoutBuffer.Xrgb8888,
            allowPending, out pending);
    }

    // Takes one owned file ref, regardless of success. The same producer
    // import, write epoch, async retirement and copy serve both platforms.
    private int PrepareLinearPresent(Session session, FiberTask task, Surface surface, Binding binding,
        LinuxFile? file, uint pitch, uint fourcc, bool allowPending, out PendingLinearPresent? pending)
    {
        pending = null;
        uint width = (uint)surface.Width, height = (uint)surface.Height;
        try
        {
            if (surface.PendingPresent != null) return -0x3002;
            if (file == null || pitch % 4 != 0 || pitch < (ulong)width * 4) return -0x300C;
            ulong size = file.OpenedInode?.Size ?? 0;
            if ((ulong)pitch * height > size || size > 32UL << 20) return -0x300C;
            if (!Bind(session, binding)) return AngleError();

            var imports = surface.LinearImports ??= [];
            if (!imports.TryGetValue(file, out var import))
            {
                if (imports.Count >= 3)
                {
                    if (surface.Kind != AndroidWindow) return -0x3003;
                    // BufferQueue can replace slots. Evict a retired native
                    // producer import; the consumer has its own backing lease.
                    var evicted = imports.First();
                    imports.Remove(evicted.Key);
                    if (!evicted.Value.Retire()) return -0x3002;
                }
                var lease = SharedGpuPrime.AcquireDirect(file, size, _angle.LinearCopyAlignment);
                if (lease == null) return -0x300C;
                nint native = _angle.ImportDrawLinear(lease);
                if (native == 0)
                {
                    lease.Dispose();
                    return -0x3002;
                }
                try { import = new LinearImport(_angle, file, lease, native, pitch, fourcc); }
                catch
                {
                    _angle.DestroyDrawLinear(native);
                    lease.Dispose();
                    throw;
                }
                var key = file;
                file = null; // ownership transferred to the import
                try { imports.Add(key, import); }
                catch
                {
                    if (!import.Retire())
                        _logger.LogError("Host GL shared GPU import failed to retire; retaining its mapping and driver until process exit.");
                    throw;
                }
                _logger.LogDebug("Host GL imported shared GPU slot {Width}x{Height}, {Size} bytes", width, height, size);
            }
            if (pitch != import.Pitch || fourcc != import.Fourcc) return -0x300C;
            if (import.Lease.ReserveWrite(task.CommonKernel) is not { } write) return -0x3002;
            if (write.Ready.Signaled)
                return CompleteLinearPresent(session, task, surface, binding, import, write);

            if (!allowPending)
            {
                write.Dispose();
                return -0x3002;
            }
            try
            {
                pending = new PendingLinearPresent(this, task.CommonKernel, session, surface, binding, import, write);
                surface.PendingPresent = pending;
            }
            catch
            {
                write.Dispose();
                throw;
            }
            _logger.LogDebug("Host GL waiting for shared GPU consumer retirement");
            return 0; // no reply until the scheduler resumes this request
        }
        finally { file?.Close(); }
    }

    private async ValueTask<int> FinishLinearPresentAsync(PendingLinearPresent pending, FiberTask task, ulong address)
    {
        TaskAsyncOperationHandle? cleanup = null;
        AwaitResult waited = AwaitResult.Interrupted;
        try
        {
            if (task.TryEnterAsyncOperation(null, out cleanup) && cleanup != null && cleanup.TryAddRegistration(pending))
            {
                // A retained last display frame may never retire; bound the
                // wait, and register cancellation separately for task exit.
                var timer = pending.Write.Ready.Signaled ? null : task.CommonKernel.ScheduleTimer(10_000, pending.Cancel);
                try
                {
                    waited = pending.Write.Ready.Signaled ? AwaitResult.Completed :
                        await SchedulerUtils.WaitAny(task, pending.Write.Ready.Ready, pending.Canceled);
                }
                finally { timer?.Cancel(); }
            }

            using (_angle.EnterDisplayLock())
            {
                int result = -0x3002;
                if (ReferenceEquals(pending.Surface.PendingPresent, pending))
                {
                    pending.Surface.PendingPresent = null;
                    var session = pending.Session;
                    var binding = pending.Binding;
                    var import = pending.Import;
                    if (waited == AwaitResult.Completed && pending.Write.Ready.Signaled && !_disposed &&
                        !task.IsRetiring && _sessions.Contains(session) && ReferenceEquals(session.Owner, task.Process) &&
                        session.Bindings.TryGetValue(task, out var current) && current == binding &&
                        session.Contexts.ContainsKey(binding.Context) &&
                        session.Surfaces.TryGetValue(binding.Draw, out var surface) && ReferenceEquals(surface, pending.Surface) &&
                        surface.LinearImports?.TryGetValue(import.File, out var currentImport) == true &&
                        ReferenceEquals(import, currentImport))
                        result = CompleteLinearPresent(session, task, surface, binding, import, pending.Write);
                    else
                        pending.Write.Dispose();
                }

                if (task.IsRetiring)
                {
                    if (result >= 0) task.Process.Syscalls.TryFreeFD(result, task);
                    return -(int)Errno.EINTR;
                }
                return WriteIoctlResult(task, address, result, true);
            }
        }
        finally
        {
            cleanup?.TryCompleteWithoutScheduling();
            pending.Dispose();
        }
    }

    // Invoked under the owner/display lock, after either the ready fast
    // path or a revalidated scheduler wait. Never write before TryBegin.
    private unsafe int CompleteLinearPresent(Session session, FiberTask task, Surface surface, Binding binding,
        LinearImport import, SharedGpuEpochs.WriteEpoch write)
    {
        if (!Bind(session, binding))
        {
            write.Dispose();
            return AngleError();
        }
        if (!write.TryBegin())
        {
            write.Dispose();
            return -0x3002;
        }
        uint width = (uint)surface.Width, height = (uint)surface.Height;
        int result = _angle.CopyDrawLinear(import.Native, width, height, import.Pitch, import.Fourcc, out uint fourcc);
        if (result != 0)
        {
            // A failed native copy does not prove retirement. Destroying
            // the importer either retires it before canceling the active
            // epoch or quarantines both the native import and epoch.
            surface.LinearImports!.Remove(import.File);
            if (!import.Retire())
                _logger.LogError("Host GL copy failed without proven retirement; quarantining its shared write epoch.");
            _logger.LogWarning("Host GL shared GPU transfer rejected ({Result}, format {Format:X8})", result, fourcc);
            return -0x3002;
        }
        if (fourcc != import.Fourcc)
        {
            write.Dispose(); // the native copy completed, but contents are unusable
            return -0x3002;
        }
        if (_angle.SwapBuffers(_angle.Display, surface.Handle) == 0)
        {
            write.Dispose(); // presentation failed after the actual copy completed
            return AngleError();
        }

        write.Publish();
        int fence = VirtualGpuSyncFile.CreateFenceFd(task, null);
        if (fence < 0) return -0x3003;
        ReleaseAndroidAcquisition(surface);
        _logger.LogDebugDeferred("Host GL shared GPU transfer {Width}x{Height} pitch={Pitch}, acquire fence fd={Fd}",
            $"{width}{height}{import.Pitch}{fence}");
        return fence;
    }
}
