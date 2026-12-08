using System.Runtime.InteropServices;
using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Podish.Core.Graphics;

namespace Podish.Browser;

/// <summary>
/// One trusted static ANGLE transport per browser scheduler. The managed gate
/// covers the entire checked ioctl, not just individual native commands.
/// </summary>
[SupportedOSPlatform("browser")]
internal sealed partial class BrowserAngleStaticTransport
{
    private readonly KernelScheduler _scheduler;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly List<Cleanup> _resources = [];
    private bool _closing;
    private bool _failed;

    internal BrowserAngleStaticTransport(KernelScheduler scheduler)
    {
        _scheduler = scheduler;
        scheduler.ConfigureBrowserCooperativeRun(YieldHost, HostWait, ShutdownAsync);
    }

    internal static bool IsSelected() => IsStaticAngleTransport();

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
        try { await CloseStaticAngleHost(_failed); }
        catch { _failed = true; }
    }

    internal ValueTask<int> CallAsync(int op, int context, int draw, int read, uint[] args, byte[]? payload)
    {
        if (_failed) return ValueTask.FromResult(-(int)Errno.EIO);
        if (op == GlesOp.GlGetError && (payload == null || payload.Length == 0))
        {
            try
            {
                int result = CommandStaticGetError(context, draw, read);
                if (result != int.MinValue) return ValueTask.FromResult(result);
            }
            catch (JSException)
            {
                _failed = true;
                return ValueTask.FromResult(-(int)Errno.EIO);
            }
        }
        return CallPinnedAsync(op, context, draw, read, args, payload);
    }

    private async ValueTask<int> CallPinnedAsync(int op, int context, int draw, int read, uint[] args, byte[]? payload)
    {
        GCHandle words = default, bytes = default;
        try
        {
            words = GCHandle.Alloc(args, GCHandleType.Pinned);
            if (payload is { Length: > 0 }) bytes = GCHandle.Alloc(payload, GCHandleType.Pinned);
            return await CommandStaticGles(op, context, draw, read, words.AddrOfPinnedObject(),
                bytes.IsAllocated ? bytes.AddrOfPinnedObject() : 0, payload?.Length ?? 0);
        }
        catch (JSException)
        {
            _failed = true;
            return -(int)Errno.EIO;
        }
        finally
        {
            if (bytes.IsAllocated) bytes.Free();
            if (words.IsAllocated) words.Free();
        }
    }

    internal async ValueTask<int> DisplayAsync(int op, int id, int first = 0, int second = 0)
    {
        if (_failed) return -(int)Errno.EIO;
        try { return await CommandStaticDisplay(op, id, first, second); }
        catch (JSException) { _failed = true; return -(int)Errno.EIO; }
    }

    internal async ValueTask<int> SubmitFenceAsync(int op, int context, int draw, int read, int id = 0)
    {
        if (_failed) return -(int)Errno.EIO;
        try { return await SubmitStaticFence(op, context, draw, read, id); }
        catch (JSException) { _failed = true; return -(int)Errno.EIO; }
    }

    internal async ValueTask<int> WaitFenceAsync(int token)
    {
        try { return await WaitStaticFence(token); }
        catch (JSException) { _failed = true; return -1; }
    }

    internal bool TrackFence(int token, GpuSubmissionCompletion completion) =>
        _scheduler.TryQueueCooperativeHostOperation(async () =>
        {
            int status = await WaitFenceAsync(token);
            completion.Complete(status == 1, retired: status == 1);
        });

    [JSImport("isStaticAngleTransport", "podish-worker.mjs")]
    private static partial bool IsStaticAngleTransport();
    [JSImport("yieldHost", "podish-worker.mjs")]
    private static partial Task YieldHost();
    [JSImport("waitForInterrupt", "podish-worker.mjs")]
    private static partial Task<int> HostWait(int mask, int timeout);
    [JSImport("commandStaticGles", "podish-worker.mjs")]
    private static partial Task<int> CommandStaticGles(int op, int context, int draw, int read, nint args, nint payload, int length);
    [JSImport("commandStaticGetError", "podish-worker.mjs")]
    private static partial int CommandStaticGetError(int context, int draw, int read);
    [JSImport("commandStaticDisplay", "podish-worker.mjs")]
    private static partial Task<int> CommandStaticDisplay(int op, int id, int first, int second);
    [JSImport("submitStaticFence", "podish-worker.mjs")]
    private static partial Task<int> SubmitStaticFence(int op, int context, int draw, int read, int id);
    [JSImport("waitStaticFence", "podish-worker.mjs")]
    private static partial Task<int> WaitStaticFence(int token);
    [JSImport("closeStaticAngleHost", "podish-worker.mjs")]
    private static partial Task CloseStaticAngleHost(bool failed);
}
