using System.Diagnostics;
using System.Text.Json;
using System.Buffers.Binary;
using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.Syscalls;
using Fiberish.VFS;
using Fiberish.Core.VFS.TTY;
using Microsoft.Extensions.Logging.Abstractions;
using GuestProcess = Fiberish.Core.Process;

static class Program
{
    const ulong Code = 0x100000, Buffer = 0x200000;
    const uint Add = 0x9100054a, Subs = 0xf100056b, Svc = 0xd4000001;
    static uint Mov(int register, int value) => 0xd2800000u | ((uint)value << 5) | (uint)register;
    static uint Bne(int offset) => 0x54000001u | ((uint)(offset & 0x7ffff) << 5);
    static uint Cmp(int reg, int value) => 0xf100001fu | ((uint)value << 10) | ((uint)reg << 5);
    static void Check(bool ok, string detail) { if (!ok) throw new InvalidOperationException(detail); }

    public static int Main(string[] args)
    {
        if (args.Length < 5) throw new ArgumentException("fair|io|callback|timer|futex count variant iterations|requests seed [trace|off]");
        string kind = args[0], variant = args[2];
        int count = int.Parse(args[1]), work = int.Parse(args[3]), seed = int.Parse(args[4]);
        bool trace = args.Length < 6 || args[5] != "off";
        Check(count <= 64 && count >= 0 && work > 0, "bounded input");
        var result = kind switch
        {
            "fair" => Fair(count, variant, work, trace),
            "io" or "callback" or "timer" => Io(kind, count, variant, work, seed),
            "futex" => Futex(work),
            _ => throw new ArgumentException(kind)
        };
        Console.WriteLine(JsonSerializer.Serialize(result, new JsonSerializerOptions { IncludeFields = true }));
        return 0;
    }

