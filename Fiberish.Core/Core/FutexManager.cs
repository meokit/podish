using Fiberish.Native;

namespace Fiberish.Core;

internal enum WaiterCompletionState : byte
{
    Pending,
    Completed,
    Canceled
}

public class Waiter
{
    private Action? _successCallback;
    private int _completionState;

    internal Waiter(FutexKey key)
    {
        Key = key;
    }

    internal FiberTask? PiTask { get; set; }
    internal bool AcquiredPi { get; set; }
    internal FutexKey Key { get; set; }
    internal bool CheckpointSupported { get; set; } = true;
    internal long? CheckpointRealtimeDeadlineNs { get; set; }
    internal long? CheckpointMonotonicDeadlineNs { get; set; }
    internal uint BitsetMask { get; init; } = LinuxConstants.FUTEX_BITSET_MATCH_ANY;
    internal ulong Ticket { get; init; }
    internal bool IsCompleted => Volatile.Read(ref _completionState) != (int)WaiterCompletionState.Pending;
    internal bool Result => Volatile.Read(ref _completionState) == (int)WaiterCompletionState.Completed;

    internal void BindSuccessCallback(Action callback)
    {
        var state = (WaiterCompletionState)Volatile.Read(ref _completionState);
        if (state == WaiterCompletionState.Completed)
        {
            callback();
            return;
        }

        if (state == WaiterCompletionState.Canceled)
            return;

        _successCallback = callback;
        state = (WaiterCompletionState)Volatile.Read(ref _completionState);
        if (state == WaiterCompletionState.Completed)
            Interlocked.Exchange(ref _successCallback, null)?.Invoke();
        else if (state == WaiterCompletionState.Canceled)
            _ = Interlocked.Exchange(ref _successCallback, null);
    }

    internal bool TryComplete()
    {
        if (Interlocked.CompareExchange(ref _completionState, (int)WaiterCompletionState.Completed,
                (int)WaiterCompletionState.Pending) != (int)WaiterCompletionState.Pending)
            return false;

        Interlocked.Exchange(ref _successCallback, null)?.Invoke();
        return true;
    }

    internal bool TryCancel()
    {
        if (Interlocked.CompareExchange(ref _completionState, (int)WaiterCompletionState.Canceled,
                (int)WaiterCompletionState.Pending) != (int)WaiterCompletionState.Pending)
            return false;

        _ = Interlocked.Exchange(ref _successCallback, null);
        return true;
    }
}

public partial class FutexManager
{

    internal ITaskAsyncRegistration CreateWaitRegistration(FutexKey key, Waiter waiter)
    {
        return new WaitRegistration(this, waiter);
    }

    internal void CancelWait(FutexKey key, Waiter waiter)
    {
        CancelWait(waiter);
    }

    private sealed class WaitRegistration : ITaskAsyncRegistration
    {
        private readonly FutexManager _manager;
        private Waiter? _waiter;

        public WaitRegistration(FutexManager manager, Waiter waiter)
        {
            _manager = manager;
            _waiter = waiter;
        }

        public bool IsActive => _waiter != null;

        public void Cancel()
        {
            var waiter = Interlocked.Exchange(ref _waiter, null);
            if (waiter == null) return;
            _manager.CancelWait(waiter);
        }

        public void Dispose()
        {
            Cancel();
        }
    }
}
