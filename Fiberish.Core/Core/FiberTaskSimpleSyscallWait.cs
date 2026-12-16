using System.Threading.Tasks.Sources;
using Fiberish.Native;

using Fiberish.Syscalls;
using Fiberish.VFS;

namespace Fiberish.Core;

internal interface ICheckpointFileWait
{
    CheckpointWait Capture();
    IDisposable Register(Action ready);
    int? Complete(WakeReason reason);
}

internal interface ICheckpointDeferredFileWait : ICheckpointFileWait
{
    bool NeedsDeferredCompletion(WakeReason reason);
    ValueTask<int> CompleteDeferred();
}

internal interface ICheckpointSignalWait : ICheckpointFileWait
{
    ulong SignalSet { get; }
    bool InterruptingOnly { get; }
}

public partial class FiberTask
{
    private SimpleSyscallWaitSource? _simpleSyscallWait;

#if FIBER_NATIVE_KERNEL && FIBER_AARCH64_SMP
    // A short sleep is usually faster through same-slice wake or normal
    // admission. Avoid turning a racing pair into serial handoffs on one
    // lane. Two tick boundaries guarantee at least one full tick asleep.
    private long _localFutexAfter;
    internal ulong LocalFutexTicket(long tick, out long operation)
    {
        const uint wait = LinuxConstants.FUTEX_PRIVATE_FLAG | LinuxConstants.FUTEX_WAIT;
        const uint waitBitset = LinuxConstants.FUTEX_PRIVATE_FLAG | LinuxConstants.FUTEX_WAIT_BITSET;
        operation = 0;
        if (tick < _localFutexAfter || _simpleSyscallWait is not { } source || !_handlingAsyncSyscall ||
            PendingSyscall == null || PendingWideSyscall != null ||
            Status != FiberTaskStatus.Waiting || ExecutionMode != TaskExecutionMode.WaitingAsyncSyscall ||
            IsReadyQueued || Exited || IsRetiring || Continuation != null || _hasPendingAsyncSyscallCompletion ||
            _pendingFilePage != null || _pendingFaultFromInterrupt || _hasDeferredSignalMaskRestore ||
            InterruptingSignal != null || Ptrace != null || SeccompFilters != null || IsRealtime ||
            SyscallNr != X86SyscallNumbers.futex_time64 || SyscallArg2 is not (wait or waitBitset) ||
            ((PendingSignals | Process.PendingProcessSignals) & ~SignalMask) != 0)
            return 0;
        return source.LocalTicket(out operation);
    }

    // The CPU has already advanced beyond the successful WAIT. Do not let
    // FinalizeAsyncSyscall overwrite x0 or enqueue the same task again.
    internal void ConsumeLocalFutex(ulong ticket)
    {
        var observed = _observedAsyncSyscall;
        _simpleSyscallWait!.ConsumeLocal(ticket);
        // Cancel the Rust operation so a queued or late completion callback
        // for the consumed local wait becomes stale instead of resuming it.
        if (observed != null)
            NativeTask.fk_task_async_cancel(NativeState, observed.Id);
        if (observed == null || ReferenceEquals(_observedAsyncSyscall, observed))
            _observedAsyncSyscall = null;
        PendingSyscall = null;
        _handlingAsyncSyscall = false;
        ExecutionMode = TaskExecutionMode.RunningGuest;
    }
#endif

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

    internal bool TryWaitFile(ICheckpointFileWait fileWait, out ValueTask<int> result, int? timeoutMs = null) =>
        (_simpleSyscallWait ??= new SimpleSyscallWaitSource(this)).TryStartFile(fileWait, out result, timeoutMs);

    internal Timer? CheckpointWaitTimer => _simpleSyscallWait?.Timer;
    internal bool HasCheckpointSignalWait => _simpleSyscallWait?.IsSignalWait == true;

