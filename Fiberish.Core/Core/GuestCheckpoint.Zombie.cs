using Fiberish.Core.VFS.TTY;

namespace Fiberish.Core;

/// <summary>Wait-visible state of a reparented process after all tasks and resources have retired.</summary>
public sealed class CheckpointZombieProcess
{
    public CheckpointProcess Process { get; set; } = new();
    public int ExitStatus { get; set; }
    public bool ExitedBySignal { get; set; }
    public int TermSignal { get; set; }
    public bool CoreDumped { get; set; }
    public bool HasControllingTty { get; set; }
    public long UserCpuNs { get; set; }
    public long SystemCpuNs { get; set; }
    public long ChildrenUserCpuNs { get; set; }
    public long ChildrenSystemCpuNs { get; set; }
}

public partial class Process
{
    /// <summary>True only for an inert restored zombie with no VM or descriptor table.</summary>
    internal bool IsCheckpointZombie { get; private set; }

    private Process(int zombiePid)
    {
        TGID = zombiePid;
        Mem = null!;
        Syscalls = null!;
        UTS = new UTSNamespace();
#if FIBER_NATIVE_KERNEL
        ResourceLimits = new ResourceLimitTable(NativeState, DefaultResourceLimits);
#else
        ResourceLimits = (ResourceLimit[])DefaultResourceLimits.Clone();
#endif
        MemoryReleased = true;
        IsCheckpointZombie = true;
    }

    internal CheckpointZombieProcess CaptureZombieCheckpoint(TtyDiscipline? tty = null)
    {
        if (State != ProcessState.Zombie || Kind != ProcessKind.Normal || TGID <= 0 || PPID <= 0 ||
            Threads.Count != 0 || RunningTask != null || !MemoryReleased || !HasFrozenCpuTimeSnapshot ||
            Children.Count != 0 || SemUndo.Count != 0 || AlarmTimer != null || ItimerRealIntervalMs != 0 ||
            PosixTimers.Count != 0 || HasArmedCpuItimer || PtraceChildren?.Count > 0 || PtraceExit != null ||
            HasWaitableStop || HasWaitableContinue || IdentityCapabilityConstraint != null ||
            (!IsCheckpointZombie && (Syscalls == null || !Syscalls.IsClosedForZombieCheckpoint)))
            throw new NotSupportedException($"Zombie {TGID} has live resources, tracing, timers, children, or unfrozen accounting.");
        if (ControllingTty != null && !ReferenceEquals(ControllingTty, tty))
            throw new NotSupportedException($"Zombie {TGID} has a separate controlling terminal.");
        if (_stateChangeEvent?.HasCheckpointWaiters == true)
            throw new CheckpointNotQuiescentException($"Zombie {TGID} has a pending state-change waiter.");
        var state = new CheckpointZombieProcess
        {
            Process = CaptureProcessMetadata(), ExitStatus = ExitStatus, ExitedBySignal = ExitedBySignal,
            TermSignal = TermSignal, CoreDumped = CoreDumped, HasControllingTty = ControllingTty != null, UserCpuNs = FrozenUserCpuTimeNs,
            SystemCpuNs = FrozenSystemCpuTimeNs, ChildrenUserCpuNs = FrozenChildrenUserCpuTimeNs,
            ChildrenSystemCpuNs = FrozenChildrenSystemCpuTimeNs
        };
        ValidateZombieCheckpoint(state);
        return state;
    }

    internal static void ValidateZombieCheckpoint(CheckpointZombieProcess state)
    {
        if (state?.Process == null || state.Process.Pid <= 0 || state.Process.Ppid <= 0 ||
            state.Process.Pid == state.Process.Ppid || state.Process.IdentityCapabilityFilterId != 0 ||
            state.UserCpuNs < 0 || state.SystemCpuNs < 0 || state.ChildrenUserCpuNs < 0 || state.ChildrenSystemCpuNs < 0 ||
            state.UserCpuNs > long.MaxValue - state.ChildrenUserCpuNs ||
            state.SystemCpuNs > long.MaxValue - state.ChildrenSystemCpuNs ||
            (state.ExitedBySignal ? state.TermSignal is < 1 or > 64 : state.TermSignal != 0 || state.CoreDumped))
            throw new InvalidDataException("Invalid zombie process checkpoint.");
    }

    internal static Process RestoreZombieCheckpoint(CheckpointZombieProcess state, TtyDiscipline? tty = null)
    {
        ValidateZombieCheckpoint(state);
        if (state.HasControllingTty && tty == null)
            throw new InvalidDataException("Zombie controlling terminal is missing.");
        var result = new Process(state.Process.Pid);
        result.RestoreCheckpoint(state.Process);
        result.State = ProcessState.Zombie;
        result.ExitStatus = state.ExitStatus;
        result.ExitedBySignal = state.ExitedBySignal;
        result.TermSignal = state.TermSignal;
        result.CoreDumped = state.CoreDumped;
        result.ControllingTty = state.HasControllingTty ? tty : null;
        result.FrozenUserCpuTimeNs = state.UserCpuNs;
        result.FrozenSystemCpuTimeNs = state.SystemCpuNs;
        result.FrozenChildrenUserCpuTimeNs = state.ChildrenUserCpuNs;
        result.FrozenChildrenSystemCpuTimeNs = state.ChildrenSystemCpuNs;
        result.HasFrozenCpuTimeSnapshot = true;
        return result;
    }
}
