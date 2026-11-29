using Fiberish.Native;
using Fiberish.Syscalls;

namespace Fiberish.Core;

public partial class FiberTask
{
    internal PtraceState? Ptrace { get; set; }
    internal SigInfo? PtraceResumeSignal { get; set; }
    internal bool PtraceDeferredSyscall { get; set; }
    internal uint PtraceSyscallNumber { get; set; } = uint.MaxValue;
    internal bool PtraceInSyscall { get; set; }
    internal ulong PtraceSyscallArg0 { get; set; }
    private long? _ptraceInterruptedSyscall;
    private bool _ptraceSyscallExitPending;
    private bool _ptraceExecPending;
    private int? _ptraceFatalExit;
    private bool _ptraceCoreDumped;

    internal void PtraceExec()
    {
        _ptraceExecPending = Ptrace != null;
    }

    internal bool PtraceSyscallCompleted()
    {
        if (Ptrace == null) return false;
        _ptraceSyscallExitPending = true;
        return PtraceReportSyscallCompletion();
    }

    private bool PtraceReportSyscallCompletion()
    {
        if (!_ptraceSyscallExitPending) return false;
        if (Ptrace is not { } state)
        {
            _ptraceSyscallExitPending = false;
            _ptraceExecPending = false;
            return false;
        }
        if (state.Stopped)
        {
            Status = FiberTaskStatus.Waiting;
            return true;
        }
        if (_ptraceExecPending)
        {
            _ptraceExecPending = false;
            if ((state.Options & PtraceOptions.Exec) != 0)
                state.Stop(PtraceStop.Event, (int)Signal.SIGTRAP, PtraceEvent.Exec, (uint)TID);
            else if (!state.Seized)
                state.Stop(PtraceStop.Signal, (int)Signal.SIGTRAP, info: new SigInfo
                {
                    Signo = (int)Signal.SIGTRAP,
                    Code = 0,
                    Pid = PID,
                    Uid = (uint)Process.UID
                });
            if (state.Stopped) return true;
        }
        _ptraceSyscallExitPending = false;
        if (state.SyscallTracing)
            state.Stop(PtraceStop.SyscallExit, PtraceSyscallSignal(state), message: 2);
        else if (state.SingleStep)
            PtraceStepComplete(state);
        return state.Stopped;
    }

    internal static int PtraceSyscallSignal(PtraceState state) =>
        (int)Signal.SIGTRAP | ((state.Options & PtraceOptions.Sysgood) != 0 ? 0x80 : 0);

    private void PtraceStepComplete(PtraceState state)
    {
        state.SingleStep = false;
        state.Stop(PtraceStop.Signal, (int)Signal.SIGTRAP, info: new SigInfo
        {
            Signo = (int)Signal.SIGTRAP,
            Code = 2, // TRAP_TRACE
            HasAddr = true,
            Addr = (uint)CPU.InstructionPointer,
            ArmFaultAddress = CPU.IsAArch64 ? CPU.InstructionPointer : null
        });
    }

    private bool PtraceParked()
    {
        if (Ptrace is not { } state || (!state.Stopped && !state.Listening)) return false;

        var pending = GetVisiblePendingSignals();
        if ((pending & (1UL << ((int)Signal.SIGKILL - 1))) != 0)
        {
            TerminateBySignal((int)Signal.SIGKILL, false, reportPtraceEvent: false);
            return true;
        }

        if (state.Listening &&
            (state.InterruptPending || (pending & (1UL << ((int)Signal.SIGCONT - 1))) != 0))
        {
            state.InterruptPending = false;
            state.Stop(PtraceStop.Event, (int)Signal.SIGTRAP, PtraceEvent.Stop);
        }

        Status = FiberTaskStatus.Waiting;
        return true;
    }

    private bool PtraceBeforeGuestRun()
    {
        if (_ptraceFatalExit is int signal)
        {
            _ptraceFatalExit = null;
            TerminateBySignal(signal, _ptraceCoreDumped, reportPtraceEvent: false);
            return true;
        }
        if (!PtraceDeferredSyscall) return false;
        PtraceDeferredSyscall = false;
        Process.Syscalls.HandlePtraceDeferredSyscall(this);
        if (!Exited && Ptrace?.Stopped != true) CommonKernel.Schedule(this);
        return true;
    }

