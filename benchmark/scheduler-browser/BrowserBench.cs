using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Serialization;
using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.Syscalls;
using Fiberish.VFS;
using Podish.Browser;
using SchedulerBrowser;

// Compiled only in the isolated benchmark assembly. The production interop
// class and dispatcher are linked unchanged from Podish.Browser.
namespace SchedulerBrowser
{
[SupportedOSPlatform("browser")]
public static partial class BrowserBenchExports
{
    [JSImport("requestTimer", "podish-worker.mjs")]
    internal static partial void RequestTimer(int delayMs);
    [JSImport("cancelTimer", "podish-worker.mjs")]
    internal static partial void CancelTimer();
    [JSImport("signalInterrupt", "podish-worker.mjs")]
    internal static partial void SignalInterrupt(int bits);
    [JSImport("clockMs", "scheduler-bench")]
    internal static partial double ClockMs();
    [JSImport("notifyParked", "scheduler-bench")]
    internal static partial void NotifyParked();

    [JSImport("yieldHost", "scheduler-bench")]
    internal static partial Task YieldHost();
    [JSImport("waitForInterrupt", "scheduler-bench")]
    internal static partial Task<int> WaitForInterruptAsync(int mask, int timeout);

    [JSImport("completeHost", "scheduler-bench")]
    internal static partial Task<int> CompleteHost();

    [JSExport]
    public static async Task<string> Run(string kind, int count, string variant, int amount, int seed, bool trace, string jit, string mode)
    {
        if (!OperatingSystem.IsBrowser()) throw new PlatformNotSupportedException();
        return JsonSerializer.Serialize(await Program.RunBrowser(kind, count, variant, amount, seed, trace, jit, mode),
            BrowserBenchJson.Default.BrowserTrial);
    }
}

}

[SupportedOSPlatform("browser")]
static partial class Program
{
    static BrowserClockAnchor Anchor()
    {
        double lo = BrowserBenchExports.ClockMs();
        long tick = Stopwatch.GetTimestamp();
        double hi = BrowserBenchExports.ClockMs();
        return new(tick, lo, hi);
    }

