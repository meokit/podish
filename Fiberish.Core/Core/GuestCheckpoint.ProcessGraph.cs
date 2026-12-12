using System.Text.Json;
using System.Text.Json.Serialization;
using Fiberish.Core.Net;
using Fiberish.Syscalls;
using Fiberish.VFS;

namespace Fiberish.Core;

public sealed class CheckpointGraphProcess
{
    public GuestCheckpointSnapshot State { get; set; } = new();
    public List<int> Children { get; set; } = [];
    public List<CheckpointThread> Threads { get; set; } = [];
    public int UtsId { get; set; }
    // Present only if the original thread-group leader has exited.
    public int? RepresentativeTid { get; set; }
}

public sealed record CheckpointPrivateNetwork(GuestNetworkCheckpoint State,
    PrivateEgressPolicyCheckpoint EgressPolicy, NetworkSysctlCheckpoint Sysctls, ushort? AggregateCursor = null);

/// <summary>Live processes and unreaped child exits in one scheduler and mount namespace.</summary>
public sealed class GuestProcessGraphSnapshot
{
    public int Version { get; set; } = 1;
    public int MainPid { get; set; }
    public long? GuestMonotonicNs { get; set; }
    public CheckpointPrivateNetwork? PrivateNetwork { get; set; }
    public FileGraphSnapshot Files { get; set; } = new();
    public CheckpointDynamicMounts? DynamicMounts { get; set; }
    public OverlayCheckpoint? RootOverlay { get; set; }
    public List<CheckpointGraphProcess> Processes { get; set; } = [];
    public List<CheckpointZombieProcess> Zombies { get; set; } = [];
    public List<CheckpointSeccompFilter> SeccompFilters { get; set; } = [];
    public List<int> ForegroundQueue { get; set; } = [];
    public List<int> NormalQueue { get; set; } = [];
    public List<CheckpointParkedTask> Parked { get; set; } = [];
    public List<VirtualDaemonCheckpoint> VirtualDaemons { get; set; } = [];
    public void Write(Stream destination) => JsonSerializer.Serialize(destination, this, GuestProcessGraphJsonContext.Default.GuestProcessGraphSnapshot);
    public static GuestProcessGraphSnapshot Read(Stream source) => JsonSerializer.Deserialize(source, GuestProcessGraphJsonContext.Default.GuestProcessGraphSnapshot)
        ?? throw new InvalidDataException("Empty process graph.");
}

[JsonSerializable(typeof(GuestProcessGraphSnapshot))]
internal partial class GuestProcessGraphJsonContext : JsonSerializerContext;

/// <summary>Owns child runtimes. Stop and quiesce the scheduler, then dispose this object
/// on its owner thread before disposing the supplied root runtime or scheduler.</summary>
public sealed class RestoredGuestProcessGraph : IDisposable
{
    private readonly List<KernelRuntime> _children;
    private readonly KernelScheduler _scheduler;
    private readonly Fiberish.Core.Process[] _processes;
    internal RestoredGuestProcessGraph(KernelScheduler scheduler, List<KernelRuntime> children, IReadOnlyList<FiberTask> tasks)
    {
        _scheduler = scheduler; _children = children; Tasks = tasks;
        _processes = scheduler.GetProcessesSnapshot().Where(process => process.Kind != ProcessKind.VirtualDaemon).ToArray();
    }
    public IReadOnlyList<FiberTask> Tasks { get; }
    public void Dispose()
    {
        _scheduler.AssertSchedulerThread();
        if (_scheduler.CurrentTask != null) throw new InvalidOperationException("Stop the scheduler before disposing the process graph.");
        var active = _processes.Where(p => ReferenceEquals(_scheduler.GetProcess(p.TGID), p)).ToArray();
        foreach (var task in active.SelectMany(p => p.Threads))
        {
            if (task.Status == FiberTaskStatus.Waiting) task.AssertCheckpointWaiting();
            else task.AssertCheckpointRunnable();
        }
        foreach (var process in active)
        {
            var tasks = process.Threads.ToArray();
            _scheduler.DetachProcessTasks(process.TGID);
            if (process.Syscalls is { } syscalls)
                ProcFsManager.OnProcessExit(syscalls, process.TGID);
            foreach (var task in tasks) task.TryFinalizeTaskRetirement();
            _scheduler.UnregisterProcess(process.TGID);
        }
        foreach (var runtime in _children) runtime.Dispose();
        _children.Clear();
    }
}

