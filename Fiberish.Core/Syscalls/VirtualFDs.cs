using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.VFS;
using Timer = Fiberish.Core.Timer;
using WaitHandle = Fiberish.Core.AsyncWaitQueue;

namespace Fiberish.Syscalls;

public class EventFdInode : TmpfsInode, ITaskWaitSource, IDispatcherWaitSource, IDispatcherEdgeWaitSource
{
    private const ulong MaxCounter = ulong.MaxValue - 1;
    private readonly bool _isSemaphore;
    private ulong _counter;
    private bool _lifecycleClosed;
    private WaitHandle? _readHandle;
    private PooledReadWriteWaitQueues? _waitQueues;
    private WaitHandle? _writeHandle;

    public EventFdInode(ulong ino, SuperBlock superBlock, KernelScheduler? scheduler, ulong initval, FileFlags flags) :
        base(ino, superBlock)
    {
        _counter = initval;
        if (scheduler != null)
            EnsureWaitQueues(scheduler);
        _isSemaphore = (flags & (FileFlags)LinuxConstants.EFD_SEMAPHORE) != 0;
        AnonymousInodeLifecycle.Initialize(this, "EventFdInode.ctor");
    }

    internal EventFdFileCheckpoint CaptureCheckpoint()
    {
        if (_lifecycleClosed || _readHandle?.HasCheckpointWaiters == true || _writeHandle?.HasCheckpointWaiters == true)
            throw new NotSupportedException("Eventfd has live wait registrations or has already closed.");
        return new EventFdFileCheckpoint(_counter, _isSemaphore);
    }

    internal static EventFdInode RestoreCheckpoint(SuperBlock superBlock, EventFdFileCheckpoint snapshot) =>
        new(0, superBlock, null, snapshot.Counter, snapshot.Semaphore ? (FileFlags)LinuxConstants.EFD_SEMAPHORE : 0);

    private StateScope EnterStateScope([CallerMemberName] string? caller = null)
    {
        return default;
    }

    private static void PulseHandle(AsyncWaitQueue? handle, KernelScheduler? scheduler)
    {
        if (handle == null || scheduler == null)
            return;

        if (scheduler.IsSchedulerThread)
        {
            handle.Set();
            return;
        }

        scheduler.ScheduleFromAnyThread(() =>
        {
            handle.Set();
        });
    }


    bool IDispatcherWaitSource.RegisterWait(LinuxFile linuxFile, IReadyDispatcher dispatcher, Action callback,
        short events)
    {
        var scheduler = dispatcher.Scheduler
                        ?? throw new InvalidOperationException("Eventfd readiness wait requires an explicit scheduler.");
        EnsureWaitQueues(scheduler);
        return RegisterWaitCore(linuxFile, callback, scheduler, null, events);
    }

    IDisposable? IDispatcherWaitSource.RegisterWaitHandle(LinuxFile linuxFile, IReadyDispatcher dispatcher,
        Action callback, short events)
    {
        var scheduler = dispatcher.Scheduler
                        ?? throw new InvalidOperationException("Eventfd readiness wait requires an explicit scheduler.");
        EnsureWaitQueues(scheduler);
        return RegisterWaitHandleCore(linuxFile, callback, scheduler, null, events);
    }

    IDisposable? IDispatcherEdgeWaitSource.RegisterEdgeTriggeredWaitHandle(LinuxFile linuxFile,
        IReadyDispatcher dispatcher, Action callback, short events)
    {
        var scheduler = dispatcher.Scheduler;
        if (scheduler == null)
            return null;
        EnsureWaitQueues(scheduler);
        return RegisterEdgeTriggeredWaitHandleCore(linuxFile, callback, scheduler, null, events);
    }

    bool ITaskWaitSource.RegisterWait(LinuxFile linuxFile, FiberTask task, Action callback, short events)
    {
        EnsureWaitQueues(task.CommonKernel);
        return RegisterWaitCore(linuxFile, callback, null, task, events);
    }

    IDisposable? ITaskWaitSource.RegisterWaitHandle(LinuxFile linuxFile, FiberTask task, Action callback, short events)
    {
        EnsureWaitQueues(task.CommonKernel);
        return RegisterWaitHandleCore(linuxFile, callback, null, task, events);
    }

