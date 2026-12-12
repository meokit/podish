using System.Buffers;
using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using System.Diagnostics;
using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Podish.Core.Graphics;

namespace Podish.Browser;

/// <summary>
/// One trusted shared ANGLE transport per browser scheduler. The managed gate
/// covers the entire checked ioctl, not just individual native commands.
/// </summary>
[SupportedOSPlatform("browser")]
internal sealed partial class BrowserAngleSyncTransport
{
    private const int ReadbackReady = 1;
    private const int ReadbackComplete = 2;
    private const int ReadbackSeedFallback = 3;
    private readonly KernelScheduler _scheduler;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly List<Cleanup> _resources = [];
    private bool _closing;
    private bool _failed;
    private readonly bool _tracePins;

    internal BrowserAngleSyncTransport(KernelScheduler scheduler)
    {
        _scheduler = scheduler;
        _tracePins = TraceSharedAnglePins();
        scheduler.ConfigureBrowserSynchronousHostRun(ShutdownAsync);
    }

    internal readonly record struct GuestAccess(FiberTask Task, VMAManager Memory)
    {
        internal GuestAccess(FiberTask task) : this(task, task.Process.Mem) { }
        internal bool IsLive => Task.CommonKernel.Running && !Task.IsRetiring && !Task.Exited && !Task.Process.MemoryReleased &&
            ReferenceEquals(Task.Process.Mem, Memory) && ReferenceEquals(Task.CPU.Owner, Task);
        internal void Check()
        {
            if (!IsLive) throw new GuestTransferException(Errno.EINTR);
        }
    }

    internal sealed class Lease(SemaphoreSlim gate) : IDisposable
    {
        private SemaphoreSlim? _gate = gate;
        public void Dispose() => Interlocked.Exchange(ref _gate, null)?.Release();
    }

    internal async ValueTask<Lease> EnterAsync()
    {
        await _gate.WaitAsync();
        return new Lease(_gate);
    }

    internal sealed class Cleanup(Func<ValueTask> dispose, bool session)
    {
        internal readonly Func<ValueTask> Dispose = dispose;
        internal readonly bool Session = session;
        internal bool Scheduled, Completed;
    }

    internal Cleanup RegisterCleanup(Func<ValueTask> dispose, bool session)
    {
        var item = new Cleanup(dispose, session);
        _resources.Add(item);
        return item;
    }

    // VFS Release stays synchronous, but native cleanup waits for the
    // transaction gate. Keep the resource object alive until it completes.
    internal void Release(Cleanup item)
    {
        if (item.Scheduled || item.Completed || _closing) return;
        item.Scheduled = true;
        if (!_scheduler.TryQueueCooperativeHostOperation(() => CleanupAsync(item)))
            item.Scheduled = false; // final drain owns it
    }

    private async ValueTask CleanupAsync(Cleanup item)
    {
        using var gate = await EnterAsync();
        if (item.Completed) return;
        try { await item.Dispose(); }
        finally
        {
            item.Completed = true;
            _resources.Remove(item);
        }
    }

    private async ValueTask ShutdownAsync()
    {
        _closing = true;
        // Session images and EGL contexts are released before gralloc files.
        // A file release during session disposal can leave another item for
        // this final drain: do not snapshot the registry once.
        while (_resources.Count != 0)
        {
            var item = _resources.FirstOrDefault(x => x.Session) ?? _resources[0];
            try { await CleanupAsync(item); }
            catch { _failed = true; }
        }
    }

    internal ValueTask<int> CallAsync(int op, int context, int draw, int read, uint[] args, byte[]? payload)
    {
        if (_failed) return ValueTask.FromResult(-(int)Errno.EIO);
        return ValueTask.FromResult(CallWorker(op, context, draw, read, args, payload));
    }

    private unsafe int CallWorker(int op, int context, int draw, int read, uint[] args, byte[]? payload)
    {
        fixed (uint* words = args)
        fixed (byte* bytes = payload)
            return CommandWorkerGles(op, context, draw, read, (nint)words, (nint)bytes, payload?.Length ?? 0);
    }

