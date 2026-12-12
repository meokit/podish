using System.Buffers.Binary;
using System.Diagnostics;
using Fiberish.Core;
using Fiberish.Core.Net;
using Fiberish.Diagnostics;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.Syscalls;
using Fiberish.VFS;
using Microsoft.Extensions.Logging;
using Podish.Core;

if (args.Length != 2)
    throw new ArgumentException("Usage: SurfaceFlingerCheckpointProbe PREPARED_IMAGE NEW_OUTPUT_DIRECTORY");
var image = Path.GetFullPath(args[0]);
var output = Path.GetFullPath(args[1]);
if (!File.Exists(Path.Combine(image, "image.json")))
    throw new ArgumentException("Expected a prepared Native Android OCI image directory.");
if (Directory.Exists(output) && Directory.EnumerateFileSystemEntries(output).Any())
    throw new ArgumentException("Use a new or empty output directory.");
var guestOutput = Path.Combine(output, "guest");
Directory.CreateDirectory(guestOutput);
File.Copy(Path.Combine(AppContext.BaseDirectory, "observe.sh"), Path.Combine(guestOutput, "observe.sh"));

using var context = new PodishContext(new PodishContextOptions
{
    WorkDir = output, LogFile = Path.Combine(output, "engine.log"), LogLevel = "info"
});
var loggerFactory = context.LoggerFactory;
using var logScope = Logging.BeginScope(loggerFactory);
var logger = loggerFactory.CreateLogger("SurfaceFlingerCheckpointProbe");
var runtimeService = new ContainerRuntimeService(logger, loggerFactory);
var controller = new ContainerProcessController();
var eventStore = new ContainerEventStore(Path.Combine(output, "events.jsonl"));
var checkpoint = Path.Combine(output, "android.checkpoint");
var schedulerReady = new TaskCompletionSource<(KernelRuntime Runtime, KernelScheduler Scheduler, int InitPid,
    CheckpointMountBaseline? MountBaseline)>(
    TaskCreationOptions.RunContinuationsAsynchronously);
var bootArgs = new[] { "androidboot.hardware=redroid", "androidboot.podish=1", "androidboot.use_memfd=1",
    "androidboot.redroid_gpu_mode=guest", "androidboot.podish_wayland=0", "androidboot.redroid_width=540",
    "androidboot.redroid_height=320", "androidboot.redroid_fps=15" };

// Exercise admission with the Android device profile's OCI overlay and private network.
ContainerRunRequest AdmissionRequest(string id, string? save = null, string? restore = null) => new()
{
    RootfsPath = image,
    Image = image,
    ContainerId = id,
    ContainerDir = output,
    EventStore = eventStore,
    LogDriver = ContainerLogDriver.None,
    Exe = "/init",
    FileSystemBackend = ContainerFileSystemBackend.OverlayTmpfs,
    UseOverlay = true,
    NetworkMode = NetworkMode.Private,
    EnableAndroidBinder = true,
    EnableWaylandServer = true,
    CheckpointFile = save,
    RestoreCheckpoint = restore,
    ProcessController = controller
};

Require(await runtimeService.RunAsync(AdmissionRequest("android-save", save: checkpoint)) == 125 &&
    !File.Exists(checkpoint) && !controller.HasStarted, "Android save must be rejected before guest startup or publication.");
Require(await runtimeService.RunAsync(AdmissionRequest("android-restore", restore: checkpoint)) == 125 &&
    !controller.HasStarted, "Android restore must be rejected before starting a new guest.");

