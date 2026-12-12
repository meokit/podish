using Microsoft.Extensions.Logging;

namespace Fiberish.Core;

public partial class KernelScheduler
{
    private Func<ValueTask>? _configuredBrowserShutdown;

    public bool HasConfiguredBrowserRun => _configuredBrowserShutdown != null;

    private readonly List<SynchronousHostReply> _synchronousHostReplies = [];
    private sealed record SynchronousHostReply(Func<int> Poll, TaskCompletionSource<int> Result, bool Periodic);
    private const int SynchronousHostIdleMs = 10;
    private long _nextSynchronousHostPoll;
    private int _synchronousHostWaitMs = SynchronousHostIdleMs;
    private bool HasSynchronousHostReplies => _synchronousHostReplies.Count != 0;
    private bool HasPendingHostCallbackWork => _events.Reader.TryPeek(out _) || _urgentEvents.Reader.TryPeek(out _);

    // No JS Promise or host event-loop turn is required to complete a
    // reply. The scheduler owns the continuation and observes only the
    // trusted consumer's terminal receipt.
    public void ConfigureBrowserSynchronousHostRun(Func<ValueTask> shutdown)
    {
        ArgumentNullException.ThrowIfNull(shutdown);
        if (!OperatingSystem.IsBrowser() || HasConfiguredBrowserRun || _synchronousRunDepth != 0)
            throw new InvalidOperationException("Browser synchronous host run configuration is unavailable.");
        _configuredBrowserShutdown = shutdown;
    }

    public ValueTask<int> WaitSynchronousHostReply(Func<int> poll, bool periodic = false)
    {
        AssertSchedulerThread();
        if (!_synchronousBrowserHostRun || _cooperativeHostOperations == 0)
            throw new InvalidOperationException("No owned host reply operation.");
        var result = new TaskCompletionSource<int>();
        _synchronousHostReplies.Add(new SynchronousHostReply(poll, result, periodic));
        // Recheck at the first safe point even if the IRQ arrived before
        // registration or was consumed by an unrelated synchronous wait.
        _nextSynchronousHostPoll = 0;
        if (periodic) _synchronousHostWaitMs = 1;
        return new ValueTask<int>(result.Task);
    }

    private void PollSynchronousHostReplies()
    {
        // Snapshot count; completion can synchronously enqueue another
        // request. Remove before invoking managed continuations.
        for (int i = _synchronousHostReplies.Count - 1; i >= 0; i--)
        {
            var reply = _synchronousHostReplies[i];
            int status = reply.Poll();
            if (status == int.MinValue) continue;
            _synchronousHostReplies.RemoveAt(i);
            reply.Result.SetResult(status);
        }
        _synchronousHostWaitMs = _synchronousHostReplies.Any(x => x.Periodic) ? 1 : SynchronousHostIdleMs;
        _nextSynchronousHostPoll = _sw.ElapsedMilliseconds + _synchronousHostWaitMs;
    }

    private void DrainSynchronousHostReplies()
    {
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(_synchronizationContext);
        try
        {
            Running = false;
            while (_cooperativeHostOperations != 0)
            {
                _isInsideRunLoop = true;
                PollSynchronousHostReplies();
                DrainEventsWithBudget(int.MaxValue);
                if (_cooperativeHostOperations == 0) break;
                _isInsideRunLoop = false;
                if (!HasPendingHostCallbackWork)
                    BrowserSchedulerHostBridge.WaitForEvent(_synchronousHostWaitMs, "host-drain");
            }
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
    }
    public async ValueTask RunConfiguredBrowserAsync()
    {
        if (_configuredBrowserShutdown == null)
            throw new InvalidOperationException("No configured browser run.");
        _synchronousBrowserHostRun = true;
        try
        {
            await RunBrowserAsync();
        }
        finally
        {
            try { DrainSynchronousHostReplies(); }
            catch (Exception error)
            {
                // Failed pump is not proof of host settlement.
                Logger.LogCritical(error, "Synchronous host drain failed; discard browser Worker.");
                await Task.Delay(Timeout.Infinite);
            }
            _synchronousBrowserHostRun = false;
            await _configuredBrowserShutdown();
        }
    }

    // A synchronous VFS release or a submitted GPU fence can outlive
    // the caller. Track actual settlement under the scheduler-wide
    // context and include it in the shutdown drain.
    public bool TryQueueCooperativeHostOperation(Func<ValueTask> cleanup)
    {
        ArgumentNullException.ThrowIfNull(cleanup);
        if (!OwnsBrowserHostOperations) return false;
        AssertSchedulerThread();
        BeginCooperativeHostOperation();
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(_synchronizationContext);
        try { _ = RunCleanupAsync(); }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
        return true;

        async Task RunCleanupAsync()
        {
            try { await cleanup(); }
            catch (Exception error) { Logger.LogError(error, "Cooperative host operation failed."); }
            finally { EndCooperativeHostOperation(); }
        }
    }
}
