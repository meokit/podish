using System.Runtime.CompilerServices;
#if PODISH_BOOT_PROFILE
using System.Diagnostics;
#endif
using Fiberish.Core.Net;

namespace Fiberish.Core;

public static class BrowserSchedulerHostBridge
{
    private const int PacketBudget = 128;
    private static readonly Lock Sync = new();
    private static Action<int>? _armTimer;
    private static Action? _cancelTimer;
    private static Action<int>? _signalInterrupt;
    private static Func<int, int, int>? _waitForInterrupt;
    private static Func<int, int>? _pollInterrupt;
    private static Func<int, int>? _dispatchInput;
    private static Func<int, int>? _flushOutput;
    private static int _irqInputReady;
    private static int _irqOutputDrained;
    private static int _irqTimer;
    private static int _irqSchedulerWake;
    private static int _irqHttpRpc;
    private static int _irqTunnel;
    private static int _irqJitReady;
    private static bool _nativeWaitTimeout;
    private static Func<LoopbackNetNamespace, Func<bool>>? _tunnelFactory;
    private static Func<bool>? _tunnelService;
    private static readonly HashSet<HostIoWaitRegistration> HostIoWaiters = [];

    public static bool IsConfigured
    {
        get
        {
            lock (Sync)
            {
                return (_nativeWaitTimeout || (_armTimer != null && _cancelTimer != null))
                       && _signalInterrupt != null
                       && _waitForInterrupt != null
                       && _pollInterrupt != null
                       && _dispatchInput != null
                       && _flushOutput != null;
            }
        }
    }

    public static void Configure(
        int irqInputReady,
        int irqOutputDrained,
        int irqTimer,
        int irqSchedulerWake,
        int irqHttpRpc,
        Action<int>? armTimer,
        Action? cancelTimer,
        Action<int> signalInterrupt,
        Func<int, int, int> waitForInterrupt,
        Func<int, int> pollInterrupt,
        Func<int, int> dispatchInput,
        Func<int, int> flushOutput,
        int irqTunnel = 0,
        Func<LoopbackNetNamespace, Func<bool>>? tunnelFactory = null,
        int irqJitReady = 0)
    {
        lock (Sync)
        {
            _irqInputReady = irqInputReady;
            _irqOutputDrained = irqOutputDrained;
            _irqTimer = irqTimer;
            _irqSchedulerWake = irqSchedulerWake;
            _irqHttpRpc = irqHttpRpc;
            _irqTunnel = irqTunnel;
            _irqJitReady = irqJitReady;
            _nativeWaitTimeout = false;
            _tunnelFactory = tunnelFactory;
            _armTimer = armTimer;
            _cancelTimer = cancelTimer;
            _signalInterrupt = signalInterrupt;
            _waitForInterrupt = waitForInterrupt;
            _pollInterrupt = pollInterrupt;
            _dispatchInput = dispatchInput;
            _flushOutput = flushOutput;
        }
    }

    // Native memory.atomic.wait32 supports a deadline directly. The
    // Qualification hosts may provide a JS timer instead.
    public static void EnableNativeWaitTimeout()
    {
        lock (Sync) _nativeWaitTimeout = true;
    }

#if PODISH_BROWSER_SYNC
    private static Func<Task>? _runSlices;
    public static void ConfigureSliceRunner(Func<Task> runner) => _runSlices = runner;
    internal static Task RunSlicesAsync() =>
        (_runSlices ?? throw new InvalidOperationException("The Browser slice runner is not configured."))();
#endif

    // Exactly one guest owner per Browser worker; the registration is released
    // before the container namespace is destroyed.
    public static IDisposable AttachTunnel(LoopbackNetNamespace ns)
    {
        lock (Sync)
        {
            if (_tunnelService != null || _tunnelFactory == null || _irqTunnel == 0)
                throw new InvalidOperationException("Browser tunnel owner is unavailable.");
            var service = _tunnelFactory(ns);
            _tunnelService = service;
            return new TunnelRegistration(service);
        }
    }