    internal async ValueTask<int?> CallResidentAsync(int op, int context, int draw, int read,
        uint[] args, GuestMemory guest, ulong address, int length)
    {
        if (_failed) return -(int)Errno.EIO;
        long pinStart = _tracePins ? Stopwatch.GetTimestamp() : 0;
        var lease = guest.TryPinResidentInput(address, length);
        if (lease == null) return null;
        double pinMs = _tracePins ? Stopwatch.GetElapsedTime(pinStart).TotalMilliseconds : 0;
        uint[] descriptors;
        try { descriptors = new uint[checked(lease.Segments.Count * 2)]; }
        catch (OutOfMemoryException) { lease.Dispose(); return null; }
        for (int i = 0; i < lease.Segments.Count; ++i)
        {
            descriptors[i * 2] = unchecked((uint)(nuint)lease.Segments[i].Pointer);
            descriptors[i * 2 + 1] = (uint)lease.Segments[i].Length;
        }
        // The managed global transaction gate and cooperative ioctl lifetime
        // remain owned across this await. Guest retirement cannot free the
        // file, context or external input.
        lease.MarkSubmitted();
        try
        {
            int token = SubmitResident(op, context, draw, read, args, descriptors, length);
            // Negative submit result guarantees that no request was posted.
            if (token == 0) throw new InvalidOperationException("Missing resident submission receipt.");
            int result = token < 0 ? token : PollResidentUpload(token);
            if (token > 0 && result == int.MinValue)
                result = await _scheduler.WaitSynchronousHostReply(() => PollResidentUpload(token));
            int segments = lease.Segments.Count;
            long releaseStart = _tracePins ? Stopwatch.GetTimestamp() : 0;
            lease.Complete();
            if (_tracePins)
            {
                try { ReportResidentPin(length, segments, pinMs, Stopwatch.GetElapsedTime(releaseStart).TotalMilliseconds); }
                catch (JSException) { /* Optional telemetry is not an upload failure. */ }
            }
            return result;
        }
        catch (Exception)
        {
            // An exception crossing the host boundary is not a reliable
            // cancellation acknowledgement. Fail closed; the whole browser
            // Worker must be discarded rather than freeing the backing.
            _failed = true;
            await Task.Delay(Timeout.Infinite);
            return -(int)Errno.EIO;
        }
    }

    // A GPU-ready receipt is not a write lease. Only a synchronous
    // scheduler-owned commit can publish a freshly qualified output run.
    internal async ValueTask<(int Result, bool Direct)> CallReadbackAsync(int op, int context, int draw, int read,
        uint[] args, byte[] payload, GuestMemory guest, ulong destination, VmArea? expectedArea)
    {
        if (_failed) return (-(int)Errno.EIO, false);
        // ANGLE can read or write this view until its terminal receipt.
        // A fixed scope confined to the submit import would end too soon.
        using var payloadPin = payload.AsMemory().Pin();
        try
        {
            int token = SubmitReadback(op, context, draw, read, args, payloadPin, payload.Length);
            if (token < 0) return (token, false);
            if (token == 0) throw new InvalidOperationException("Missing readback submission receipt.");
            int status = await ReadbackStatusAsync(token);
            if (status == ReadbackSeedFallback)
            {
                _scheduler.AssertSchedulerThread();
                bool seeded = false;
                try
                {
                    if (expectedArea == null ||
                        ReferenceEquals(guest.ResidentOutputArea(destination, payload.Length), expectedArea))
                    {
                        guest.Read(destination, payload);
                        seeded = true;
                    }
                }
                catch (GuestTransferException) { }
                if (DecideReadback(token, 0, 0, seeded) < 0)
                    throw new InvalidOperationException("Readback seed decision not accepted.");
                status = await ReadbackStatusAsync(token);
            }
            if (status == ReadbackReady)
            {
                _scheduler.AssertSchedulerThread();
                GuestMemory.PinnedResidentOutput? lease = null;
                uint[]? descriptors = null;
                try
                {
                    if (expectedArea != null)
                        lease = guest.TryPinResidentOutput(destination, payload.Length, expectedArea);
                    if (lease != null)
                    {
                        descriptors = new uint[checked(lease.Segments.Count * 2)];
                        for (int i = 0; i < lease.Segments.Count; ++i)
                        {
                            descriptors[i * 2] = unchecked((uint)(nuint)lease.Segments[i].Pointer);
                            descriptors[i * 2 + 1] = (uint)lease.Segments[i].Length;
                        }
                    }
                }
                catch (OutOfMemoryException) { lease?.Dispose(); lease = null; }
                catch (GuestTransferException) { lease?.Dispose(); lease = null; }
                int decision = -1;
                if (lease != null && descriptors != null)
                {
                    lease.MarkSubmitted();
                    // This import returns only after terminal acknowledgment,
                    // or a negative pre-post refusal. No managed await here.
                    try { decision = CommitReadback(token, descriptors); }
                    catch (Exception error)
                    {
                        // Do not let the scheduler run after uncertain
                        // external write acceptance, even while pinned.
                        Environment.FailFast("Unsettled synchronous GPU output commit.", error);
                        throw;
                    }
                    lease.Complete();
                }
                else lease?.Dispose();
                if (decision < 0)
                {
                    if (DecideReadback(token, 0, 0, true) < 0)
                        throw new InvalidOperationException("Readback decision not accepted.");
                    status = await ReadbackStatusAsync(token);
                }
                else status = PollReadback(token);
            }
            if (status != ReadbackComplete) throw new InvalidOperationException("No readback terminal receipt.");
            return FinishReadback(token);
        }
        catch (Exception)
        {
            // A trap at the host boundary is not a consumer receipt. Never
            // release a possibly live output run or continue this runtime.
            _failed = true;
            await Task.Delay(Timeout.Infinite);
            return (-(int)Errno.EIO, false);
        }
    }