    internal static async Task<BrowserTrial> RunBrowser(string kind, int count, string variant, int amount, int seed, bool trace, string jit, string mode)
    {
        Check(kind is "fair" or "host" or "io" or "callback" or "timer", "case kind");
        bool fixedWork = kind is "fair" or "host";
        Check(count >= 0 && count <= 16 && (!fixedWork || count > 0), "bounded workers");
        Check(jit is "exact" or "off", "explicit CPU configuration");
        Check(mode is "sync" or "cooperative", "scheduler mode");
        Check(amount > 0 && amount <= (kind == "fair" ? 500_000 : kind == "host" ? 4096 : 256), "bounded work");
        using var s = new Scope();
        // Match Android Browser CPU options, without mounting Android or a rootfs.
        s.Memory.ConfigureCpu([$"JitMode={jit}", "BlockCacheSize=8m"]);
        var dispatcher = new BrowserEventDispatcher();
        BrowserSchedulerHostBridge.Configure(
            BrowserSabInterop.IrqInputReady, BrowserSabInterop.IrqOutputDrained,
            BrowserSabInterop.IrqTimer, BrowserSabInterop.IrqSchedulerWake, BrowserSabInterop.IrqHttpRpc,
            BrowserBenchExports.RequestTimer, BrowserBenchExports.CancelTimer, BrowserBenchExports.SignalInterrupt,
            BrowserSabInterop.WaitForInterrupt, BrowserSabInterop.PollInterrupt,
            max => dispatcher.DispatchQueue(BrowserSabQueueKind.Input, max),
            _ => 0); // No buffered console output; replies directly use the real output SAB.
        Check(BrowserSchedulerHostBridge.IsConfigured, "configured real Browser bridge");

        var result = new BrowserTrial
        {
            kind = kind, count = count, variant = variant, seed = seed, trace = trace,
            jit = jit, mode = mode, frequency = Stopwatch.Frequency,
            iterations = fixedWork ? amount : 0, requests = fixedWork ? 0 : amount
        };
        var records = new IoRecord[result.requests];
        var recorder = new Recorder { Requests = records };
        if (trace) recorder.Attach();

        FiberTask? consumer = null;
        var hostInodes = new List<HostIoctlInode>();
        int received = 0, replies = 0;
        if (kind == "fair")
        {
            Check(variant is "equal" or "sys1" or "sys16" or "tty", "fair variant");
            for (int i = 0; i < count; i++)
            {
                bool foreground = variant == "tty" && i % 2 == 0;
                int calls = variant.StartsWith("sys") && i % 2 != 0 ? int.Parse(variant[3..]) : 0;
                var task = s.Start(WorkCode(calls), "cpu", foreground,
                    variant == "tty" || i == 0 ? null : s.Tasks[0].Process);
                SetWork(task, amount);
            }
            if (variant == "tty")
                s.Scheduler.ScheduleLocal(() =>
                {
                    foreach (var task in s.Tasks.Where((_, i) => i % 2 == 0))
                        s.Scheduler.NoteInteractiveWake(task);
                });
        }
        else if (kind == "host")
        {
            Check(variant is "plain" or "marked-immediate" or "marked-async", "host ioctl variant");
            Check(variant == "plain" || mode == "cooperative", "host marker needs cooperative run");
            for (int i = 0; i < count; i++)
            {
                var task = s.Start(HostIoctlCode(), "host-ioctl", false, i == 0 ? null : s.Tasks[0].Process);
                var sys = task.Process.Syscalls;
                HostIoctlInode inode = variant == "plain"
                    ? new HostIoctlInode((ulong)(200 + i), sys.MemfdSuperBlock, false)
                    : new MarkedHostIoctlInode((ulong)(200 + i), sys.MemfdSuperBlock, variant == "marked-async");
                var file = new LinuxFile(new Dentry(FsName.FromString("host-ioctl"), inode, null, sys.MemfdSuperBlock),
                    FileFlags.O_RDWR, sys.AnonMount);
                int fd = sys.AllocFD(file);
                Check(fd >= 0, "host ioctl fd");
                task.CPU.WriteArmRegister(20, (ulong)fd);
                task.CPU.WriteArmRegister(11, (ulong)amount);
                hostInodes.Add(inode);
            }
        }
        else
        {
            // Same real AArch64 read→check→write→check loop as Native A0.
            consumer = s.Start(IoCode(), "consumer");
            recorder.Consumer = consumer;
            var sys = consumer.Process.Syscalls;
            var input = new BrowserObservedFd(20, sys.MemfdSuperBlock, s.Scheduler, true);
            var output = new BrowserObservedFd(21, sys.MemfdSuperBlock, s.Scheduler, false);
            var inputFile = new LinuxFile(new Dentry(FsName.FromString("request"), input, null, sys.MemfdSuperBlock),
                FileFlags.O_RDWR, sys.AnonMount);
            var outputFile = new LinuxFile(new Dentry(FsName.FromString("reply"), output, null, sys.MemfdSuperBlock),
                FileFlags.O_RDWR, sys.AnonMount);
            int inputFd = sys.AllocFD(inputFile), outputFd = sys.AllocFD(outputFile);
            Check(consumer.Process.Mem.Mmap(Buffer, LinuxConstants.PageSize, Protection.Read | Protection.Write,
                MapFlags.Private | MapFlags.Fixed | MapFlags.Anonymous, null, 0, "[eventfd-buf]", consumer.CPU) == Buffer,
                "buffer map");
            consumer.CPU.WriteArmRegister(20, (ulong)inputFd);
            consumer.CPU.WriteArmRegister(21, (ulong)outputFd);
            consumer.CPU.WriteArmRegister(22, Buffer);
            consumer.CPU.WriteArmRegister(11, (ulong)amount);

            // One request increments semaphore by one, every successful read/response
            // consumes exactly one in FIFO ordinal order. The host checks all IDs.
            input.ReadObserved = () =>
            {
                int i = recorder.Reads++;
                Check(i < received && i < amount, "read without request");
                records[i].Read = Stopwatch.GetTimestamp();
                records[i].Inline = trace ? (recorder.InlineRead ? 1 : 0) : -1;
            };
            void Reply(int id)
            {
                Check(id == replies && id < amount, "reply sequence");
                records[id].Reply = Stopwatch.GetTimestamp();
                Span<byte> reply = stackalloc byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(reply, id);
                Check(dispatcher.Emit(BrowserSabQueueKind.Output, BrowserSabInterop.EventOutputBytes, reply) == 12,
                    "SAB reply ring full");
                if (++replies == amount && kind != "io") s.Scheduler.Running = false;
            }
            output.WriteObserved = () =>
            {
                Check(recorder.Reads > replies, "guest response without read");
                Reply(replies);
            };
            byte[] one = [1, 0, 0, 0, 0, 0, 0, 0];
            dispatcher.Register(BrowserSabQueueKind.Input, BrowserSabInterop.EventInputBytes, payload =>
            {
                Check(kind != "timer" && payload.Length == 12, "input packet length/kind");
                int id = BinaryPrimitives.ReadInt32LittleEndian(payload);
                Check(id == received && id < amount, "request missing/duplicate/out of order");
                received++;
                records[id].Ingress = Stopwatch.GetTimestamp();
                if (kind == "callback") Reply(id); // bridge-only control, not guest I/O
                else
                {
                    records[id].WriteRc = input.WriteFromHost(null, inputFile, one, 0);
                    Check(records[id].WriteRc == 8, "eventfd host write");
                }
            });
            for (int i = 0; i < count; i++)
            {
                var task = s.Start(WorkCode(0), "load", false, i == 0 ? null : s.Tasks[1].Process);
                SetWork(task, 1_000_000_000);
            }
            if (kind == "timer")
            {
                for (int i = 0; i < amount; i++)
                {
                    int id = i, delay = (i + 1) * 10;
                    records[id].Publish = Stopwatch.GetTimestamp(); // timer request timestamp
                    records[id].Due = records[id].Publish + Stopwatch.Frequency * delay / 1000;
                    s.Scheduler.ScheduleTimer(delay, () =>
                    {
                        records[id].Ingress = Stopwatch.GetTimestamp();
                        Reply(id);
                    });
                }
            }
            else
            {
                // A genuine blocked guest read is the setup barrier. The independent
                // host worker then publishes SAB packets, never an owner callback.
                // Even trace-off retains this one lightweight end hook, not the recorder.
                bool announced = false;
                var priorEnd = SchedulerBaselineTrace.OnEnd;
                SchedulerBaselineTrace.OnEnd = task =>
                {
                    priorEnd?.Invoke(task);
                    if (kind == "io" && ReferenceEquals(task, consumer) && task.Exited && replies == amount)
                        s.Scheduler.Running = false;
                    if (!announced && ReferenceEquals(task, consumer) && task.Status == FiberTaskStatus.Waiting)
                    {
                        announced = true;
                        BrowserBenchExports.NotifyParked();
                    }
                };
            }
        }

        var yields = new List<long>(256);
        var waits = new List<long>(256);
        SchedulerBaselineTrace.OnHostYield = (begin, end) => yields.Add(end - begin);
        SchedulerBaselineTrace.OnIdleWait = (begin, end) => waits.Add(end - begin);
        result.clockBefore = Anchor();
        // Retain allocation/GC counters, but timings are the actual loop wall,
        // not process CPU cycles or GPU time.
        long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        int gc0 = GC.CollectionCount(0), gc1 = GC.CollectionCount(1), gc2 = GC.CollectionCount(2);
        result.begin = Stopwatch.GetTimestamp();
        recorder.Start(s.Tasks, result.begin);
        try
        {
            // Both modes use the same real scheduler, A0 policy, and 1M
            // Browser AArch64 quota. Only the host wait/yield path differs.
            if (mode == "cooperative")
                await s.Scheduler.RunBrowserCooperativeAsync(BrowserBenchExports.YieldHost,
                    BrowserBenchExports.WaitForInterruptAsync, fixedWork ? 15_000 : 8_000);
            else
                s.Scheduler.Run(fixedWork ? 15_000 : 8_000);
        }
        finally
        {
            result.end = Stopwatch.GetTimestamp();
            result.allocatedBytes = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
            result.gc0 = GC.CollectionCount(0) - gc0;
            result.gc1 = GC.CollectionCount(1) - gc1;
            result.gc2 = GC.CollectionCount(2) - gc2;
            SchedulerBaselineTrace.OnHostYield = null;
            SchedulerBaselineTrace.OnIdleWait = null;
            result.clockAfter = Anchor();
        }
        result.yieldTicks = yields.ToArray();
        result.idleTicks = waits.ToArray();
        result.slices = recorder.Rows.Select(r => new BrowserSlice(r.Tid, r.Quota, r.State, r.Ready,
            r.Begin, r.Guest, r.End, r.ServiceNs, r.Remaining, r.Exit)).ToArray();
        result.tasks = s.Tasks.Select((t, i) => new BrowserTask(t.TID,
            kind == "fair" && variant.StartsWith("sys") && i % 2 != 0 ? int.Parse(variant[3..]) : 0,
            kind == "fair" && variant == "tty" && i % 2 == 0, fixedWork ? amount : 0,
            t.Exited, t.ExitStatus, t.UserCpuTimeNs)).ToArray();
        result.records = records.Select(r => new BrowserRecord(r.Due, r.Publish, r.Ingress, r.Read,
            r.Ready, r.Guest, r.Reply, r.Inline, r.WriteRc)).ToArray();
        result.replies = replies; result.reads = recorder.Reads; result.received = received;
        result.consumerExited = consumer?.Exited ?? false;
        result.consumerExit = consumer?.ExitStatus ?? -1;
        result.loadTids = fixedWork ? [] : s.Tasks.Skip(1).Select(t => t.TID).ToArray();
        result.hostCalls = hostInodes.Sum(x => x.Calls);
        result.hostPending = hostInodes.Sum(x => x.Pending);
        result.hostCompleted = hostInodes.Sum(x => x.Completed);
        recorder.Parked.Dispose();
        return result;
    }