    public override int ReadToHost(FiberTask? task, LinuxFile file, Span<byte> buffer, long offset)
    {
        _ = task;
        if (buffer.Length < 8) return -(int)Errno.EINVAL;

        using (EnterStateScope())
        {
            if (_lifecycleClosed)
                return 0;

            if (_counter == 0)
                // Linux eventfd(2): reads on a zero counter block unless O_NONBLOCK is set.
                // We surface EAGAIN here so the generic VFS read path can call WaitForRead().
                return -(int)Errno.EAGAIN;

            ulong val;
            if (_isSemaphore)
            {
                val = 1;
                _counter--;
            }
            else
            {
                val = _counter;
                _counter = 0;
            }

            BinaryPrimitives.WriteUInt64LittleEndian(buffer[..8], val);

            if (_counter == 0)
                _readHandle?.Reset();
            // Linux eventfd wakes POLLOUT pollers after every successful read.
            PulseHandle(_writeHandle, _waitQueues?.Scheduler);

            return 8;
        }
    }

    public override int WriteFromHost(FiberTask? task, LinuxFile file, ReadOnlySpan<byte> buffer,
        long offset)
    {
        _ = task;
        if (buffer.Length < 8) return -(int)Errno.EINVAL;

        var add = BinaryPrimitives.ReadUInt64LittleEndian(buffer[..8]);
        if (add == 0xFFFFFFFFFFFFFFFF) return -(int)Errno.EINVAL;

        using (EnterStateScope())
        {
            if (_lifecycleClosed)
                return -(int)Errno.EPIPE;

            if (MaxCounter - _counter < add)
                // Linux eventfd(2): writes that would overflow block unless O_NONBLOCK is set.
                // Return EAGAIN so the generic VFS write path can wait for POLLOUT.
                return -(int)Errno.EAGAIN;

            _counter += add;
            // Linux eventfd wakes POLLIN pollers after every successful write.
            PulseHandle(_readHandle, _waitQueues?.Scheduler);
            if (_counter == MaxCounter)
                _writeHandle?.Reset();
            return 8;
        }
    }

    public override ValueTask<int> ReadV(Engine engine, LinuxFile file, FiberTask? task,
        ArraySegment<Iovec> iovs, long offset, int flags)
    {
        return ReadVViaHostBuffer(engine, file, task, iovs, offset, flags);
    }

    public override ValueTask<int> WriteV(Engine engine, LinuxFile file, FiberTask? task,
        ArraySegment<Iovec> iovs, long offset, int flags)
    {
        return WriteVViaHostBuffer(engine, file, task, iovs, offset, flags);
    }

    public override short Poll(LinuxFile file, short events)
    {
        short revents = 0;
        using (EnterStateScope())
        {
            if (_lifecycleClosed)
                return 0;

            if ((events & LinuxConstants.POLLIN) != 0 && _counter > 0)
                revents |= LinuxConstants.POLLIN;
            // Linux eventfd(2): POLLOUT is reported if writing a value of at least 1 would not block.
            if ((events & LinuxConstants.POLLOUT) != 0 && _counter < MaxCounter)
                revents |= LinuxConstants.POLLOUT;
        }

        return revents;
    }

    public override bool RegisterWait(LinuxFile file, Action callback, short events)
    {
        var registration = RegisterWaitHandle(file, callback, events);
        return registration != null;
    }

    public override IDisposable? RegisterWaitHandle(LinuxFile file, Action callback, short events)
    {
        using (EnterStateScope())
        {
            if (_lifecycleClosed)
                return null;

            short immediateReady = 0;
            if ((events & LinuxConstants.POLLIN) != 0 && _counter > 0)
                immediateReady |= LinuxConstants.POLLIN;
            if ((events & LinuxConstants.POLLOUT) != 0 && _counter < MaxCounter)
                immediateReady |= LinuxConstants.POLLOUT;

            if (immediateReady != 0)
            {
                callback();
                return NoopWaitRegistration.Instance;
            }

            if (_waitQueues == null || _readHandle == null || _writeHandle == null)
                return null;

            var readWatch = new QueueReadinessWatch(LinuxConstants.POLLIN, () => _counter > 0, _readHandle,
                _readHandle.Reset);
            var writeWatch = new QueueReadinessWatch(LinuxConstants.POLLOUT, () => _counter < MaxCounter, _writeHandle,
                _writeHandle.Reset);
            return QueueReadinessRegistration.RegisterHandle(callback, _waitQueues.Scheduler, events, readWatch,
                writeWatch);
        }
    }