using var runtimeThread = new ContainerRuntimeThread(logger, loggerFactory);
var run = runtimeThread.Start(new ContainerRunRequest
{
    RootfsPath = image,
    Image = image,
    ContainerId = "android-live",
    ContainerDir = output,
    EventStore = eventStore,
    LogDriver = ContainerLogDriver.None,
    Exe = "/init",
    ExeArgs = bootArgs,
    FileSystemBackend = ContainerFileSystemBackend.OverlayTmpfs,
    UseOverlay = true,
    NetworkMode = NetworkMode.Private,
    EnableAndroidBinder = true,
    MemoryQuotaBytes = 1536L * 1024 * 1024,
    ProcessController = controller,
    // Use the existing pre-run callback without opening a host display. The guest uses redroid HWC.
    EnablePulseServer = true,
    ConfigureVirtualDaemons = (runtime, scheduler, _, initPid) =>
    {
        CheckpointMountBaseline? baseline = null;
        try { baseline = runtime.Syscalls.CaptureCheckpointMountBaseline(); }
        catch (NotSupportedException ex)
        {
            File.WriteAllText(Path.Combine(guestOutput, "checkpoint-mounts.txt"), ex.Message);
        }
        schedulerReady.SetResult((runtime, scheduler, initPid, baseline));
    },
    Volumes = [$"{guestOutput}:/checkpoint-probe",
        $"{Path.Combine(AppContext.BaseDirectory, "probe.rc")}:/system/etc/init/podish-checkpoint-probe.rc:ro"]
});
using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
try
{
    await WaitForPhase("before");
    var before = ReadPhase("before");
    var (runtime, scheduler, initPid, mountBaseline) = await schedulerReady.Task.WaitAsync(timeout.Token);
    var rejected = new TaskCompletionSource<(int Processes, int Tasks, int Waiting, string Reason)>(
        TaskCreationOptions.RunContinuationsAsynchronously);
    var captureStart = Stopwatch.GetTimestamp();
    bool mountsEligible = false;
    scheduler.ScheduleAtCheckpointBoundary(() =>
    {
        try
        {
            var processes = scheduler.GetProcessesSnapshot();
            Require(processes.Any(process => process.TGID == before.Pid && process.ExecutablePath == "/system/bin/surfaceflinger"),
                "The guest-reported SurfaceFlinger was missing from the live scheduler.");
            var init = scheduler.GetTask(initPid) ?? throw new InvalidOperationException("Android init is missing.");
            try
            {
                GuestCheckpoint.Capture(runtime, scheduler, init,
                    _ => throw new InvalidOperationException("Unsupported Android capture reached file serialization."));
                throw new InvalidOperationException("Live Android checkpoint unexpectedly succeeded.");
            }
            catch (NotSupportedException ex) when (ex.Message == "Checkpoint requires exactly one registered task and process.")
            {
                logger.LogInformation("Live checkpoint rejected with {ProcessCount} processes and SurfaceFlinger PID {Pid}: {Reason}",
                    processes.Count, before.Pid, ex.Message);
            }
            if (mountBaseline != null)
            {
                var result = "Mount topology and its persisted objects are eligible.";
                try
                {
                    _ = runtime.Syscalls.CaptureCheckpointDynamicMounts(mountBaseline);
                    mountsEligible = true;
                }
                catch (NotSupportedException ex) { result = ex.Message; }
                File.WriteAllText(Path.Combine(guestOutput, "checkpoint-mounts.txt"),
                    $"{result}\nactivePtys={runtime.Syscalls.PtyManager.ActivePtyCount}\n");
            }
            if (runtime.Syscalls.RootMount?.SB is OverlaySuperBlock overlay)
            {
                string result;
                try
                {
                    foreach (var process in processes)
                        if (process.Threads.FirstOrDefault(task => task.TID == process.TGID) is { } leader)
                            process.Mem.CaptureDirtySharedPages(leader.CPU);
                    var state = OverlayCheckpoint.Capture(overlay);
                    result = $"upperInodes={state.Upper.Inodes.Count}\nwhiteoutDirectories={state.Directories.Count}\n";
                }
                catch (Exception ex) when (ex is NotSupportedException or InvalidDataException)
                {
                    result = ex.Message;
                }
                File.WriteAllText(Path.Combine(guestOutput, "checkpoint-overlay.txt"), result);
            }
            AttemptProcessGraph();
        }
        catch (Exception ex)
        {
            rejected.TrySetException(ex);
        }
    });

    void AttemptProcessGraph()
    {
        try
        {
            var processes = scheduler.GetProcessesSnapshot();
            var tasks = processes.SelectMany(process => process.Threads).ToArray();
            int waiting = tasks.Count(task => task.Status == FiberTaskStatus.Waiting);
            Require(waiting > 0, "Expected Android services parked in kernel waits.");
            try
            {
                GuestProcessGraphCheckpoint.Capture(runtime, scheduler,
                    file => file.TryGetGuestPath(out var path) ? path :
                        throw new NotSupportedException($"An Android open description has no restorable path ({file.OpenedInode?.GetType().Name ?? "none"})."),
                    mountsEligible ? mountBaseline : null, isolatedPrivateNetwork: true, allowPrivateNetworkLoss: true);
                throw new InvalidOperationException("The live Android process graph unexpectedly checkpointed.");
            }
            catch (CheckpointNotQuiescentException ex) when (
                ex.Message is ("Scheduler has active execution." or "Scheduler has queued work." or
                    "Scheduler has a host operation in progress." or
                    "Scheduler has a pending dequeue token for a waiting task." or
                    "Task has an active wait, continuation, fault, or other transient state." or
                    "Task has an unsupported or transient wait state.") &&
                Stopwatch.GetElapsedTime(captureStart) < TimeSpan.FromSeconds(10))
            {
                scheduler.ScheduleTimer(20, () => scheduler.ScheduleAtCheckpointBoundary(AttemptProcessGraph));
            }
            catch (NotSupportedException ex) when (ex.Message == "Active ptrace state is not supported by checkpoints." &&
                Stopwatch.GetElapsedTime(captureStart) < TimeSpan.FromSeconds(20))
            {
                scheduler.ScheduleTimer(100, () => scheduler.ScheduleAtCheckpointBoundary(AttemptProcessGraph));
            }
            catch (Exception ex) when (ex is CheckpointNotQuiescentException or NotSupportedException)
            {
                var waitingBySyscall = tasks.Where(task => task.Status == FiberTaskStatus.Waiting)
                    .GroupBy(task => task.SyscallNr == X86SyscallNumbers.ioctl
                        ? $"ioctl 0x{task.SyscallArg2:x8}" : DescribeSyscall(task.SyscallNr))
                    .OrderByDescending(group => group.Count())
                    .Select(group => $"{group.Key} {group.Count()}");
                var directIoWaits = tasks.Where(task => task.Status == FiberTaskStatus.Waiting &&
                        task.SyscallNr is X86SyscallNumbers.read or X86SyscallNumbers.recvmsg or X86SyscallNumbers.accept4)
                    .Select(task =>
                    {
                        var fd = unchecked((int)task.SyscallArg1);
                        var file = task.Process.Syscalls.GetFD(fd, task);
                        var path = file != null && file.TryGetGuestPath(out var name) ? name : "";
                        return $"{task.PID}:{task.TID} {DescribeSyscall(task.SyscallNr)} fd={fd} " +
                            $"{file?.OpenedInode?.GetType().Name ?? "unknown"} {path}";
                    });
                var liveProcesses = processes.Where(process => process.Syscalls != null).ToArray();
                var openByInode = liveProcesses.SelectMany(process => process.Syscalls.FDs.Values)
                    .Distinct<LinuxFile>(ReferenceEqualityComparer.Instance)
                    .GroupBy(file => file.OpenedInode?.GetType().Name ?? "unknown")
                    .OrderByDescending(group => group.Count())
                    .Select(group => $"{group.Key} {group.Count()}");
                var procFiles = liveProcesses.SelectMany(process => process.Syscalls.FDs
                        .Where(pair => pair.Value.OpenedInode?.SuperBlock is ProcSuperBlock)
                        .Select(pair => $"{process.TGID}:{pair.Key} {pair.Value.Position} " +
                            (pair.Value.TryGetGuestPath(out var path) ? path : "<no path>")));
                var timerFiles = liveProcesses.SelectMany(process => process.Syscalls.FDs
                        .Where(pair => pair.Value.OpenedInode is TimerFdInode)
                        .Select(pair => (Pid: process.TGID, Fd: pair.Key, File: pair.Value)))
                    .GroupBy(item => item.File, (IEqualityComparer<LinuxFile>)ReferenceEqualityComparer.Instance)
                    .Select(group => $"refs={string.Join(',', group.Select(item => $"{item.Pid}:{item.Fd}"))} " +
                        ((TimerFdInode)group.Key.OpenedInode!).InspectCheckpointInventory(group.Key));
                var privateSockets = liveProcesses.SelectMany(process => process.Syscalls.FDs
                        .Where(pair => pair.Value.OpenedInode is NetstackSocketInode)
                        .Select(pair => (Pid: process.TGID, Fd: pair.Key, Socket: (NetstackSocketInode)pair.Value.OpenedInode!)))
                    .GroupBy(item => item.Socket, (IEqualityComparer<NetstackSocketInode>)ReferenceEqualityComparer.Instance)
                    .Select(group => $"refs={string.Join(',', group.Select(item => $"{item.Pid}:{item.Fd}"))} {group.Key.InspectCheckpointInventory()}");
                var binderDevices = liveProcesses.SelectMany(process => process.Syscalls.FDs.Values)
                    .Where(BinderCheckpointInventory.Supports)
                    .GroupBy(file => file.OpenedInode, ReferenceEqualityComparer.Instance)
                    .Select(group => BinderCheckpointInventory.Inspect(group.First()));
                var sharedMappings = liveProcesses.SelectMany(process => process.Mem.VMAs
                        .Where(vma => (vma.Flags & MapFlags.Shared) != 0)
                        .Select(vma => (Pid: process.TGID, Vma: vma)))
                    .GroupBy(item => $"logical={item.Vma.LogicalInode?.GetType().Name ?? "none"} " +
                        $"backing={item.Vma.BackingInode?.GetType().Name ?? "none"} " +
                        $"fs={item.Vma.LogicalInode?.SuperBlock?.Type?.Name ?? "none"}")
                    .OrderByDescending(group => group.Count())
                    .Select(group => $"{group.Key} count={group.Count()} examples=" + string.Join("; ",
                        group.Take(5).Select(item => $"{item.Pid}:0x{item.Vma.Start:x} {item.Vma.Name}")));
                File.WriteAllLines(Path.Combine(guestOutput, "checkpoint-inventory.txt"),
                    new[] { "Waiting syscalls" }.Concat(waitingBySyscall)
                        .Concat(new[] { "", "Direct I/O waits (pid:tid syscall fd type path)" }).Concat(directIoWaits)
                        .Concat(new[] { "", "Open descriptions" }).Concat(openByInode)
                        .Concat(new[] { "", "Open proc files (pid:fd offset path)" }).Concat(procFiles)
                        .Concat(new[] { "", "Timer descriptions" }).Concat(timerFiles)
                        .Concat(new[] { "", "Private network sockets" }).Concat(privateSockets)
                        .Concat(new[] { "", "Binder devices" }).Concat(binderDevices)
                        .Concat(new[] { "", "Shared mappings" }).Concat(sharedMappings)
                        .Concat(new[] { "", "Mounts" }).Concat(runtime.Syscalls.Mounts.Select(mount =>
                            $"{mount.FsType} {runtime.Syscalls.GetAbsolutePath(new PathLocation(mount.Root, mount))}")));
                logger.LogInformation("Process graph capture rejected with {Waiting} waiting tasks of {Tasks}: {Reason}",
                    waiting, tasks.Length, ex.Message);
                rejected.SetResult((processes.Count, tasks.Length, waiting, ex.Message));
            }
        }
        catch (Exception ex)
        {
            rejected.TrySetException(ex);
        }
    }
    var result = await rejected.Task.WaitAsync(timeout.Token);
    File.WriteAllText(Path.Combine(guestOutput, "capture.rejected"),
        $"processes={result.Processes}\ntasks={result.Tasks}\nwaiting={result.Waiting}\nreason={result.Reason}\n");
    await WaitForPhase("after");
    var after = ReadPhase("after");
    Require(before.Pid == after.Pid, $"SurfaceFlinger PID changed from {before.Pid} to {after.Pid}.");
    Require(before.Width == after.Width && before.Height == after.Height, "Screenshot dimensions changed.");
    Require(File.ReadAllText(Path.Combine(guestOutput, "checkpoint-control")).Trim() == "absent",
        "The unsupported Android configuration exposed the guest checkpoint endpoint.");
    Require(!File.Exists(checkpoint), "A rejected attempt published a checkpoint.");
    Console.WriteLine($"ANDROID_SURFACEFLINGER_REJECTION_PROBE_PASS pid={after.Pid} processes={result.Processes} " +
        $"tasks={result.Tasks} waiting={result.Waiting} " +
        $"screenshots={after.Width}x{after.Height} layers={before.Layers}->{after.Layers}");
}
finally
{
    if (!controller.TryForceStop() && !run.IsCompleted)
        controller.TrySignalInitProcess((int)Signal.SIGKILL);
    await run.WaitAsync(TimeSpan.FromSeconds(30));
}

