using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Threading.Tasks.Sources;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.Syscalls;
using Fiberish.X86.Native;
using Xunit;

namespace Fiberish.Tests.Core;

public class SyscallParkRaceTests
{
    private static readonly TimeSpan WorkerTimeout = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PendingSyscall_OldCachedCallback_DoesNotConsumeWithheldNextSource(bool wide)
    {
        var p = new PendingTask(600 + (wide ? 1 : 0), 610 + (wide ? 1 : 0), wide);
        var first = new ControlledSource(wide);
        var second = new ControlledSource(wide);
        var resultA = wide ? 0x112233445566L : 0x11223344L;
        var resultB = wide ? 0x123456789abcL : 0x22334455L;

        p.Install(first);
        first.SetResult(resultA);
        Assert.Equal(0, first.GetResultCount);
        Assert.Equal(0UL, ObservedResult(p.Engine, wide));
        _ = DrainSchedulerEvents(p.Scheduler);
        Assert.Equal(1, first.GetResultCount);
        Assert.Null(p.Task.PendingSyscall);
        AssertResult(p.Engine, wide, resultA);
        Assert.Same(p.Task, TryDequeueTask(p.Scheduler));
        Assert.Null(TryDequeueTask(p.Scheduler));
        Assert.False(p.Task.IsReadyQueued);

        p.Task.Status = FiberTaskStatus.Waiting;
        p.Task.ExecutionMode = TaskExecutionMode.WaitingAsyncSyscall;
        p.Install(second);
        second.CompleteWithheld(resultB);
        Assert.Equal(0, second.GetResultCount);

        // The cached callback from the first wait now runs after the second
        // source registered, while the second source is complete but has not
        // delivered its own notification.
        first.InvokeStaleContinuation();
        _ = DrainSchedulerEvents(p.Scheduler);
        Assert.Equal(1, first.GetResultCount);
        Assert.Equal(0, second.GetResultCount);
        Assert.NotNull(p.Task.PendingSyscall);
        AssertResult(p.Engine, wide, resultA);
        Assert.Null(TryDequeueTask(p.Scheduler));
        Assert.False(p.Task.IsReadyQueued);
        Assert.Equal(FiberTaskStatus.Waiting, p.Task.Status);

        second.ReleaseNotification();
        Assert.Equal(0, second.GetResultCount);
        AssertResult(p.Engine, wide, resultA);
        _ = DrainSchedulerEvents(p.Scheduler);
        Assert.Equal(1, second.GetResultCount);
        Assert.Equal(1, first.GetResultCount);
        Assert.Null(p.Task.PendingSyscall);
        AssertResult(p.Engine, wide, resultB);
        Assert.Same(p.Task, TryDequeueTask(p.Scheduler));
        Assert.Null(TryDequeueTask(p.Scheduler));
        Assert.False(p.Task.IsReadyQueued);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 1)]
    [InlineData(false, 2)]
    [InlineData(false, 3)]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    [InlineData(true, 2)]
    [InlineData(true, 3)]
    public void PendingSyscall_CompletionAroundRegistration_DeliversOnceOnScheduler(bool wide, int timing)
    {
        var p = new PendingTask(620 + timing * 2 + (wide ? 1 : 0), 630 + timing * 2 + (wide ? 1 : 0), wide);
        var source = new ControlledSource(wide);
        var result = wide ? 0x123456789abcL : 0x13572468L;

        if (timing == 0)
        {
            // Already complete when the observer starts.
            source.SetResult(result);
            Assert.Equal(0, source.GetResultCount);
            p.Install(source);
        }
        else if (timing is 1 or 2)
        {
            source.Barrier = timing == 1
                ? RegistrationBarrier.BeforeStore
                : RegistrationBarrier.AfterStore;
            var worker = new BackgroundCall(() =>
            {
                if (!source.BarrierReached.Wait(WorkerTimeout))
                    throw new TimeoutException("Registration barrier was not reached.");
                try
                {
                    source.SetResult(result);
                }
                finally
                {
                    source.BarrierRelease.Set();
                }
            });
            worker.Start();
            try
            {
                p.Install(source);
            }
            finally
            {
                source.BarrierRelease.Set();
            }

            worker.Join();
        }
        else
        {
            p.Install(source);
            var worker = new BackgroundCall(() => source.SetResult(result));
            worker.Start();
            worker.Join();
        }

        Assert.Equal(0, source.GetResultCount);
        Assert.Equal(0UL, ObservedResult(p.Engine, wide));
        _ = DrainSchedulerEvents(p.Scheduler);
        Assert.Equal(1, source.GetResultCount);
        Assert.Null(p.Task.PendingSyscall);
        AssertResult(p.Engine, wide, result);
        Assert.Same(p.Task, TryDequeueTask(p.Scheduler));
        Assert.Null(TryDequeueTask(p.Scheduler));
        Assert.False(p.Task.IsReadyQueued);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void PendingSyscall_RetirementRacingCompletion_ConsumesOnceWithoutEngineWriteOrReadyToken(
        bool wide, bool queuedBeforeRetirement)
    {
        var p = new PendingTask(700 + (wide ? 1 : 0), 710 + (wide ? 1 : 0), wide);
        var source = new ControlledSource(wide);
        var result = wide ? 0x123456789abcL : 0x24681357L;
        p.Install(source);
        p.Task.OwnsCPU = false;

        if (queuedBeforeRetirement)
        {
            source.SetResult(result);
            Assert.Equal(0, source.GetResultCount);
            p.Scheduler.DetachTask(p.Task);
        }
        else
        {
            p.Scheduler.DetachTask(p.Task);
            Assert.Equal(FiberTaskStatus.Terminated, p.Task.Status);
            source.SetResult(result);
        }

        Assert.Equal(0, source.GetResultCount);
        Assert.Equal(0UL, ObservedResult(p.Engine, wide));
        _ = DrainSchedulerEvents(p.Scheduler);
        Assert.Equal(1, source.GetResultCount);
        Assert.Null(p.Task.PendingSyscall);
        Assert.Null(p.Task.PendingWideSyscall);
        Assert.Equal(FiberTaskStatus.Terminated, p.Task.Status);
        Assert.Equal(0UL, ObservedResult(p.Engine, wide));
        Assert.Null(TryDequeueTask(p.Scheduler));
        Assert.False(p.Task.IsReadyQueued);

        source.InvokeStaleContinuation();
        _ = DrainSchedulerEvents(p.Scheduler);
        Assert.Equal(1, source.GetResultCount);
        Assert.Equal(0UL, ObservedResult(p.Engine, wide));
        Assert.Null(TryDequeueTask(p.Scheduler));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PendingSyscall_SameTidReuse_StaleCallbacksDoNotConsumeNewTask(bool wide)
    {
        var tid = 810 + (wide ? 1 : 0);
        var p = new PendingTask(800 + (wide ? 1 : 0), tid, wide);
        var oldSource = new ControlledSource(wide);
        var oldResult = wide ? 0x111122223333L : 0x11223344L;
        var newResult = wide ? 0x444455556666L : 0x55667788L;

        p.Install(oldSource);
        oldSource.SetResult(oldResult);
        Assert.Equal(0, oldSource.GetResultCount);
        p.Task.OwnsCPU = false;
        p.Scheduler.DetachTask(p.Task);
        Assert.Equal(FiberTaskStatus.Terminated, p.Task.Status);

        var (newTask, newEngine) = p.CreateReplacementTask(tid);
        Assert.Same(newTask, p.Scheduler.GetTask(tid));
        var newSource = new ControlledSource(wide);
        InstallPending(newTask, newSource);
        newSource.CompleteWithheld(newResult);

        _ = DrainSchedulerEvents(p.Scheduler);
        Assert.Equal(1, oldSource.GetResultCount);
        Assert.Equal(0UL, ObservedResult(p.Engine, wide));
        Assert.Equal(0, newSource.GetResultCount);
        Assert.NotNull(newTask.PendingSyscall);
        Assert.Equal(0UL, ObservedResult(newEngine, wide));
        Assert.Null(TryDequeueTask(p.Scheduler));
        Assert.False(newTask.IsReadyQueued);
        Assert.Equal(FiberTaskStatus.Waiting, newTask.Status);

        oldSource.InvokeStaleContinuation();
        _ = DrainSchedulerEvents(p.Scheduler);
        Assert.Equal(1, oldSource.GetResultCount);
        Assert.Equal(0, newSource.GetResultCount);
        Assert.NotNull(newTask.PendingSyscall);
        Assert.Equal(0UL, ObservedResult(newEngine, wide));

        newSource.ReleaseNotification();
        Assert.Equal(0, newSource.GetResultCount);
        Assert.Equal(0UL, ObservedResult(newEngine, wide));
        _ = DrainSchedulerEvents(p.Scheduler);
        Assert.Equal(1, newSource.GetResultCount);
        Assert.Null(newTask.PendingSyscall);
        AssertResult(newEngine, wide, newResult);
        Assert.Same(newTask, TryDequeueTask(p.Scheduler));
        Assert.Null(TryDequeueTask(p.Scheduler));
        Assert.False(newTask.IsReadyQueued);
        Assert.Equal(1, oldSource.GetResultCount);
        Assert.Equal(0UL, ObservedResult(p.Engine, wide));
    }

    [Fact]
    public async Task FutexWait_SignalInterruptThenRetry_WakeDeliversFreshResult()
    {
        var p = new PendingTask(900, 901, wide: false);
        var task = p.Task;
        task.SyscallNr = 120;
        task.SyscallEip = 0x400000;
        var futex = new FutexManager();
        var key = FutexKey.Private(p.Process.Mem, 0x1000, 0);
        var wheel = (TimeWheel)typeof(KernelScheduler)
            .GetField("_timerSystem", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(p.Scheduler)!;

        var waiter1 = futex.PrepareWait(key);
        Assert.True(task.TryWaitFutex(waiter1, futex.CreateWaitRegistration(key, waiter1), 20, out var first));
        p.AttachWait(first);
        Assert.True(task.TrySetActiveWaitReason(WakeReason.Signal));
        wheel.Advance(wheel.CurrentTick + 100);
        _ = DrainSchedulerEvents(p.Scheduler);
        Assert.True(first.IsCompleted);
        Assert.Equal(-(int)Errno.ERESTARTSYS, await first);
        Assert.Null(task.PendingSyscall);
        Assert.Equal(0, futex.GetWaiterCount(key));
        Assert.Equal((uint)task.SyscallNr, p.Engine.RegRead(Reg.EAX));
        Assert.Same(task, TryDequeueTask(p.Scheduler));
        Assert.Null(TryDequeueTask(p.Scheduler));
        Assert.False(task.IsReadyQueued);

        task.Status = FiberTaskStatus.Waiting;
        task.ExecutionMode = TaskExecutionMode.WaitingAsyncSyscall;
        var waiter2 = futex.PrepareWait(key);
        Assert.True(task.TryWaitFutex(waiter2, futex.CreateWaitRegistration(key, waiter2), null, out var second));
        p.AttachWait(second);
        Assert.Equal(1, futex.Wake(key, 1));
        _ = DrainSchedulerEvents(p.Scheduler);
        Assert.True(second.IsCompleted);
        Assert.Equal(0, await second);
        Assert.Null(task.PendingSyscall);
        Assert.Equal(0, futex.GetWaiterCount(key));
        Assert.Equal(0u, p.Engine.RegRead(Reg.EAX));
        Assert.Same(task, TryDequeueTask(p.Scheduler));
        Assert.Null(TryDequeueTask(p.Scheduler));
        Assert.False(task.IsReadyQueued);
        Assert.Equal(FiberTaskStatus.Ready, task.Status);
    }

    [Fact]
    public void FutexWait_RetirementCancelsWaiterAndIgnoresLateTimerAndWake()
    {
        var p = new PendingTask(910, 911, wide: false);
        var task = p.Task;
        task.SyscallNr = 120;
        task.SyscallEip = 0x400000;
        p.Engine.SetSyscallResult(77);
        var futex = new FutexManager();
        var key = FutexKey.Private(p.Process.Mem, 0x2000, 0);
        var wheel = (TimeWheel)typeof(KernelScheduler)
            .GetField("_timerSystem", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(p.Scheduler)!;

        var waiter = futex.PrepareWait(key);
        Assert.True(task.TryWaitFutex(waiter, futex.CreateWaitRegistration(key, waiter), 20, out var pending));
        p.AttachWait(pending);
        Assert.Equal(1, futex.GetWaiterCount(key));

        task.OwnsCPU = false;
        p.Scheduler.DetachTask(task);
        Assert.Null(task.PendingSyscall);
        Assert.Equal(FiberTaskStatus.Terminated, task.Status);
        Assert.Equal(0, futex.GetWaiterCount(key));

        wheel.Advance(wheel.CurrentTick + 100);
        Assert.Equal(0, futex.Wake(key, 1));
        _ = DrainSchedulerEvents(p.Scheduler);
        Assert.Equal(77u, p.Engine.RegRead(Reg.EAX));
        Assert.Null(TryDequeueTask(p.Scheduler));
        Assert.False(task.IsReadyQueued);
        Assert.Equal(FiberTaskStatus.Terminated, task.Status);
        Assert.Equal(0, futex.GetWaiterCount(key));
    }

    private static void InstallPending(FiberTask task, ControlledSource source)
    {
        if (source.Wide)
        {
            task.PendingSyscall = ValueTask.FromResult(0);
            task.PendingWideSyscall = source.LongValueTask;
        }
        else
        {
            task.PendingSyscall = source.IntValueTask;
            task.PendingWideSyscall = null;
        }

        task.Status = FiberTaskStatus.Waiting;
        task.ExecutionMode = TaskExecutionMode.WaitingAsyncSyscall;
        task.ObservePendingSyscall(captureSchedulerContext: false);
    }

    private static void ClearInitialAdmission(FiberTask task, KernelScheduler scheduler)
    {
        Assert.Same(task, TryDequeueTask(scheduler));
        Assert.False(task.IsReadyQueued);
        _ = DrainSchedulerEvents(scheduler);
        task.Status = FiberTaskStatus.Waiting;
        task.ExecutionMode = TaskExecutionMode.WaitingAsyncSyscall;
    }

    private static ulong ObservedResult(Engine engine, bool wide) =>
        wide ? engine.ReturnValue : engine.RegRead(Reg.EAX);

    private static void AssertResult(Engine engine, bool wide, long value)
    {
        if (wide)
            Assert.Equal(unchecked((ulong)value), engine.ReturnValue);
        else
            Assert.Equal((ulong)unchecked((uint)value), engine.RegRead(Reg.EAX));
    }

    private static bool DrainSchedulerEvents(KernelScheduler scheduler)
    {
        var drainEvents = typeof(KernelScheduler).GetMethod("DrainEvents",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(drainEvents);
        return (bool)drainEvents!.Invoke(scheduler, null)!;
    }

    private static FiberTask? TryDequeueTask(KernelScheduler scheduler)
    {
        var method = typeof(KernelScheduler).GetMethod("TryDequeue", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        var args = new object?[] { null };
        var dequeued = (bool)method!.Invoke(scheduler, args)!;
        return dequeued ? Assert.IsType<FiberTask>(args[0]) : null;
    }

    private sealed class PendingTask
    {
        private readonly TestRuntimeFactory _runtime;
        public KernelScheduler Scheduler { get; }
        public Process Process { get; }
        public FiberTask Task { get; }
        public Engine Engine { get; }
        public bool Wide { get; }

        public PendingTask(int pid, int tid, bool wide)
        {
            Wide = wide;
            Scheduler = new KernelScheduler();
            _runtime = new TestRuntimeFactory();
            Engine = _runtime.CreateEngine();
            if (wide) Engine.SelectArchitecture(GuestArchitecture.AArch64);
            Engine.SetSyscallResult(0);
            var memory = _runtime.CreateAddressSpace();
            var syscalls = new SyscallManager(Engine, memory, 0);
            Process = new Process(pid, memory, syscalls);
            Scheduler.RegisterProcess(Process);
            Task = new FiberTask(tid, Process, Engine, Scheduler);
            ClearInitialAdmission(Task, Scheduler);
        }

        public void Install(ControlledSource source)
        {
            Assert.Equal(Wide, source.Wide);
            InstallPending(Task, source);
        }

        public void AttachWait(ValueTask<int> pending)
        {
            Task.PendingSyscall = pending;
            Task.Status = FiberTaskStatus.Waiting;
            Task.ExecutionMode = TaskExecutionMode.WaitingAsyncSyscall;
            Task.ObservePendingSyscall(captureSchedulerContext: false);
        }

        public (FiberTask Task, Engine Engine) CreateReplacementTask(int tid)
        {
            var engine = _runtime.CreateEngine();
            if (Wide) engine.SelectArchitecture(GuestArchitecture.AArch64);
            engine.SetSyscallResult(0);
            var task = new FiberTask(tid, Process, engine, Scheduler);
            Assert.Same(task, TryDequeueTask(Scheduler));
            Assert.False(task.IsReadyQueued);
            task.Status = FiberTaskStatus.Waiting;
            task.ExecutionMode = TaskExecutionMode.WaitingAsyncSyscall;
            return (task, engine);
        }
    }

    private enum RegistrationBarrier
    {
        None,
        BeforeStore,
        AfterStore
    }

    private sealed class ControlledSource : IValueTaskSource<int>, IValueTaskSource<long>
    {
        private readonly object _gate = new();
        private readonly short _token = 1;
        private ValueTaskSourceStatus _status = ValueTaskSourceStatus.Pending;
        private long _result;
        private Exception? _error;
        private Action<object?>? _continuation;
        private object? _state;
        private bool _withholdNotification;
        private bool _notificationInvoked;

        public ControlledSource(bool wide)
        {
            Wide = wide;
        }

        public bool Wide { get; }
        public int GetResultCount { get; private set; }
        public int OnCompletedCount { get; private set; }
        public RegistrationBarrier Barrier { get; set; }
        public ManualResetEventSlim BarrierReached { get; } = new(false);
        public ManualResetEventSlim BarrierRelease { get; } = new(false);

        public ValueTask<int> IntValueTask
        {
            get
            {
                if (Wide) throw new InvalidOperationException("This source is a wide source.");
                return new ValueTask<int>(this, _token);
            }
        }

        public ValueTask<long> LongValueTask
        {
            get
            {
                if (!Wide) throw new InvalidOperationException("This source is an int source.");
                return new ValueTask<long>(this, _token);
            }
        }

        public void SetResult(long value)
        {
            Action<object?>? notify = null;
            object? notifyState = null;
            lock (_gate)
            {
                if (_status != ValueTaskSourceStatus.Pending)
                    throw new InvalidOperationException("Source is already completed.");
                _result = value;
                _status = ValueTaskSourceStatus.Succeeded;
                if (!_withholdNotification && !_notificationInvoked && _continuation != null)
                {
                    _notificationInvoked = true;
                    notify = _continuation;
                    notifyState = _state;
                }
            }

            notify?.Invoke(notifyState);
        }

        public void CompleteWithheld(long value)
        {
            lock (_gate)
            {
                if (_status != ValueTaskSourceStatus.Pending)
                    throw new InvalidOperationException("Source is already completed.");
                _withholdNotification = true;
                _result = value;
                _status = ValueTaskSourceStatus.Succeeded;
            }
        }

        public void ReleaseNotification()
        {
            Action<object?> continuation;
            object? state;
            lock (_gate)
            {
                if (_status == ValueTaskSourceStatus.Pending)
                    throw new InvalidOperationException("Source is not completed.");
                if (_notificationInvoked)
                    throw new InvalidOperationException("Notification was already delivered.");
                if (_continuation == null)
                    throw new InvalidOperationException("No continuation is registered.");
                _notificationInvoked = true;
                continuation = _continuation;
                state = _state;
            }

            continuation(state);
        }

        public void InvokeStaleContinuation()
        {
            Action<object?> continuation;
            object? state;
            lock (_gate)
            {
                if (_continuation == null)
                    throw new InvalidOperationException("No continuation is registered.");
                continuation = _continuation;
                state = _state;
            }

            continuation(state);
        }

        ValueTaskSourceStatus IValueTaskSource<int>.GetStatus(short token) => GetStatusCore(token);

        void IValueTaskSource<int>.OnCompleted(Action<object?> continuation, object? state, short token,
            ValueTaskSourceOnCompletedFlags flags) =>
            OnCompletedCore(continuation, state, token);

        int IValueTaskSource<int>.GetResult(short token) => unchecked((int)GetResultCore(token));

        ValueTaskSourceStatus IValueTaskSource<long>.GetStatus(short token) => GetStatusCore(token);

        void IValueTaskSource<long>.OnCompleted(Action<object?> continuation, object? state, short token,
            ValueTaskSourceOnCompletedFlags flags) =>
            OnCompletedCore(continuation, state, token);

        long IValueTaskSource<long>.GetResult(short token) => GetResultCore(token);

        private ValueTaskSourceStatus GetStatusCore(short token)
        {
            lock (_gate)
            {
                if (token != _token) throw new InvalidOperationException("ValueTask token mismatch.");
                return _status;
            }
        }

        private void OnCompletedCore(Action<object?> continuation, object? state, short token)
        {
            if (token != _token) throw new InvalidOperationException("ValueTask token mismatch.");
            lock (_gate) OnCompletedCount++;

            var barrier = Barrier;
            if (barrier == RegistrationBarrier.BeforeStore)
            {
                BarrierReached.Set();
                if (!BarrierRelease.Wait(WorkerTimeout))
                    throw new TimeoutException("Timed out waiting for the concurrent completion.");
            }

            Action<object?>? notify = null;
            object? notifyState = null;
            lock (_gate)
            {
                if (_continuation != null && !ReferenceEquals(_continuation, continuation))
                    throw new InvalidOperationException("Multiple continuations registered.");
                _continuation = continuation;
                _state = state;
                if (_status != ValueTaskSourceStatus.Pending &&
                    !_withholdNotification && !_notificationInvoked)
                {
                    _notificationInvoked = true;
                    notify = continuation;
                    notifyState = state;
                }
            }

            if (barrier == RegistrationBarrier.AfterStore)
            {
                BarrierReached.Set();
                if (!BarrierRelease.Wait(WorkerTimeout))
                    throw new TimeoutException("Timed out waiting for the concurrent completion.");
            }

            notify?.Invoke(notifyState);
        }

        private long GetResultCore(short token)
        {
            lock (_gate)
            {
                if (token != _token) throw new InvalidOperationException("ValueTask token mismatch.");
                if (_status == ValueTaskSourceStatus.Pending)
                    throw new InvalidOperationException("ValueTask result read before completion.");
                GetResultCount++;
                if (GetResultCount > 1)
                    throw new InvalidOperationException("ValueTask result was consumed more than once.");
                if (_status == ValueTaskSourceStatus.Faulted)
                    throw _error!;
                return _result;
            }
        }

        public void SetException(Exception error)
        {
            Action<object?>? notify = null;
            object? notifyState = null;
            lock (_gate)
            {
                if (_status != ValueTaskSourceStatus.Pending)
                    throw new InvalidOperationException("Source is already completed.");
                _error = error;
                _status = ValueTaskSourceStatus.Faulted;
                if (!_withholdNotification && !_notificationInvoked && _continuation != null)
                {
                    _notificationInvoked = true;
                    notify = _continuation;
                    notifyState = _state;
                }
            }

            notify?.Invoke(notifyState);
        }
    }

    private sealed class BackgroundCall
    {
        private readonly Action _action;
        private readonly Thread _thread;
        private Exception? _error;

        public BackgroundCall(Action action)
        {
            _action = action;
            _thread = new Thread(Run) { IsBackground = true, Name = "SyscallParkRaceTest" };
        }

        private void Run()
        {
            try
            {
                _action();
            }
            catch (Exception ex)
            {
                _error = ex;
            }
        }

        public void Start() => _thread.Start();

        public void Join()
        {
            Assert.True(_thread.Join(WorkerTimeout),
                "Background completion did not finish within the bounded wait.");
            if (_error != null)
                ExceptionDispatchInfo.Capture(_error).Throw();
        }
    }
}
