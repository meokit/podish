using Microsoft.Extensions.Logging;

namespace Fiberish.Core;

public partial class KernelScheduler
{
    private Func<Task>? _configuredBrowserYield;
    private Func<int, int, Task<int>>? _configuredBrowserWait;
    private Func<ValueTask>? _configuredBrowserShutdown;

    public bool HasConfiguredBrowserRun => _configuredBrowserYield != null;

    // Trusted host configuration only, before guest dispatch starts.
    public void ConfigureBrowserCooperativeRun(Func<Task> yieldToHost,
        Func<int, int, Task<int>> waitForInterrupt, Func<ValueTask> shutdown)
    {
        ArgumentNullException.ThrowIfNull(yieldToHost);
        ArgumentNullException.ThrowIfNull(waitForInterrupt);
        ArgumentNullException.ThrowIfNull(shutdown);
        if (!OperatingSystem.IsBrowser() || HasConfiguredBrowserRun || _runActive != 0 || _synchronousRunDepth != 0)
            throw new InvalidOperationException("Browser cooperative run configuration is unavailable.");
        _configuredBrowserYield = yieldToHost;
        _configuredBrowserWait = waitForInterrupt;
        _configuredBrowserShutdown = shutdown;
    }

    public async ValueTask RunConfiguredBrowserAsync()
    {
        if (_configuredBrowserYield == null || _configuredBrowserWait == null || _configuredBrowserShutdown == null)
            throw new InvalidOperationException("No configured browser run.");
        try
        {
            await RunBrowserCooperativeAsync(_configuredBrowserYield, _configuredBrowserWait);
        }
        finally
        {
            // A failed host pump is not proof that in-flight native work
            // ended. If even the emergency drain below could not run,
            // never return to managed container teardown; a new Worker is
            // required. Normal stop drains and returns without this path.
            if (_cooperativeHostOperations != 0)
            {
                Logger.LogCritical("Unable to drain cooperative host operations; discard the browser Worker.");
                await Task.Delay(Timeout.Infinite);
            }
            await _configuredBrowserShutdown();
        }
    }

    // A synchronous VFS release or a submitted GPU fence can outlive
    // the caller. Track actual settlement under the scheduler-wide
    // context and include it in the shutdown drain.
    public bool TryQueueCooperativeHostOperation(Func<ValueTask> cleanup)
    {
        ArgumentNullException.ThrowIfNull(cleanup);
        if (!_cooperativeBrowserRun) return false;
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