    public override IDisposable? RegisterEdgeTriggeredWaitHandle(LinuxFile file, Action callback, short events)
    {
        using (EnterStateScope())
        {
            if (_lifecycleClosed || _waitQueues == null || _readHandle == null || _writeHandle == null)
                return null;

            var readWatch = new QueueReadinessWatch(LinuxConstants.POLLIN, () => _counter > 0, _readHandle,
                _readHandle.Reset);
            var writeWatch = new QueueReadinessWatch(LinuxConstants.POLLOUT, () => _counter < MaxCounter, _writeHandle,
                _writeHandle.Reset);
            return QueueReadinessRegistration.RegisterHandleOnNextSignal(callback, _waitQueues.Scheduler, events,
                readWatch, writeWatch);
        }
    }

    public override async ValueTask<AwaitResult> WaitForRead(LinuxFile file, FiberTask task)
    {
        EnsureWaitQueues(task.CommonKernel);
        WaitHandle? readHandle;
        using (EnterStateScope())
        {
            if (_lifecycleClosed)
                return AwaitResult.Completed;

            if (_counter > 0)
                return AwaitResult.Completed;

            readHandle = _readHandle;
            if (readHandle == null)
                return AwaitResult.Completed;

            if (readHandle.IsSignaled)
                readHandle.Reset();
        }

        return await readHandle.WaitInterruptiblyAsync(task);
    }

    public override async ValueTask<AwaitResult> WaitForWrite(LinuxFile file, FiberTask task,
        int minWritableBytes = 1)
    {
        _ = minWritableBytes;
        EnsureWaitQueues(task.CommonKernel);
        WaitHandle? writeHandle;
        using (EnterStateScope())
        {
            if (_lifecycleClosed)
                return AwaitResult.Completed;

            if (_counter < MaxCounter)
                return AwaitResult.Completed;

            writeHandle = _writeHandle;
            if (writeHandle == null)
                return AwaitResult.Completed;

            if (writeHandle.IsSignaled)
                writeHandle.Reset();
        }

        return await writeHandle.WaitInterruptiblyAsync(task);
    }

    public override void Release(LinuxFile linuxFile)
    {
        CloseLifecycleOnce();
        base.Release(linuxFile);
    }

    protected override void OnEvictCache()
    {
        CloseLifecycleOnce();
        base.OnEvictCache();
    }

    private bool RegisterWaitCore(LinuxFile? file, Action callback, KernelScheduler? scheduler, FiberTask? task,
        short events)
    {
        using (EnterStateScope())
        {
            if (_lifecycleClosed)
                return false;

            if (_waitQueues == null || _readHandle == null || _writeHandle == null)
                return false;

            var readWatch = new QueueReadinessWatch(LinuxConstants.POLLIN, () => _counter > 0, _readHandle,
                _readHandle.Reset);
            var writeWatch = new QueueReadinessWatch(LinuxConstants.POLLOUT, () => _counter < MaxCounter, _writeHandle,
                _writeHandle.Reset);

            if (task != null)
                return QueueReadinessRegistration.Register(callback, task, events, readWatch, writeWatch);

            return QueueReadinessRegistration.Register(callback, scheduler!, events, readWatch, writeWatch);
        }
    }

    private IDisposable? RegisterWaitHandleCore(LinuxFile? file, Action callback, KernelScheduler? scheduler,
        FiberTask? task, short events)
    {
        using (EnterStateScope())
        {
            if (_lifecycleClosed)
                return null;

            if (_waitQueues == null || _readHandle == null || _writeHandle == null)
                return null;

            var readWatch = new QueueReadinessWatch(LinuxConstants.POLLIN, () => _counter > 0, _readHandle,
                _readHandle.Reset);
            var writeWatch = new QueueReadinessWatch(LinuxConstants.POLLOUT, () => _counter < MaxCounter, _writeHandle,
                _writeHandle.Reset);

            if (task != null)
                return QueueReadinessRegistration.RegisterHandle(callback, task, events, readWatch, writeWatch);

            return QueueReadinessRegistration.RegisterHandle(callback, scheduler!, events, readWatch, writeWatch);
        }
    }

