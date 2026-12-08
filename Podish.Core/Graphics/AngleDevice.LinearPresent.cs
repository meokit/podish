using Fiberish.Core;
using Fiberish.Native;
using Fiberish.VFS;
using Microsoft.Extensions.Logging;
using static Podish.Core.Graphics.GlToken;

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
        internal NativePublication? InFlight;

        internal bool Retire()
        {
            // Dispose the shared lease (and any active write epoch) only
            // after native GPU retirement. Failed retirement quarantines it.
            InFlight?.Drain();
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

    // Shared wait/registration contract for both a window swap and a
    // writable native EGLImage publication. No scheduler wait is entered
    // while owner/display lock is held.
    private abstract class PendingGpuWrite(AngleDevice owner, KernelScheduler scheduler,
        SharedGpuEpochs.WriteEpoch write) : ITaskAsyncRegistration
    {
        protected readonly AngleDevice Owner = owner;
        internal readonly SharedGpuEpochs.WriteEpoch Write = write;
        internal readonly AsyncWaitQueue Canceled = new(scheduler);
        protected abstract bool Current { get; }
        protected abstract void Clear();
        internal abstract bool FenceResult { get; }
        internal PendingGpuFinish? Finish;
        internal virtual bool FinishAfterWrite => false;
        protected abstract int Fail();
        protected abstract int Complete(FiberTask task);

        public bool IsActive
        {
            get { using (Owner._angle.EnterDisplayLock()) return Current; }
        }

        public void Cancel()
        {
            using (Owner._angle.EnterDisplayLock()) CancelLocked();
        }

        public void Dispose() => Cancel();

        internal void CancelLocked()
        {
            if (!Current) return;
            Clear();
            Write.Dispose();
            if (scheduler.IsSchedulerThread) Canceled.Set();
            else scheduler.ScheduleFromAnyThread(Canceled.Set);
        }

        internal int ResumeLocked(FiberTask task, bool ready)
        {
            if (!Current) return Fail();
            Clear();
            if (ready && Write.Ready.Signaled && !Owner._disposed && !task.IsRetiring)
                return Complete(task);
            Write.Dispose();
            return Fail();
        }
    }

    private sealed class PendingLinearPresent(AngleDevice owner, KernelScheduler scheduler, Session session,
        Surface surface, Binding binding, LinearImport import, SharedGpuEpochs.WriteEpoch write)
        : PendingGpuWrite(owner, scheduler, write)
    {
        protected override bool Current => ReferenceEquals(surface.PendingPresent, this);
        protected override void Clear() => surface.PendingPresent = null;
        internal override bool FenceResult => true;
        protected override int Fail() => -EGL_BAD_ACCESS;

        protected override int Complete(FiberTask task)
        {
            if (Owner._sessions.Contains(session) && ReferenceEquals(session.Owner, task.Process) &&
                session.Bindings.TryGetValue(task, out var current) && current == binding &&
                session.Contexts.ContainsKey(binding.Context) &&
                session.Surfaces.TryGetValue(binding.Draw, out var currentSurface) && ReferenceEquals(surface, currentSurface) &&
                surface.LinearImports?.TryGetValue(import.File, out var currentImport) == true &&
                ReferenceEquals(import, currentImport))
                return Owner.CompleteLinearPresent(session, task, surface, binding, import, Write);
            Write.Dispose();
            return Fail();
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
        out PendingGpuWrite? pending)
    {
        pending = null;
        if (!session.Surfaces.TryGetValue(id, out var surface) || surface.Kind != Wayland ||
            !session.Bindings.TryGetValue(task, out var binding) || binding.Draw != id)
            return -EGL_BAD_SURFACE;
        var file = task.Process.Syscalls.PinFD(fd, task);
        if (file == null) return -EGL_BAD_PARAMETER;
        return PrepareLinearPresent(session, task, surface, binding, file, pitch, DrmScanoutBuffer.Xrgb8888,
            allowPending, out pending);
    }

    // Takes one owned file ref, regardless of success. The same producer
    // import, write epoch, async retirement and copy serve both platforms.
    private int PrepareLinearPresent(Session session, FiberTask task, Surface surface, Binding binding,
        LinuxFile? file, uint pitch, uint fourcc, bool allowPending, out PendingGpuWrite? pending)
    {
        pending = null;
        uint width = (uint)surface.Width, height = (uint)surface.Height;
        try
        {
            if (surface.PendingPresent != null) return -EGL_BAD_ACCESS;
            if (file == null || pitch % 4 != 0 || pitch < (ulong)width * 4) return -EGL_BAD_PARAMETER;
            ulong size = file.OpenedInode?.Size ?? 0;
            if ((ulong)pitch * height > size || size > 32UL << 20) return -EGL_BAD_PARAMETER;
            if (!Bind(session, binding)) return AngleError();

            var imports = surface.LinearImports ??= [];
            if (!imports.TryGetValue(file, out var import))
            {
                if (imports.Count >= 3)
                {
                    if (surface.Kind != AndroidWindow) return -EGL_BAD_ALLOC;
                    // BufferQueue can replace slots. Evict a retired native
                    // producer import; the consumer has its own backing lease.
                    var evicted = imports.First();
                    imports.Remove(evicted.Key);
                    if (!evicted.Value.Retire()) return -EGL_BAD_ACCESS;
                }
                var lease = SharedGpuPrime.AcquireDirect(file, size, _angle.LinearCopyAlignment);
                if (lease == null) return -EGL_BAD_PARAMETER;
                nint native = _angle.ImportDrawLinear(lease);
                if (native == 0)
                {
                    lease.Dispose();
                    return -EGL_BAD_ACCESS;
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
            if (pitch != import.Pitch || fourcc != import.Fourcc) return -EGL_BAD_PARAMETER;
            if (import.InFlight is { } previous)
            {
                if (!previous.Ready || !previous.Drain()) return -EGL_BAD_ACCESS;
                import.InFlight = null;
            }
            if (import.Lease.ReserveWrite(task.CommonKernel) is not { } write) return -EGL_BAD_ACCESS;
            if (write.Ready.Signaled)
                return CompleteLinearPresent(session, task, surface, binding, import, write);

            if (!allowPending)
            {
                write.Dispose();
                return -EGL_BAD_ACCESS;
            }
            try
            {
                var request = new PendingLinearPresent(this, task.CommonKernel, session, surface, binding, import, write);
                pending = request;
                surface.PendingPresent = request;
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

    private async ValueTask<int> FinishGpuWriteAsync(PendingGpuWrite pending, FiberTask task, ulong address)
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
                    if (pending.FinishAfterWrite)
                    {
                        // CancelLocked disposes the reservation and signals Ready.
                        // Ordinary guest signals must not finish a GL wait early.
                        waited = await pending.Write.Ready.WaitForRetirementAsync(task)
                            ? AwaitResult.Completed : AwaitResult.Interrupted;
                    }
                    else
                        waited = pending.Write.Ready.Signaled ? AwaitResult.Completed :
                            await SchedulerUtils.WaitAny(task, pending.Write.Ready.Ready, pending.Canceled);
                }
                finally { timer?.Cancel(); }
            }

            using (_angle.EnterDisplayLock())
            {
                int result = pending.ResumeLocked(task, waited == AwaitResult.Completed);

                if (task.IsRetiring)
                {
                    if (pending.FenceResult && result >= 0) task.Process.Syscalls.TryFreeFD(result, task);
                    return -(int)Errno.EINTR;
                }
                if (pending.Finish == null)
                    return WriteIoctlResult(task, address, result, pending.FenceResult);
            }
            return await FinishGpuFinishAsync(pending.Finish!, task, address);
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
            return -EGL_BAD_ACCESS;
        }
        uint width = (uint)surface.Width, height = (uint)surface.Height;
        if (_angle.SupportsAsyncDraw)
        {
            var completion = new GpuSubmissionCompletion(task.CommonKernel, write);
            int fd = VirtualGpuSyncFile.CreateFenceFd(task, completion.Fence);
            if (fd < 0) { write.Dispose(); return -EGL_BAD_ALLOC; }
            int submitted = _angle.SubmitDrawLinear(import.Native, width, height, import.Pitch, import.Fourcc, out uint actual);
            if (submitted != 0)
            {
                task.Process.Syscalls.TryFreeFD(fd, task);
                surface.LinearImports!.Remove(import.File);
                if (!import.Retire())
                    _logger.LogError("Host GL submission failed without proven GPU retirement");
                return -EGL_BAD_ACCESS;
            }
            bool swapped = actual == import.Fourcc && _angle.SwapBuffers(_angle.Display, surface.Handle) != 0;
            var publication = new NativePublication(_angle, import.Native, completion, swapped,
                () => _logger.LogDebug("Host GL shared GPU transfer {Width}x{Height} pitch={Pitch}, acquire fence fd={Fd}",
                    width, height, import.Pitch, fd), _logger);
            import.InFlight = publication;
            _logger.LogDebug("Host GL submitted asynchronous shared GPU transfer {Width}x{Height}", width, height);
            TrackPublication(session.Contexts[binding.Context], publication);
            if (!swapped)
            {
                task.Process.Syscalls.TryFreeFD(fd, task);
                return -EGL_BAD_ACCESS;
            }
            ReleaseAndroidAcquisition(surface);
            return fd;
        }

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
            return -EGL_BAD_ACCESS;
        }
        if (fourcc != import.Fourcc)
        {
            write.Dispose(); // the native copy completed, but contents are unusable
            return -EGL_BAD_ACCESS;
        }
        if (_angle.SwapBuffers(_angle.Display, surface.Handle) == 0)
        {
            write.Dispose(); // presentation failed after the actual copy completed
            return AngleError();
        }

        write.Publish();
        int fence = VirtualGpuSyncFile.CreateFenceFd(task, null);
        if (fence < 0) return -EGL_BAD_ALLOC;
        ReleaseAndroidAcquisition(surface);
        _logger.LogDebugDeferred("Host GL shared GPU transfer {Width}x{Height} pitch={Pitch}, acquire fence fd={Fd}",
            $"{width}{height}{import.Pitch}{fence}");
        return fence;
    }
}
