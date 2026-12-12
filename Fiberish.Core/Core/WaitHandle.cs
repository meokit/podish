using System.Runtime.CompilerServices;
using Fiberish.VFS;

namespace Fiberish.Core;

/// <summary>
///     A lightweight async coordination primitive owned by a single KernelScheduler.
///     Allows tasks (FiberTasks) to await events like I/O, timers, or process exit.
///     Replaces standard WaitHandle/ManualResetEvent for our cooperative scheduler.
/// </summary>
public class AsyncWaitQueue
{
    private readonly List<WaiterEntry> _drainBuffer = new();
    private readonly Lock _gate = new();
    private readonly List<WaiterEntry> _waiters = new();

    private bool _isSignaled;
    private long _nextWaiterId;
    private long _signalSequence;
    private KernelScheduler? _ownerScheduler;
    private readonly bool _urgent;
    internal bool Urgent => _urgent;
    private PollNotificationQueue? _pollNotifications;

    internal bool HasCheckpointWaiters
    {
        get
        {
            AssertSchedulerThread();
            lock (_gate)
                return _waiters.Any(waiter => !EpollCheckpointRegistrations.Includes(waiter.EpollOwner, waiter.PollTask)) ||
                    _pollNotifications?.HasCheckpointWork == true;
        }
    }

    internal bool HasCheckpointWaitersExcept(IReadOnlySet<FiberTask>? approved)
    {
        AssertSchedulerThread();
        lock (_gate)
            return _waiters.Where(waiter => waiter.Context != null && approved?.Contains(waiter.Context) == true)
                    .GroupBy(waiter => waiter.Context).Any(group => group.Count() > 1) ||
                _waiters.Any(waiter => !EpollCheckpointRegistrations.Includes(waiter.EpollOwner, waiter.PollTask) &&
                (waiter.Context == null || approved == null || !approved.Contains(waiter.Context))) ||
                _pollNotifications?.HasCheckpointWork == true;
    }

    internal void ValidateExclusivePipeReaderQueue()
    {
        lock (_gate)
            if (_pollNotifications?.HasCheckpointWork == true || _waiters.Any(waiter => !waiter.PipeReader))
                throw new InvalidDataException("Mixed pipe readiness waiters cannot be restored.");
    }

    internal int CheckpointPipeReaderOrdinal(FiberTask task)
    {
        lock (_gate)
        {
            if (_pollNotifications?.HasCheckpointWork == true || _waiters.Any(waiter => !waiter.PipeReader))
                throw new NotSupportedException("Mixed pipe readiness waiters cannot be checkpointed.");
            var index = _waiters.FindIndex(waiter => ReferenceEquals(waiter.PollTask, task));
            if (index < 0 || _waiters.Count(waiter => ReferenceEquals(waiter.PollTask, task)) != 1)
                throw new CheckpointNotQuiescentException("Pipe reader registration changed.");
            return index;
        }
    }

    internal int CheckpointPipeReaderCount
    {
        get
        {
            lock (_gate)
            {
                var count = _waiters.Count(waiter => waiter.PipeReader);
                if (count != 0 && (_waiters.Count != count || _pollNotifications?.HasCheckpointWork == true))
                    throw new NotSupportedException("Mixed pipe readiness waiters cannot be checkpointed.");
                return count;
            }
        }
    }

    internal IDisposable SubscribePoll(IReadyDispatcher dispatcher, Func<short, bool> notify,
        short interests, bool exclusive)
    {
        AssertSchedulerThread(dispatcher.Scheduler);
        if (dispatcher.Scheduler != null) AssertSchedulerOwnership(dispatcher.Scheduler);
        return (_pollNotifications ??= new PollNotificationQueue()).Subscribe(dispatcher, notify, interests, exclusive);
    }

    public AsyncWaitQueue(KernelScheduler ownerScheduler, bool urgent = false)
    {
        _ownerScheduler = ownerScheduler;
        _urgent = urgent;
    }

