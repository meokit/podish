using System.Runtime.CompilerServices;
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
    private static Func<LoopbackNetNamespace, Func<bool>>? _tunnelFactory;
    private static Func<bool>? _tunnelService;
    private static readonly HashSet<HttpWaitRegistration> HttpWaiters = [];

    public static bool IsConfigured
    {
        get
        {
            lock (Sync)
            {
                return _armTimer != null
                       && _cancelTimer != null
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
        Action<int> armTimer,
        Action cancelTimer,
        Action<int> signalInterrupt,
        Func<int, int, int> waitForInterrupt,
        Func<int, int> pollInterrupt,
        Func<int, int> dispatchInput,
        Func<int, int> flushOutput,
        int irqTunnel = 0,
        Func<LoopbackNetNamespace, Func<bool>>? tunnelFactory = null)
    {
        lock (Sync)
        {
            _irqInputReady = irqInputReady;
            _irqOutputDrained = irqOutputDrained;
            _irqTimer = irqTimer;
            _irqSchedulerWake = irqSchedulerWake;
            _irqHttpRpc = irqHttpRpc;
            _irqTunnel = irqTunnel;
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

    public static void WaitForEvent(int timeoutMs)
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
        }

        if (armTimer == null
            || cancelTimer == null
            || signalInterrupt == null
            || waitForInterrupt == null
            || pollInterrupt == null
            || dispatchInput == null
            || flushOutput == null)
            throw new InvalidOperationException("Browser scheduler host bridge is not configured.");

        var mask = irqInputReady | irqOutputDrained | irqTimer | irqSchedulerWake | irqHttpRpc | irqTunnel;

        var ready = ProcessInterrupts(pollInterrupt(mask), irqInputReady, irqOutputDrained, irqHttpRpc,
            dispatchInput, flushOutput, signalInterrupt);
        // A bounded step before parking observes guest TX even without a host IRQ.
        // If it published work, return to the scheduler instead of sleeping over it.
        if (ServiceTunnel() || ready)
            return;

        if (timeoutMs >= 0)
            armTimer(timeoutMs);

        try
        {
            while (true)
            {
                var flags = waitForInterrupt(mask, -1);
                ready = ProcessInterrupts(flags, irqInputReady, irqOutputDrained, irqHttpRpc,
                    dispatchInput, flushOutput, signalInterrupt);
                if (ServiceTunnel() || ready)
                    return;
            }
        }
        finally
        {
            if (timeoutMs >= 0)
                cancelTimer();
        }
    }

    internal static bool PollPendingInterrupts(bool observeSchedulerWake = false)
    {
        Func<int, int>? poll;
        Func<int, int>? dispatchInput;
        Func<int, int>? flushOutput;
        Action<int>? signalInterrupt;
        int irqInputReady;
        int irqOutputDrained;
        int irqHttpRpc;
        int irqSchedulerWake;
        int irqTunnel;
        lock (Sync)
        {
            poll = _pollInterrupt;
            dispatchInput = _dispatchInput;
            flushOutput = _flushOutput;
            signalInterrupt = _signalInterrupt;
            irqInputReady = _irqInputReady;
            irqOutputDrained = _irqOutputDrained;
            // Preserve a completion IRQ until a waiter exists, as in the old
            // runnable-path HTTP poll. Timer/wake bits belong to the idle path.
            irqHttpRpc = HttpWaiters.Count != 0 ? _irqHttpRpc : 0;
            irqSchedulerWake = observeSchedulerWake ? _irqSchedulerWake : 0;
            irqTunnel = _tunnelService != null ? _irqTunnel : 0;
        }

        if (poll == null || dispatchInput == null || flushOutput == null || signalInterrupt == null)
            return false;

        var mask = irqInputReady | irqOutputDrained | irqHttpRpc | irqSchedulerWake | irqTunnel;
        var flags = poll(mask);
        ProcessInterrupts(flags, irqInputReady, irqOutputDrained, irqHttpRpc,
            dispatchInput, flushOutput, signalInterrupt);
        ServiceTunnel();
        return (flags & irqSchedulerWake) != 0;
    }

    private static void WakeHttpWaiters()
    {
        HttpWaitRegistration[] waiters;
        lock (Sync)
            waiters = [.. HttpWaiters];
        foreach (var waiter in waiters)
            waiter.Operation.TryComplete(WakeReason.IO);
    }

    public static IDisposable TrackHttpRequest(FiberTask task, IDisposable request)
    {
        if (task.TryEnterAsyncOperation(null, out var operation) && operation != null &&
            operation.TryAddRegistration(TaskAsyncRegistration.From(request)))
            return new HttpRequestRegistration(operation);
        request.Dispose();
        throw new OperationCanceledException();
    }

    public readonly struct HttpRpcWait(FiberTask task, int timeoutMs)
    {
        public Awaiter GetAwaiter() => new(task, timeoutMs);

        public readonly struct Awaiter(FiberTask task, int timeoutMs) : INotifyCompletion
        {
            private readonly FiberTask.WaitToken _token = task.BeginWaitToken();
            public bool IsCompleted => false;
            public WakeReason GetResult() => task.CompleteWaitToken(_token);

            public void OnCompleted(Action continuation)
            {
                if (!task.TryEnterAsyncOperation(_token, out var operation) || operation == null)
                    return;

                operation.TryInitialize(continuation);
                var waiter = new HttpWaitRegistration(operation);
                lock (Sync)
                    HttpWaiters.Add(waiter);

                if (!operation.TryAddRegistration(waiter)) return;
                if (timeoutMs >= 0)
                    operation.TryAddRegistration(TaskAsyncRegistration.From(
                        task.CommonKernel.ScheduleTimer(timeoutMs, () => operation.TryComplete(WakeReason.Timer))));
                task.ArmInterruptingSignalSafetyNet(_token, () => operation.TryComplete(WakeReason.Signal));
            }
        }
    }

    private sealed class HttpRequestRegistration(TaskAsyncOperationHandle operation) : IDisposable
    {
        public void Dispose() => operation.TryCompleteWithoutScheduling();
    }

    private sealed class HttpWaitRegistration(TaskAsyncOperationHandle operation) : ITaskAsyncRegistration
    {
        public TaskAsyncOperationHandle Operation => operation;
        public bool IsActive => operation.IsActive;
        public void Cancel() => Dispose();

        public void Dispose()
        {
            lock (Sync)
                HttpWaiters.Remove(this);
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
            WakeHttpWaiters();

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