    private ValueTask<int> ReadbackStatusAsync(int token)
    {
        int status = PollReadback(token);
        return status != int.MinValue ? ValueTask.FromResult(status) :
            _scheduler.WaitSynchronousHostReply(() => PollReadback(token));
    }

    private static unsafe int SubmitReadback(int op, int context, int draw, int read, uint[] args,
        MemoryHandle payloadPin, int length)
    {
        fixed (uint* words = args)
            return SubmitReadbackNative(op, context, draw, read, (nint)words, (nint)payloadPin.Pointer, length);
    }

    private static unsafe int CommitReadback(int token, uint[] descriptors)
    {
        fixed (uint* segments = descriptors)
            return DecideReadback(token, (nint)segments, descriptors.Length / 2, true);
    }

    private static unsafe (int Result, bool Direct) FinishReadback(int token)
    {
        int direct = 0;
        int result = FinishReadbackNative(token, (nint)(&direct));
        if (result == int.MinValue) throw new InvalidOperationException("Missing readback result.");
        return (result, direct != 0);
    }

    private static unsafe int SubmitResident(int op, int context, int draw, int read, uint[] args, uint[] descriptors, int length)
    {
        fixed (uint* words = args)
        fixed (uint* segments = descriptors)
            return SubmitResidentUpload(op, context, draw, read, (nint)words, (nint)segments, descriptors.Length / 2, length);
    }

    internal ValueTask<int> DisplayAsync(int op, int id, int first = 0, int second = 0)
    {
        if (_failed) return ValueTask.FromResult(-(int)Errno.EIO);
        try { return ValueTask.FromResult(CommandWorkerDisplay(op, id, first, second)); }
        catch (JSException) { _failed = true; return ValueTask.FromResult(-(int)Errno.EIO); }
    }

    internal ValueTask<int> SubmitFenceAsync(int op, int context, int draw, int read, int id = 0)
    {
        if (_failed) return ValueTask.FromResult(-(int)Errno.EIO);
        try { return ValueTask.FromResult(SubmitWorkerFence(op, context, draw, read, id)); }
        catch (JSException) { _failed = true; return ValueTask.FromResult(-(int)Errno.EIO); }
    }

    internal async ValueTask<int> WaitFenceAsync(int token)
    {
        try
        {
            int status = PollWorkerFence(token);
            if (status != 0) return status;
            return await _scheduler.WaitSynchronousHostReply(() =>
            {
                int result = PollWorkerFence(token);
                return result == 0 ? int.MinValue : result;
            }, periodic: true);
        }
        catch (JSException) { _failed = true; return -1; }
    }

    internal bool TrackFence(int token, GpuSubmissionCompletion completion) =>
        _scheduler.TryQueueCooperativeHostOperation(async () =>
        {
            int status = await WaitFenceAsync(token);
            completion.Complete(status == 1, retired: status == 1);
        });

    [JSImport("traceSharedAnglePins", "podish-worker.mjs")]
    private static partial bool TraceSharedAnglePins();
    [JSImport("reportResidentPin", "podish-worker.mjs")]
    private static partial void ReportResidentPin(int length, int segments, double pinMs, double releaseMs);
    [JSImport("commandAngleGles", "podish-worker.mjs")]
    private static partial int CommandWorkerGles(int op, int context, int draw, int read, nint args, nint payload, int length);
    [JSImport("commandAngleWebGpuDisplay", "podish-worker.mjs")]
    private static partial int CommandWorkerDisplay(int op, int id, int first, int second);
    [JSImport("submitAngleGpuFence", "podish-worker.mjs")]
    private static partial int SubmitWorkerFence(int op, int context, int draw, int read, int id);
    [JSImport("pollAngleGpuFence", "podish-worker.mjs")]
    private static partial int PollWorkerFence(int token);
    [JSImport("submitAngleReadback", "podish-worker.mjs")]
    private static partial int SubmitReadbackNative(int op, int context, int draw, int read, nint args, nint payload, int length);
    [JSImport("pollAngleReadback", "podish-worker.mjs")]
    private static partial int PollReadback(int token);
    [JSImport("decideAngleReadback", "podish-worker.mjs")]
    private static partial int DecideReadback(int token, nint descriptors, int count, bool seeded);
    [JSImport("finishAngleReadback", "podish-worker.mjs")]
    private static partial int FinishReadbackNative(int token, nint direct);
    [JSImport("submitAngleResidentUpload", "podish-worker.mjs")]
    private static partial int SubmitResidentUpload(int op, int context, int draw, int read, nint args, nint descriptors, int count, int length);
    [JSImport("pollAngleResidentUpload", "podish-worker.mjs")]
    private static partial int PollResidentUpload(int token);
}
