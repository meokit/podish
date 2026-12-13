using Fiberish.Native;

namespace Fiberish.Core;

public sealed class CheckpointSignalAction
{
    public int Signal { get; set; }
    public ulong Handler { get; set; }
    public uint Flags { get; set; }
    public ulong Restorer { get; set; }
    public ulong Mask { get; set; }
}

public sealed class CheckpointProcess
{
    public int Pid { get; set; }
    public int Ppid { get; set; }
    public int Sid { get; set; }
    public int Pgid { get; set; }
    public int Uid { get; set; }
    public int Gid { get; set; }
    public int Euid { get; set; }
    public int Egid { get; set; }
    public int Suid { get; set; }
    public int Sgid { get; set; }
    public int Fsuid { get; set; }
    public int Fsgid { get; set; }
    public int[] Groups { get; set; } = [];
    public uint[] Effective { get; set; } = [];
    public uint[] Permitted { get; set; } = [];
    public uint[] Inheritable { get; set; } = [];
    public uint[] Bounding { get; set; } = [];
    public ResourceLimit[] Limits { get; set; } = [];
    public UTSNamespace Uts { get; set; } = new();
    public int Umask { get; set; }
    public int ParentDeathSignal { get; set; }
    public bool ChildSubreaper { get; set; }
    public int Dumpable { get; set; }
    public bool NoNewPrivs { get; set; }
    public int IdentityCapabilityFilterId { get; set; }
    public bool KeepCapabilities { get; set; }
    public bool LinuxCapabilityTransitions { get; set; }
    public bool StrictIdentityCapabilities { get; set; }
    public int TscMode { get; set; }
    public bool ThpDisabled { get; set; }
    public long TimerSlackNs { get; set; }
    public long DefaultTimerSlackNs { get; set; }
    public bool HasExeced { get; set; }
    public int NextPosixTimerId { get; set; }
    public long LastCpuSoftWarningSec { get; set; }
    public int MembarrierCommands { get; set; }
    public long ExitedThreadsUserNs { get; set; }
    public long ExitedThreadsSystemNs { get; set; }
    public long ChildrenUserNs { get; set; }
    public long ChildrenSystemNs { get; set; }
    public byte[] ExecutablePath { get; set; } = [];
    public byte[][] Arguments { get; set; } = [];
    public byte[] CommandLine { get; set; } = [];
    public byte[] AuxiliaryVector { get; set; } = [];
    public string Comm { get; set; } = "";
    public List<CheckpointSignalAction> Signals { get; set; } = [];
    public ulong PendingSignals { get; set; }
    public List<CheckpointSignalInfo> PendingQueue { get; set; } = [];

    internal int CpuAccountingVersionOffset =>
        (ExitedThreadsUserNs | ExitedThreadsSystemNs | ChildrenUserNs | ChildrenSystemNs) != 0 ? 256 : 0;
}

public partial class Process
{
    internal CheckpointProcess CaptureCheckpoint(bool allowChildren = false)
    {
        if (State != ProcessState.Running || Kind != ProcessKind.Normal || (!allowChildren && Children.Count != 0) || SemUndo.Count != 0 ||
            AlarmTimer != null || ItimerRealIntervalMs != 0 || PosixTimers.Count != 0 || HasArmedCpuItimer ||
            PtraceChildren?.Count > 0 ||
            PtraceExit != null || MemoryReleased || HasWaitableStop || HasWaitableContinue || ExitedBySignal || CoreDumped)
            throw new NotSupportedException("Process has unsupported child, timer, pending signal, tracing, IPC, or lifecycle state.");
        return CaptureProcessMetadata();
    }

    private CheckpointProcess CaptureProcessMetadata()
    {
        return new CheckpointProcess
        {
            Pid = TGID, Ppid = PPID, Sid = SID, Pgid = PGID, Uid = UID, Gid = GID, Euid = EUID, Egid = EGID,
            Suid = SUID, Sgid = SGID, Fsuid = FSUID, Fsgid = FSGID, Groups = [.. SupplementaryGroups],
            Effective = [.. CapEffective], Permitted = [.. CapPermitted], Inheritable = [.. CapInheritable], Bounding = [.. CapBounding],
            Limits = [.. ResourceLimits], Uts = UTS.Clone(), Umask = Umask, ParentDeathSignal = ParentDeathSignal,
            ChildSubreaper = IsChildSubreaper, Dumpable = Dumpable, NoNewPrivs = NoNewPrivs, KeepCapabilities = KeepCapabilities,
            LinuxCapabilityTransitions = UseLinuxCapabilityTransitions, StrictIdentityCapabilities = StrictIdentityCapabilities,
            TscMode = TscMode, ThpDisabled = ThpDisabled, TimerSlackNs = TimerSlackNs, DefaultTimerSlackNs = DefaultTimerSlackNs,
            HasExeced = HasExeced, NextPosixTimerId = NextPosixTimerId, LastCpuSoftWarningSec = LastCpuSoftWarningSec, MembarrierCommands = MembarrierRegisteredCommands,
            ExitedThreadsUserNs = ExitedThreadsUserCpuTimeNs, ExitedThreadsSystemNs = ExitedThreadsSystemCpuTimeNs,
            ChildrenUserNs = ChildrenUserCpuTimeNs, ChildrenSystemNs = ChildrenSystemCpuTimeNs,
            ExecutablePath = [.. ExecutablePathRaw], Arguments = CommandLineArgumentBytes.Select(x => x.ToArray()).ToArray(),
            CommandLine = [.. CommandLineRaw], AuxiliaryVector = [.. AuxiliaryVector], Comm = Comm,
            PendingSignals = PendingProcessSignals,
            PendingQueue = PendingProcessSignalQueue.Snapshot().Select(CheckpointSignalInfo.Capture).ToList(),
            Signals = SignalActions.Select(p => new CheckpointSignalAction { Signal = p.Key, Handler = p.Value.Handler,
                Flags = p.Value.Flags, Restorer = p.Value.Restorer, Mask = p.Value.Mask }).ToList()
        };
    }

