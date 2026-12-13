using System.Text.Json;
using System.Text.Json.Serialization;
using Fiberish.Native;
using Fiberish.Core.VFS.TTY;
using Fiberish.Memory;
using Fiberish.Syscalls;
using Fiberish.VFS;

namespace Fiberish.Core;

public sealed class CheckpointTask
{
    public int Tid { get; set; }
    public int SeccompFilterId { get; set; }
    public ulong SignalMask { get; set; }
    public int? InterruptingSignal { get; set; }
    public ulong PendingSignals { get; set; }
    public List<CheckpointSignalInfo> PendingQueue { get; set; } = [];
    public ulong AltStackSp { get; set; }
    public ulong AltStackSize { get; set; }
    public int AltStackFlags { get; set; }
    public ulong ChildClearTid { get; set; }
    public ulong RobustListHead { get; set; }
    public uint RobustListSize { get; set; }
    public ulong SyscallEip { get; set; }
    public uint SyscallNr { get; set; }
    public uint SyscallArg1 { get; set; }
    public uint SyscallArg2 { get; set; }
    public uint SyscallArg3 { get; set; }
    public bool PtraceInSyscall { get; set; }
    public uint PtraceSyscallNumber { get; set; }
    public ulong PtraceSyscallArg0 { get; set; }
    public int LastVirtualCpu { get; set; }
    public int Nice { get; set; }
    public int Policy { get; set; }
    public int RtPriority { get; set; }
    public bool ResetOnFork { get; set; }
    public ulong Affinity { get; set; } = ulong.MaxValue;
    public long RrUsedNs { get; set; }

    internal void RestoreScheduling(FiberTask task)
    {
        var rt = Policy is LinuxConstants.SCHED_FIFO or LinuxConstants.SCHED_RR;
        if (Nice is < -20 or > 19 ||
            (!rt && Policy is not (LinuxConstants.SCHED_OTHER or LinuxConstants.SCHED_BATCH or LinuxConstants.SCHED_IDLE)) ||
            (rt ? RtPriority is < 1 or > 99 : RtPriority != 0) ||
            RrUsedNs is < 0 or >= FiberTask.RoundRobinNs || (Affinity & task.AvailableCpus) == 0)
            throw new InvalidDataException("Invalid scheduling state or incompatible virtual CPU topology.");
        task.Nice = Nice;
        task.Policy = Policy;
        task.RtPriority = RtPriority;
        task.ResetOnFork = ResetOnFork;
        task.Affinity = Affinity;
        task.RrUsedNs = RrUsedNs;
        if ((task.AllowedCpus & (1UL << task.LastVirtualCpu)) == 0)
            task.LastVirtualCpu = System.Numerics.BitOperations.TrailingZeroCount(task.AllowedCpus);
    }

    public long UserCpuTimeNs { get; set; }
    public long SystemCpuTimeNs { get; set; }
}

/// <summary>A versioned single-task checkpoint. The runtime and mounts are supplied at restore.</summary>
public sealed class GuestCheckpointSnapshot
{
    public List<CheckpointParkedTask> Parked { get; set; } = [];
    public List<CheckpointSeccompFilter> SeccompFilters { get; set; } = [];
    public int Version { get; set; } = 1;
    public EngineSnapshot Engine { get; set; } = new();
    public CheckpointProcess Process { get; set; } = new();
    public CheckpointTask Task { get; set; } = new();
    public FileGraphSnapshot FileGraph { get; set; } = new();
    public CheckpointCwdSnapshot Cwd { get; set; } = new();
    // Frontend captures and validates the portable mounted-resource configuration.
    public byte[] MountDigest { get; set; } = [];
    public List<FileDescriptorSnapshot> Descriptors { get; set; } = [];
    public int NextTaskId { get; set; }
    public int InitPid { get; set; }
    public ulong BrkAddr { get; set; }
    public ulong BrkBase { get; set; }
    public uint SigReturnAddr { get; set; }
    public uint RtSigReturnAddr { get; set; }
    public bool HasControllingTty { get; set; }
    public TtyCheckpoint? Tty { get; set; }

    public void Write(Stream destination) => JsonSerializer.Serialize(destination, this, GuestCheckpointJsonContext.Default.GuestCheckpointSnapshot);
    public static GuestCheckpointSnapshot Read(Stream source) =>
        JsonSerializer.Deserialize(source, GuestCheckpointJsonContext.Default.GuestCheckpointSnapshot) ??
        throw new InvalidDataException("Empty guest checkpoint.");
}