    sealed class Scope : IDisposable
    {
        public readonly MemoryRuntimeContext Memory = new();
        public readonly KernelScheduler Scheduler = new();
        public readonly List<FiberTask> Tasks = [];
        public readonly List<GuestProcess> Processes = [];
        public FiberTask Start(uint[] instructions, string name, bool foreground = false, GuestProcess? shared = null)
        {
            var engine = new Engine(Memory);
            engine.SelectArchitecture(GuestArchitecture.AArch64);
            GuestProcess process;
            if (shared == null)
            {
                var mem = new VMAManager(Memory);
                var sys = new SyscallManager(engine, mem, 0);
                var id = Scheduler.AllocateTaskId();
                process = new GuestProcess(id, mem, sys) { PGID = id, SID = id };
                Scheduler.RegisterProcess(process);
                var sb = (TmpfsSuperBlock)new Tmpfs(memoryContext: Memory)
                    .ReadSuper(new FileSystemType { Name = "tmpfs" }, 0, string.Empty, null);
                sys.MountRoot(sb);
                if (foreground)
                    process.ControllingTty = new TtyDiscipline(new NullDriver(), new NullSignals(), NullLogger.Instance, Scheduler)
                    { ForegroundPgrp = id, SessionId = id };
                Processes.Add(process);
            }
            else
            {
                process = shared;
                process.Syscalls.RegisterEngine(engine);
            }
            int tid = shared == null ? process.TGID : Scheduler.AllocateTaskId();
            var task = new FiberTask(tid, process, engine, Scheduler);
            process.Syscalls.RegisterEngine(engine);
            Tasks.Add(task);
            // Each thread has its own immutable code page, but shares the actual address space
            // and SyscallManager/Process for the non-TTY fairness runs.
            ulong address = Code + (ulong)Tasks.Count * LinuxConstants.PageSize;
            Check(process.Mem.Mmap(address, LinuxConstants.PageSize, Protection.Read | Protection.Write | Protection.Exec,
                MapFlags.Private | MapFlags.Fixed | MapFlags.Anonymous, null, 0, "[scheduler-bench]", engine) == address, "code map");
            var bytes = new byte[instructions.Length * 4];
            for (int i = 0; i < instructions.Length; i++)
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * 4), instructions[i]);
            Check(engine.CopyToUser(address, bytes), "code copy");
            engine.InstructionPointer = address;
            return task;
        }
        public void Dispose()
        {
            SchedulerBaselineTrace.OnReady = null; SchedulerBaselineTrace.OnBegin = null;
            SchedulerBaselineTrace.OnGuest = null; SchedulerBaselineTrace.OnEnd = null;
            foreach (var task in Tasks)
                if (!task.Exited) Scheduler.DetachTask(task);
            foreach (var process in Processes) process.Syscalls.Close();
            Scheduler.Dispose();
            Memory.Dispose();
        }
    }

    sealed class NullDriver : ITtyDriver
    {
        public bool CanWrite => true;
        public int Write(TtyEndpointKind kind, ReadOnlySpan<byte> buffer) => buffer.Length;
        public void Flush() { }
        public bool RegisterWriteWait(Action callback, KernelScheduler scheduler) => false;
    }
    sealed class NullSignals : ISignalBroadcaster
    {
        public void SignalProcessGroup(FiberTask? task, int pgid, int signal) { }
        public void SignalForegroundTask(FiberTask? task, int signal) { }
    }

    // 128 instructions per completed iteration, including 2 loop-control instructions.
    // Replace chosen ALU operations by real synchronous Linux getpid syscalls.
    static uint[] WorkCode(int syscalls)
    {
        var code = Enumerable.Range(0, 126).Select(i => i < syscalls ? Svc : Add).ToList();
        code.Add(Subs); code.Add(Bne(-127));
        code.AddRange([Mov(0, 0), Mov(8, 93), Svc]);
        return code.ToArray();
    }

    static void SetWork(FiberTask task, long iterations)
    {
        task.CPU.WriteArmRegister(11, (ulong)iterations);
        task.CPU.WriteArmRegister(8, 172); // AArch64 getpid
    }

    struct Slice
    {
        public int Tid, Quota, State;
        public long Ready, Begin, Guest, End, ServiceNs, Remaining;
        public bool Exit;
    }
    sealed class Recorder
    {
        readonly Dictionary<int, long> ready = new();
        readonly List<Slice> rows = new(8192);
        Slice current;
        bool active;
        long prior;
        public FiberTask? Consumer;
        public IoRecord[]? Requests;
        public int Reads;
        public readonly AutoResetEvent Parked = new(false);
        public void Attach()
        {
            SchedulerBaselineTrace.OnReady = task =>
            {
                long now = Stopwatch.GetTimestamp();
                ready[task.TID] = now;
                if (ReferenceEquals(task, Consumer) && Reads > 0 && Requests![Reads - 1].Reply == 0)
                {
                    ref var req = ref Requests[Reads - 1];
                    if (req.Read > 0 && req.Ready == 0) req.Ready = now;
                }
            };
            SchedulerBaselineTrace.OnBegin = (task, quota) =>
            {
                long now = Stopwatch.GetTimestamp();
                prior = task.UserCpuTimeNs;
                active = true; current = new Slice { Tid = task.TID, Ready = ready.GetValueOrDefault(task.TID), Begin = now, Quota = quota };
            };
            SchedulerBaselineTrace.OnGuest = task =>
            {
                long now = Stopwatch.GetTimestamp();
                current.Guest = now;
                if (ReferenceEquals(task, Consumer) && Reads > 0 && Requests![Reads - 1].Reply == 0)
                {
                    ref var req = ref Requests[Reads - 1];
                    if (req.Ready > 0 && req.Guest == 0) req.Guest = now;
                }
            };
            SchedulerBaselineTrace.OnEnd = task =>
            {
                var row = current;
                row.End = Stopwatch.GetTimestamp(); row.Exit = task.Exited;
                row.ServiceNs = task.UserCpuTimeNs - prior; row.State = (int)task.Status;
                // Fixed-work CPU loops only; do not read disposed engines after exit.
                row.Remaining = task.Exited ? 0 : ReferenceEquals(task, Consumer) ? -1 : (long)task.CPU.ReadArmRegister(11);
                Check(rows.Count < 8192, "trace capacity exhausted");
                rows.Add(row); active = false;
                if (ReferenceEquals(task, Consumer) && task.Status == FiberTaskStatus.Waiting && Reads == 0)
                    Parked.Set();
            };
        }
        public void Start(IEnumerable<FiberTask> tasks, long start)
        {
            foreach (var task in tasks) ready[task.TID] = start;
        }
        public List<Slice> Rows => rows;
        public bool InlineRead => active && current.Guest > 0 && current.Tid == Consumer?.TID;
    }

    static object Fair(int count, string variant, int iterations, bool trace)
    {
        Check(count >= 1 && iterations <= 2_000_000, "bounded workers/iterations");
        using var s = new Scope();
        var recorder = new Recorder();
        if (trace) recorder.Attach();
        var types = new int[count];
        var ttys = new bool[count];
        for (int i = 0; i < count; i++)
        {
            bool foreground = variant == "tty" && i % 2 == 0;
            int calls = variant.StartsWith("sys") && i % 2 != 0 ? int.Parse(variant[3..]) : 0;
            types[i] = calls;
            ttys[i] = foreground;
            var task = s.Start(WorkCode(calls), "cpu", foreground,
                variant == "tty" || i == 0 ? null : s.Tasks[0].Process);
            SetWork(task, iterations);
        }
        // One ordinary genuine NoteInteractiveWake hint before launch, matching existing
        // KernelSchedulerTests foreground configuration. No periodic synthetic boosts.
        if (variant == "tty")
            s.Scheduler.ScheduleLocal(() =>
            {
                foreach (var task in s.Tasks.Where((_, i) => ttys[i])) s.Scheduler.NoteInteractiveWake(task);
            });
        long begin = Stopwatch.GetTimestamp();
        recorder.Start(s.Tasks, begin);
        s.Scheduler.Run(15_000);
        long end = Stopwatch.GetTimestamp();
        recorder.Parked.Dispose();
        var tasks = s.Tasks.Select((t, i) => new
        {
            tid = t.TID, syscalls = types[i], foreground = ttys[i], iterations,
            exited = t.Exited, exit = t.ExitStatus, cpuNs = t.UserCpuTimeNs
        }).ToArray();
        return new { kind = "fair", count, variant, iterations, trace, frequency = Stopwatch.Frequency,
            begin, end, tasks, slices = recorder.Rows };
    }

    // Semaphoric eventfd: one external write increments by one, one guest read consumes
    // exactly one. A second eventfd receives the actual subsequent guest write response.
    // Override only to timestamp successful calls; base implementation remains unchanged.
    sealed class ObservedEventFd(ulong ino, SuperBlock sb, KernelScheduler scheduler, bool semaphore)
        : EventFdInode(ino, sb, scheduler, 0, FileFlags.O_RDWR |
            (semaphore ? (FileFlags)LinuxConstants.EFD_SEMAPHORE : 0))
    {
        public Action? ReadObserved, WriteObserved;
        public override int ReadToHost(FiberTask? task, LinuxFile file, Span<byte> buffer, long offset)
        {
            int rc = base.ReadToHost(task, file, buffer, offset);
            if (rc == 8 && task != null) ReadObserved?.Invoke();
            return rc;
        }
        public override int WriteFromHost(FiberTask? task, LinuxFile file, ReadOnlySpan<byte> buffer, long offset)
        {
            int rc = base.WriteFromHost(task, file, buffer, offset);
            if (rc == 8 && task != null) WriteObserved?.Invoke();
            return rc;
        }
    }
    struct IoRecord
    {
        public long Due, Publish, Ingress, Read, Ready, Guest, Reply;
        public int Inline, WriteRc;
    }

    static uint[] IoCode()
    {
        // x20=request fd, x21=reply fd, x22=buffer, x11=count.
        // read(fd, buffer, 8); verify return==8; write(reply, buffer, 8);
        // verify return==8; decrement; exit 0 (failure exit 1).
        return [
            0xaa1403e0, 0xaa1603e1, Mov(2,8), Mov(8,63), Svc, Cmp(0,8), Bne(13),
            0xaa1503e0, 0xaa1603e1, Mov(2,8), Mov(8,64), Svc, Cmp(0,8), Bne(6),
            Subs, Bne(-15), Mov(0,0), Mov(8,93), Svc,
            Mov(0,1), Mov(8,93), Svc
        ];
    }

    static object Io(string kind, int count, string variant, int requests, int seed)
    {
        Check(requests <= 1024, "bounded requests");
        using var s = new Scope();
        var records = new IoRecord[requests];
        var recorder = new Recorder { Requests = records };
        recorder.Attach();
        var consumer = s.Start(IoCode(), "consumer");
        recorder.Consumer = consumer;
        var sys = consumer.Process.Syscalls;
        var input = new ObservedEventFd(20, sys.MemfdSuperBlock, s.Scheduler, true);
        var output = new ObservedEventFd(21, sys.MemfdSuperBlock, s.Scheduler, false);
        var inputFile = new LinuxFile(new Dentry(FsName.FromString("request"), input, null, sys.MemfdSuperBlock),
            FileFlags.O_RDWR, sys.AnonMount);
        var outputFile = new LinuxFile(new Dentry(FsName.FromString("reply"), output, null, sys.MemfdSuperBlock),
            FileFlags.O_RDWR, sys.AnonMount);
        int inputFd = sys.AllocFD(inputFile), outputFd = sys.AllocFD(outputFile);
        Check(consumer.Process.Mem.Mmap(Buffer, LinuxConstants.PageSize, Protection.Read | Protection.Write,
            MapFlags.Private | MapFlags.Fixed | MapFlags.Anonymous, null, 0, "[eventfd-buf]", consumer.CPU) == Buffer, "buffer map");
        consumer.CPU.WriteArmRegister(20, (ulong)inputFd);
        consumer.CPU.WriteArmRegister(21, (ulong)outputFd);
        consumer.CPU.WriteArmRegister(22, Buffer);
        consumer.CPU.WriteArmRegister(11, (ulong)requests);
        int replies = 0;
        input.ReadObserved = () =>
        {
            int i = recorder.Reads++;
            Check(i < requests, "too many reads");
            records[i].Read = Stopwatch.GetTimestamp();
            records[i].Inline = recorder.InlineRead ? 1 : 0;
        };
        output.WriteObserved = () =>
        {
            int i = replies++;
            Check(i < requests && recorder.Reads > i, "out-of-order reply");
            records[i].Reply = Stopwatch.GetTimestamp();
            if (replies == requests) s.Scheduler.Running = false;
        };
        for (int i = 0; i < count; i++)
        {
            var task = s.Start(WorkCode(0), "load", false, i == 0 ? null : s.Tasks[1].Process);
            SetWork(task, 1_000_000_000);
        }

        var random = new Random(seed);
        var byteOne = new byte[8]; byteOne[0] = 1;
        Exception? publisherError = null;
        var thread = new Thread(() =>
        {
            try
            {
                Check(recorder.Parked.WaitOne(5000), "consumer did not park on real read");
                long due = Stopwatch.GetTimestamp();
                for (int i = 0; i < requests; i++)
                {
                    int interval = variant switch
                    {
                        "5ms" => 5,
                        "20ms" => 20,
                        "burst" => i % 4 == 0 ? 20 : 0,
                        _ => throw new ArgumentException(variant)
                    };
                    if (i == 0) interval += random.Next(1, 4);
                    due += interval * Stopwatch.Frequency / 1000;
                    long delay = due - Stopwatch.GetTimestamp();
                    if (delay > 0) Thread.Sleep(TimeSpan.FromSeconds((double)delay / Stopwatch.Frequency));
                    int index = i;
                    records[index].Due = due;
                    records[index].Publish = Stopwatch.GetTimestamp();
                    s.Scheduler.ScheduleFromAnyThread(() =>
                    {
                        records[index].Ingress = Stopwatch.GetTimestamp();
                        if (kind == "io") records[index].WriteRc = input.WriteFromHost(null, inputFile, byteOne, 0);
                        else
                        {
                            records[index].Reply = Stopwatch.GetTimestamp();
                            if (++replies == requests) s.Scheduler.Running = false;
                        }
                    });
                }
            }
            catch (Exception e) { publisherError = e; s.Scheduler.Running = false; }
        }) { IsBackground = true, Name = "baseline-publisher" };
        if (kind == "timer")
        {
            for (int i = 0; i < requests; i++)
            {
                int index = i;
                int delay = (i + 1) * 10;
                records[i].Publish = Stopwatch.GetTimestamp();
                records[i].Due = records[i].Publish + Stopwatch.Frequency * delay / 1000;
                s.Scheduler.ScheduleTimer(delay, () =>
                {
                    records[index].Ingress = records[index].Reply = Stopwatch.GetTimestamp();
                    if (++replies == requests) s.Scheduler.Running = false;
                });
            }
        }
        long begin = Stopwatch.GetTimestamp();
        recorder.Start(s.Tasks, begin);
        if (kind != "timer") thread.Start();
        s.Scheduler.Run(8_000);
        long end = Stopwatch.GetTimestamp();
        if (kind != "timer") Check(thread.Join(5000), "publisher did not finish");
        recorder.Parked.Dispose();
        return new { kind, count, variant, requests, seed, frequency = Stopwatch.Frequency,
            begin, end, replies, reads = recorder.Reads, consumerExited = consumer.Exited, consumerExit = consumer.ExitStatus,
            publisherError = publisherError?.ToString(), records, slices = recorder.Rows,
            loadTids = s.Tasks.Skip(1).Select(t => t.TID).ToArray() };
    }
    static object Futex(int turnsPerThread)
    {
        Check(turnsPerThread <= 2_000, "bounded futex turns");
        using var s = new Scope();
        var recorder = new Recorder();
        recorder.Attach();
        uint[] code = [
            0xb9400282, 0x6b17005f, 0x54000120, // ldr w2,[x20]; cmp w2,w23; b.eq +9 (turn)
            0xaa1403e0, Mov(1,128), Mov(3,0), Mov(4,0), Mov(5,0), Mov(8,98), Svc, 0x17fffff6,
            0xb9000298, 0xaa1403e0, Mov(1,129), Mov(2,1), Mov(8,98), Svc, Subs, Bne(-18),
            Mov(0,0), Mov(8,93), Svc
        ];
        var waiter = s.Start(code, "futex-B");
        var producer = s.Start(code, "futex-A", false, waiter.Process);
        Check(waiter.Process.Mem.Mmap(Buffer, LinuxConstants.PageSize, Protection.Read | Protection.Write,
            MapFlags.Private | MapFlags.Fixed | MapFlags.Anonymous, null, 0, "[futex-word]", waiter.CPU) == Buffer, "futex map");
        Check(waiter.CPU.CopyToUser(Buffer, new byte[4]), "futex initialize");
        foreach (var task in s.Tasks)
        {
            task.CPU.WriteArmRegister(20, Buffer);
            task.CPU.WriteArmRegister(23, task == waiter ? 1u : 0u);
            task.CPU.WriteArmRegister(24, task == waiter ? 0u : 1u);
            task.CPU.WriteArmRegister(11, (ulong)turnsPerThread);
        }
        var wakes = new List<(int Tid, int Count, long Tick)>(2 * turnsPerThread + 4);
        SchedulerBaselineTrace.OnFutexWake = (task, count) =>
            wakes.Add((task.TID, count, Stopwatch.GetTimestamp()));
        long begin = Stopwatch.GetTimestamp();
        recorder.Start(s.Tasks, begin);
        s.Scheduler.Run(8_000);
        long end = Stopwatch.GetTimestamp();
        SchedulerBaselineTrace.OnFutexWake = null;
        recorder.Parked.Dispose();
        return new { kind = "futex", count = 2, turnsPerThread, frequency = Stopwatch.Frequency,
            begin, end, tasks = s.Tasks.Select(t => new { tid = t.TID, exited = t.Exited, exit = t.ExitStatus }).ToArray(),
            wakes = wakes.Select(w => new { tid = w.Tid, count = w.Count, tick = w.Tick }).ToArray(), slices = recorder.Rows };
    }

}