    public bool IsSignaled
    {
        get
        {
            AssertSchedulerThread();
            lock (_gate)
            {
                return _isSignaled;
            }
        }
    }

    public void Signal()
    {
        AssertSchedulerThread();
        List<WaiterEntry>? toWake = null;
        long signalSequence;
        lock (_gate)
        {
            _isSignaled = true;
            _signalSequence++;
            signalSequence = _signalSequence;
            toWake = _drainBuffer;
            toWake.Clear();
            for (var i = _waiters.Count - 1; i >= 0; i--)
            {
                var waiter = _waiters[i];
                if (waiter.RequiredSignalSequence > signalSequence)
                    continue;

                toWake.Add(waiter);
                _waiters.RemoveAt(i);
            }

        }

        foreach (var waiter in toWake)
            waiter.Schedule(_urgent);

        toWake.Clear();
        _pollNotifications?.Signal();
    }

    public void Reset()
    {
        AssertSchedulerThread();
        lock (_gate)
        {
            _isSignaled = false;
        }
    }

    internal void ResetForReuse(KernelScheduler ownerScheduler)
    {
        ownerScheduler.AssertSchedulerThread();
        lock (_gate)
        {
            _ownerScheduler = ownerScheduler;
            _isSignaled = false;
            _signalSequence = 0;
            _waiters.Clear();
        }
    }

    public WaitQueueAwaitable WaitAsync(FiberTask currentTask)
    {
        return new WaitQueueAwaitable(this, currentTask, false);
    }

    public WaitQueueAwaitable WaitInterruptiblyAsync(FiberTask currentTask)
    {
        return new WaitQueueAwaitable(this, currentTask, true);
    }

    public WaitQueueAwaitable WaitInterruptiblyAsync(FiberTask currentTask, int timeoutMs)
    {
        return new WaitQueueAwaitable(this, currentTask, true, timeoutMs);
    }

    // For compatibility with previous WaitHandle usage
    public void Set()
    {
        Signal();
    }

    public void Register(Action continuation, FiberTask context, FiberTask.WaitToken? token = null)
    {
        RegisterCancelable(continuation, context, token, context.CommonKernel);
    }

    public void Register(Action continuation, KernelScheduler scheduler)
    {
        RegisterCancelable(continuation, null, null, scheduler);
    }

    public IDisposable? RegisterCancelable(Action continuation, FiberTask context,
        FiberTask.WaitToken? token = null)
    {
        return RegisterCancelable(continuation, context, token, context.CommonKernel);
    }

    public IDisposable? RegisterCancelable(Action continuation, KernelScheduler scheduler)
    {
        return RegisterCancelable(continuation, null, null, scheduler);
    }

    public IDisposable? RegisterCancelableOnNextSignal(Action continuation, FiberTask context,
        FiberTask.WaitToken? token = null)
    {
        return RegisterCancelable(continuation, context, token, context.CommonKernel, wakeImmediatelyIfSignaled: false);
    }

    public IDisposable? RegisterCancelableOnNextSignal(Action continuation, KernelScheduler scheduler)
    {
        return RegisterCancelable(continuation, null, null, scheduler, wakeImmediatelyIfSignaled: false);
    }

    // Single-queue operation callbacks only settle their operation and enqueue the
    // actual await continuation. For urgent IPC avoid enqueueing that intermediate callback.
    internal IDisposable? RegisterOperation(Action complete, FiberTask task, FiberTask.WaitToken token) =>
        RegisterCancelable(complete, task, token, task.CommonKernel, completeInline: _urgent);

    private IDisposable? RegisterCancelable(Action continuation, FiberTask? context, FiberTask.WaitToken? token,
        KernelScheduler scheduler, bool wakeImmediatelyIfSignaled = true, bool completeInline = false)
    {
        AssertSchedulerThread(scheduler);
        lock (_gate)
        {
            AssertSchedulerOwnership(scheduler);

            if (_isSignaled && wakeImmediatelyIfSignaled)
            {
                ScheduleContinuationWithWaitReason(scheduler, continuation, context, token, _urgent);
                return NoopRegistration.Instance;
            }

            var id = ++_nextWaiterId;
            var requiredSignalSequence = wakeImmediatelyIfSignaled ? 0 : _signalSequence + 1;
            _waiters.Add(new WaiterEntry(id, continuation, context, token, scheduler, requiredSignalSequence, completeInline, EpollCheckpointRegistrations.RegisteringOwner, EpollCheckpointRegistrations.RegisteringPollTask, EpollCheckpointRegistrations.RegisteringPipeRead));
            return new WaitRegistration(this, id);
        }
    }