    private IDisposable? RegisterEdgeTriggeredWaitHandleCore(LinuxFile? file, Action callback,
        KernelScheduler? scheduler, FiberTask? task, short events)
    {
        using (EnterStateScope())
        {
            if (_lifecycleClosed || _waitQueues == null || _readHandle == null || _writeHandle == null)
                return null;

            var readWatch = new QueueReadinessWatch(LinuxConstants.POLLIN, () => _counter > 0, _readHandle,
                _readHandle.Reset);
            var writeWatch = new QueueReadinessWatch(LinuxConstants.POLLOUT, () => _counter < MaxCounter, _writeHandle,
                _writeHandle.Reset);

            if (task != null)
                return QueueReadinessRegistration.RegisterHandleOnNextSignal(callback, task, events, readWatch,
                    writeWatch);

            return QueueReadinessRegistration.RegisterHandleOnNextSignal(callback, scheduler!, events, readWatch,
                writeWatch);
        }
    }

    private void CloseLifecycleOnce()
    {
        if (_lifecycleClosed)
            return;

        _lifecycleClosed = true;
        _counter = 0;
        _readHandle?.Reset();
        _writeHandle?.Reset();
        _waitQueues?.ReturnToPool();
        _readHandle = null;
        _writeHandle = null;
        AnonymousInodeLifecycle.CloseAliasesAndFinalize(this, "EventFdInode.CloseLifecycleOnce");
    }

    private void EnsureWaitQueues(KernelScheduler scheduler)
    {
        if (_waitQueues != null)
            return;

        _waitQueues = new PooledReadWriteWaitQueues(scheduler);
        _readHandle = _waitQueues.ReadQueue;
        _writeHandle = _waitQueues.WriteQueue;
        _writeHandle.Set();
        if (_counter > 0)
            _readHandle.Set();
        if (_counter == MaxCounter)
            _writeHandle.Reset();
    }

    private readonly struct StateScope : IDisposable
    {
        public void Dispose()
        {
        }
    }
}

public sealed record TimerFdCheckpointInventory(int ClockId, FileFlags FileFlags, bool Armed, bool Absolute,
    bool CancelOnSetRequested, long IntervalMs, long AbsoluteDeadlineMs, long SchedulerDeadlineTick,
    ulong Expirations, int LastSetPid, int WaiterCount);

public class TimerFdInode : TmpfsInode
{
    private readonly Lock _lock = new();
    private int _openDescriptions;
    private long _timerGeneration;
    private readonly List<TimerFdWaiter> _waiters = [];
    private sealed record TimerFdWaiter(Action Callback, EpollInode? Owner, FiberTask? PollTask);
    private ulong _expirations;

    private readonly int _clockId;
    private long _intervalTicks;
    private KernelScheduler? _scheduler;
    private Timer? _timer;
    private bool _absoluteTimer;
    private bool _cancelOnSetRequested;
    private long _absoluteDeadlineMs;
    private int _lastSetPid;
    private long _valueTicks; // Absolute expiration tick in the scheduler's real-time domain

    internal static bool IsAlarmClock(int clockId) =>
        clockId is LinuxConstants.CLOCK_REALTIME_ALARM or LinuxConstants.CLOCK_BOOTTIME_ALARM;

    internal bool IsAlarm => IsAlarmClock(_clockId);

    public TimerFdInode(ulong ino, SuperBlock superBlock, int clockId = LinuxConstants.CLOCK_MONOTONIC)
        : base(ino, superBlock)
    {
        _clockId = clockId;
    }

    public override void Open(LinuxFile file)
    {
        base.Open(file);
        lock (_lock) _openDescriptions++;
    }

    public override void Release(LinuxFile file)
    {
        lock (_lock)
        {
            if (_openDescriptions > 0 && --_openDescriptions == 0) RetireTimerLocked();
        }
        base.Release(file);
    }

    protected override void OnEvictCache()
    {
        lock (_lock) RetireTimerLocked();
        base.OnEvictCache();
    }

    private void RetireTimerLocked()
    {
        _timerGeneration++;
        _timer?.Cancel();
        _timer = null;
        _scheduler = null;
        _valueTicks = 0;
        _intervalTicks = 0;
        _absoluteTimer = false;
        _absoluteDeadlineMs = 0;
        _cancelOnSetRequested = false;
        _waiters.Clear();
    }

