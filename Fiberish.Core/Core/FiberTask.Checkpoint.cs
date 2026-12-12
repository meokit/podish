namespace Fiberish.Core;

public partial class FiberTask
{
    internal void RestoreCheckpointInterruptingSignal(int? signal) => InterruptingSignal = signal;

    internal void AssertCheckpointWaiting()
    {
        CommonKernel.AssertSchedulerThread();
        if (Status != FiberTaskStatus.Waiting || ExecutionMode != TaskExecutionMode.WaitingAsyncSyscall || Exited ||
            Continuation != null || PendingSyscall == null || PendingWideSyscall != null || BlockingTimer != null ||
            _activeWaitId == 0 || _activeWaitContinuation == null || _hasPendingAsyncSyscallCompletion ||
            _pendingAsyncSyscallError != null || _pendingFilePage != null || _pendingFaultFromInterrupt ||
            _pendingMemoryFaultSignal != null || _hasDeferredSignalMaskRestore ||
            (_signalWaitId != 0 && !HasCheckpointSignalWait) || _yieldAfterFutexWake ||
            !_handlingAsyncSyscall || VforkDoneEvent != null || VforkParent != null)
            throw new CheckpointNotQuiescentException("Task has an unsupported or transient wait state.");
        AssertCheckpointUntraced();
    }

    internal void AssertCheckpointRunnable()
    {
        CommonKernel.AssertSchedulerThread();
        if (Status != FiberTaskStatus.Ready || ExecutionMode != TaskExecutionMode.RunningGuest || Exited ||
            Continuation != null || PendingSyscall != null || PendingWideSyscall != null || BlockingTimer != null ||
            _activeWaitId != 0 || _activeWaitContinuation != null || _hasPendingAsyncSyscallCompletion ||
            _pendingAsyncSyscallError != null || _pendingFilePage != null || _pendingFaultFromInterrupt ||
            _pendingMemoryFaultSignal != null || _hasDeferredSignalMaskRestore || _signalWaitId != 0 || _yieldAfterFutexWake ||
            _handlingAsyncSyscall || !AsyncScope.IsCheckpointQuiescent || VforkDoneEvent != null || VforkParent != null)
            throw new CheckpointNotQuiescentException("Task has an active wait, continuation, fault, or other transient state.");
        AssertCheckpointUntraced();
    }

    private void AssertCheckpointUntraced()
    {
        if (Ptrace != null || PtraceResumeSignal != null || PtraceDeferredSyscall)
            throw new NotSupportedException("Active ptrace state is not supported by checkpoints.");
    }
}
