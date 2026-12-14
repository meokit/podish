#if PODISH_BROWSER_SYNC
namespace Fiberish.Core;

public partial class KernelScheduler
{
    private static KernelScheduler? _browserSliceOwner;
    private ExecutionContext? _browserSliceContext;
    private int _browserSliceBudget;
    private bool _browserCheckpointPaused;
    private long _browserCheckpointMonotonicNs;

    public void SetBrowserCheckpointPaused(bool paused)
    {
        if (_browserCheckpointPaused == paused) return;
        _browserCheckpointPaused = paused;
        if (paused)
        {
            _browserCheckpointMonotonicNs = GuestMonotonicNanoseconds;
            _sw.Stop();
        }
        else
        {
            RebaseGuestMonotonic(_browserCheckpointMonotonicNs);
            _sw.Start();
        }
    }
    private SliceResult _browserSliceResult;
    private bool _browserSliceStarted;
#if PODISH_BOOT_PROFILE
    private BootProfile? _browserBootProfile;
#endif
#if FIBER_AARCH64_SMP || FIBER_I386_SMP
    private GuestVirtualCpus? _browserVirtualCpus;
#endif

    public static int RunBrowserSlice(int milliseconds)
    {
        var owner = _browserSliceOwner ?? throw new InvalidOperationException("No active Browser scheduler.");
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(milliseconds);
        if (owner._browserCheckpointPaused) return (int)SliceResult.Yield;
        owner._browserSliceBudget = milliseconds;
        if (owner._browserSliceContext is { } context)
            ExecutionContext.Run(context, static state => ((KernelScheduler)state!).RunBrowserSliceCore(), owner);
        else
            owner.RunBrowserSliceCore();
        return (int)owner._browserSliceResult;
    }

    private void RunBrowserSliceCore() =>
        _browserSliceResult = RunLoop(-1, pollBrowserHost: true, sliceMs: _browserSliceBudget);

    internal async ValueTask RunBrowserAsync()
    {
        if (_synchronousRunDepth != 0 || _browserSliceOwner != null)
            throw new InvalidOperationException("A Browser scheduler already owns this worker.");

        _browserSliceContext = ExecutionContext.Capture();
        _browserSliceResult = SliceResult.Yield;
        _browserSliceOwner = this;
        Interlocked.Increment(ref _synchronousRunDepth);
        try
        {
            await BrowserSchedulerHostBridge.RunSlicesAsync();
            if (_browserSliceResult != SliceResult.Completed)
                throw new InvalidOperationException("The Browser scheduler driver ended before guest completion.");
        }
        finally
        {
            _browserSliceOwner = null;
            _browserSliceContext = null;
            _browserSliceStarted = false;
#if PODISH_BOOT_PROFILE
            _browserBootProfile = null;
#endif
#if FIBER_AARCH64_SMP || FIBER_I386_SMP
            _browserVirtualCpus?.Dispose();
            _browserVirtualCpus = null;
#if FIBER_AARCH64_SMP
            BrowserServices?.Report();
#endif
            ReleaseGuestRoundStop();
#endif
            Interlocked.Decrement(ref _synchronousRunDepth);
        }
    }
}
#endif