public static class GuestProcessGraphCheckpoint
{
    private const int DynamicMountVersionOffset = 4;
    private const int RootOverlayVersionOffset = 16;
    private const int BootstrapMountVersionOffset = 32;
    private const int PtyAllocatorVersionOffset = 64;
    private const int ZombieVersionOffset = 512;
    private const int GuestClockVersionOffset = 1024;
    private const int PrivateNetworkVersionOffset = 2048;
    private const int LeaderlessGroupVersionOffset = 131072;
    private const int VirtualDaemonVersionOffset = 1048576;
    private const int VirtualDaemonIdentityVersionOffset = 4194304;

    private static void InstallAggregateNetwork(KernelRuntime runtime, NetstackSocketInode[] sockets, ushort cursor)
    {
        var ns = runtime.Syscalls.TryGetPrivateNetNamespace() ?? throw new InvalidDataException("Missing private network.");
        if (sockets.Any(socket => !ReferenceEquals(socket.CheckpointNamespace, ns)))
            throw new InvalidDataException("Private socket belongs to another namespace.");
        ns.InstallAggregateCheckpointCursor(sockets.Select(socket => socket.CheckpointListener).OfType<LoopbackNetNamespace.TcpListenerSocket>().ToArray(),
            sockets.Select(socket => socket.CheckpointUdp).OfType<LoopbackNetNamespace.UdpDatagramSocket>().ToArray(),
            sockets.Select(socket => socket.CheckpointReservedTcpPort).Where(port => port != 0).ToArray(), cursor);
    }

