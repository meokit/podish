using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.Syscalls;
using Fiberish.VFS;
using GuestProcess = Fiberish.Core.Process;

[assembly: SupportedOSPlatform("browser")]

Console.WriteLine("Async guest ioctl qualification");
await Task.Delay(-1);

public static partial class Probe
{
    private const int Wake = 16;
    private const ulong Code = 0x10000;
    private static readonly List<int> Dispatches = [];
    private static readonly List<int> Completions = [];
    private static readonly List<string> Violations = [];

    [JSImport("wait", "async-ioctl-probe")]
    private static partial Task<int> HostWait(int mask, int timeout);
    [JSImport("signal", "async-ioctl-probe")]
    private static partial void HostSignal(int bits);
    [JSImport("poll", "async-ioctl-probe")]
    private static partial int HostPoll(int mask);
    [JSImport("yieldHost", "async-ioctl-probe")]
    private static partial Task HostYield();
    [JSImport("operation", "async-ioctl-probe")]
    private static partial Task<int> HostOperation(int id);
    [JSImport("syncGles", "async-ioctl-probe")]
    private static partial int HostSyncGles();

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class ProbeInode : Inode, ICooperativeHostIoctl
    {
        public int Releases { get; private set; }

        public ProbeInode(SuperBlock sb)
        {
            SuperBlock = sb;
            Type = InodeType.CharDev;
            Ino = 400;
            Mode = 0x1b6;
            SetInitialLinkCount(1, "Test-only async ioctl");
        }

        public override void Release(LinuxFile file)
        {
            ++Releases;
            base.Release(file);
        }

        public ValueTask<int> IoctlAsync(LinuxFile file, FiberTask task, uint request, ulong address)
        {
            Check(request is >= 1 and <= 10 && address == 0, "Unexpected fixture ioctl");
            var id = (int)request;
            Check(!Dispatches.Contains(id), "ioctl dispatched twice");
            Dispatches.Add(id);
            if (id == 3)
            {
                Completions.Add(id);
                return ValueTask.FromResult(33);
            }
            if (id == 9)
            {
                var result = HostSyncGles();
                Completions.Add(id);
                return ValueTask.FromResult(result);
            }
            if (id == 7)
                task.CommonKernel.ScheduleTimer(10, () => task.CommonKernel.QueueTaskSignal(task, (int)Signal.SIGKILL));
            if (id == 8)
                task.CommonKernel.ScheduleTimer(10, () => task.CommonKernel.Running = false);
            if (id == 10)
                task.CommonKernel.ScheduleTimer(10, () =>
                {
                    if (task.Status != FiberTaskStatus.Waiting)
                        Violations.Add("Explicit retirement did not find a waiting guest");
                    // Exercise the existing task detach/retirement contract
                    // independently of when an uninterruptible ioctl delivers SIGKILL.
                    task.Exited = true;
                    task.ExitStatus = 137;
                    task.CommonKernel.DetachTask(task);
                });
            return CompleteAsync(id, task);
        }

        private async ValueTask<int> CompleteAsync(int id, FiberTask task)
        {
            try
            {
                var result = await HostOperation(id);
                if (id == 10 && (!task.IsRetiring || !task.Exited))
                    Violations.Add("Explicitly retired guest was not retired before completion");
                else if (id == 7 && task.Status != FiberTaskStatus.Waiting && !task.IsRetiring)
                    Violations.Add("Signalled guest was neither waiting nor retiring");
                else if (id != 7 && id != 10 && task.Status != FiberTaskStatus.Waiting)
                    Violations.Add("Guest did not stay blocked until async completion");
                return result;
            }
            finally
            {
                if (Releases != 0) Violations.Add("File closed while host operation was active");
                Completions.Add(id);
            }
        }
    }

    private sealed class Fixture : IDisposable
    {
        private readonly Engine _engine;
        private readonly SyscallManager _sm;
        public FiberTask Task { get; }
        public ProbeInode Inode { get; }
        public Fixture(MemoryRuntimeContext memory, KernelScheduler scheduler, int id)
        {
            _engine = new Engine(memory);
            _engine.SelectArchitecture(GuestArchitecture.AArch64);
            var mem = new VMAManager(memory);
            _sm = new SyscallManager(_engine, mem, 0);
            var process = new GuestProcess(100 + id, mem, _sm);
            scheduler.RegisterProcess(process);
            Task = new FiberTask(100 + id, process, _engine, scheduler);
            var sb = new Tmpfs(memoryContext: memory)
                .ReadSuper(new FileSystemType { Name = "tmpfs" }, 0, string.Empty, null);
            _sm.MountRoot(sb);
            Inode = new ProbeInode(sb);
            var file = new LinuxFile(new Dentry("probe", Inode, null, sb), FileFlags.O_RDWR, null);
            int fd = _sm.AllocFD(file, 3);
            Check(fd == 3, "Test descriptor allocation");
            mem.Mmap(Code, LinuxConstants.PageSize, Protection.Read | Protection.Write,
                MapFlags.Private | MapFlags.Fixed | MapFlags.Anonymous, null, 0, "[test]", _engine);
            Check(mem.HandleFault(Code, true, _engine), "Fixture mapping");
            // Actual AArch64 instructions: ioctl(fd=3, request=id, arg=0);
            // exit with its return value. No synthetic managed syscall entry.
            List<uint> instructions = [
                0xd2800060,                  // mov x0, #3
                0xd2800001 | ((uint)id << 5), // mov x1, #id
                0xd2800002,                  // mov x2, #0
                0xd28003a8,                  // mov x8, #29 (ioctl)
                0xd4000001,                  // svc #0
            ];
            if (id == 5)
                instructions.AddRange([
                    0xf100001f | (55u << 10), // cmp x0, #55
                    0x54000001 | (6u << 5),   // b.ne exit
                    0xd2800060,              // mov x0, #3
                    0xd2800121,              // mov x1, #9 (sync GLES ioctl)
                    0xd2800002,              // mov x2, #0
                    0xd28003a8,              // mov x8, #29
                    0xd4000001,              // svc #0
                ]);
            instructions.AddRange([0xd2800ba8, 0xd4000001]); // exit
            uint[] code = [.. instructions];
            Check(_engine.CopyToUser(Code, System.Runtime.InteropServices.MemoryMarshal.AsBytes(code.AsSpan())), "Guest instructions");
            Check(mem.Mprotect(Code, LinuxConstants.PageSize, Protection.Read | Protection.Exec, _engine, out _) == 0,
                "Guest RX mapping");
            _engine.InstructionPointer = Code;
        }