    // Real AArch64 ioctl(fd, 1, 0) and check the return value on every
    // iteration. This measures syscall dispatch/completion, never GPU work.
    static uint[] HostIoctlCode() =>
    [
        0xaa1403e0, // mov x0,x20 (fd)
        Mov(1,1), Mov(2,0), Mov(8,29), Svc,
        Cmp(0,123), Bne(6), // fail if result differs
        Subs, Bne(-8),
        Mov(0,0), Mov(8,93), Svc,
        Mov(0,1), Mov(8,93), Svc
    ];

    class HostIoctlInode : Inode, IAsyncIoctl
    {
        readonly bool asynchronous;
        public int Calls, Pending, Completed;

        public HostIoctlInode(ulong ino, SuperBlock sb, bool asynchronous)
        {
            this.asynchronous = asynchronous;
            SuperBlock = sb;
            Ino = ino;
            Type = InodeType.CharDev;
            Mode = 0x1b6;
            SetInitialLinkCount(1, "Benchmark host ioctl");
        }

        public ValueTask<int> IoctlAsync(LinuxFile file, FiberTask task, uint request, ulong address)
        {
            Check(request == 1 && address == 0, "host ioctl fixture");
            ++Calls;
            if (!asynchronous)
            {
                ++Completed;
                return ValueTask.FromResult(123);
            }
            var operation = CompleteAsync();
            if (!operation.IsCompletedSuccessfully) ++Pending;
            return operation;
        }