    public static GuestProcessGraphSnapshot Capture(KernelRuntime runtime, KernelScheduler scheduler, Func<LinuxFile, string> guestPath,
        CheckpointMountBaseline? mountBaseline = null, bool isolatedPrivateNetwork = false, bool allowPrivateNetworkLoss = false,
        VirtualDaemonRegistry? virtualDaemons = null)
    {
        if (allowPrivateNetworkLoss && !isolatedPrivateNetwork)
            throw new NotSupportedException("Private network loss requires isolated network admission.");
        ArgumentNullException.ThrowIfNull(runtime); ArgumentNullException.ThrowIfNull(scheduler); ArgumentNullException.ThrowIfNull(guestPath);
        var (foreground, normal) = scheduler.CaptureCheckpointRunQueues();
        var captureTime = GuestCheckpointWaits.CaptureTime.AtBoundary(scheduler);
        var daemonPids = virtualDaemons?.All.Select(daemon => daemon.Process.TGID).ToHashSet() ?? [];
        var tasks = scheduler.CaptureCheckpointTasks().Where(task => !daemonPids.Contains(task.PID)).ToArray();
        var processes = scheduler.GetProcessesSnapshot().ToDictionary(process => process.TGID);
        var groups = tasks.GroupBy(t => t.PID).ToDictionary(g => g.Key, g => g.ToArray());
        if (tasks.Length == 0)
            throw new NotSupportedException("No registered guest tasks are available.");
        var zombies = new List<CheckpointZombieProcess>();
        foreach (var process in processes.Values.Where(process => !groups.ContainsKey(process.TGID) && !daemonPids.Contains(process.TGID)))
        {
            if (process.State != ProcessState.Zombie || !groups.ContainsKey(process.PPID))
                throw new NotSupportedException($"Process {process.TGID} has no tasks and no restorable exit (state {process.State}).");
            zombies.Add(process.CaptureZombieCheckpoint(runtime.Syscalls.Tty));
        }
        if (tasks.Select(t => t.CPU).Distinct(ReferenceEqualityComparer.Instance).Count() != tasks.Length)
            throw new NotSupportedException("Registered tasks share a CPU engine.");
        var leaders = new List<FiberTask>();
        foreach (var group in groups.Values)
        {
            var candidate = group[0].Process;
            var identity = $"PID {candidate.TGID} ({candidate.Comm})";
            var leader = group.SingleOrDefault(t => t.TID == t.PID);
            if (leader == null)
            {
                if (ReferenceEquals(candidate.Mem, runtime.Syscalls.Mem) || ReferenceEquals(candidate.Syscalls, runtime.Syscalls))
                    throw new NotSupportedException($"{identity} is the bootstrap process and has no live leader.");
                leader = group.MinBy(t => t.TID)!;
            }
            if (!ReferenceEquals(processes.GetValueOrDefault(leader.PID), candidate) ||
                candidate.Threads.Count != group.Length || group.Any(t => !candidate.Threads.Contains(t) || !ReferenceEquals(t.Process, candidate)))
                throw new NotSupportedException($"{identity} has inconsistent registered thread ownership.");
            if (group.Any(t => !ReferenceEquals(t.CPU.Owner, t) || t.CPU.CurrentMmuIdentityInternal != leader.CPU.CurrentMmuIdentityInternal ||
                t.CPU.Architecture != leader.CPU.Architecture))
                throw new NotSupportedException($"{identity} has threads with a different VM, CPU owner or architecture.");
            if (leader.CPU.CurrentMmuAttachmentCount != group.Length)
                throw new NotSupportedException($"{identity} has {leader.CPU.CurrentMmuAttachmentCount} MMU attachments for {group.Length} registered threads.");
            if (!ReferenceEquals(candidate.Mem.MemoryContext, runtime.MemoryContext) || !ReferenceEquals(candidate.Mem, candidate.Syscalls.Mem))
                throw new NotSupportedException($"{identity} has inconsistent memory runtime ownership.");
            if (!candidate.Syscalls.CheckpointSharesMountNamespace(runtime.Syscalls))
                throw new NotSupportedException($"{identity} has a separate mount namespace.");
            if (!ReferenceEquals(candidate.Syscalls.Tty, runtime.Syscalls.Tty))
                throw new NotSupportedException($"{identity} uses a separate console.");
            if (!candidate.Syscalls.CheckpointTasksShareFileTable(group))
                throw new NotSupportedException($"{identity} has threads with separate descriptor tables.");
            leaders.Add(leader);
        }
        if (leaders.Select(t => t.Process.Mem).Distinct(ReferenceEqualityComparer.Instance).Count() != leaders.Count ||
            leaders.Select(t => t.CPU.CurrentMmuIdentityInternal).Distinct().Count() != leaders.Count ||
            leaders.Select(t => t.Process.Syscalls).Distinct(ReferenceEqualityComparer.Instance).Count() != leaders.Count)
            throw new NotSupportedException("Shared address spaces or descriptor tables across processes are not supported.");
        for (int i = 0; i < leaders.Count; i++) for (int j = i + 1; j < leaders.Count; j++)
            if (leaders[i].Process.Syscalls.CheckpointSharesFsState(leaders[j].Process.Syscalls))
                throw new NotSupportedException("Shared filesystem state across processes is not supported.");
        var main = leaders.SingleOrDefault(t => ReferenceEquals(t.CPU, runtime.Engine) &&
            ReferenceEquals(t.Process.Mem, runtime.Syscalls.Mem) && ReferenceEquals(t.Process.Syscalls, runtime.Syscalls));
        if (main == null) throw new NotSupportedException("The runtime's bootstrap process is not present.");
        if (leaders.Any(t => t.Process.Syscalls.BrkBase != runtime.Syscalls.BrkBase))
            throw new NotSupportedException("Processes must share a compatible brk base.");
        foreach (var process in processes.Values)
            if (process.Children.Distinct().Count() != process.Children.Count ||
                process.Children.Any(id => !processes.TryGetValue(id, out var child) || child.PPID != process.TGID) ||
                (processes.TryGetValue(process.PPID, out var parent) && !parent.Children.Contains(process.TGID)))
                throw new NotSupportedException("Inconsistent or external child relationship.");
        GuestCheckpoint.FlushCheckpointFileBackings(leaders);
        var mounts = mountBaseline == null ? null : runtime.Syscalls.CaptureCheckpointDynamicMounts(mountBaseline);
        OverlayCheckpoint? rootOverlay = null;
        if (mountBaseline != null && runtime.Syscalls.RootMount?.SB is OverlaySuperBlock overlay)
        {
            var pinned = new HashSet<TmpfsInode>(ReferenceEqualityComparer.Instance);
            void Collect(LinuxFile? file)
            {
                file = file?.MmapIoFile ?? file;
                if (file?.OpenedInode is OverlayInode inode && ReferenceEquals(file.Mount?.SB, overlay) &&
                    inode.GetCheckpointPinnedUpperBacking(file) is { Type: InodeType.File } upper &&
                    ReferenceEquals(upper.SuperBlock, overlay.UpperSB)) pinned.Add(upper);
            }
            foreach (var task in leaders)
            {
                foreach (var file in task.Process.Syscalls.FDs.Values) Collect(file);
                foreach (var vma in task.Process.Mem.VMAs) Collect(vma.File);
            }
            rootOverlay = OverlayCheckpoint.Capture(overlay, pinned);
        }
        CheckpointPrivateNetwork? privateNetwork = null;
        if (isolatedPrivateNetwork)
        {
            var state = runtime.Syscalls.GuestNetworkState;
            if (state.SourceNamespace is not { } ns ||
                leaders.Any(task => !ReferenceEquals(task.Process.Syscalls.GuestNetworkState, state)))
                throw new NotSupportedException("Processes must share the isolated private network.");
            privateNetwork = new CheckpointPrivateNetwork(state.CaptureCheckpoint(), PrivateEgressPolicyCheckpoint.Capture(ns.EgressPolicy),
                runtime.MemoryContext.NetworkSysctls.CaptureCheckpoint());
        }
        var graph = new FileGraphCaptureContext(guestPath, mounts, runtime.Syscalls, rootOverlay, isolatedPrivateNetwork,
            allowExternalTcpLoss: allowPrivateNetworkLoss, allowPrivateDatagrams: allowPrivateNetworkLoss,
            allowExternalUdpLoss: allowPrivateNetworkLoss, aggregatePrivateNetwork: allowPrivateNetworkLoss);
        var descriptors = new Dictionary<int, List<FileDescriptorSnapshot>>();
        foreach (var task in leaders)
        {
            try
            {
                descriptors.Add(task.PID, task.Process.Syscalls.CaptureFileDescriptors(graph, groups[task.PID].Length > 1));
            }
            catch (NotSupportedException ex)
            {
                throw new NotSupportedException($"Process {task.PID}: {ex.Message}", ex);
            }
        }
        graph.CaptureBinderState(runtime.Syscalls);
        var uts = new Dictionary<UTSNamespace, int>(ReferenceEqualityComparer.Instance);
        var result = new GuestProcessGraphSnapshot { MainPid = main.PID, GuestMonotonicNs = captureTime.MonotonicNs,
            DynamicMounts = mounts, RootOverlay = rootOverlay, Zombies = zombies, PrivateNetwork = privateNetwork,
            ForegroundQueue = foreground.Select(t => t.TID).ToList(), NormalQueue = normal.Select(t => t.TID).ToList() };
        foreach (var task in leaders)
        {
            if (!uts.TryGetValue(task.Process.UTS, out var id)) { id = uts.Count; uts.Add(task.Process.UTS, id); }
            var state = GuestCheckpoint.CaptureProcess(task, scheduler, graph, groups[task.PID].Length, true, descriptors[task.PID], binderCaptured: true);
            result.Processes.Add(new CheckpointGraphProcess { State = state, Children = [.. task.Process.Children], UtsId = id,
                RepresentativeTid = task.TID == task.PID ? null : task.TID,
                Threads = groups[task.PID].Where(t => t.TID != task.TID).Select(t => new CheckpointThread
                    { Task = GuestCheckpoint.CaptureTask(t), Cpu = EngineSnapshotCodec.CaptureCpu(t.CPU) }).ToList() });
        }
        var taskStates = result.Processes.SelectMany(p => new[] { (groups[p.State.Process.Pid].Single(t => t.TID == p.State.Task.Tid), p.State.Task) }.Concat(p.Threads.Select(t => (groups[p.State.Process.Pid].Single(x => x.TID == t.Task.Tid), t.Task))));
        CheckpointSeccomp.Capture(result.SeccompFilters, taskStates, result.Processes.Select(p => (groups[p.State.Process.Pid][0].Process, p.State.Process)));
        if (virtualDaemons != null)
        {
            result.VirtualDaemons = virtualDaemons.CaptureCheckpoint(graph.Capture, graph.ApproveDaemonSocket,
                value => uts.TryGetValue(value, out var id) ? id : null);
            if (!daemonPids.SetEquals(result.VirtualDaemons.Select(daemon => daemon.Pid)) ||
                result.VirtualDaemons.Any(daemon => !groups.ContainsKey(daemon.ParentPid)))
                throw new NotSupportedException("Virtual daemon owners must be in the captured guest graph.");
        }
        result.Parked = GuestCheckpointWaits.Capture(scheduler, tasks, foreground, normal, graph, captureTime, allowMonotonic: true);
        ushort? aggregateCursor = allowPrivateNetworkLoss ? graph.CaptureAggregateNetwork() : null;
        result.Files = GuestCheckpointWaits.FinishFileGraph(scheduler, foreground, normal, graph);
        if (aggregateCursor is ushort savedCursor)
        {
            if (graph.CaptureAggregateNetwork() != savedCursor)
                throw new CheckpointNotQuiescentException("Private network inventory changed during capture.");
            result.PrivateNetwork = privateNetwork! with { AggregateCursor = savedCursor };
        }
        if (privateNetwork != null && result.Files.NetlinkSockets.Values.Any(socket =>
            socket.ManagedNatGeneration is uint generation && generation != privateNetwork.State.Generation))
            throw new CheckpointNotQuiescentException("Managed network state changed during capture.");
        result.Version = CheckpointSeccomp.Version(GuestCheckpointWaits.ImageVersion(result.Parked), result.SeccompFilters.Count);
        if (mounts != null) result.Version += DynamicMountVersionOffset;
        if (rootOverlay != null) result.Version += RootOverlayVersionOffset;
        if (mounts?.BootstrapMounts.Count > 0) result.Version += BootstrapMountVersionOffset;
        if (mounts?.PtyAllocator != null) result.Version += PtyAllocatorVersionOffset;
        result.Version += result.Files.FeatureVersionOffset;
        result.Version += result.Processes.Max(process => process.State.Process.CpuAccountingVersionOffset);
        if (zombies.Count > 0) result.Version += ZombieVersionOffset;
        result.Version += GuestClockVersionOffset;
        result.Version += EngineSnapshotCodec.PrivateBackingVersionOffset;
        if (privateNetwork != null) result.Version += PrivateNetworkVersionOffset;
        if (result.Processes.Any(p => p.RepresentativeTid != null)) result.Version += LeaderlessGroupVersionOffset;
        if (result.VirtualDaemons.Count != 0) result.Version += VirtualDaemonVersionOffset;
        if (result.VirtualDaemons.Any(daemon => daemon.HasExtendedIdentity)) result.Version += VirtualDaemonIdentityVersionOffset;
        return result;
    }