        public void Dispose()
        {
            _sm.Close();
            _engine.Dispose();
        }
    }

    [JSExport]
    public static async Task<string> Run()
    {
        Dispatches.Clear();
        Completions.Clear();
        Violations.Clear();
        using var memory = new MemoryRuntimeContext();
        using var scheduler = new KernelScheduler();
        BrowserSchedulerHostBridge.Configure(1, 4, 8, Wake, 64,
            _ => throw new InvalidOperationException("Sync timer used"),
            () => throw new InvalidOperationException("Sync timer used"),
            HostSignal, (_, _) => throw new InvalidOperationException("Sync wait used"),
            HostPoll, _ => 0, _ => 0);
        using var slow = new Fixture(memory, scheduler, 1);
        using var fast = new Fixture(memory, scheduler, 2);
        using var immediate = new Fixture(memory, scheduler, 3);
        using var gpu = new Fixture(memory, scheduler, 4);
        using var gpuSecond = new Fixture(memory, scheduler, 5);
        using var error = new Fixture(memory, scheduler, 6);
        using var killed = new Fixture(memory, scheduler, 7);
        using var retired = new Fixture(memory, scheduler, 10);
        var run = scheduler.RunBrowserCooperativeAsync(HostYield, HostWait, maxTicks: 10000);
        try
        {
            await scheduler.RunBrowserCooperativeAsync(HostYield, HostWait, maxTicks: 10000);
            throw new Exception("Reentrant scheduler accepted");
        }
        catch (InvalidOperationException ex) when (ex.Message == "KernelScheduler is already running.") { }
        try
        {
            scheduler.Run(1);
            throw new Exception("Synchronous reentry accepted during cooperative run");
        }
        catch (InvalidOperationException ex) when (ex.Message == "KernelScheduler is already running.") { }
        try
        {
            scheduler.Dispose();
            throw new Exception("Disposal accepted during cooperative run");
        }
        catch (InvalidOperationException ex) when (ex.Message.StartsWith("Stop and await cooperative host operations")) { }
        await run;
        Check(slow.Task.Exited && slow.Task.ExitStatus == 11, $"Slow exit {slow.Task.ExitStatus}");
        Check(fast.Task.Exited && fast.Task.ExitStatus == 22, $"Fast exit {fast.Task.ExitStatus}");
        Check(immediate.Task.Exited && immediate.Task.ExitStatus == 33, $"Immediate exit {immediate.Task.ExitStatus}");
        Check(gpu.Task.Exited && gpu.Task.ExitStatus == 44, $"GPU exit {gpu.Task.ExitStatus}");
        Check(gpuSecond.Task.Exited && gpuSecond.Task.ExitStatus == 55, $"Second GPU exit {gpuSecond.Task.ExitStatus}");
        Check(error.Task.Exited && error.Task.ExitStatus == -(int)Errno.EFAULT, $"Error exit {error.Task.ExitStatus}");
        Check(killed.Task.Exited && killed.Task.ExitStatus == 128 + (int)Signal.SIGKILL,
            $"Killed exit {killed.Task.ExitStatus}");
        Check(killed.Inode.Releases == 1, $"Killed file release count {killed.Inode.Releases}");
        Check(retired.Task.IsRetiring && retired.Inode.Releases == 1, "Late retired ioctl did not release exactly once");
        Check(Dispatches.Count == 9 && Completions.Count == 9 && Completions.Contains(9), "Missing or duplicate completion");
        Check(Violations.Count == 0, string.Join("; ", Violations));
        Check(Completions.IndexOf(3) < Completions.IndexOf(2) && Completions.IndexOf(2) < Completions.IndexOf(1),
            $"Not immediate/fast/slow: {string.Join(',', Completions)}");
        var order = string.Join(',', Completions);
        Check(Completions[^1] == 10, "Last retired task completion was not drained");

        // Stop with a host operation outstanding. The host result is
        // consumed and its reference released, but guest code never resumes.
        using var stopScheduler = new KernelScheduler();
        using var stopped = new Fixture(memory, stopScheduler, 8);
        await stopScheduler.RunBrowserCooperativeAsync(HostYield, HostWait, maxTicks: 10000);
        Check(!stopped.Task.Exited && Completions.Contains(8), "Stop did not drain host operation");
        Check(stopped.Task.PendingSyscall == null, "Stop left a pending syscall");
        Check(Violations.Count == 0, string.Join("; ", Violations));
        stopScheduler.DetachTask(stopped.Task);
        return "PASS completion order " + order + "; sync GLES, error, retirement, reentry, stop PASS";
    }
}