async Task WaitForPhase(string phase)
{
    while (!File.Exists(Path.Combine(guestOutput, phase + ".ready")))
    {
        if (run.IsCompleted)
            throw new InvalidOperationException($"Android exited ({await run}) before phase {phase}.");
        await Task.WhenAny(run, Task.Delay(250));
        if (timeout.IsCancellationRequested)
            throw new TimeoutException($"Timed out waiting for phase {phase}. Inspect engine.log and guest/observer.log.");
    }
}

(int Pid, int Width, int Height, int Layers) ReadPhase(string phase)
{
    string Read(string suffix) => File.ReadAllText(Path.Combine(guestOutput, phase + suffix));
    Require(Read(".state").Trim() == "running", $"SurfaceFlinger is not running in phase {phase}.");
    Require(Read(".binder").Trim() == "Service SurfaceFlinger: found", $"SurfaceFlinger Binder service is missing in phase {phase}.");
    var layers = Read(".layers").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    Require(layers.Length > 0, $"No SurfaceFlinger layers in phase {phase}.");
    using var png = File.OpenRead(Path.Combine(guestOutput, phase + ".png"));
    Span<byte> header = stackalloc byte[24];
    png.ReadExactly(header);
    Require(header[..8].SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) &&
        header[12..16].SequenceEqual("IHDR"u8), $"Invalid screenshot PNG in phase {phase}.");
    int width = BinaryPrimitives.ReadInt32BigEndian(header[16..20]);
    int height = BinaryPrimitives.ReadInt32BigEndian(header[20..24]);
    Require(width > 0 && height > 0, $"Empty screenshot in phase {phase}.");
    png.Seek(-12, SeekOrigin.End);
    png.ReadExactly(header[..12]);
    Require(header[..8].SequenceEqual("\0\0\0\0IEND"u8), $"Truncated screenshot PNG in phase {phase}.");
    return (int.Parse(Read(".pid").Trim()), width, height, layers.Length);
}

static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

static string DescribeSyscall(uint number) => number switch
{
    X86SyscallNumbers.futex_time64 => "futex",
    X86SyscallNumbers.epoll_pwait => "epoll_pwait",
    X86SyscallNumbers.ioctl => "ioctl",
    X86SyscallNumbers.ppoll_time64 => "ppoll",
    X86SyscallNumbers.read => "read",
    X86SyscallNumbers.rt_sigtimedwait_time64 => "rt_sigtimedwait",
    X86SyscallNumbers.nanosleep => "nanosleep",
    X86SyscallNumbers.rt_sigsuspend => "rt_sigsuspend",
    X86SyscallNumbers.accept4 => "accept4",
    X86SyscallNumbers.recvmsg => "recvmsg",
    _ => $"syscall {number} (internal i386 numbering)"
};
