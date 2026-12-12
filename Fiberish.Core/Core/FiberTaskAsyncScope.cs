namespace Fiberish.Core;

internal interface ITaskAsyncRegistration : IDisposable
{
    bool IsActive { get; }
    void Cancel();
}

internal static class TaskAsyncRegistration
{
    public static ITaskAsyncRegistration? From(object? registration)
    {
        return registration switch
        {
            null => null,
            ITaskAsyncRegistration asyncRegistration => asyncRegistration,
            Timer timer => new TimerAsyncRegistration(timer),
            IDisposable disposable => new DisposableAsyncRegistration(disposable),
            _ => null
        };
    }

    private sealed class DisposableAsyncRegistration : ITaskAsyncRegistration
    {
        private IDisposable? _registration;

        public DisposableAsyncRegistration(IDisposable registration)
        {
            _registration = registration;
        }

        public bool IsActive => _registration != null;

        public void Cancel()
        {
            Dispose();
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref _registration, null)?.Dispose();
        }
    }

    private sealed class TimerAsyncRegistration : ITaskAsyncRegistration
    {
        private Timer? _timer;

        public TimerAsyncRegistration(Timer timer)
        {
            _timer = timer;
        }

        public bool IsActive => _timer is { Canceled: false };

        public void Cancel()
        {
            var timer = _timer;
            if (timer == null) return;
            timer.Cancel();
        }

        public void Dispose()
        {
            var timer = Interlocked.Exchange(ref _timer, null);
            timer?.Cancel();
        }
    }
}

internal sealed class FiberTaskAsyncScope
{
    private readonly Lock _gate = new();
    private readonly Dictionary<int, TaskAsyncOperationHandle> _operations = [];
    private readonly FiberTask _task;
    private bool _finalizeQueued;
    private int _nextOperationId;
    private AsyncScopeState _state;

    public FiberTaskAsyncScope(FiberTask task)
    {
        _task = task;
    }

    internal bool IsCheckpointQuiescent
    {
        get { lock (_gate) return _state == AsyncScopeState.Open && _operations.Count == 0; }
    }

    internal bool HasOnlyCheckpointOperation(TaskAsyncOperationHandle operation)
    {
        lock (_gate) return _state == AsyncScopeState.Open && _operations.Count == 1 &&
            _operations.TryGetValue(operation.OperationId, out var existing) && ReferenceEquals(existing, operation);
    }

    internal (string State, int OperationCount, bool ContainsOperation) CheckpointDiagnostics(TaskAsyncOperationHandle? operation)
    {
        lock (_gate)
            return (_state.ToString(), _operations.Count, operation != null &&
                _operations.TryGetValue(operation.OperationId, out var current) && ReferenceEquals(current, operation));
    }

    public bool IsClosing
    {
        get
        {
            lock (_gate)
            {
                return _state != AsyncScopeState.Open;
            }
        }
    }

    public bool TryEnter(FiberTask.WaitToken? token, out TaskAsyncOperationHandle? handle)
    {
        lock (_gate)
        {
            if (_state != AsyncScopeState.Open)
            {
                handle = null;
                return false;
            }

            var id = ++_nextOperationId;
            handle = new TaskAsyncOperationHandle(this, _task, id, token);
            _operations.Add(id, handle);
            return true;
        }
    }

    public void Close()
    {
        List<TaskAsyncOperationHandle>? snapshot = null;
        lock (_gate)
        {
            if (_state != AsyncScopeState.Open) return;
            _state = AsyncScopeState.Closing;
            if (_operations.Count > 0)
                snapshot = _operations.Values.ToList();
        }

        if (snapshot != null)
            foreach (var operation in snapshot)
                operation.CancelFromScope();

        TryQueueFinalizer();
    }

    public bool TryFinalizeTaskRetirement()
    {
        lock (_gate)
        {
            if (_state != AsyncScopeState.Closing || _operations.Count != 0)
                return false;

            _state = AsyncScopeState.Closed;
            return true;
        }
    }

    internal void OnOperationCompleted(TaskAsyncOperationHandle operation)
    {
        lock (_gate)
        {
            _operations.Remove(operation.OperationId);
        }

        TryQueueFinalizer();
    }

    internal bool IsTaskClosing()
    {
        lock (_gate)
        {
            return _state != AsyncScopeState.Open;
        }
    }