    private static void ScheduleContinuationWithWaitReason(
        KernelScheduler scheduler,
        Action continuation,
        FiberTask? context,
        FiberTask.WaitToken? token, bool urgent)
    {
        if (context == null || token == null || token.Value.Owner == null)
        {
            if (context != null)
            {
                scheduler.NoteInteractiveWake(context);
                scheduler.ScheduleContinuation(continuation, context, urgent);
            }
            else
                scheduler.Schedule(continuation, context, urgent);
            return;
        }

        scheduler.WakeTask(context, token.Value, WakeReason.Event, continuation, urgent);
    }

    private void Unregister(long id)
    {
        AssertSchedulerThread();
        lock (_gate)
        {
            var idx = _waiters.FindIndex(x => x.Id == id);
            if (idx >= 0) _waiters.RemoveAt(idx);
        }
    }

    private void AssertSchedulerThread(KernelScheduler? schedulerHint = null, [CallerMemberName] string? caller = null)
    {
        var scheduler = schedulerHint ?? _ownerScheduler;
        if (scheduler == null) return;
        scheduler.AssertSchedulerThread(caller);
    }

    private void AssertSchedulerOwnership(KernelScheduler schedulerHint)
    {
        if (_ownerScheduler == null)
            _ownerScheduler = schedulerHint;
        else if (!ReferenceEquals(_ownerScheduler, schedulerHint))
            throw new InvalidOperationException(
                "AsyncWaitQueue is bound to a different KernelScheduler instance.");
    }

    // Support for GetAwaiter directly on the instance (like Task)
    private sealed class NoopRegistration : IDisposable
    {
        public static readonly NoopRegistration Instance = new();

        public void Dispose()
        {
        }
    }

    private sealed class WaitRegistration : IDisposable
    {
        private readonly long _id;
        private AsyncWaitQueue? _owner;

        public WaitRegistration(AsyncWaitQueue owner, long id)
        {
            _owner = owner;
            _id = id;
        }

        public void Dispose()
        {
            var owner = Interlocked.Exchange(ref _owner, null);
            owner?.Unregister(_id);
        }
    }

    private readonly struct WaiterEntry
    {
        public WaiterEntry(long id, Action continuation, FiberTask? context, FiberTask.WaitToken? token,
            KernelScheduler scheduler, long requiredSignalSequence, bool completeInline, EpollInode? epollOwner, FiberTask? pollTask, bool pipeReader)
        {
            EpollOwner = epollOwner;
            PollTask = pollTask;
            PipeReader = pipeReader;
            Id = id;
            Continuation = continuation;
            Context = context;
            Token = token;
            Scheduler = scheduler;
            RequiredSignalSequence = requiredSignalSequence;
            CompleteInline = completeInline;
        }

        internal EpollInode? EpollOwner { get; }
        internal FiberTask? PollTask { get; }
        internal bool PipeReader { get; }
        public long Id { get; }
        public Action Continuation { get; }
        public FiberTask? Context { get; }
        public FiberTask.WaitToken? Token { get; }
        public long RequiredSignalSequence { get; }
        public KernelScheduler Scheduler { get; }
        private bool CompleteInline { get; }

        public void Schedule(bool urgent)
        {
            if (CompleteInline)
            {
                Continuation();
                return;
            }
            ScheduleContinuationWithWaitReason(Scheduler, Continuation, Context, Token, urgent);
        }
    }
}