    private sealed class TunnelRegistration(Func<bool> service) : IDisposable
    {
        public void Dispose()
        {
            lock (Sync)
                if (ReferenceEquals(_tunnelService, service))
                    _tunnelService = null;
        }
    }

    private static bool ServiceTunnel()
    {
        Func<bool>? service;
        lock (Sync) service = _tunnelService;
        return service?.Invoke() ?? false;
    }

    public static void SignalSchedulerWake()
    {
        Action<int>? signalInterrupt;
        int irqSchedulerWake;
        lock (Sync)
        {
            signalInterrupt = _signalInterrupt;
            irqSchedulerWake = _irqSchedulerWake;
        }

        if (irqSchedulerWake != 0)
            signalInterrupt?.Invoke(irqSchedulerWake);
    }

#if PODISH_BOOT_PROFILE
    private sealed class WaitProfileEntry
    {
        internal long Count, Ticks, MaxTicks;
    }
    private static readonly Dictionary<(string Source, int Flags), WaitProfileEntry> WaitProfile = [];

    internal static string TakeWaitProfile()
    {
        lock (Sync)
        {
            var text = string.Join(",", WaitProfile.OrderByDescending(p => p.Value.Ticks)
                .Select(p => $"{p.Key.Source}:0x{p.Key.Flags:x}={p.Value.Count}/" +
                             $"{p.Value.Ticks * 1000.0 / Stopwatch.Frequency:F1}/" +
                             $"{p.Value.MaxTicks * 1000.0 / Stopwatch.Frequency:F1}"));
            WaitProfile.Clear();
            return text;
        }
    }
#endif

    private static int WaitInterruptProfiled(Func<int, int, int> wait, int mask, int timeoutMs, string source)
    {
#if PODISH_BOOT_PROFILE
        long started = Stopwatch.GetTimestamp();
        int flags = wait(mask, timeoutMs);
        long duration = Stopwatch.GetTimestamp() - started;
        lock (Sync)
        {
            if (!WaitProfile.TryGetValue((source, flags), out var stat))
                WaitProfile[(source, flags)] = stat = new WaitProfileEntry();
            stat.Count++;
            stat.Ticks += duration;
            stat.MaxTicks = Math.Max(stat.MaxTicks, duration);
        }
        return flags;
#else
        return wait(mask, timeoutMs);
#endif
    }

