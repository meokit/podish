using System.Threading.Tasks.Sources;
using Fiberish.Native;

using Fiberish.Syscalls;

namespace Fiberish.Core;

public partial class FiberTask
{
    private SimpleSyscallWaitSource? _simpleSyscallWait;

    internal bool TryWaitFutex(Waiter waiter, ITaskAsyncRegistration registration, int? timeoutMs,
        out ValueTask<int> result)
    {
        return (_simpleSyscallWait ??= new SimpleSyscallWaitSource(this))
            .TryStart(waiter, registration, timeoutMs, default, out result);
    }

    internal bool TrySleepSyscall(int timeoutMs, SyscallManager.SleepSyscallCompletion sleep,
        out ValueTask<int> result)
    {
        return (_simpleSyscallWait ??= new SimpleSyscallWaitSource(this))
            .TryStart(null, null, timeoutMs, sleep, out result);
    }

    // One ordinary blocking syscall at a time per guest thread. The value-task
    // source and its continuation are reusable, while registrations still own
    // their original operation handles so a delayed signal/timer cannot act on
    // the next syscall. Other awaiters retain their existing general path.
    private sealed class SimpleSyscallWaitSource(FiberTask task) : IValueTaskSource<int>
    {
        private ManualResetValueTaskSourceCore<int> _source;
        private WaitToken _token;
        private Waiter? _waiter;
        private SyscallManager.SleepSyscallCompletion _sleep;
        private TaskAsyncOperationHandle? _operation;
        private Action? _resume;
        private bool _busy;

        internal bool TryStart(Waiter? waiter, ITaskAsyncRegistration? registration, int? timeoutMs,
            SyscallManager.SleepSyscallCompletion sleep, out ValueTask<int> result)
        {
            result = default;
            if (_busy || task.IsRetiring || waiter is { IsCompleted: true }) return false;

            var token = task.BeginWaitToken();
            if (!task.TryEnterAsyncOperation(token, out var operation) || operation == null)
            {
                task.CompleteWaitToken(token);
                return false;
            }

            _source.Reset();
            _busy = true;
            _token = token;
            _waiter = waiter;
            _sleep = sleep;
            _operation = operation;
            result = new ValueTask<int>(this, _source.Version);
            try
            {
                if (!operation.TryInitialize(_resume ??= Resume) || !operation.TryAddRegistration(registration))
                    return true;

                waiter?.BindSuccessCallback(operation.CompleteByEvent);
                if (timeoutMs is { } timeout && operation.IsActive)
                {
                    var timer = task.CommonKernel.ScheduleTimer(timeout, operation.CompleteByTimer);
                    operation.TryAddRegistration(TaskAsyncRegistration.From(timer));
                }

                if (operation.IsActive)
                    task.ArmInterruptingSignalSafetyNet(token, operation.CompleteBySignal);
            }
            catch
            {
                operation.Cancel();
                registration?.Cancel();
                task.CompleteWaitToken(token);
                Clear();
                throw;
            }

            return true;
        }

        private void Resume()
        {
            int result;
            try
            {
                var reason = task.CompleteWaitToken(_token);
                result = _waiter is { } waiter
                    ? waiter.Result ? 0 : reason == WakeReason.Timer ? -(int)Errno.ETIMEDOUT : -(int)Errno.ERESTARTSYS
                    : _sleep.Complete(reason == WakeReason.Timer || reason == WakeReason.None);
            }
            catch (Exception error)
            {
                _source.SetException(error);
                return;
            }

            _source.SetResult(result);
        }

        internal bool CancelForRetirement()
        {
            if (!_busy) return false;
            _operation?.Cancel();
            task.CompleteWaitToken(_token);
            Clear();
            _source.Reset(); // Release the unconsumed continuation; this task cannot resume.
            return true;
        }

        private void Clear()
        {
            _busy = false;
            _token = default;
            _waiter = null;
            _operation = null;
            _sleep = default;
        }

        public int GetResult(short token)
        {
            // An invalid or premature consumer must not release the active slot.
            if (token != _source.Version || _source.GetStatus(token) == ValueTaskSourceStatus.Pending)
                return _source.GetResult(token);
            try
            {
                return _source.GetResult(token);
            }
            finally
            {
                Clear();
            }
        }

        public ValueTaskSourceStatus GetStatus(short token) => _source.GetStatus(token);
        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
            _source.OnCompleted(continuation, state, token, flags);
    }
}