[JsonSerializable(typeof(GuestCheckpointSnapshot))]
internal partial class GuestCheckpointJsonContext : JsonSerializerContext;

public sealed class CheckpointNotQuiescentException(string message) : InvalidOperationException(message);

public static class GuestCheckpoint
{
    /// <summary>Call on the scheduler owner thread between guest slices. External producers must be quiesced.</summary>
    public static GuestCheckpointSnapshot Capture(KernelRuntime runtime, KernelScheduler scheduler, FiberTask task,
        Func<LinuxFile, string> guestPath)
    {
        ArgumentNullException.ThrowIfNull(runtime); ArgumentNullException.ThrowIfNull(scheduler);
        ArgumentNullException.ThrowIfNull(task); ArgumentNullException.ThrowIfNull(guestPath);
        var tasks = scheduler.CaptureCheckpointTasks();
        if (tasks.Length != 1 || !ReferenceEquals(tasks[0], task) || scheduler.GetProcessesSnapshot().Count != 1)
            throw new NotSupportedException("Checkpoint requires exactly one registered task and process.");
        if (!ReferenceEquals(task.CommonKernel, scheduler) || !ReferenceEquals(task.CPU, runtime.Engine) ||
            !ReferenceEquals(task.Process.Mem, runtime.Syscalls.Mem) || !ReferenceEquals(task.Process.Syscalls, runtime.Syscalls) ||
            task.TID != task.PID || task.Process.Threads.Count != 1)
            throw new NotSupportedException("Only the runtime's main task is supported.");
        var (foreground, normal) = scheduler.CaptureCheckpointRunQueues();
        var captureTime = GuestCheckpointWaits.CaptureTime.AtBoundary(scheduler);
        FlushCheckpointFileBackings([task]);
        var graph = new FileGraphCaptureContext(guestPath, syscalls: runtime.Syscalls);
        var snapshot = CaptureProcess(task, scheduler, graph, 1, false);
        CheckpointSeccomp.Capture(snapshot.SeccompFilters, [(task, snapshot.Task)], [(task.Process, snapshot.Process)]);
        snapshot.Parked = GuestCheckpointWaits.Capture(scheduler, tasks, foreground, normal, graph, captureTime);
        snapshot.FileGraph = GuestCheckpointWaits.FinishFileGraph(scheduler, foreground, normal, graph);
        snapshot.Version = CheckpointSeccomp.Version(GuestCheckpointWaits.ImageVersion(snapshot.Parked), snapshot.SeccompFilters.Count);
        snapshot.Version += snapshot.FileGraph.FeatureVersionOffset + snapshot.Process.CpuAccountingVersionOffset +
            snapshot.Engine.PrivateBackingVersionOffset;
        return snapshot;
    }

    internal static void FlushCheckpointFileBackings(IEnumerable<FiberTask> addressSpaces)
    {
        var hostFiles = new Dictionary<HostInode, LinuxFile>(ReferenceEqualityComparer.Instance);
        void Collect(LinuxFile? file)
        {
            file = file?.MmapIoFile ?? file;
            if (file?.OpenedInode is not HostInode { Type: InodeType.File } host || file.IsPathOnly)
                return;
            if (!hostFiles.TryGetValue(host, out var previous) ||
                ((previous.Flags & FileFlags.O_ACCMODE) == FileFlags.O_RDONLY &&
                 (file.Flags & FileFlags.O_ACCMODE) != FileFlags.O_RDONLY))
                hostFiles[host] = file;
        }

        foreach (var task in addressSpaces)
        {
            task.Process.Mem.CaptureDirtySharedPages(task.CPU);
            foreach (var vma in task.Process.Mem.VMAs)
                if ((vma.Flags & MapFlags.Shared) != 0) Collect(vma.File);
            foreach (var file in task.Process.Syscalls.FDs.Values)
                Collect(file);
        }

        foreach (var (inode, file) in hostFiles)
            inode.FlushCheckpointData(file);
    }

