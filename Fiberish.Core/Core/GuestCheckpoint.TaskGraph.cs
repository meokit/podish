using System.Text.Json;
using System.Text.Json.Serialization;
using Fiberish.Syscalls;
using Fiberish.VFS;

namespace Fiberish.Core;

public sealed class CheckpointThread
{
    public CheckpointTask Task { get; set; } = new();
    public EngineSnapshot Cpu { get; set; } = new();
}

/// <summary>Version 1 supports one process with runnable threads sharing its VM and file table.</summary>
public sealed class GuestTaskGraphSnapshot
{
    public int Version { get; set; } = 1;
    public GuestCheckpointSnapshot Main { get; set; } = new();
    public List<CheckpointThread> Threads { get; set; } = [];
    public List<CheckpointSeccompFilter> SeccompFilters { get; set; } = [];
    public List<int> ForegroundQueue { get; set; } = [];
    public List<int> NormalQueue { get; set; } = [];
    public List<CheckpointParkedTask> Parked { get; set; } = [];
    public void Write(Stream destination) => JsonSerializer.Serialize(destination, this, GuestTaskGraphJsonContext.Default.GuestTaskGraphSnapshot);
    public static GuestTaskGraphSnapshot Read(Stream source) => JsonSerializer.Deserialize(source, GuestTaskGraphJsonContext.Default.GuestTaskGraphSnapshot)
        ?? throw new InvalidDataException("Empty task graph.");
}

[JsonSerializable(typeof(GuestTaskGraphSnapshot))]
internal partial class GuestTaskGraphJsonContext : JsonSerializerContext;

public static class GuestTaskGraphCheckpoint
{
    public static GuestTaskGraphSnapshot Capture(KernelRuntime runtime, KernelScheduler scheduler, Func<LinuxFile, string> guestPath)
    {
        ArgumentNullException.ThrowIfNull(runtime); ArgumentNullException.ThrowIfNull(scheduler); ArgumentNullException.ThrowIfNull(guestPath);
        var (foreground, normal) = scheduler.CaptureCheckpointRunQueues();
        var captureTime = GuestCheckpointWaits.CaptureTime.AtBoundary(scheduler);
        var tasks = scheduler.CaptureCheckpointTasks();
        var processes = scheduler.GetProcessesSnapshot();
        if (processes.Count != 1 || tasks.Length == 0 || tasks.Any(t => !ReferenceEquals(t.Process, processes[0])) ||
            processes[0].Threads.Count != tasks.Length || tasks.Any(t => !processes[0].Threads.Contains(t)) ||
            tasks.Select(t => t.CPU).Distinct(ReferenceEqualityComparer.Instance).Count() != tasks.Length ||
            tasks.Any(t => !ReferenceEquals(t.CPU.Owner, t) || t.CPU.CurrentMmuIdentityInternal != runtime.Engine.CurrentMmuIdentityInternal ||
                t.CPU.Architecture != runtime.Engine.Architecture) ||
            !ReferenceEquals(processes[0].Mem, runtime.Memory) || !ReferenceEquals(processes[0].Syscalls, runtime.Syscalls))
            throw new NotSupportedException("The task graph must contain the threads of one process.");
        var main = tasks.SingleOrDefault(t => t.TID == t.PID);
        if (main == null || !ReferenceEquals(main.CPU, runtime.Engine) ||
            !runtime.Syscalls.CheckpointTasksShareFileTable(tasks))
            throw new NotSupportedException("The main engine and a shared descriptor table are required.");
        GuestCheckpoint.FlushCheckpointFileBackings([main]);
        var graph = new FileGraphCaptureContext(guestPath, syscalls: runtime.Syscalls);
        var mainState = GuestCheckpoint.CaptureProcess(main, scheduler, graph, tasks.Length, false);
        var snapshot = new GuestTaskGraphSnapshot {
            Main = mainState, Parked = GuestCheckpointWaits.Capture(scheduler, tasks, foreground, normal, graph, captureTime),
            ForegroundQueue = foreground.Select(t => t.TID).ToList(), NormalQueue = normal.Select(t => t.TID).ToList()
        };
        snapshot.Threads = tasks.Where(t => !ReferenceEquals(t, main)).Select(t => new CheckpointThread {
            Task = GuestCheckpoint.CaptureTask(t), Cpu = EngineSnapshotCodec.CaptureCpu(t.CPU)
        }).ToList();
        var taskStates = new[] { (main, snapshot.Main.Task) }.Concat(tasks.Where(t => !ReferenceEquals(t, main)).Zip(snapshot.Threads, (t, state) => (t, state.Task)));
        CheckpointSeccomp.Capture(snapshot.SeccompFilters, taskStates, [(main.Process, snapshot.Main.Process)]);
        mainState.FileGraph = GuestCheckpointWaits.FinishFileGraph(scheduler, foreground, normal, graph);
        snapshot.Version = CheckpointSeccomp.Version(GuestCheckpointWaits.ImageVersion(snapshot.Parked), snapshot.SeccompFilters.Count);
        snapshot.Version += mainState.FileGraph.FeatureVersionOffset + mainState.Process.CpuAccountingVersionOffset +
            mainState.Engine.PrivateBackingVersionOffset;
        return snapshot;
    }