    internal void RestoreCheckpoint(CheckpointProcess s)
    {
        if (s.Pid != TGID || s.Groups == null || s.Effective?.Length != 2 || s.Permitted?.Length != 2 ||
            s.Inheritable?.Length != 2 || s.Bounding?.Length != 2 || s.Limits?.Length != ResourceLimits.Length ||
            s.Uts == null || s.ExecutablePath == null || s.Arguments == null || s.Arguments.Any(a => a == null) ||
            s.CommandLine == null || s.AuxiliaryVector == null || s.Comm == null || s.Signals == null ||
            s.Signals.Any(a => a == null || a.Signal < 1 || a.Signal > 64) || s.Signals.Select(a => a.Signal).Distinct().Count() != s.Signals.Count ||
            s.Limits.Any(x => x.Soft > x.Hard) || s.ExitedThreadsUserNs < 0 || s.ExitedThreadsSystemNs < 0 ||
            s.ChildrenUserNs < 0 || s.ChildrenSystemNs < 0)
            throw new InvalidDataException("Invalid process checkpoint.");
        CheckpointSignalInfo.Validate(s.PendingQueue, s.PendingSignals);
        PendingProcessSignals = s.PendingSignals;
        PendingProcessSignalQueue.Restore(s.PendingQueue.Select(x => x.Restore()));
        PPID = s.Ppid; SID = s.Sid; PGID = s.Pgid; UID = s.Uid; GID = s.Gid; EUID = s.Euid; EGID = s.Egid;
        SUID = s.Suid; SGID = s.Sgid; FSUID = s.Fsuid; FSGID = s.Fsgid; SupplementaryGroups.AddRange(s.Groups);
        s.Effective.CopyTo(CapEffective, 0); s.Permitted.CopyTo(CapPermitted, 0); s.Inheritable.CopyTo(CapInheritable, 0);
        s.Bounding.CopyTo(CapBounding, 0);
#if FIBER_NATIVE_KERNEL
        ResourceLimits.Replace(s.Limits);
#else
        s.Limits.CopyTo(ResourceLimits, 0);
#endif
        UTS = s.Uts.Clone(); Umask = s.Umask;
        ParentDeathSignal = s.ParentDeathSignal; IsChildSubreaper = s.ChildSubreaper; Dumpable = s.Dumpable;
        NoNewPrivs = s.NoNewPrivs; KeepCapabilities = s.KeepCapabilities; UseLinuxCapabilityTransitions = s.LinuxCapabilityTransitions;
        StrictIdentityCapabilities = s.StrictIdentityCapabilities; TscMode = s.TscMode; ThpDisabled = s.ThpDisabled;
        TimerSlackNs = s.TimerSlackNs; DefaultTimerSlackNs = s.DefaultTimerSlackNs; HasExeced = s.HasExeced;
        NextPosixTimerId = s.NextPosixTimerId; LastCpuSoftWarningSec = s.LastCpuSoftWarningSec;
        ExitedThreadsUserCpuTimeNs = s.ExitedThreadsUserNs; ExitedThreadsSystemCpuTimeNs = s.ExitedThreadsSystemNs;
        ChildrenUserCpuTimeNs = s.ChildrenUserNs; ChildrenSystemCpuTimeNs = s.ChildrenSystemNs;
        MembarrierRegisteredCommands = s.MembarrierCommands; ExecutablePathRaw = [.. s.ExecutablePath];
        CommandLineArgumentBytes = s.Arguments.Select(a => a.ToArray()).ToArray(); CommandLineRaw = [.. s.CommandLine];
        AuxiliaryVector = [.. s.AuxiliaryVector]; Comm = s.Comm;
        foreach (var action in s.Signals) SignalActions.Add(action.Signal, new SigAction
            { Handler = action.Handler, Flags = action.Flags, Restorer = action.Restorer, Mask = action.Mask });
    }
}