    private void PtraceResolveInterruptedSyscall(int signal = 0, SigAction action = default)
    {
        if (_ptraceInterruptedSyscall is not long result) return;
        _ptraceInterruptedSyscall = null;

        // A tracer may suppress or replace the signal, or set a different return value.
        var currentResult = CPU.IsAArch64 ? (long)CPU.ReturnValue : (int)CPU.ReturnValue;
        if (currentResult != result || CPU.InstructionPointer != SyscallEip + (CPU.IsAArch64 ? 4UL : 2UL)) return;
        var restart = signal == 0 || action.Handler <= 1 ||
                      result == -(int)Errno.ERESTARTNOINTR ||
                      (result == -(int)Errno.ERESTARTSYS && (action.Flags & LinuxConstants.SA_RESTART) != 0);

        if ((action.Handler > 1 && IsSyscallNeverRestart(this, SyscallNr, SyscallArg1, SyscallArg2)) ||
            (IsStopSignal(signal) && IsSyscallInterruptedByStopSignal(this, SyscallNr, SyscallArg1)))
            restart = false;

        if (restart)
        {
            CPU.InstructionPointer = SyscallEip;
            if (CPU.IsAArch64)
            {
                CPU.WriteArmRegister(0, PtraceSyscallArg0);
                CPU.WriteArmRegister(8, PtraceSyscallNumber);
            }
            else CPU.SetSyscallResult(PtraceSyscallNumber);
        }
        else CPU.SetSyscallResult(-(int)Errno.EINTR);
    }

    private bool PtraceSignalStop(SigInfo info)
    {
        if (Ptrace is not { } state || info.Signo == (int)Signal.SIGKILL) return false;
        if (state.InterruptPending && info.Signo == (int)Signal.SIGSTOP)
        {
            state.InterruptPending = false;
            state.Stop(PtraceStop.Event, (int)Signal.SIGTRAP, PtraceEvent.Stop);
        }
        else
            state.Stop(PtraceStop.Signal, info.Signo, info: info);
        return true;
    }

    internal void PtraceClone(FiberTask child, uint flags)
    {
        if (Ptrace is not { } state || (flags & LinuxConstants.CLONE_UNTRACED) != 0) return;
        var ev = (flags & LinuxConstants.CLONE_VFORK) != 0 ? PtraceEvent.Vfork
            : (flags & 0xff) == (uint)Signal.SIGCHLD ? PtraceEvent.Fork : PtraceEvent.Clone;
        var report = (state.Options & (PtraceOptions)(1u << (int)ev)) != 0;
        if (!report && (flags & LinuxConstants.CLONE_PTRACE) == 0) return;

        PtraceState.Attach(state.Tracer, child, state.Seized, state.Options);
        if (state.Seized)
            child.Ptrace!.Stop(PtraceStop.Event, (int)Signal.SIGTRAP, PtraceEvent.Stop);
        else
            child.PostSignal((int)Signal.SIGSTOP);
        if (report) state.Stop(PtraceStop.Event, (int)Signal.SIGTRAP, ev, (uint)child.TID);
    }

    internal void PtraceRetire()
    {
        if (Process.PtraceChildren is { Count: > 0 } children)
            foreach (var state in children.Values.Where(state => state.Tracer == this).ToArray())
                state.Detach(tracerExiting: true);

        if (Ptrace is not { Exited: false } trace) return;
        if (trace.IsLeader)
            Process.PtraceExit = trace;
        else if (Process.State == ProcessState.Zombie)
            trace.ReportExit(SyscallManager.EncodeWaitExitStatus(Process), SyscallManager.BuildSigchldInfoForExit(Process));
        else
            trace.ReportExit((ExitStatus & 0xff) << 8,
                new SigInfo { Signo = (int)Signal.SIGCHLD, Status = ExitStatus & 0xff, Code = 1 });
    }
}