    /// <summary>Restore into a fresh runtime. If restore fails, discard the runtime and scheduler.</summary>
    public static IReadOnlyList<FiberTask> RestoreInto(GuestTaskGraphSnapshot snapshot, KernelRuntime runtime, KernelScheduler scheduler,
        Func<FileDescriptionSnapshot, PathLocation> resolve)
    {
        ArgumentNullException.ThrowIfNull(snapshot); ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(scheduler); ArgumentNullException.ThrowIfNull(resolve);
        if (!CheckpointSeccomp.MatchesVersion(snapshot.Version - (snapshot.Main?.FileGraph?.FeatureVersionOffset ?? 0) -
                (snapshot.Main?.Process?.CpuAccountingVersionOffset ?? 0) -
                (snapshot.Main?.Engine?.PrivateBackingVersionOffset ?? 0),
                snapshot.Parked, snapshot.SeccompFilters) ||
            snapshot.Main?.Task == null || snapshot.Main.Version != 1 || snapshot.Main.Parked?.Count != 0 ||
            snapshot.Main.Engine == null || snapshot.Main.SeccompFilters?.Count != 0 || snapshot.Threads == null ||
            snapshot.ForegroundQueue == null || snapshot.NormalQueue == null || snapshot.Threads.Any(t => t?.Task == null || t.Cpu == null))
            throw new InvalidDataException("Invalid task graph.");
        var tids = new[] { snapshot.Main.Task.Tid }.Concat(snapshot.Threads.Select(t => t.Task.Tid)).ToArray();
        var queue = snapshot.ForegroundQueue.Concat(snapshot.NormalQueue).ToArray();
        if (tids.Any(t => t <= 0 || t > snapshot.Main.NextTaskId) || tids.Distinct().Count() != tids.Length ||
            queue.Distinct().Count() != queue.Length)
            throw new InvalidDataException("Invalid task graph IDs or queues.");
        GuestCheckpointWaits.Validate(snapshot.Parked, tids, queue);
        scheduler.AssertCheckpointRestoreTarget();
        if (snapshot.Main.Engine.Architecture is not (GuestArchitecture.I386 or GuestArchitecture.AArch64))
            throw new InvalidDataException("Invalid graph architecture.");
        runtime.Engine.SelectArchitecture(snapshot.Main.Engine.Architecture);
        foreach (var thread in snapshot.Threads) ValidateThread(runtime.Engine, thread);
        var tasks = new Dictionary<int, FiberTask>();
        GuestCheckpoint.RestoreInto(snapshot.Main, runtime, scheduler, resolve, main =>
        {
            tasks.Add(main.TID, main);
            foreach (var thread in snapshot.Threads)
            {
                var task = RestoreThread(main, scheduler, thread);
                tasks.Add(task.TID, task);
            }
            CheckpointSeccomp.Restore(snapshot.SeccompFilters, new[] { (main, snapshot.Main.Task) }.Concat(snapshot.Threads.Select(t => (tasks[t.Task.Tid], t.Task))), [(main.Process, snapshot.Main.Process)]);
        }, (graph, _) => GuestCheckpointWaits.Restore(scheduler, snapshot.Parked, tasks, graph));
        scheduler.RestoreCheckpointRunQueues(snapshot.ForegroundQueue.Select(id => tasks[id]).ToArray(), snapshot.NormalQueue.Select(id => tasks[id]).ToArray());
        return tasks.Values.ToArray();
    }
    internal static void ValidateThread(Engine engine, CheckpointThread thread)
    {
        var t = thread.Task;
        if (thread.Cpu.Version != 1 || thread.Cpu.Layout != null || thread.Cpu.Mappings == null || thread.Cpu.Mappings.Count != 0 ||
            thread.Cpu.Files == null || thread.Cpu.Files.Count != 0 ||
            t.LastVirtualCpu < 0 || t.LastVirtualCpu >= KernelScheduler.CheckpointMaximumVirtualCpuCount ||
            t.UserCpuTimeNs < 0 || t.SystemCpuTimeNs < 0 || t.InterruptingSignal is < 1 or > 64)
            throw new InvalidDataException("Invalid thread state.");
        CheckpointSignalInfo.Validate(t.PendingQueue, t.PendingSignals);
        EngineSnapshotCodec.ValidateCpu(engine, thread.Cpu);
    }

    internal static FiberTask RestoreThread(FiberTask main, KernelScheduler scheduler, CheckpointThread thread)
    {
        var s = thread.Task;
        var cpu = main.CPU.Clone(true);
        FiberTask task;
        try { task = new FiberTask(s.Tid, main.Process, cpu, scheduler); }
        catch { cpu.Dispose(); throw; }
        main.Process.Syscalls.InheritTaskFileDescriptors(main, task, true);
        main.Process.Syscalls.RegisterEngine(cpu);
        task.SignalMask = s.SignalMask; task.AltStackSp = s.AltStackSp; task.AltStackSize = s.AltStackSize;
        task.AltStackFlags = s.AltStackFlags; task.ChildClearTidPtr = s.ChildClearTid; task.RobustListHead = s.RobustListHead;
        task.RobustListSize = s.RobustListSize; task.SyscallEip = s.SyscallEip; task.SyscallNr = s.SyscallNr;
        task.SyscallArg1 = s.SyscallArg1; task.SyscallArg2 = s.SyscallArg2; task.SyscallArg3 = s.SyscallArg3;
        task.PtraceInSyscall = s.PtraceInSyscall; task.PtraceSyscallNumber = s.PtraceSyscallNumber; task.PtraceSyscallArg0 = s.PtraceSyscallArg0;
        task.RestoreCheckpointInterruptingSignal(s.InterruptingSignal); task.PendingSignals = s.PendingSignals;
        task.PendingSignalQueue.Lock(q => q.AddRange(s.PendingQueue.Select(x => x.Restore())));
        task.LastVirtualCpu = scheduler.RestoreCheckpointVirtualCpu(s.LastVirtualCpu, cpu.IsAArch64);
        s.RestoreScheduling(task);
        task.AddCpuTime(s.UserCpuTimeNs, s.SystemCpuTimeNs);
        EngineSnapshotCodec.RestoreCpu(cpu, thread.Cpu);
        return task;
    }

}