    internal CheckpointWait CaptureCheckpointWait(Func<FutexKey, CheckpointFutexKey> captureKey, out Timer? timer)
    {
        AssertCheckpointWaiting();
        if (_simpleSyscallWait == null)
            throw new CheckpointNotQuiescentException($"Unsupported active wait (pid={PID}, comm={Process.Comm}, " +
                $"tid={TID}, syscall={SyscallNr}, arch={CPU.Architecture}, mode={ExecutionMode}, arg1=0x{SyscallArg1:x}).");
        var result = _simpleSyscallWait.Capture(captureKey, out timer);
        AssertCheckpointWaiting();
        result.PtraceInSyscall = PtraceInSyscall;
        result.PtraceSyscallNumber = PtraceSyscallNumber;
        result.PtraceSyscallArg0 = PtraceSyscallArg0;
        return result;
    }

    internal void RestoreCheckpointWait(CheckpointWait wait, Func<CheckpointFutexKey, FutexKey> resolveKey,
        Func<Action, Timer>? restoreTimer)
    {
        ArgumentNullException.ThrowIfNull(wait);
        Waiter? waiter = null;
        ITaskAsyncRegistration? registration = null;
        SyscallManager.SleepSyscallCompletion sleep = default;
        if (wait.Kind == "futex")
        {
            if (wait.FutexKey == null || wait.Bitset == 0 || wait.Ordinal < 0)
                throw new InvalidDataException("Invalid futex wait.");
            var key = resolveKey(wait.FutexKey);
            var futex = Process.Syscalls.Futex;
            if (futex.GetWaiterCount(key) != wait.Ordinal)
                throw new InvalidDataException("Invalid futex queue order.");
            if (wait.RealtimeDeadlineNs is long deadline && (deadline <= 0 || restoreTimer == null || wait.RealtimeCapturedNs == null))
                throw new InvalidDataException("Invalid absolute futex wait.");
            waiter = futex.PrepareWait(key, wait.Bitset);
            waiter.CheckpointRealtimeDeadlineNs = wait.RealtimeDeadlineNs;
            waiter.CheckpointMonotonicDeadlineNs = wait.MonotonicDeadlineNs;
            registration = futex.CreateWaitRegistration(key, waiter);
        }
        else if (wait.Kind == "sleep")
        {
            if (wait.FutexKey != null || wait.RemainingNs < 0 ||
                (wait.RealtimeDeadlineNs == null ? wait.ClockId != LinuxConstants.CLOCK_MONOTONIC :
                    wait.ClockId != LinuxConstants.CLOCK_REALTIME || wait.RemainingPointer != 0 || wait.InterruptedResult != -(int)Errno.EINTR) ||
                (wait.MonotonicDeadlineNs != null && (wait.ClockId != LinuxConstants.CLOCK_MONOTONIC ||
                    wait.RemainingPointer != 0 || wait.InterruptedResult != -(int)Errno.EINTR)) ||
                wait.InterruptedResult is not (-(int)Errno.ERESTARTSYS) and not (-(int)Errno.EINTR))
                throw new InvalidDataException("Invalid sleep wait.");
            sleep = SyscallManager.SleepSyscallCompletion.Restore(CPU, wait.ClockId, wait.RemainingNs,
                wait.RemainingPointer, wait.Time64, wait.InterruptedResult, wait.RealtimeDeadlineNs, wait.MonotonicDeadlineNs);
        }
        else if (wait.Kind is "poll" or "unix-accept" or "netstack-accept" or "signal-wait" or "signal-suspend" or "pipe-read" or "netlink-recvmsg" or "unix-recvmsg" or "unix-recvfrom" or "unix-read" or "inotify-read")
        {
            if (wait.FileTimed != (restoreTimer != null)) throw new InvalidDataException("Invalid poll timer.");
            var fileWait = wait.Kind switch {
                "poll" => SyscallManager.RestorePollWait(this, wait),
                "unix-accept" => SyscallManager.RestoreUnixAcceptWait(this, wait),
                "netstack-accept" => SyscallManager.RestoreNetstackAcceptWait(this, wait),
                "signal-wait" => SyscallManager.RestoreSignalWait(this, wait),
                "signal-suspend" => SyscallManager.RestoreSignalSuspend(this, wait),
                "netlink-recvmsg" => SyscallManager.RestoreNetlinkReceive(this, wait),
                "unix-recvmsg" => SyscallManager.RestoreUnixReceive(this, wait),
                "unix-recvfrom" or "unix-read" => SyscallManager.RestoreUnixRecvFrom(this, wait),
                "inotify-read" => SyscallManager.RestoreInotifyRead(this, wait),
                _ => SyscallManager.RestorePipeRead(this, wait) };
            if (!(_simpleSyscallWait ??= new SimpleSyscallWaitSource(this)).TryStartFile(fileWait, out var filePending, restoreTimer: restoreTimer))
            {
                (fileWait as IDisposable)?.Dispose();
                throw new InvalidDataException("Cannot restore file wait.");
            }
            PtraceInSyscall = wait.PtraceInSyscall;
            PtraceSyscallNumber = wait.PtraceSyscallNumber;
            PtraceSyscallArg0 = wait.PtraceSyscallArg0;
            PendingSyscall = filePending;
            Status = FiberTaskStatus.Waiting;
            ExecutionMode = TaskExecutionMode.WaitingAsyncSyscall;
            ObservePendingSyscall(OperatingSystem.IsBrowser());
            return;
        }
        else if (wait.Kind is "binder-read" or "epoll")
        {
            if ((wait.Kind == "binder-read" && (restoreTimer != null || wait.FileTimed)) ||
                (wait.Kind == "epoll" && wait.FileTimed != (restoreTimer != null)) || wait.FileDescriptor < 0 ||
                Process.Syscalls.GetFD(wait.FileDescriptor, this) is not { } file)
                throw new InvalidDataException("Invalid file wait.");
            ICheckpointFileWait fileWait = wait.Kind == "binder-read" && file.IoInode is BinderDeviceInode binder
                ? binder.RestoreCheckpointRead(file, this, wait)
                : wait.Kind == "epoll" ? SyscallManager.RestoreEpollWait(this, file, wait)
                : throw new InvalidDataException("Invalid file wait type.");
            if (!(_simpleSyscallWait ??= new SimpleSyscallWaitSource(this)).TryStartFile(fileWait, out var filePending, restoreTimer: restoreTimer))
                throw new InvalidDataException("Cannot restore Binder wait.");
            PtraceInSyscall = wait.PtraceInSyscall;
            PtraceSyscallNumber = wait.PtraceSyscallNumber;
            PtraceSyscallArg0 = wait.PtraceSyscallArg0;
            PendingSyscall = filePending;
            Status = FiberTaskStatus.Waiting;
            ExecutionMode = TaskExecutionMode.WaitingAsyncSyscall;
            ObservePendingSyscall(OperatingSystem.IsBrowser());
            return;
        }
        else throw new InvalidDataException("Unsupported wait kind.");
        try
        {
            if (!(_simpleSyscallWait ??= new SimpleSyscallWaitSource(this))
                .TryStart(waiter, registration, null, sleep, out var pending, restoreTimer))
                throw new InvalidDataException("Cannot restore wait.");
            PtraceInSyscall = wait.PtraceInSyscall;
            PtraceSyscallNumber = wait.PtraceSyscallNumber;
            PtraceSyscallArg0 = wait.PtraceSyscallArg0;
            PendingSyscall = pending;
            Status = FiberTaskStatus.Waiting;
            ExecutionMode = TaskExecutionMode.WaitingAsyncSyscall;
            ObservePendingSyscall(OperatingSystem.IsBrowser());
        }
        catch { registration?.Cancel(); throw; }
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
        private ICheckpointFileWait? _fileWait;
        private SyscallManager.SleepSyscallCompletion _sleep;
        private TaskAsyncOperationHandle? _operation;
        private Action? _resume;
        private bool _busy;
        private bool _fileTimedOut;
        internal Timer? Timer { get; private set; }
        internal bool IsSignalWait => _busy && _fileWait is ICheckpointSignalWait &&
            _operation is { IsActive: true };

        internal CheckpointWait Capture(Func<FutexKey, CheckpointFutexKey> captureKey, out Timer? timer)
        {
            var busy = _busy;
            var operation = _operation;
            var active = operation is { IsActive: true };
            var onlyOperation = operation != null && task.AsyncScope.HasOnlyCheckpointOperation(operation);
            var pendingMatches = task.PendingSyscall == new ValueTask<int>(this, _source.Version);
            var timerCanceled = Timer?.Canceled == true;
            if (!busy || !active || !onlyOperation || !pendingMatches || timerCanceled)
            {
                var scope = task.AsyncScope.CheckpointDiagnostics(operation);
                var comm = new string(task.Process.Comm.Take(32).Select(c => c is >= ' ' and <= '~' ? c : '?').ToArray());
                var kind = _fileWait?.GetType().Name ?? (_waiter != null ? "futex" : "sleep");
                var state = busy ? _source.GetStatus(_source.Version).ToString() : "idle";
                var ioTarget = "";
                if (task.SyscallNr is X86SyscallNumbers.read or X86SyscallNumbers.readv or X86SyscallNumbers.recvfrom or
                    X86SyscallNumbers.recvmsg or X86SyscallNumbers.accept4)
                {
                    var fd = unchecked((int)task.SyscallArg1);
                    var file = task.Process.Syscalls.GetFD(fd, task);
                    var inode = file?.IoInode;
                    var socket = inode as UnixSocketInode ?? file?.OpenedInode as UnixSocketInode;
                    ioTarget = $", ioFd={fd}, openedInode={file?.OpenedInode?.GetType().Name ?? "missing"}, " +
                        $"ioInode={inode?.GetType().Name ?? "missing"}, ioFlags={file?.Flags.ToString() ?? "none"}, " +
                        $"ioCountOrArg3={task.SyscallArg3}";
                    if (socket != null)
                        ioTarget += $", unixSocketType={socket.UnixSocketType}, unixState=[{socket.InspectCheckpointReceiveEligibility()}]";
                    if (task.SyscallNr == X86SyscallNumbers.recvfrom && task.CPU.IsAArch64)
                        ioTarget += $", recvInputFlags=0x{task.CPU.ReadArmRegister(3):x}, " +
                            $"recvAddressPair={task.CPU.ReadArmRegister(4) != 0}/{task.CPU.ReadArmRegister(5) != 0}";
                    if (task.SyscallNr == X86SyscallNumbers.recvmsg)
                        ioTarget += $", recvInputFlags=0x{task.SyscallArg3:x}";
                    if (task.SyscallNr == X86SyscallNumbers.accept4 && task.CPU.IsAArch64)
                        ioTarget += $", acceptInputFlags=0x{task.CPU.ReadArmRegister(3):x}";
                }
                throw new CheckpointNotQuiescentException($"Wait has already completed " +
                    $"(pid={task.PID}, comm={comm}, tid={task.TID}, syscall={task.SyscallNr}, arch={task.CPU.Architecture}, " +
                    $"kind={kind}, status={task.Status}, mode={task.ExecutionMode}, busy={busy}, active={active}, " +
                    $"operationState={operation?.CheckpointOperationState.ToString() ?? "none"}, " +
                    $"scope={scope.State}, operationCount={scope.OperationCount}, operationPresent={scope.ContainsOperation}, " +
                    $"onlyOperation={onlyOperation}, pendingMatches={pendingMatches}, valueTaskStatus={state}, " +
                    $"wakeReason={task.GetWaitReason(_token)}, timerCanceled={timerCanceled}, fileTimedOut={_fileTimedOut}{ioTarget}).");
            }
            timer = Timer;
            if (_fileWait != null) return _fileWait.Capture();
            if (_waiter is { } waiter)
            {
                if (!waiter.CheckpointSupported)
                    throw new NotSupportedException("PI and absolute-timed futex waits cannot be checkpointed.");
                return new CheckpointWait { Kind = "futex", FutexKey = captureKey(waiter.Key),
                    Bitset = waiter.BitsetMask, Ordinal = task.Process.Syscalls.Futex.CheckpointOrdinal(waiter),
                    RealtimeDeadlineNs = waiter.CheckpointRealtimeDeadlineNs,
                    MonotonicDeadlineNs = waiter.CheckpointMonotonicDeadlineNs,
                    RealtimeCapturedNs = waiter.CheckpointRealtimeDeadlineNs == null ? null : SyscallManager.GetSleepClockNs(LinuxConstants.CLOCK_REALTIME) };
            }
            if (!_sleep.CheckpointSupported || Timer == null)
                throw new NotSupportedException("Unsupported sleep clock or deadline.");
            return new CheckpointWait { Kind = "sleep", ClockId = _sleep.ClockId,
                RemainingNs = _sleep.CheckpointRemainingNs(), RemainingPointer = _sleep.RemainingPointer,
                Time64 = _sleep.Time64, InterruptedResult = _sleep.InterruptedResult,
                RealtimeDeadlineNs = _sleep.RealtimeDeadlineNs,
                MonotonicDeadlineNs = _sleep.MonotonicDeadlineNs,
                RealtimeCapturedNs = _sleep.RealtimeDeadlineNs == null ? null : SyscallManager.GetSleepClockNs(LinuxConstants.CLOCK_REALTIME) };
        }

        internal bool TryStartFile(ICheckpointFileWait fileWait, out ValueTask<int> result, int? timeoutMs = null,
            Func<Action, Timer>? restoreTimer = null)
        {
            result = default;
            if (_busy || task.IsRetiring) return false;
            _source.Reset();
            _busy = true;
            _fileWait = fileWait;
            result = new ValueTask<int>(this, _source.Version);
            try
            {
                if (timeoutMs != null || restoreTimer != null)
                    Timer = restoreTimer != null ? restoreTimer(OnFileTimeout) : task.CommonKernel.ScheduleTimer(timeoutMs!.Value, OnFileTimeout);
                ArmFile();
            }
            catch { Timer?.Cancel(); Clear(); throw; }
            return true;
        }

        private void OnFileTimeout()
        {
            _fileTimedOut = true;
            _operation?.CompleteByTimer();
        }

        private void ArmFile()
        {
            var token = task.BeginWaitToken();
            if (!task.TryEnterAsyncOperation(token, out var operation) || operation == null)
            {
                task.CompleteWaitToken(token);
                throw new InvalidOperationException("Cannot arm file wait.");
            }
            _token = token;
            _operation = operation;
            try
            {
                if (_fileWait is ICheckpointSignalWait signalWait)
                    task.RegisterSignalWait(token, signalWait.SignalSet, signalWait.InterruptingOnly
                        ? SignalWaitKind.Interrupting : SignalWaitKind.WaitSet);
                if (!operation.TryInitialize(_resume ??= Resume) ||
                    !operation.TryAddRegistration(TaskAsyncRegistration.From(_fileWait!.Register(operation.CompleteByEvent))))
                    return;
                if (operation.IsActive) task.ArmInterruptingSignalSafetyNet(token, operation.CompleteBySignal);
            }
            catch
            {
                operation.Cancel();
                task.CompleteWaitToken(token);
                throw;
            }
        }

        internal bool TryStart(Waiter? waiter, ITaskAsyncRegistration? registration, int? timeoutMs,
            SyscallManager.SleepSyscallCompletion sleep, out ValueTask<int> result, Func<Action, Timer>? restoreTimer = null)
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
#if FIBER_NATIVE_KERNEL && FIBER_AARCH64_SMP
            if (waiter != null) task._localFutexAfter = task.CommonKernel.CurrentTick + 2;
#endif
            _sleep = sleep;
            _operation = operation;
            result = new ValueTask<int>(this, _source.Version);
            try
            {
                if (!operation.TryInitialize(_resume ??= Resume) || !operation.TryAddRegistration(registration))
                    return true;

                waiter?.BindSuccessCallback(operation.CompleteByEvent);
                if (operation.IsActive && (timeoutMs != null || restoreTimer != null))
                {
                    Timer = restoreTimer != null ? restoreTimer(operation.CompleteByTimer)
                        : task.CommonKernel.ScheduleTimer(timeoutMs!.Value, operation.CompleteByTimer);
                    operation.TryAddRegistration(TaskAsyncRegistration.From(Timer));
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
                if (_fileWait != null)
                {
                    if (_fileTimedOut && reason != WakeReason.Signal) reason = WakeReason.Timer;
                    if (_fileWait is ICheckpointDeferredFileWait deferred && deferred.NeedsDeferredCompletion(reason))
                    {
                        FinishDeferred(deferred);
                        return;
                    }
                    var completed = _fileWait.Complete(reason);
                    if (completed == null) { ArmFile(); return; }
                    Timer?.Cancel();
                    result = completed.Value;
                }
                else result = _waiter is { } waiter
                    ? waiter.Result ? 0 : reason == WakeReason.Timer ? -(int)Errno.ETIMEDOUT : -(int)Errno.ERESTARTSYS
                    : _sleep.Complete(reason == WakeReason.Timer || reason == WakeReason.None);
            }
            catch (Exception error)
            {
                if (_fileWait != null) Timer?.Cancel();
                _source.SetException(error);
                return;
            }

            _source.SetResult(result);
        }

        private async void FinishDeferred(ICheckpointDeferredFileWait deferred)
        {
            try
            {
                var result = await deferred.CompleteDeferred();
                if (_busy && ReferenceEquals(_fileWait, deferred)) _source.SetResult(result);
            }
            catch (Exception error)
            {
                if (_busy && ReferenceEquals(_fileWait, deferred)) _source.SetException(error);
            }
        }

#if FIBER_NATIVE_KERNEL && FIBER_AARCH64_SMP
        internal ulong LocalTicket(out long operation)
        {
            operation = 0;
            if (!_busy || Timer != null || _waiter is not { IsCompleted: false, PiTask: null,
                    CheckpointSupported: true, Key.Kind: FutexKeyKind.Private } waiter ||
                waiter.Ticket == 0 ||
                !ReferenceEquals(waiter.Key.Identity, task.Process.Mem) ||
                _operation is not { IsActive: true } operationHandle ||
                !task.AsyncScope.HasOnlyCheckpointOperation(operationHandle) ||
                task.GetWaitReason(_token) != WakeReason.None)
                return 0;
            var parked = task.ParkedSyscallId(new ValueTask<int>(this, _source.Version));
            if (parked <= 0) return 0;
            operation = parked;
            return waiter.Ticket;
        }

        internal void ConsumeLocal(ulong ticket)
        {
            // The bucket already unlinked the ticket. CancelRegistrations
            // cannot reclaim it, and the subsequent callback sees a terminal
            // operation. No timer, external awaiter or signal competes here.
            if (_waiter?.Ticket != ticket || _operation?.TryCompleteWithoutScheduling() != true)
                throw new InvalidOperationException("Local futex dispatch lost its wait registration.");
            task.CompleteWaitToken(_token);
            Clear();
            _source.Reset();
        }
#endif

        internal bool CancelForRetirement()
        {
            if (!_busy) return false;
            _operation?.Cancel();
            if (_fileWait != null) Timer?.Cancel();
            task.CompleteWaitToken(_token);
            Clear();
            _source.Reset(); // Release the unconsumed continuation; this task cannot resume.
            return true;
        }

        private void Clear()
        {
            _busy = false;
            _fileTimedOut = false;
            _token = default;
            _waiter = null;
            (_fileWait as IDisposable)?.Dispose();
            _fileWait = null;
            _operation = null;
            Timer = null;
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