        async ValueTask<int> CompleteAsync()
        {
            var result = await BrowserBenchExports.CompleteHost();
            ++Completed;
            return result;
        }
    }

    sealed class MarkedHostIoctlInode(ulong ino, SuperBlock sb, bool asynchronous)
        : HostIoctlInode(ino, sb, asynchronous), ICooperativeHostIoctl;

    // A real EventFdInode; only observe successful operations and validate
    // the semaphore value sent back by the real guest write.
    sealed class BrowserObservedFd(ulong ino, SuperBlock sb, KernelScheduler scheduler, bool semaphore)
        : EventFdInode(ino, sb, scheduler, 0, FileFlags.O_RDWR |
            (semaphore ? (FileFlags)LinuxConstants.EFD_SEMAPHORE : 0))
    {
        public Action? ReadObserved, WriteObserved;
        public override int ReadToHost(FiberTask? task, LinuxFile file, Span<byte> buffer, long offset)
        {
            int rc = base.ReadToHost(task, file, buffer, offset);
            if (rc == 8 && task != null)
            {
                Check(!semaphore || BinaryPrimitives.ReadUInt64LittleEndian(buffer) == 1, "read payload");
                ReadObserved?.Invoke();
            }
            return rc;
        }
        public override int WriteFromHost(FiberTask? task, LinuxFile file, ReadOnlySpan<byte> buffer, long offset)
        {
            int rc = base.WriteFromHost(task, file, buffer, offset);
            if (rc == 8 && task != null)
            {
                Check(BinaryPrimitives.ReadUInt64LittleEndian(buffer) == 1, "guest response payload");
                WriteObserved?.Invoke();
            }
            return rc;
        }
    }
}

// Explicit source-generated metadata for trimmed/NativeAOT Browser build.
internal sealed record BrowserClockAnchor(long tick, double loMs, double hiMs);
internal sealed record BrowserSlice(int Tid, int Quota, int State, long Ready, long Begin, long Guest,
    long End, long ServiceNs, long Remaining, bool Exit);
internal sealed record BrowserTask(int tid, int syscalls, bool foreground, int iterations,
    bool exited, int exit, long cpuNs);
internal sealed record BrowserRecord(long Due, long Publish, long Ingress, long Read, long Ready,
    long Guest, long Reply, int Inline, int WriteRc);
internal sealed class BrowserTrial
{
    public string kind="", variant="", jit="", mode="";
    public int count, seed, iterations, requests, replies, reads, received, consumerExit;
    public bool trace, consumerExited;
    public long frequency, begin, end, allocatedBytes;
    public int gc0, gc1, gc2;
    public int hostCalls, hostPending, hostCompleted;
    public long[] yieldTicks = [], idleTicks = [];
    public BrowserClockAnchor? clockBefore, clockAfter;
    public BrowserTask[] tasks = [];
    public BrowserSlice[] slices = [];
    public BrowserRecord[] records = [];
    public int[] loadTids = [];
}
[JsonSourceGenerationOptions(IncludeFields = true)]
[JsonSerializable(typeof(BrowserTrial))]
internal partial class BrowserBenchJson : JsonSerializerContext { }