    public static void WaitForEvent(int timeoutMs, string source = "host")
    {
        Action<int>? armTimer;
        Action? cancelTimer;
        Action<int>? signalInterrupt;
        Func<int, int, int>? waitForInterrupt;
        Func<int, int>? pollInterrupt;
        Func<int, int>? dispatchInput;
        Func<int, int>? flushOutput;
        int irqInputReady;
        int irqOutputDrained;
        int irqTimer;
        int irqSchedulerWake;
        int irqHttpRpc;
        int irqTunnel;
        int irqJitReady;
        bool nativeWaitTimeout;

        lock (Sync)
        {
            armTimer = _armTimer;
            cancelTimer = _cancelTimer;
            signalInterrupt = _signalInterrupt;
            waitForInterrupt = _waitForInterrupt;
            pollInterrupt = _pollInterrupt;
            dispatchInput = _dispatchInput;
            flushOutput = _flushOutput;
            irqInputReady = _irqInputReady;
            irqOutputDrained = _irqOutputDrained;
            irqTimer = _irqTimer;
            irqSchedulerWake = _irqSchedulerWake;
            irqHttpRpc = _irqHttpRpc;
            irqTunnel = _tunnelService != null ? _irqTunnel : 0;
            irqJitReady = _irqJitReady;
            nativeWaitTimeout = _nativeWaitTimeout;
        }

        if ((!nativeWaitTimeout && (armTimer == null || cancelTimer == null))
            || signalInterrupt == null
            || waitForInterrupt == null
            || pollInterrupt == null
            || dispatchInput == null
            || flushOutput == null)
            throw new InvalidOperationException("Browser scheduler host bridge is not configured.");

        var mask = irqInputReady | irqOutputDrained | irqTimer | irqSchedulerWake | irqHttpRpc | irqTunnel | irqJitReady;

        var ready = ProcessInterrupts(pollInterrupt(mask), irqInputReady, irqOutputDrained, irqHttpRpc,
            dispatchInput, flushOutput, signalInterrupt);
        // A bounded step before parking observes guest TX even without a host IRQ.
        // If it published work, return to the scheduler instead of sleeping over it.
        if (ServiceTunnel() || ready)
            return;

        if (nativeWaitTimeout)
        {
            // The timeout is a real native wait deadline, not a second
            // page timer/IRQ round trip. A matching notification still wins.
            var start = Environment.TickCount64;
            while (true)
            {
                int remaining = timeoutMs < 0 ? -1
                    : (int)Math.Max(0, timeoutMs - (Environment.TickCount64 - start));
                var flags = WaitInterruptProfiled(waitForInterrupt, mask, remaining, source);
                if (flags == 0) return;
                ready = ProcessInterrupts(flags, irqInputReady, irqOutputDrained, irqHttpRpc,
                    dispatchInput, flushOutput, signalInterrupt);
                if (ServiceTunnel() || ready) return;
            }
        }

        if (timeoutMs >= 0)
            armTimer!(timeoutMs);
        try
        {
            while (true)
            {
                var flags = WaitInterruptProfiled(waitForInterrupt, mask, -1, source);
                ready = ProcessInterrupts(flags, irqInputReady, irqOutputDrained, irqHttpRpc,
                    dispatchInput, flushOutput, signalInterrupt);
                if (ServiceTunnel() || ready)
                    return;
            }
        }
        finally
        {
            if (timeoutMs >= 0)
                cancelTimer!();
        }
    }

    private static int RunnableInterruptMaskLocked(bool observeSchedulerWake)
    {
        // Preserve a completion IRQ until a waiter exists, as in the old
        // runnable-path HTTP poll. Timer/wake bits belong to the idle path.
        var mask = _irqInputReady | _irqOutputDrained;
        if (HostIoWaiters.Count != 0) mask |= _irqHttpRpc;
        if (observeSchedulerWake) mask |= _irqSchedulerWake;
        if (_tunnelService != null) mask |= _irqTunnel;
        return mask;
    }

    internal static int RunnableInterruptMask(bool observeSchedulerWake = false)
    {
        lock (Sync)
            return RunnableInterruptMaskLocked(observeSchedulerWake);
    }

    internal static bool PollPendingInterrupts(bool observeSchedulerWake = false)
    {
        Func<int, int>? poll;
        Func<int, int>? dispatchInput;
        Func<int, int>? flushOutput;
        Action<int>? signalInterrupt;
        int mask;
        int irqInputReady;
        int irqOutputDrained;
        int irqHttpRpc;
        int irqSchedulerWake;
        lock (Sync)
        {
            poll = _pollInterrupt;
            dispatchInput = _dispatchInput;
            flushOutput = _flushOutput;
            signalInterrupt = _signalInterrupt;
            mask = RunnableInterruptMaskLocked(observeSchedulerWake);
            irqInputReady = mask & _irqInputReady;
            irqOutputDrained = mask & _irqOutputDrained;
            irqHttpRpc = mask & _irqHttpRpc;
            irqSchedulerWake = mask & _irqSchedulerWake;
        }

        if (poll == null || dispatchInput == null || flushOutput == null || signalInterrupt == null)
            return false;

        var flags = poll(mask);
        ProcessInterrupts(flags, irqInputReady, irqOutputDrained, irqHttpRpc,
            dispatchInput, flushOutput, signalInterrupt);
        ServiceTunnel();
        return (flags & irqSchedulerWake) != 0;
    }