    internal static GuestCheckpointSnapshot CaptureProcess(FiberTask task, KernelScheduler scheduler,
        FileGraphCaptureContext graph, int attachmentCount, bool allowChildren,
        List<FileDescriptorSnapshot>? capturedDescriptors = null, bool binderCaptured = false)
    {
        var sys = task.Process.Syscalls;
        var memory = task.Process.Mem;
        if (task.Process.ControllingTty != null && !ReferenceEquals(task.Process.ControllingTty, sys.Tty))
            throw new NotSupportedException("A separate controlling terminal is not supported.");
        if (!sys.SysVShm.IsCheckpointEmpty || !sys.SysVSem.IsCheckpointEmpty)
            throw new NotSupportedException("System V IPC state is not supported.");
        if (sys.ProcessRoot.Mount != sys.RootMount || sys.ProcessRoot.Dentry != sys.RootMount?.Root)
            throw new NotSupportedException("A changed process root is not supported.");
        var process = task.Process.CaptureCheckpoint(allowChildren);
        var descriptors = capturedDescriptors ?? sys.CaptureFileDescriptors(graph, attachmentCount > 1);
        if (!binderCaptured) graph.CaptureBinderState(sys);
        var engine = EngineSnapshotCodec.CaptureForTask(task.CPU, memory, graph, attachmentCount);
        return new GuestCheckpointSnapshot
        {
            Engine = engine, Process = process, Descriptors = descriptors,
            Cwd = sys.CaptureCheckpointCwd(graph),
            NextTaskId = scheduler.SnapshotNextTaskId, InitPid = scheduler.InitPid,
            BrkAddr = sys.BrkAddr, BrkBase = sys.BrkBase, SigReturnAddr = sys.SigReturnAddr,
            RtSigReturnAddr = sys.RtSigReturnAddr, HasControllingTty = task.Process.ControllingTty != null,
            Tty = sys.Tty?.CaptureCheckpoint(),
            Task = CaptureTask(task)
        };
    }

    internal static CheckpointTask CaptureTask(FiberTask task)
    {
        return new CheckpointTask { Tid = task.TID, SignalMask = task.SignalMask, InterruptingSignal = task.InterruptingSignal, PendingSignals = task.PendingSignals,
                PendingQueue = task.PendingSignalQueue.Lock(q => q.Select(CheckpointSignalInfo.Capture).ToList()), AltStackSp = task.AltStackSp,
                AltStackSize = task.AltStackSize, AltStackFlags = task.AltStackFlags, ChildClearTid = task.ChildClearTidPtr,
                RobustListHead = task.RobustListHead, RobustListSize = task.RobustListSize, SyscallEip = task.SyscallEip,
                SyscallNr = task.SyscallNr, SyscallArg1 = task.SyscallArg1, SyscallArg2 = task.SyscallArg2,
                SyscallArg3 = task.SyscallArg3, PtraceInSyscall = task.PtraceInSyscall, PtraceSyscallNumber = task.PtraceSyscallNumber,
                Nice = task.Nice, Policy = task.Policy, RtPriority = task.RtPriority, ResetOnFork = task.ResetOnFork,
                Affinity = task.Affinity, RrUsedNs = task.RrUsedNs,
                PtraceSyscallArg0 = task.PtraceSyscallArg0, LastVirtualCpu = task.LastVirtualCpu, UserCpuTimeNs = task.UserCpuTimeNs, SystemCpuTimeNs = task.SystemCpuTimeNs };
    }

    /// <summary>Restore into an empty scheduler and address space after the frontend has mounted resources.</summary>
    public static FiberTask RestoreInto(GuestCheckpointSnapshot snapshot, KernelRuntime runtime, KernelScheduler scheduler,
        Func<FileDescriptionSnapshot, PathLocation> resolve)
    {
        ArgumentNullException.ThrowIfNull(snapshot); ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(scheduler); ArgumentNullException.ThrowIfNull(resolve);
        if (snapshot.Task == null || snapshot.Parked == null || snapshot.FileGraph == null || snapshot.Process == null ||
            snapshot.Engine == null ||
            !CheckpointSeccomp.MatchesVersion(snapshot.Version - snapshot.FileGraph.FeatureVersionOffset -
                snapshot.Process.CpuAccountingVersionOffset - snapshot.Engine.PrivateBackingVersionOffset,
                snapshot.Parked, snapshot.SeccompFilters))
            throw new InvalidDataException("Invalid checkpoint task state or version.");
        GuestCheckpointWaits.Validate(snapshot.Parked, [snapshot.Task.Tid], snapshot.Parked.Count == 0 ? [snapshot.Task.Tid] : []);
        return RestoreInto(snapshot, runtime, scheduler, resolve,
            task => CheckpointSeccomp.Restore(snapshot.SeccompFilters, [(task, snapshot.Task)], [(task.Process, snapshot.Process)]),
            (graph, task) => GuestCheckpointWaits.Restore(scheduler, snapshot.Parked,
                new Dictionary<int, FiberTask> { [task.TID] = task }, graph));
    }