    /// <summary>If restoration fails, discard the supplied scheduler and runtime.</summary>
    public static RestoredGuestProcessGraph RestoreInto(GuestProcessGraphSnapshot snapshot, KernelRuntime runtime, KernelScheduler scheduler,
        Func<FileDescriptionSnapshot, PathLocation> resolve, CheckpointMountBaseline? mountBaseline = null,
        OverlayCheckpointRestore? rootOverlay = null, bool isolatedPrivateNetwork = false, bool allowPrivateNetworkLoss = false,
        VirtualDaemonRegistry? virtualDaemons = null, Func<string, string, int, ICheckpointVirtualDaemon>? daemonFactory = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot); ArgumentNullException.ThrowIfNull(runtime); ArgumentNullException.ThrowIfNull(scheduler); ArgumentNullException.ThrowIfNull(resolve);
        scheduler.AssertCheckpointRestoreTarget();
        var kernelVersion = snapshot.DynamicMounts == null ? snapshot.Version : snapshot.Version - DynamicMountVersionOffset;
        if (snapshot.RootOverlay != null) kernelVersion -= RootOverlayVersionOffset;
        if (snapshot.DynamicMounts?.BootstrapMounts?.Count > 0) kernelVersion -= BootstrapMountVersionOffset;
        if (snapshot.DynamicMounts?.PtyAllocator != null) kernelVersion -= PtyAllocatorVersionOffset;
        kernelVersion -= snapshot.Files?.FeatureVersionOffset ?? 0;
        kernelVersion -= snapshot.Processes?.Select(process => process?.State?.Process?.CpuAccountingVersionOffset ?? 0)
            .DefaultIfEmpty().Max() ?? 0;
        if (snapshot.Zombies?.Count > 0) kernelVersion -= ZombieVersionOffset;
        if (snapshot.GuestMonotonicNs != null) kernelVersion -= GuestClockVersionOffset;
        if (snapshot.Processes?.Any(p => p?.State?.Engine?.Version == 2) == true)
            kernelVersion -= EngineSnapshotCodec.PrivateBackingVersionOffset;
        if (snapshot.PrivateNetwork != null) kernelVersion -= PrivateNetworkVersionOffset;
        if (snapshot.Processes?.Any(p => p?.RepresentativeTid != null) == true) kernelVersion -= LeaderlessGroupVersionOffset;
        if (snapshot.VirtualDaemons?.Count > 0) kernelVersion -= VirtualDaemonVersionOffset;
        if (snapshot.VirtualDaemons?.Any(daemon => daemon?.HasExtendedIdentity == true) == true)
            kernelVersion -= VirtualDaemonIdentityVersionOffset;
        if ((snapshot.DynamicMounts == null) != (mountBaseline == null) ||
            (snapshot.RootOverlay == null) != (rootOverlay == null) ||
            snapshot.GuestMonotonicNs < 0 ||
            (snapshot.PrivateNetwork != null) != isolatedPrivateNetwork ||
            (snapshot.PrivateNetwork?.AggregateCursor != null) != allowPrivateNetworkLoss ||
            snapshot.PrivateNetwork?.AggregateCursor != snapshot.Files?.AggregatePrivateNetworkCursor ||
            (allowPrivateNetworkLoss && !isolatedPrivateNetwork) || snapshot.PrivateNetwork?.AggregateCursor is < 49152 ||
            (rootOverlay != null && (mountBaseline == null || !ReferenceEquals(rootOverlay.Checkpoint, snapshot.RootOverlay) ||
                !ReferenceEquals(rootOverlay.SuperBlock, runtime.Syscalls.RootMount?.SB))) ||
            !CheckpointSeccomp.MatchesVersion(kernelVersion, snapshot.Parked, snapshot.SeccompFilters) || snapshot.Files == null ||
            snapshot.Processes == null || snapshot.Processes.Count == 0 || snapshot.Zombies == null || snapshot.VirtualDaemons == null ||
            snapshot.VirtualDaemons.Count > 16 || snapshot.VirtualDaemons.Any(daemon => daemon == null || daemon.TaskIds == null) ||
            (snapshot.VirtualDaemons.Count != 0 && (virtualDaemons == null || daemonFactory == null)) ||
            snapshot.Processes.Count > 65536 || snapshot.Zombies.Count > 65536 - snapshot.Processes.Count ||
            snapshot.ForegroundQueue == null || snapshot.NormalQueue == null || snapshot.Processes.Any(p => p?.State?.Process == null || p.State.Engine == null || p.State.Task == null || p.Children == null || p.Threads == null || p.Threads.Any(t => t?.Task == null || t.Cpu == null) || p.UtsId < 0))
            throw new InvalidDataException("Invalid process graph.");
        if (snapshot.Processes.Any(p => p.State.Engine.Version != snapshot.Processes[0].State.Engine.Version))
            throw new InvalidDataException("Mixed private backing snapshot versions.");
        if (snapshot.Processes.Select(p => p.State.Process.Pid).Distinct().Count() != snapshot.Processes.Count)
            throw new InvalidDataException("Duplicate process ID.");
        if (snapshot.Processes.Any(p => p.State.Version != 1 || p.State.Parked?.Count != 0 || p.State.SeccompFilters?.Count != 0))
            throw new InvalidDataException("Nested process records cannot contain parked tasks.");
        var records = snapshot.Processes.ToDictionary(p => p.State.Process.Pid);
        var processMetadata = records.ToDictionary(pair => pair.Key, pair => pair.Value.State.Process);
        var daemonParents = new Dictionary<int, int>();
        var daemonSocketIds = new HashSet<int>();
        foreach (var daemon in snapshot.VirtualDaemons)
        {
            if (!daemonParents.TryAdd(daemon.Pid, daemon.ParentPid) || processMetadata.ContainsKey(daemon.Pid) ||
                !records.TryGetValue(daemon.ParentPid, out var parent) || !parent.Children.Contains(daemon.Pid) ||
                !daemon.TaskIds.Contains(daemon.Pid) || daemon.Sockets == null)
                throw new InvalidDataException("Invalid virtual daemon process identity.");
            foreach (var socket in daemon.Sockets)
                if (socket == null || snapshot.Files.UnixSocketDescriptions == null ||
                    !snapshot.Files.UnixSocketDescriptions.TryGetValue(socket.FileId, out var id) || !daemonSocketIds.Add(id))
                    throw new InvalidDataException("Invalid virtual daemon socket identity.");
        }
        var externallyOwnedSockets = snapshot.Files.UnixSockets?.Sockets?
            .Where(socket => socket?.ExternalOwner != null).Select(socket => socket.Id) ?? [];
        if (!daemonSocketIds.SetEquals(externallyOwnedSockets))
            throw new InvalidDataException("Unix socket ownership differs from the virtual daemon checkpoint.");
        foreach (var zombie in snapshot.Zombies)
        {
            Process.ValidateZombieCheckpoint(zombie);
            if (daemonParents.ContainsKey(zombie.Process.Pid) || !processMetadata.TryAdd(zombie.Process.Pid, zombie.Process))
                throw new InvalidDataException("Duplicate process ID.");
            if (!records.TryGetValue(zombie.Process.Ppid, out var parent) || !parent.Children.Contains(zombie.Process.Pid))
                throw new InvalidDataException("Zombie has no live parent in the process graph.");
        }
        var queue = snapshot.ForegroundQueue.Concat(snapshot.NormalQueue).ToArray();
        var tids = snapshot.Processes.SelectMany(p => new[] { p.State.Task.Tid }.Concat(p.Threads.Select(t => t.Task.Tid))).ToArray();
        var allTaskIds = tids.Concat(snapshot.Zombies.Select(zombie => zombie.Process.Pid))
            .Concat(snapshot.VirtualDaemons.SelectMany(daemon => daemon.TaskIds)).ToArray();
        if (allTaskIds.Length > 65536 || allTaskIds.Any(id => id <= 0) || allTaskIds.Distinct().Count() != allTaskIds.Length)
            throw new InvalidDataException("Invalid task IDs.");
        if (!records.ContainsKey(snapshot.MainPid) ||
            queue.Distinct().Count() != queue.Length ||
            snapshot.Processes.Any(p => (p.RepresentativeTid is int representative
                    ? representative <= 0 || representative != p.State.Task.Tid || representative == p.State.Process.Pid || p.State.Process.Pid == snapshot.MainPid
                    : p.State.Task.Tid != p.State.Process.Pid) ||
                p.Children.Distinct().Count() != p.Children.Count ||
                p.Children.Any(id => processMetadata.TryGetValue(id, out var child)
                    ? child.Ppid != p.State.Process.Pid : daemonParents.GetValueOrDefault(id) != p.State.Process.Pid) ||
                (processMetadata.ContainsKey(p.State.Process.Ppid) &&
                    (!records.TryGetValue(p.State.Process.Ppid, out var parent) || !parent.Children.Contains(p.State.Process.Pid)))))
            throw new InvalidDataException("Invalid process graph topology.");
        if (snapshot.Processes.Any(p => p.RepresentativeTid != null && allTaskIds.Contains(p.State.Process.Pid)))
            throw new InvalidDataException("A leaderless process ID collides with a live task ID.");
        GuestCheckpointWaits.Validate(snapshot.Parked, tids, queue);
        foreach (var record in snapshot.Processes)
        {
            var seen = new HashSet<int>();
            var current = record;
            while (true)
            {
                if (!seen.Add(current.State.Process.Pid)) throw new InvalidDataException("Cyclic parent relationship.");
                if (!records.TryGetValue(current.State.Process.Ppid, out current!)) break;
            }
        }
        foreach (var group in snapshot.Processes.GroupBy(p => p.UtsId))
        {
            var first = group.First().State.Process.Uts;
            if (first == null || group.Any(p => p.State.Process.Uts == null ||
                p.State.Process.Uts.SysName != first.SysName || p.State.Process.Uts.NodeName != first.NodeName ||
                p.State.Process.Uts.Release != first.Release || p.State.Process.Uts.Version != first.Version ||
                p.State.Process.Uts.Machine != first.Machine || p.State.Process.Uts.DomainName != first.DomainName))
                throw new InvalidDataException("Inconsistent shared UTS namespace.");
        }
        var root = records[snapshot.MainPid];
        if (allTaskIds.Any(id => id > root.State.NextTaskId) || processMetadata.Keys.Any(id => id <= 0 || id > root.State.NextTaskId) ||
            (snapshot.Zombies.Any(zombie => zombie.HasControllingTty) && (root.State.Tty == null || runtime.Syscalls.Tty == null)) ||
            (root.State.InitPid != 0 && !records.ContainsKey(root.State.InitPid)) ||
            snapshot.Processes.Any(p => p.State.NextTaskId != root.State.NextTaskId || p.State.InitPid != root.State.InitPid ||
                p.State.BrkBase != root.State.BrkBase || p.State.Engine?.Architecture != root.State.Engine?.Architecture))
            throw new InvalidDataException("Incompatible process graph state.");
        if (root.State.Engine?.Architecture is not (GuestArchitecture.I386 or GuestArchitecture.AArch64))
            throw new InvalidDataException("Invalid process graph architecture.");
        runtime.Engine.SelectArchitecture(root.State.Engine.Architecture);
        foreach (var thread in snapshot.Processes.SelectMany(p => p.Threads)) GuestTaskGraphCheckpoint.ValidateThread(runtime.Engine, thread);
        using var mounts = snapshot.DynamicMounts == null ? null :
            runtime.Syscalls.RestoreCheckpointDynamicMounts(mountBaseline!, snapshot.DynamicMounts, deferCommit: true);
        if (snapshot.PrivateNetwork is { } privateNetwork)
        {
            if (runtime.Syscalls.TryGetPrivateNetNamespace() is not { } ns || privateNetwork.State == null ||
                privateNetwork.EgressPolicy == null)
                throw new InvalidDataException("Missing isolated private network configuration.");
            NetworkSysctlState.ValidateCheckpoint(privateNetwork.Sysctls);
            var state = GuestNetworkState.RestoreCheckpoint(ns, privateNetwork.State);
            var egress = privateNetwork.EgressPolicy.Restore();
            runtime.MemoryContext.NetworkSysctls.RestoreCheckpoint(privateNetwork.Sysctls);
            runtime.Syscalls.InstallCheckpointGuestNetworkState(state);
            ns.EgressPolicy = egress;
        }
        using var graph = new FileGraphRestoreContext(snapshot.Files, resolve, runtime.Syscalls, scheduler, mounts, rootOverlay, isolatedPrivateNetwork,
            allowExternalTcpLoss: allowPrivateNetworkLoss, allowPrivateDatagrams: allowPrivateNetworkLoss,
            allowExternalUdpLoss: allowPrivateNetworkLoss, aggregatePrivateNetwork: allowPrivateNetworkLoss);
        var aggregateSockets = allowPrivateNetworkLoss ? graph.PrepareAggregateNativeSockets() : [];
        var children = new List<KernelRuntime>();
        try
        {
            var main = GuestCheckpoint.RestoreProcess(root.State, runtime, scheduler, graph, snapshot.Files);
            var tasks = new Dictionary<int, FiberTask> { [main.TID] = main };
            var representatives = new Dictionary<int, FiberTask> { [main.PID] = main };
            foreach (var record in snapshot.Processes.Where(p => p != root))
            {
                var childRuntime = runtime.CreateCheckpointProcessRuntime(main);
                children.Add(childRuntime);
                var task = GuestCheckpoint.RestoreProcess(record.State, childRuntime, scheduler, graph, snapshot.Files,
                    allowMissingGroupLeader: record.RepresentativeTid != null);
                tasks.Add(task.TID, task);
                representatives.Add(task.PID, task);
            }
            foreach (var record in snapshot.Processes)
            {
                var leader = representatives[record.State.Process.Pid];
                foreach (var thread in record.Threads)
                {
                    var task = GuestTaskGraphCheckpoint.RestoreThread(leader, scheduler, thread);
                    tasks.Add(task.TID, task);
                }
            }
            var uts = new Dictionary<int, UTSNamespace>();
            foreach (var record in snapshot.Processes)
            {
                var process = representatives[record.State.Process.Pid].Process;
                process.Children.AddRange(record.Children);
                if (uts.TryGetValue(record.UtsId, out var shared)) process.UTS = shared;
                else uts.Add(record.UtsId, process.UTS);
            }
            foreach (var zombie in snapshot.Zombies)
                scheduler.RegisterProcess(Process.RestoreZombieCheckpoint(zombie, runtime.Syscalls.Tty));
            CheckpointSeccomp.Restore(snapshot.SeccompFilters, snapshot.Processes.SelectMany(p => new[] { (tasks[p.State.Task.Tid], p.State.Task) }.Concat(p.Threads.Select(t => (tasks[t.Task.Tid], t.Task)))), snapshot.Processes.Select(p => (representatives[p.State.Process.Pid].Process, p.State.Process)));
            if (snapshot.PrivateNetwork?.AggregateCursor is ushort cursor)
                InstallAggregateNetwork(runtime, aggregateSockets, cursor);
            graph.RestoreFileState();
            if (snapshot.GuestMonotonicNs is long epoch)
                scheduler.RebaseGuestMonotonic(epoch);
            GuestCheckpointWaits.Restore(scheduler, snapshot.Parked, tasks, graph, snapshot.GuestMonotonicNs);
            scheduler.RestoreCheckpointRunQueues(snapshot.ForegroundQueue.Select(id => tasks[id]).ToArray(), snapshot.NormalQueue.Select(id => tasks[id]).ToArray());
            if (snapshot.VirtualDaemons.Count != 0)
                virtualDaemons!.RestoreCheckpoint(snapshot.VirtualDaemons, daemonFactory!, graph.GetOwnedReference,
                    id => uts.GetValueOrDefault(id));
            mounts?.Commit();
            return new RestoredGuestProcessGraph(scheduler, children, tasks.Values.ToArray());
        }
        catch
        {
            foreach (var process in scheduler.GetProcessesSnapshot())
            {
                var registeredTasks = process.Threads.ToArray();
                scheduler.DetachProcessTasks(process.TGID);
                if (process.Syscalls is { } syscalls)
                    ProcFsManager.OnProcessExit(syscalls, process.TGID);
                foreach (var task in registeredTasks) task.TryFinalizeTaskRetirement();
                scheduler.UnregisterProcess(process.TGID);
            }
            foreach (var child in children) child.Dispose();
            throw;
        }
    }
}