    private void TryQueueFinalizer()
    {
        lock (_gate)
        {
            if (_state != AsyncScopeState.Closing || _operations.Count != 0 || _finalizeQueued)
                return;

            _finalizeQueued = true;
        }

        _task.CommonKernel.Schedule(SchedulerWorkItem.FinalizeTaskRetirement(_task));
    }

    private enum AsyncScopeState
    {
        Open,
        Closing,
        Closed
    }
}

internal sealed class TaskAsyncOperationHandle
{
    private readonly Lock _gate = new();
    private ITaskAsyncRegistration? _firstRegistration;
    private ITaskAsyncRegistration? _secondRegistration;
    private List<ITaskAsyncRegistration>? _additionalRegistrations;
    private readonly FiberTaskAsyncScope _scope;
    private readonly FiberTask _task;
    private Action? _continuation;
    private int _state;

    public TaskAsyncOperationHandle(FiberTaskAsyncScope scope, FiberTask task, int operationId,
        FiberTask.WaitToken? token)
    {
        _scope = scope;
        _task = task;
        OperationId = operationId;
        Token = token;
    }

    public int OperationId { get; }
    public FiberTask.WaitToken? Token { get; }
    public bool IsActive => Volatile.Read(ref _state) == 0;
    internal int CheckpointOperationState => Volatile.Read(ref _state);

    public bool TryInitialize(Action continuation)
    {
        if (!IsActive) return false;
        _continuation = continuation;
        return true;
    }

    public bool TryAddRegistration(ITaskAsyncRegistration? registration)
    {
        if (registration == null)
            return true;

        lock (_gate)
        {
            if (!IsActive || _scope.IsTaskClosing())
            {
                registration.Cancel();
                registration.Dispose();
                return false;
            }

            if (_firstRegistration == null)
                _firstRegistration = registration;
            else if (_secondRegistration == null)
                _secondRegistration = registration;
            else
                (_additionalRegistrations ??= []).Add(registration);
            return true;
        }
    }

    internal void CompleteByEvent() => TryComplete(WakeReason.Event);
    internal void CompleteBySignal() => TryComplete(WakeReason.Signal);
    internal void CompleteByTimer() => TryComplete(WakeReason.Timer);

    public bool TryComplete(WakeReason? reason, bool urgent = false)
    {
        if (Interlocked.CompareExchange(ref _state, 1, 0) != 0)
            return false;

        var continuation = _continuation;
        CancelRegistrations();

        if (!_scope.IsTaskClosing() && continuation != null)
        {
            if (reason.HasValue && Token.HasValue &&
                _task.TrySetWaitReason(Token.Value, reason.Value, false) && urgent &&
                _task.CommonKernel.IsSchedulerThread)
                _task.CommonKernel.NoteInteractiveWake(_task);

            _task.CommonKernel.ScheduleContinuation(continuation, _task, urgent);
        }

        CompleteCore();
        return true;
    }

    public bool TryCompleteWithoutScheduling()
    {
        if (Interlocked.CompareExchange(ref _state, 1, 0) != 0)
            return false;

        CancelRegistrations();
        CompleteCore();
        return true;
    }

    public void CancelFromScope()
    {
        if (Interlocked.Exchange(ref _state, 2) != 0)
            return;

        CancelRegistrations();
        CompleteCore();
    }

    public void Cancel()
    {
        CancelFromScope();
    }

    public bool TryRun(Action action)
    {
        if (Interlocked.CompareExchange(ref _state, 1, 0) != 0)
            return false;

        CancelRegistrations();
        if (!_scope.IsTaskClosing())
            action();
        CompleteCore();
        return true;
    }

    private void CancelRegistrations()
    {
        ITaskAsyncRegistration? first;
        ITaskAsyncRegistration? second;
        List<ITaskAsyncRegistration>? additional;
        lock (_gate)
        {
            first = _firstRegistration;
            second = _secondRegistration;
            additional = _additionalRegistrations;
            _firstRegistration = null;
            _secondRegistration = null;
            _additionalRegistrations = null;
        }

        // Detach the registrations once and release them in insertion order,
        // outside the lock. The terminal state prevents additional writes.
        CancelRegistration(first);
        CancelRegistration(second);
        if (additional != null)
            foreach (var registration in additional)
                CancelRegistration(registration);
    }

    private static void CancelRegistration(ITaskAsyncRegistration? registration)
    {
        if (registration == null) return;
        registration.Cancel();
        registration.Dispose();
    }

    private void CompleteCore()
    {
        _continuation = null;
        _scope.OnOperationCompleted(this);
    }
}