    public TimerFdCheckpointInventory InspectCheckpointInventory(LinuxFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (!ReferenceEquals(file.OpenedInode, this)) throw new ArgumentException("Timerfd file mismatch.", nameof(file));
        lock (_lock)
            return new TimerFdCheckpointInventory(_clockId, file.Flags, _timer != null, _absoluteTimer,
                _cancelOnSetRequested, _intervalTicks, _absoluteDeadlineMs, _valueTicks, _expirations, _lastSetPid, _waiters.Count);
    }

    internal bool CheckpointIsArmed { get { lock (_lock) return _timer != null; } }

    internal TimerFdFileCheckpoint CaptureCheckpoint()
    {
        lock (_lock)
        {
            if (_timer is { Canceled: true } || (_timer == null) != (_valueTicks == 0) ||
                (_timer != null && (_cancelOnSetRequested || (_absoluteTimer && _clockId is not
                    (LinuxConstants.CLOCK_MONOTONIC or LinuxConstants.CLOCK_BOOTTIME or LinuxConstants.CLOCK_BOOTTIME_ALARM)))))
                throw new NotSupportedException($"Unsupported timerfd state: clock={_clockId}, absolute={_absoluteTimer}, armed={_timer != null}, ownerPid={_lastSetPid}, waiters={_waiters.Count}.");
            return new TimerFdFileCheckpoint(_clockId, _intervalTicks, _expirations)
            { MonotonicDeadlineMs = _timer != null && _absoluteTimer ? _absoluteDeadlineMs : null,
                CancelOnSetRequested = _cancelOnSetRequested };
        }
    }

    internal void ValidateCheckpointWaiters()
    {
        lock (_lock)
            if (_waiters.Any(waiter => !EpollCheckpointRegistrations.Includes(waiter.Owner, waiter.PollTask)))
                throw new NotSupportedException("Timerfd has unsupported wait registrations.");
    }

    internal Timer? CaptureCheckpointTimer(TimerFdFileCheckpoint state, KernelScheduler scheduler)
    {
        lock (_lock)
        {
            if ((_timer != null && (!ReferenceEquals(_scheduler, scheduler) || _timer.Canceled)) ||
                state.ClockId != _clockId || state.IntervalMs != _intervalTicks || state.Expirations != _expirations ||
                state.CancelOnSetRequested != _cancelOnSetRequested ||
                state.MonotonicDeadlineMs != (_timer != null && _absoluteTimer ? _absoluteDeadlineMs : null))
                throw new CheckpointNotQuiescentException("Timerfd changed during capture.");
            return _timer;
        }
    }

    internal void RestoreCheckpointTimer(KernelScheduler scheduler, Timer timer, long delay)
    {
        lock (_lock)
        {
            if (_timer != null || _valueTicks != 0 || delay <= 0)
                throw new InvalidDataException("Invalid restored timerfd timer.");
            _scheduler = scheduler;
            _timer = timer;
            _valueTicks = checked(scheduler.CurrentRealTick + delay);
        }
    }

    internal Action CreateCheckpointTimerCallback()
    {
        lock (_lock)
        {
            var generation = _timerGeneration;
            return () => TimerCallbackForGeneration(generation);
        }
    }

    internal static TimerFdInode RestoreCheckpoint(SuperBlock superBlock, TimerFdFileCheckpoint snapshot) =>
        new(0, superBlock, snapshot.ClockId) { _intervalTicks = snapshot.IntervalMs, _expirations = snapshot.Expirations,
            _absoluteTimer = snapshot.MonotonicDeadlineMs != null, _absoluteDeadlineMs = snapshot.MonotonicDeadlineMs ?? 0,
            _cancelOnSetRequested = snapshot.CancelOnSetRequested };

    public void SetTime(FiberTask task, long intervalTicks, long valueTicks, bool isAbsolute, bool cancelOnSetRequested = false)
    {
        lock (_lock)
        {
            _timer?.Cancel();
            _timer = null;
            var generation = ++_timerGeneration;
            var scheduler = task.CommonKernel;
            _scheduler = scheduler;
            _intervalTicks = intervalTicks;
            _absoluteTimer = isAbsolute && valueTicks > 0;
            _cancelOnSetRequested = cancelOnSetRequested;
            _absoluteDeadlineMs = _absoluteTimer ? valueTicks : 0;
            _lastSetPid = task.PID;

            if (valueTicks > 0)
            {
                var delay = isAbsolute
                    ? Math.Max(0, valueTicks - AbsoluteNowMs())
                    : valueTicks;
                _valueTicks = scheduler.CurrentRealTick + delay;
                _timer = scheduler.ScheduleTimer(delay, () => TimerCallbackForGeneration(generation));
            }
            else
            {
                _valueTicks = 0;
            }
        }
    }