public readonly struct WaitQueueAwaitable
{
    private readonly AsyncWaitQueue _queue;
    private readonly FiberTask _currentTask;
    private readonly bool _interruptOnSignals;
    private readonly int? _timeoutMs;

    public WaitQueueAwaitable(AsyncWaitQueue queue, FiberTask currentTask, bool interruptOnSignals,
        int? timeoutMs = null)
    {
        _queue = queue;
        _currentTask = currentTask;
        _interruptOnSignals = interruptOnSignals;
        _timeoutMs = timeoutMs;
    }

    public WaitQueueAwaiter GetAwaiter()
    {
        return new WaitQueueAwaiter(_queue, _currentTask, _interruptOnSignals, _timeoutMs);
    }
}

public readonly struct WaitQueueAwaiter : INotifyCompletion
{
    private readonly AsyncWaitQueue _queue;
    private readonly FiberTask _currentTask;
    private readonly bool _interruptOnSignals;
    private readonly int? _timeoutMs;
    private readonly FiberTask.WaitToken _token;

    public WaitQueueAwaiter(AsyncWaitQueue queue, FiberTask currentTask, bool interruptOnSignals,
        int? timeoutMs = null)
    {
        _queue = queue;
        _currentTask = currentTask;
        _interruptOnSignals = interruptOnSignals;
        _timeoutMs = timeoutMs;
        _token = currentTask.BeginWaitToken();
    }

    public bool IsCompleted => _queue.IsSignaled;

    public void OnCompleted(Action continuation)
    {
        var currentTask = _currentTask;
        if (!currentTask.TryEnterAsyncOperation(_token, out var operation) || operation == null)
            return;

        var state = new QueueWaitOperation(continuation, operation, _queue.Urgent);
        state.TryRegister(_queue.RegisterOperation(state.OnQueueSignaled, currentTask, _token));
        if (_timeoutMs is { } timeoutMs)
            state.TryRegister(currentTask.CommonKernel.ScheduleTimer(timeoutMs, state.OnTimeout));
        if (_interruptOnSignals)
            currentTask.ArmInterruptingSignalSafetyNet(_token, state.OnSignal);
        else
            currentTask.ArmSignalSafetyNet(_token, state.OnSignal);
    }

    public AwaitResult GetResult()
    {
        var task = _currentTask;
        var reason = task.CompleteWaitToken(_token);
        if (reason == WakeReason.Timer) return AwaitResult.TimedOut;
        if (reason != WakeReason.Event && reason != WakeReason.None) return AwaitResult.Interrupted;
        return AwaitResult.Completed;
    }

    private sealed class QueueWaitOperation
    {
        private readonly TaskAsyncOperationHandle _operation;
        private readonly bool _urgent;

        public QueueWaitOperation(Action continuation, TaskAsyncOperationHandle operation, bool urgent)
        {
            _operation = operation;
            _urgent = urgent;
            _operation.TryInitialize(continuation);
        }

        public void TryRegister(object? registration)
        {
            _operation.TryAddRegistration(TaskAsyncRegistration.From(registration));
        }

        public void OnQueueSignaled()
        {
            _operation.TryComplete(WakeReason.Event, _urgent);
        }

        public void OnSignal()
        {
            _operation.TryComplete(WakeReason.Signal);
        }

        public void OnTimeout()
        {
            _operation.TryComplete(WakeReason.Timer);
        }
    }
}

public static class SchedulerUtils
{
    public static SelectAwaitable WaitAny(FiberTask currentTask, params AsyncWaitQueue[] queues)
    {
        return new SelectAwaitable(queues, currentTask);
    }
}

public readonly struct SelectAwaitable
{
    private readonly AsyncWaitQueue[] _queues;
    private readonly FiberTask _currentTask;

    public SelectAwaitable(AsyncWaitQueue[] queues, FiberTask currentTask)
    {
        _queues = queues;
        _currentTask = currentTask;
    }

    public SelectAwaiter GetAwaiter()
    {
        return new SelectAwaiter(_queues, _currentTask);
    }
}