    internal static void WakeHostIoWaiters() => WakeHostIoWaiters(null);

    internal static void WakeHostIoWaiters(KernelScheduler? scheduler)
    {
        HostIoWaitRegistration[] waiters;
        lock (Sync)
            waiters = [.. HostIoWaiters];
        foreach (var waiter in waiters)
            if (scheduler == null || ReferenceEquals(waiter.Scheduler, scheduler))
                waiter.Operation.TryComplete(WakeReason.IO);
    }

    public static IDisposable TrackHostIoRequest(FiberTask task, IDisposable request)
    {
        if (task.TryEnterAsyncOperation(null, out var operation) && operation != null &&
            operation.TryAddRegistration(TaskAsyncRegistration.From(request)))
            return new HostIoRequestRegistration(operation);
        request.Dispose();
        throw new OperationCanceledException();
    }

    public readonly struct HostIoWait(FiberTask task, int timeoutMs, bool interruptible = true)
    {
        public Awaiter GetAwaiter() => new(task, timeoutMs, interruptible);

        public readonly struct Awaiter(FiberTask task, int timeoutMs, bool interruptible) : INotifyCompletion
        {
            private readonly FiberTask.WaitToken _token = task.BeginWaitToken();
            public bool IsCompleted => false;
            public WakeReason GetResult() => task.CompleteWaitToken(_token);

            public void OnCompleted(Action continuation)
            {
                if (!task.TryEnterAsyncOperation(_token, out var operation) || operation == null)
                    return;

                operation.TryInitialize(continuation);
                var waiter = new HostIoWaitRegistration(task.CommonKernel, operation);
                lock (Sync)
                    HostIoWaiters.Add(waiter);

                if (!operation.TryAddRegistration(waiter)) return;
                if (timeoutMs >= 0)
                    operation.TryAddRegistration(TaskAsyncRegistration.From(
                        task.CommonKernel.ScheduleTimer(timeoutMs, () => operation.TryComplete(WakeReason.Timer))));
                if (interruptible) task.ArmInterruptingSignalSafetyNet(_token, () => operation.TryComplete(WakeReason.Signal));
            }
        }
    }

    private sealed class HostIoRequestRegistration(TaskAsyncOperationHandle operation) : IDisposable
    {
        public void Dispose() => operation.TryCompleteWithoutScheduling();
    }

    private sealed class HostIoWaitRegistration(KernelScheduler scheduler, TaskAsyncOperationHandle operation) : ITaskAsyncRegistration
    {
        public KernelScheduler Scheduler => scheduler;
        public TaskAsyncOperationHandle Operation => operation;
        public bool IsActive => operation.IsActive;
        public void Cancel() => Dispose();

        public void Dispose()
        {
            lock (Sync)
                HostIoWaiters.Remove(this);
        }
    }

    private static bool ProcessInterrupts(
        int flags,
        int irqInputReady,
        int irqOutputDrained,
        int irqHttpRpc,
        Func<int, int> dispatchInput,
        Func<int, int> flushOutput,
        Action<int> signalInterrupt)
    {
        if (flags == 0)
            return false;

        if ((flags & irqHttpRpc) != 0)
            WakeHostIoWaiters();

        // Taking a SAB IRQ clears a coalesced bit, not a packet count.
        // If a bounded batch was exhausted, arrange another scheduler turn
        // even if the producer never signals again.
        var retry = 0;
        if ((flags & irqInputReady) != 0 && dispatchInput(PacketBudget) == PacketBudget)
            retry |= irqInputReady;

        if ((flags & irqOutputDrained) != 0 && flushOutput(PacketBudget) == PacketBudget)
            retry |= irqOutputDrained;

        if (retry != 0)
            signalInterrupt(retry);

        return true;
    }
}