    // Guest alarm clocks share the scheduler's time sources. The guest does not suspend the host.
    private long AbsoluteNowMs() => _clockId is LinuxConstants.CLOCK_REALTIME or LinuxConstants.CLOCK_REALTIME_ALARM
        ? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        : _scheduler?.GuestMonotonicMilliseconds ?? MonotonicClock.Milliseconds;

    public void GetTime(FiberTask task, out long intervalTicks, out long valueTicks)
    {
        lock (_lock)
        {
            intervalTicks = _intervalTicks;
            if (_valueTicks <= 0)
            {
                valueTicks = 0;
                return;
            }

            var scheduler = _scheduler ?? task.CommonKernel;
            var remain = _valueTicks - scheduler.CurrentRealTick;
            valueTicks = remain < 0 ? 0 : remain;
        }
    }

    private void TimerCallback()
    {
        long generation;
        lock (_lock) generation = _timerGeneration;
        TimerCallbackForGeneration(generation);
    }

    private void TimerCallbackForGeneration(long generation)
    {
        List<TimerFdWaiter> toWake;
        lock (_lock)
        {
            if (generation != _timerGeneration) return;
            _expirations++;

            if (_intervalTicks > 0)
            {
                _valueTicks += _intervalTicks;
                if (_absoluteTimer)
                    _absoluteDeadlineMs = _absoluteDeadlineMs > long.MaxValue - _intervalTicks
                        ? long.MaxValue : _absoluteDeadlineMs + _intervalTicks;
                var scheduler = _scheduler;
                if (scheduler != null)
                {
                    var delay = Math.Max(0, _valueTicks - scheduler.CurrentRealTick);
                    _timer = scheduler.ScheduleTimer(delay, () => TimerCallbackForGeneration(generation));
                }
            }
            else
            {
                _valueTicks = 0;
                _timer = null;
                _absoluteTimer = false;
                _absoluteDeadlineMs = 0;
            }

            toWake = [.._waiters];
            _waiters.Clear();
        }

        foreach (var w in toWake) w.Callback();
    }

    public override int ReadToHost(FiberTask? task, LinuxFile file, Span<byte> buffer, long offset)
    {
        _ = task;
        if (buffer.Length < 8) return -(int)Errno.EINVAL;

        lock (_lock)
        {
            if (_expirations == 0)
                // Linux timerfd_create(2): blocking reads wait until one or more expirations occur.
                // Return EAGAIN here so the generic VFS read path can invoke WaitForRead().
                return -(int)Errno.EAGAIN;

            BinaryPrimitives.WriteUInt64LittleEndian(buffer[..8], _expirations);
            _expirations = 0;
            return 8;
        }
    }

    public override int WriteFromHost(FiberTask? task, LinuxFile file, ReadOnlySpan<byte> buffer,
        long offset)
    {
        _ = task;
        return -(int)Errno.EINVAL;
    }

    public override ValueTask<int> ReadV(Engine engine, LinuxFile file, FiberTask? task,
        ArraySegment<Iovec> iovs, long offset, int flags)
    {
        return ReadVViaHostBuffer(engine, file, task, iovs, offset, flags);
    }

    public override ValueTask<int> WriteV(Engine engine, LinuxFile file, FiberTask? task,
        ArraySegment<Iovec> iovs, long offset, int flags)
    {
        return WriteVViaHostBuffer(engine, file, task, iovs, offset, flags);
    }

    public override short Poll(LinuxFile file, short events)
    {
        short revents = 0;
        lock (_lock)
        {
            if ((events & LinuxConstants.POLLIN) != 0 && _expirations > 0)
                revents |= LinuxConstants.POLLIN;
        }

        return revents;
    }

    public override bool RegisterWait(LinuxFile file, Action callback, short events)
    {
        var registration = RegisterWaitHandle(file, callback, events);
        return registration != null;
    }