public readonly struct SelectAwaiter : INotifyCompletion
{
    private readonly AsyncWaitQueue[] _queues;
    private readonly FiberTask _currentTask;
    private readonly FiberTask.WaitToken _token;

    public SelectAwaiter(AsyncWaitQueue[] queues, FiberTask currentTask)
    {
        _queues = queues;
        _currentTask = currentTask;
        _token = currentTask.BeginWaitToken();
    }

    public bool IsCompleted
    {
        get
        {
            foreach (var q in _queues)
                if (q.IsSignaled)
                    return true;
            return false;
        }
    }

    public void OnCompleted(Action continuation)
    {
        var currentTask = _currentTask;
        if (!currentTask.TryEnterAsyncOperation(_token, out var operation) || operation == null)
            return;

        var state = new SelectWaitOperation(currentTask, continuation, operation);
        foreach (var q in _queues)
            state.TryRegister(q.RegisterCancelable(state.OnQueueSignaled, currentTask, _token));
        currentTask.ArmSignalSafetyNet(_token, state.OnSignal);
    }

    public AwaitResult GetResult()
    {
        var task = _currentTask;
        var reason = task.CompleteWaitToken(_token);
        if (reason != WakeReason.Event && reason != WakeReason.None) return AwaitResult.Interrupted;
        return AwaitResult.Completed;
    }

    private sealed class SelectWaitOperation
    {
        private readonly TaskAsyncOperationHandle _operation;

        public SelectWaitOperation(FiberTask task, Action continuation, TaskAsyncOperationHandle operation)
        {
            _operation = operation;
            _operation.TryInitialize(continuation);
        }

        public void TryRegister(IDisposable? registration)
        {
            _operation.TryAddRegistration(TaskAsyncRegistration.From(registration));
        }

        public void OnQueueSignaled()
        {
            _operation.TryComplete(WakeReason.Event);
        }

        public void OnSignal()
        {
            _operation.TryComplete(WakeReason.Signal);
        }
    }
}