    internal static FiberTask RestoreInto(GuestCheckpointSnapshot snapshot, KernelRuntime runtime, KernelScheduler scheduler,
        Func<FileDescriptionSnapshot, PathLocation> resolve, Action<FiberTask> restoreTasks,
        Action<FileGraphRestoreContext, FiberTask> restoreWaits)
    {
        scheduler.AssertCheckpointRestoreTarget();
        using var graph = new FileGraphRestoreContext(snapshot.FileGraph, resolve, runtime.Syscalls, scheduler);
        return RestoreProcess(snapshot, runtime, scheduler, graph, beforeReturn: task =>
        {
            restoreTasks(task);
            graph.RestoreFileState();
            restoreWaits(graph, task);
        });
    }

    internal static FiberTask RestoreProcess(GuestCheckpointSnapshot snapshot, KernelRuntime runtime, KernelScheduler scheduler,
        FileGraphRestoreContext graph, FileGraphSnapshot? sharedGraph = null, Action<FiberTask>? beforeReturn = null,
        bool allowMissingGroupLeader = false)
    {
        var fileGraph = sharedGraph ?? snapshot.FileGraph;
        var kernelVersion = snapshot.Version >= 128 ? snapshot.Version - (fileGraph?.FeatureVersionOffset ?? 0) -
            (snapshot.Process?.CpuAccountingVersionOffset ?? 0) -
            (snapshot.Engine?.PrivateBackingVersionOffset ?? 0) : snapshot.Version;
        if (!(GuestCheckpointWaits.MatchesImageVersion(kernelVersion, snapshot.Parked) || CheckpointSeccomp.MatchesVersion(kernelVersion, snapshot.Parked, snapshot.SeccompFilters)) ||
            snapshot.Engine == null || snapshot.Process == null || snapshot.Task == null ||
            fileGraph == null || snapshot.Cwd == null || snapshot.Descriptors == null || snapshot.Process.Pid <= 0 ||
            snapshot.Task.Tid <= 0 || (!allowMissingGroupLeader && snapshot.Task.Tid != snapshot.Process.Pid) ||
            snapshot.NextTaskId < snapshot.Task.Tid || snapshot.NextTaskId < snapshot.Process.Pid || snapshot.InitPid < 0 ||
            snapshot.Task.LastVirtualCpu < 0 || snapshot.Task.LastVirtualCpu >= KernelScheduler.CheckpointMaximumVirtualCpuCount ||
            snapshot.Task.UserCpuTimeNs < 0 || snapshot.Task.SystemCpuTimeNs < 0 || snapshot.BrkBase != runtime.Syscalls.BrkBase ||
            (snapshot.HasControllingTty && (runtime.Syscalls.Tty == null || snapshot.Tty == null)) ||
            (snapshot.Tty != null && runtime.Syscalls.Tty == null) ||
            (snapshot.Tty != null && snapshot.Tty.ControlCharacters?.Length != 32))
            throw new InvalidDataException("Invalid checkpoint or incompatible runtime.");
        if (snapshot.Task.InterruptingSignal is < 1 or > 64) throw new InvalidDataException("Invalid interrupting signal.");
        CheckpointSignalInfo.Validate(snapshot.Task.PendingQueue, snapshot.Task.PendingSignals);
        var sys = runtime.Syscalls;
        var process = new Process(snapshot.Process.Pid, runtime.Memory, sys);
        process.RestoreCheckpoint(snapshot.Process);
        // Resolve every description before changing the bootstrap table; console resolvers need it.
        foreach (var entry in fileGraph.Descriptions)
            graph.GetOwnedReference(entry.Id).Close();
        var previousCwd = sys.CurrentWorkingDirectory;
        var previousTty = snapshot.Tty != null ? sys.Tty!.CaptureCheckpoint() : null;
        var previousBrk = sys.BrkAddr;
        var previousSigReturn = sys.SigReturnAddr;
        var previousRtSigReturn = sys.RtSigReturnAddr;
        var previous = sys.FDs.Select(pair => (pair.Key, pair.Value, CloseOnExec: sys.IsFdCloseOnExec(pair.Key))).ToArray();
        foreach (var (_, file, _) in previous) file.Get();
        FiberTask? task = null;
        bool registered = false;
        bool procStarted = false;
        try
        {
            foreach (var (fd, _, _) in previous) sys.TryFreeFD(fd);
#if FIBER_I386_SMP
            runtime.Memory.CheckpointI386SmpPrefault = snapshot.Engine.Architecture == GuestArchitecture.I386 && scheduler.I386VirtualCpuCount > 1;
            try { EngineSnapshotCodec.RestoreForTask(snapshot.Engine, runtime, graph); }
            finally { runtime.Memory.CheckpointI386SmpPrefault = false; }
#else
            EngineSnapshotCodec.RestoreForTask(snapshot.Engine, runtime, graph);
#endif
            sys.RestoreFileDescriptors(graph, snapshot.Descriptors);
            sys.RestoreCheckpointCwd(snapshot.Cwd, graph);
            sys.BrkAddr = snapshot.BrkAddr;
            sys.RestoreVdsoAddresses(snapshot.SigReturnAddr, snapshot.RtSigReturnAddr);
            if (snapshot.Tty != null) sys.Tty!.RestoreCheckpoint(snapshot.Tty);
            if (snapshot.HasControllingTty) process.ControllingTty = sys.Tty;
            scheduler.RegisterProcess(process); registered = true;
            task = new FiberTask(snapshot.Task.Tid, process, runtime.Engine, scheduler) { OwnsCPU = false,
                SignalMask = snapshot.Task.SignalMask, AltStackSp = snapshot.Task.AltStackSp,
                AltStackSize = snapshot.Task.AltStackSize, AltStackFlags = snapshot.Task.AltStackFlags,
                ChildClearTidPtr = snapshot.Task.ChildClearTid, RobustListHead = snapshot.Task.RobustListHead,
                RobustListSize = snapshot.Task.RobustListSize, SyscallEip = snapshot.Task.SyscallEip,
                SyscallNr = snapshot.Task.SyscallNr, SyscallArg1 = snapshot.Task.SyscallArg1,
                SyscallArg2 = snapshot.Task.SyscallArg2, SyscallArg3 = snapshot.Task.SyscallArg3,
                PtraceInSyscall = snapshot.Task.PtraceInSyscall, PtraceSyscallNumber = snapshot.Task.PtraceSyscallNumber,
                PtraceSyscallArg0 = snapshot.Task.PtraceSyscallArg0 };
            sys.RegisterEngine(runtime.Engine);
            task.RestoreCheckpointInterruptingSignal(snapshot.Task.InterruptingSignal);
            task.PendingSignals = snapshot.Task.PendingSignals;
            task.PendingSignalQueue.Lock(q => q.AddRange(snapshot.Task.PendingQueue.Select(x => x.Restore())));
            task.LastVirtualCpu = scheduler.RestoreCheckpointVirtualCpu(snapshot.Task.LastVirtualCpu, task.CPU.IsAArch64);
            snapshot.Task.RestoreScheduling(task);
            task.AddCpuTime(snapshot.Task.UserCpuTimeNs, snapshot.Task.SystemCpuTimeNs);
            scheduler.RestoreCheckpointIds(snapshot.Process.Pid, snapshot.NextTaskId, snapshot.InitPid);
            ProcFsManager.OnProcessStart(sys, process); procStarted = true;
            beforeReturn?.Invoke(task);
            runtime.ClearMemoryOnDispose = true;
            return task;
        }
        catch
        {
            if (task != null)
            {
                var threads = process.Threads.ToArray();
                scheduler.DetachProcessTasks(process.TGID);
                foreach (var thread in threads) thread.TryFinalizeTaskRetirement();
            }
            if (procStarted) ProcFsManager.OnProcessExit(sys, process.TGID);
            if (registered) scheduler.UnregisterProcess(process.TGID);
            if (sys.Tty != null && previousTty != null) sys.Tty.RestoreCheckpoint(previousTty);
            foreach (var fd in sys.FDs.Keys.ToArray()) sys.TryFreeFD(fd);
            sys.UpdateCurrentWorkingDirectory(previousCwd, "CheckpointRollback");
            sys.BrkAddr = previousBrk;
            sys.RestoreVdsoAddresses(previousSigReturn, previousRtSigReturn);
            runtime.Memory.Clear(runtime.Engine); runtime.Memory.Layout = null;
            foreach (var (fd, file, cloexec) in previous)
            {
                file.Get();
                if (sys.AllocFD(file, fd, cloexec) != fd) throw new InvalidOperationException("Could not roll back bootstrap descriptors.");
            }
            throw;
        }
        finally { foreach (var (_, file, _) in previous) file.Close(); }
    }

}