    public override IDisposable? RegisterWaitHandle(LinuxFile file, Action callback, short events)
    {
        lock (_lock)
        {
            if ((events & LinuxConstants.POLLIN) != 0 && _expirations > 0)
            {
                callback();
                return NoopWaitRegistration.Instance;
            }

            var waiter = new TimerFdWaiter(callback, EpollCheckpointRegistrations.RegisteringOwner,
                EpollCheckpointRegistrations.RegisteringPollTask);
            _waiters.Add(waiter);
            return new CallbackRegistration(this, _waiters, waiter);
        }
    }

    public override IDisposable? RegisterEdgeTriggeredWaitHandle(LinuxFile file, Action callback, short events)
    {
        lock (_lock)
        {
            if ((events & LinuxConstants.POLLIN) == 0)
                return null;

            var waiter = new TimerFdWaiter(callback, EpollCheckpointRegistrations.RegisteringOwner,
                EpollCheckpointRegistrations.RegisteringPollTask);
            _waiters.Add(waiter);
            return new CallbackRegistration(this, _waiters, waiter);
        }
    }

    public override async ValueTask<AwaitResult> WaitForRead(LinuxFile file, FiberTask task)
    {
        lock (_lock)
        {
            if (_expirations > 0)
                return AwaitResult.Completed;
        }

        // Linux timerfd_create(2): reads sleep until the timer has one or more expirations queued.
        return await new CallbackWaitAwaitable(task,
            callback => RegisterWaitHandle(file, callback, LinuxConstants.POLLIN));
    }

    private sealed class CallbackRegistration : IDisposable
    {
        private readonly TimerFdWaiter _waiter;
        private readonly TimerFdInode _owner;
        private List<TimerFdWaiter>? _waiters;

        public CallbackRegistration(TimerFdInode owner, List<TimerFdWaiter> waiters, TimerFdWaiter waiter)
        {
            _owner = owner;
            _waiters = waiters;
            _waiter = waiter;
        }

        public void Dispose()
        {
            var waiters = Interlocked.Exchange(ref _waiters, null);
            if (waiters == null) return;
            lock (_owner._lock)
            {
                waiters.Remove(_waiter);
            }
        }
    }
}

internal readonly struct CallbackWaitAwaitable
{
    private readonly Func<Action, IDisposable?> _register;
    private readonly FiberTask _task;

    public CallbackWaitAwaitable(FiberTask task, Func<Action, IDisposable?> register)
    {
        _task = task;
        _register = register;
    }

    public CallbackWaitAwaiter GetAwaiter()
    {
        return new CallbackWaitAwaiter(_task, _register);
    }
}

internal readonly struct CallbackWaitAwaiter : INotifyCompletion
{
    private readonly Func<Action, IDisposable?> _register;
    private readonly FiberTask _task;
    private readonly FiberTask.WaitToken _token;

    public CallbackWaitAwaiter(FiberTask task, Func<Action, IDisposable?> register)
    {
        _task = task;
        _register = register;
        _token = task.BeginWaitToken();
    }

    public bool IsCompleted => false;

    public void OnCompleted(Action continuation)
    {
        if (!_task.TryEnterAsyncOperation(_token, out var operation) || operation == null)
            return;

        var state = new CallbackWaitOperation(continuation, operation);
        state.TryRegister(_register(state.OnReady));
        _task.ArmInterruptingSignalSafetyNet(_token, state.OnSignal);
    }

    public AwaitResult GetResult()
    {
        var reason = _task.CompleteWaitToken(_token);
        return reason == WakeReason.None || reason == WakeReason.Event
            ? AwaitResult.Completed
            : AwaitResult.Interrupted;
    }

    private sealed class CallbackWaitOperation
    {
        private readonly TaskAsyncOperationHandle _operation;

        public CallbackWaitOperation(Action continuation, TaskAsyncOperationHandle operation)
        {
            _operation = operation;
            _operation.TryInitialize(continuation);
        }

        public void TryRegister(IDisposable? registration)
        {
            _operation.TryAddRegistration(TaskAsyncRegistration.From(registration));
        }

        public void OnReady()
        {
            _operation.TryComplete(WakeReason.Event);
        }

        public void OnSignal()
        {
            _operation.TryComplete(WakeReason.Signal);
        }
    }
}