/// <summary>
///     Awaitable for waiting on child process state changes.
///     Used by wait4() to avoid busy-polling.
/// </summary>
public readonly struct ChildStateAwaitable
{
    private readonly Process _parent;
    private readonly int _targetPid; // -1=any, 0=same pgid, >0=specific, <-1=pgid
    private readonly bool _wantStopped;
    private readonly bool _wantContinued;
    private readonly bool _wantExited;
    private readonly uint _options;
    private readonly KernelScheduler _scheduler;
    private readonly FiberTask _task;

    public ChildStateAwaitable(Process parent, FiberTask task, int targetPid, bool wantStopped = true,
        bool wantContinued = true, bool wantExited = true, uint options = 0)
    {
        _parent = parent;
        _targetPid = targetPid;
        _wantStopped = wantStopped;
        _wantContinued = wantContinued;
        _wantExited = wantExited;
        _options = options;
        _scheduler = task.CommonKernel;
        _task = task;
    }

    public ChildStateAwaiter GetAwaiter()
    {
        return new ChildStateAwaiter(_parent, _targetPid, _wantStopped, _wantContinued, _wantExited, _options,
            _scheduler, _task);
    }

    public readonly struct ChildStateAwaiter : INotifyCompletion
    {
        private readonly Process _parent;
        private readonly int _targetPid;
        private readonly bool _wantStopped;
        private readonly bool _wantContinued;
        private readonly bool _wantExited;
        private readonly uint _options;
        private readonly KernelScheduler _scheduler;
        private readonly FiberTask _task;
        private readonly FiberTask.WaitToken _token;

        public ChildStateAwaiter(Process parent, int targetPid, bool wantStopped, bool wantContinued,
            bool wantExited, uint options, KernelScheduler scheduler, FiberTask task)
        {
            _parent = parent;
            _targetPid = targetPid;
            _wantStopped = wantStopped;
            _wantContinued = wantContinued;
            _wantExited = wantExited;
            _options = options;
            _scheduler = scheduler;
            _task = task;
            _token = task.BeginWaitToken();
        }

        public bool IsCompleted
        {
            get
            {
                if (_parent.PtraceChildren is { } traces)
                    foreach (var trace in traces.Values)
                        if (trace.Waitable && trace.Matches(_task, _targetPid, (_options & 0x20000000) != 0) &&
                            (trace.Exited ? _wantExited : _wantStopped))
                            return true;

                // Check if any matching child already has a waitable state
                foreach (var childPid in _parent.Children)
                {
                    var childProc = _scheduler.GetProcess(childPid);
                    if (childProc == null) continue;
                    if (!MatchesTarget(childPid, childProc)) continue;
                    if ((_wantExited && childProc.State == ProcessState.Zombie && childProc.PtraceExit == null) ||
                        (_wantStopped && childProc.HasWaitableStop &&
                         !Fiberish.Syscalls.SyscallManager.IsPtraceWaitChild(_task, childPid, _options)) ||
                        (_wantContinued && childProc.HasWaitableContinue))
                        return true;
                }

                return false;
            }
        }

        public void OnCompleted(Action continuation)
        {
            if (!_task.TryEnterAsyncOperation(_token, out var operation) || operation == null)
                return;

            var state = new ChildStateOperation(_task, continuation, operation);

            // Register on all matching children's StateChangeEvent queues
            // Only register on events that are NOT yet signaled to avoid duplicate scheduling
            var registered = false;

            foreach (var childPid in _parent.Children)
            {
                var childProc = _scheduler.GetProcess(childPid);
                if (childProc == null) continue;
                if (!MatchesTarget(childPid, childProc)) continue;

                // Child state notifications are edge-triggered in wait* semantics.
                // Clear stale sticky state so we can register for the next transition.
                if (childProc.StateChangeEvent.IsSignaled) childProc.StateChangeEvent.Reset();
                state.TryRegister(childProc.StateChangeEvent.RegisterCancelable(state.OnChildStateChanged, _scheduler));
                registered = true;
            }

            if (_parent.PtraceWaitEvent is { } ptraceWait)
                foreach (var trace in _parent.PtraceChildren!.Values)
                {
                    if (!trace.Matches(_task, _targetPid, (_options & 0x20000000) != 0)) continue;
                    if (ptraceWait.IsSignaled) ptraceWait.Reset();
                    state.TryRegister(ptraceWait.RegisterCancelable(state.OnChildStateChanged, _scheduler));
                    registered = true;
                    break;
                }

            // If no registrations happened (all events already signaled), schedule immediately
            if (!registered)
            {
                state.OnChildStateChanged();
                return; // already scheduled, no need for safety net
            }

            // wait4/waitid should only be interrupted by signals that would actually
            // break the wait. Default-ignored signals like SIGCHLD/SIGWINCH should
            // not wake the wait just to force a rescan.
            _task.ArmInterruptingSignalSafetyNet(_token, state.OnSignal);
        }

        public AwaitResult GetResult()
        {
            var reason = _task.CompleteWaitToken(_token);
            if (reason != WakeReason.Event && reason != WakeReason.None) return AwaitResult.Interrupted;

            return AwaitResult.Completed;
        }

        private bool MatchesTarget(int childPid, Process childProc)
        {
            if (_targetPid == -1) return true;
            if (_targetPid > 0) return childPid == _targetPid;
            if (_targetPid == 0) return childProc.PGID == _parent.PGID;
            return childProc.PGID == -_targetPid;
        }

        private sealed class ChildStateOperation
        {
            private readonly TaskAsyncOperationHandle _operation;

            public ChildStateOperation(FiberTask task, Action continuation, TaskAsyncOperationHandle operation)
            {
                _operation = operation;
                _operation.TryInitialize(continuation);
            }

            public void TryRegister(IDisposable? registration)
            {
                _operation.TryAddRegistration(TaskAsyncRegistration.From(registration));
            }

            public void OnChildStateChanged()
            {
                _operation.TryComplete(WakeReason.Event);
            }

            public void OnSignal()
            {
                _operation.TryComplete(WakeReason.Signal);
            }
        }
    }
}
