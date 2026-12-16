using System.Text;
using Fiberish.Core;
using Fiberish.Core.VFS.TTY;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.Syscalls;
using Microsoft.Extensions.Logging.Abstractions;
using Fiberish.X86.Native;
using Xunit;

namespace Fiberish.Tests.Core;

public class KernelSchedulerTests
{
    // Mock Process using nulls where acceptable for tests
    private Process CreateMockProcess(int pid)
    {
        // We can't easily mock VMAManager/SyscallManager without real Engine, unless we mock them too.
        // For Scheduler tests, we might get away with nulls if we don't access them.
        // FiberTask checks Process.Mem for faults.
        return TestRuntimeFactory.CreateProcess(pid);
    }

    [Fact]
    public void PingPong_Scheduling_Works()
    {
        var kernel = new KernelScheduler();
        var sb = new StringBuilder();

        // We need a way to run async logic on FiberTask without real CPU execution
        // Since FiberTask logic is determined by the Continuation (Action), 
        // we can manually set the Initial Continuation to our async method state machine.

        // However, C# compiler generates the state machine.
        // We will simulate "Entry Point" by just registering a task and an action.

        var t1 = new FiberTask(101, CreateMockProcess(100), new MockEngine(), kernel);
        var t2 = new FiberTask(102, CreateMockProcess(100), new MockEngine(), kernel);

        async void RunTask1()
        {
            sb.Append("T1-Start;");
            await new YieldAwaitable(t1);
            sb.Append("T1-Mid;");
            await new YieldAwaitable(t1);
            sb.Append("T1-End;");
            t1.Exited = true; // Mark as exited
            t1.Status = FiberTaskStatus.Terminated;
        }

        async void RunTask2()
        {
            sb.Append("T2-Start;");
            await new YieldAwaitable(t2);
            sb.Append("T2-Mid;");
            await new YieldAwaitable(t2);
            sb.Append("T2-End;");
            t2.Exited = true;
            t2.Status = FiberTaskStatus.Terminated;
        }

        // Register tasks
        // When we call the async method (RunTask1), it runs synchronously until the first await.
        // The first await (YieldAwaitable) will capture the continuation and register it with the Kernel.
        // BUT, YieldAwaitable.UnsafeOnCompleted needs null to be set!

        // So we must invoke the initial calls INSIDE the kernel run loop or with Current set.

        // Register tasks with initial entry points
        // The first execution will happen when Kernel picks them up.
        // Since RunTask1 is async void, passing it as Action works.
        t1.Continuation = RunTask1;
        kernel.RegisterTask(t1);

        t2.Continuation = RunTask2;
        kernel.RegisterTask(t2);

        // Run (AsyncLocal sets context)
        kernel.Run(100);

        var result = sb.ToString();
        Assert.Equal("T1-Start;T2-Start;T1-Mid;T2-Mid;T1-End;T2-End;", result);
    }

    [Fact]
    public void Run_WhenIngressEventsFloodQueue_TaskStillGetsASliceBeforeAllEventsDrain()
    {
        var kernel = new KernelScheduler();
        var sb = new StringBuilder();

        var task = new FiberTask(201, CreateMockProcess(200), new MockEngine(), kernel);
        task.Continuation = () =>
        {
            sb.Append("TASK;");
            task.Exited = true;
            task.Status = FiberTaskStatus.Terminated;
        };

        for (var i = 0; i < 256; i++)
        {
            var capture = i;
            kernel.ScheduleFromAnyThread(() => sb.Append($"E{capture};"));
        }

        kernel.RegisterTask(task);
        kernel.Run(100);

        var result = sb.ToString();
        var taskIndex = result.IndexOf("TASK;", StringComparison.Ordinal);
        Assert.True(taskIndex >= 0);
        Assert.Contains("E0;", result);
        Assert.Contains("E255;", result);
        Assert.True(taskIndex < result.IndexOf("E255;", StringComparison.Ordinal),
            "TASK should run before the scheduler drains every ingress event.");
    }

#if FIBER_AARCH64_SMP
    [Fact]
    public void Run_WhenUrgentIngressRefillsItself_ReadyTaskAndOrdinaryWorkStillRun()
    {
        using var kernel = new KernelScheduler();
        using var cpu = new MockEngine();
        var task = new FiberTask(201, CreateMockProcess(200), cpu, kernel);
        const int burstSize = 256;
        var handled = 0;
        var atOrdinaryWork = 0;
        var atTask = 0;

        void RefillUrgentQueue()
        {
            if (++handled < burstSize)
                kernel.ScheduleFromAnyThread(RefillUrgentQueue, null, urgent: true);
        }

        task.Continuation = () =>
        {
            atTask = handled;
            task.Exited = true;
            task.Status = FiberTaskStatus.Terminated;
        };
        kernel.ScheduleFromAnyThread(() => atOrdinaryWork = handled);
        kernel.ScheduleFromAnyThread(RefillUrgentQueue, null, urgent: true);

        kernel.Run();

        Assert.InRange(atOrdinaryWork, 1, burstSize - 1);
        Assert.InRange(atTask, atOrdinaryWork, burstSize - 1);
        Assert.Equal(burstSize, handled);
    }
#endif

    [Fact]
    public void ScheduleContinuation_ForegroundWake_RunsBeforeNormalIngress()
    {
        var kernel = new KernelScheduler();
        var sb = new StringBuilder();
        var task = CreateForegroundTask(kernel, 300, 301);

        for (var i = 0; i < 4; i++)
        {
            var capture = i;
            kernel.ScheduleFromAnyThread(() => sb.Append($"N{capture};"));
        }

        kernel.NoteInteractiveWake(task);
        kernel.ScheduleContinuation(() => sb.Append("FG;"), task);

        Assert.True(DrainSchedulerEvents(kernel));
        Assert.StartsWith("FG;", sb.ToString());
    }

    [Fact]
    public void Schedule_WhenForegroundTaskGetsFreshWake_DequeuesBeforeNormalReadyTask()
    {
        var kernel = new KernelScheduler();
        var background = new FiberTask(401, CreateMockProcess(400), new MockEngine(), kernel);
        var foreground = CreateForegroundTask(kernel, 410, 411);

        Assert.NotNull(TryDequeueTask(kernel));
        Assert.NotNull(TryDequeueTask(kernel));

        background.Status = FiberTaskStatus.Waiting;
        foreground.Status = FiberTaskStatus.Waiting;

        kernel.Schedule(background);
        kernel.NoteInteractiveWake(foreground);
        kernel.Schedule(foreground);

        Assert.Same(foreground, TryDequeueTask(kernel));
        Assert.Same(background, TryDequeueTask(kernel));
    }

    [Fact]
    public void AsyncWaitQueueSignal_ForegroundContext_RunsBeforeNormalIngress()
    {
        var kernel = new KernelScheduler();
        var sb = new StringBuilder();
        var task = CreateForegroundTask(kernel, 420, 421);
        var queue = new AsyncWaitQueue(kernel);

        for (var i = 0; i < 4; i++)
        {
            var capture = i;
            kernel.ScheduleFromAnyThread(() => sb.Append($"N{capture};"));
        }

        using var reg = queue.RegisterCancelable(() => sb.Append("FG;"), task);
        queue.Signal();

        Assert.True(DrainSchedulerEvents(kernel));
        Assert.StartsWith("FG;", sb.ToString());
    }

    [Theory]
#if FIBER_GUEST_AARCH64
    [InlineData(GuestArchitecture.AArch64)]
#endif
#if FIBER_GUEST_I386
    [InlineData(GuestArchitecture.I386)]
#endif
    public void Run_WhenForegroundGraceActive_BackgroundSliceIsCapped(GuestArchitecture architecture)
    {
        const ulong codeAddress = 0x100000;
        const uint pageSize = LinuxConstants.PageSize;
        // One million retired instructions complete 500,000 two-instruction iterations.
        const ulong expectedIterations = 500_000;

        using var memory = new MemoryRuntimeContext();
        using var engine = new Engine(memory);
        using var kernel = new KernelScheduler();
        engine.SelectArchitecture(architecture);
        var mm = new VMAManager(memory);
        var process = new Process(501, mm, new SyscallManager(engine, mm, 0));
        kernel.RegisterProcess(process);
        var background = new FiberTask(501, process, engine, kernel);
        ReadOnlySpan<byte> code = engine.IsAArch64
            ? [
                0x4a, 0x05, 0x00, 0x91, // add x10,x10,#1
                0xeb, 0xff, 0xff, 0xb4, // cbz x11, loop
                0x00, 0x00, 0x80, 0xd2, // mov x0,#0
                0xa8, 0x0b, 0x80, 0xd2, // mov x8,#93
                0x01, 0x00, 0x00, 0xd4  // svc #0
            ]
            : [
                0x40, 0xe3, 0xfd,       // inc eax; jecxz loop
                0xbb, 0, 0, 0, 0,       // mov ebx,0
                0xb8, 1, 0, 0, 0,       // mov eax,1
                0xcd, 0x80              // int 0x80
            ];
        Assert.Equal(codeAddress, mm.Mmap(codeAddress, pageSize, Protection.Read | Protection.Write,
            MapFlags.Private | MapFlags.Anonymous | MapFlags.FixedNoReplace, null, 0, "[foreground-grace]", engine));
        Assert.True(engine.CopyToUser(codeAddress, code));
        Assert.Equal(0, ProcessAddressSpaceSync.Mprotect(mm, engine, codeAddress, pageSize,
            Protection.Read | Protection.Exec, process));
        engine.InstructionPointer = codeAddress;

        var foreground = CreateForegroundTask(kernel, 510, 511);
        Assert.Same(background, TryDequeueTask(kernel));
        Assert.Same(foreground, TryDequeueTask(kernel));
        background.Status = FiberTaskStatus.Waiting;
        foreground.Status = FiberTaskStatus.Terminated;
        foreground.Exited = true;

        kernel.ScheduleFromAnyThread(() => kernel.NoteInteractiveWake(foreground));
        kernel.Schedule(background);
        using var observerEngine = new MockEngine();
        var observer = new FiberTask(521, CreateMockProcess(520), observerEngine, kernel);
        ulong iterations = 0;
        observer.Continuation = () =>
        {
            if (engine.IsAArch64)
            {
                iterations = engine.ReadArmRegister(10);
                engine.WriteArmRegister(11, 1);
            }
            else
            {
                iterations = engine.RegRead(Reg.EAX);
                engine.RegWrite(Reg.ECX, 1);
            }
            observer.Exited = true;
            observer.Status = FiberTaskStatus.Terminated;
        };

        kernel.Run(5_000);

        Assert.Equal(expectedIterations, iterations);
        Assert.True(background.Exited);
        Assert.Equal(0, background.ExitStatus);
    }

#if FIBER_NATIVE_KERNEL
    [Fact]
    public void ConcurrentStartupAdmissionsShareExactlyOneTokenPerTask()
    {
        using var kernel = new KernelScheduler();
        var process = CreateMockProcess(100);
        var tasks = Enumerable.Range(101, 24)
            .Select(id => new FiberTask(id, process, new MockEngine(), kernel)).ToArray();
        foreach (var task in tasks)
        {
            Assert.Same(task, TryDequeueTask(kernel));
            task.Status = FiberTaskStatus.Waiting;
        }

        Parallel.For(0, tasks.Length * 16, i => kernel.ScheduleFromAnyThread(tasks[i % tasks.Length]));
        var remaining = tasks.ToHashSet();
        while (TryDequeueTask(kernel) is { } task)
        {
            Assert.True(remaining.Remove(task));
            Assert.Equal(FiberTaskStatus.Ready, task.Status);
            Assert.False(task.IsReadyQueued);
        }
        Assert.Empty(remaining);
    }
#endif

    [Fact]
    public void OnlyOneDispatchCanClaimADequeuedTaskAndLateWakeCannotReviveIt()
    {
        using var kernel = new KernelScheduler();
        var task = new FiberTask(101, CreateMockProcess(100), new MockEngine(), kernel);
        Assert.False(task.TryClaimReady());
        Assert.Same(task, TryDequeueTask(kernel));
        Assert.True(task.TryClaimReady());
        Assert.False(task.TryClaimReady());
        Assert.Equal(FiberTaskStatus.Running, task.Status);

        task.Status = FiberTaskStatus.Waiting;
        kernel.Schedule(task);
        Assert.Same(task, TryDequeueTask(kernel));
        Assert.True(task.TryClaimReady());
        task.Status = FiberTaskStatus.Terminated;
        kernel.Schedule(task);
        Assert.Equal(FiberTaskStatus.Terminated, task.Status);
        Assert.False(task.IsReadyQueued);
        Assert.Null(TryDequeueTask(kernel));
    }

    [Fact]
    public void ClaimReadyRejectsClosedTaskEpochAndAllowsFreshReplacement()
    {
        using var kernel = new KernelScheduler();
        var process = CreateMockProcess(100);
        kernel.RegisterProcess(process);
        var stale = new FiberTask(101, process, new MockEngine(), kernel);
        kernel.RestoreCheckpointRunQueues([], []);
        var staleEpoch = stale.LifecycleEpoch;
        kernel.DetachTask(stale);
        stale.Status = FiberTaskStatus.Ready;
        Assert.False(stale.TryClaimReady());
        Assert.Equal(FiberTaskStatus.Ready, stale.Status);

        var fresh = new FiberTask(101, process, new MockEngine(), kernel);
        Assert.NotEqual(staleEpoch, fresh.LifecycleEpoch);
        kernel.RestoreCheckpointRunQueues([], []);
        Assert.True(fresh.TryClaimReady());
        Assert.Equal(FiberTaskStatus.Running, fresh.Status);
    }

    [Fact]
    public void ClaimReadyAfterSchedulerDisposeDoesNotReviveReadyTask()
    {
        using var kernel = new KernelScheduler();
        var task = new FiberTask(101, CreateMockProcess(100), new MockEngine(), kernel);
        kernel.RestoreCheckpointRunQueues([], []);
        kernel.Dispose();
        Assert.False(task.TryClaimReady());
        Assert.Equal(FiberTaskStatus.Ready, task.Status);
    }

    [Fact]
    public void ClaimReadyRejectsTaskHandleFromMirroredSchedulerWithSameEpochs()
    {
        using var left = new KernelScheduler();
        using var right = new KernelScheduler();
        var leftProcess = CreateMockProcess(100);
        var rightProcess = CreateMockProcess(100);
        left.RegisterProcess(leftProcess);
        right.RegisterProcess(rightProcess);
        var leftTask = new FiberTask(101, leftProcess, new MockEngine(), left);
        var rightTask = new FiberTask(101, rightProcess, new MockEngine(), right);
        Assert.NotEqual(0UL, leftTask.LifecycleEpoch);
        Assert.Equal(leftTask.LifecycleEpoch, rightTask.LifecycleEpoch);
        left.RestoreCheckpointRunQueues([], []);
        right.RestoreCheckpointRunQueues([], []);

        Assert.False(left.TryClaimReady(rightTask));
        Assert.False(right.TryClaimReady(leftTask));
        Assert.Equal(FiberTaskStatus.Ready, leftTask.Status);
        Assert.Equal(FiberTaskStatus.Ready, rightTask.Status);
        Assert.True(leftTask.TryClaimReady());
        Assert.True(rightTask.TryClaimReady());
        Assert.Equal(FiberTaskStatus.Running, leftTask.Status);
        Assert.Equal(FiberTaskStatus.Running, rightTask.Status);
    }

    [Fact]
    public void ReadyTokensSurviveTidReuseAndCheckpointReordering()
    {
        using var kernel = new KernelScheduler();
        var process = CreateMockProcess(100);
        kernel.RegisterProcess(process);
        var tasks = Enumerable.Range(101, 19)
            .Select(id => new FiberTask(id, process, new MockEngine(), kernel)).ToArray();

        // An old token can outlive the registry slot. Consuming it must
        // neither return the replacement nor clear its admission.
        kernel.DetachTask(tasks[1]);
        var replacement = new FiberTask(102, process, new MockEngine(), kernel);
        Assert.Same(tasks[0], TryDequeueTask(kernel));
        Assert.Same(tasks[1], TryDequeueTask(kernel));
        Assert.True(replacement.IsReadyQueued);
        kernel.Schedule(tasks[0]);
        kernel.Schedule(tasks[0]);
        foreach (var task in tasks.Skip(2)) Assert.Same(task, TryDequeueTask(kernel));
        Assert.Same(replacement, TryDequeueTask(kernel));
        Assert.Same(tasks[0], TryDequeueTask(kernel));
        Assert.Null(TryDequeueTask(kernel));

        foreach (var task in tasks.Skip(2)) kernel.Schedule(task);
        kernel.Schedule(replacement);
        kernel.RestoreCheckpointRunQueues([], [replacement, tasks[18], tasks[2]]);
        Assert.False(tasks[3].IsReadyQueued);
        kernel.Schedule(tasks[3]);
        Assert.Same(replacement, TryDequeueTask(kernel));
        Assert.Same(tasks[18], TryDequeueTask(kernel));
        Assert.Same(tasks[2], TryDequeueTask(kernel));
        Assert.Same(tasks[3], TryDequeueTask(kernel));
        Assert.Null(TryDequeueTask(kernel));
    }

    [Fact]
    public void DonationPropagatesAndDropsToRemainingWaiters()
    {
        using var kernel = new KernelScheduler();
        FiberTask Create(int id, int nice) => new(id, CreateMockProcess(id), new MockEngine(), kernel) { Nice = nice };
        var medium = Create(101, 0);
        var low = Create(102, 15);
        var via = Create(103, 10);
        var high = Create(104, -10);
        Assert.Same(high, TryDequeueTask(kernel));
        kernel.DonatePriority(new object(), via, low);
        var lockKey = new object();
        kernel.DonatePriority(lockKey, high, via);
        kernel.RefreshPriorities();
        Assert.Equal(high.EffectiveRank, low.EffectiveRank);
        Assert.Same(low, TryDequeueTask(kernel));
        kernel.WithdrawPriority(lockKey);
        kernel.RefreshPriorities();
        Assert.Equal(via.EffectiveRank, low.EffectiveRank);
        Assert.Same(medium, TryDequeueTask(kernel));
    }

    [Fact]
    public void NonTerminalWakeGetsOneShortTurnAndBackgroundAges()
    {
        using var kernel = new KernelScheduler();
        var background = new FiberTask(101, CreateMockProcess(101), new MockEngine(), kernel);
        var input = new FiberTask(102, CreateMockProcess(102), new MockEngine(), kernel);
        input.Status = FiberTaskStatus.Waiting;
        kernel.NoteInteractiveWake(input);
        kernel.Schedule(input);
        Assert.Same(input, TryDequeueTask(kernel));
        input.ConsumeInteractiveBurstDispatch();
        Assert.False(input.HasInteractiveBurstBudget);
        kernel.TimerSystem.Advance(kernel.CurrentTick + 101);
        input.Nice = -10;
        kernel.Schedule(input);
        Assert.Same(background, TryDequeueTask(kernel));
    }

    [Fact]
    public void FifoRetainsPositionUntilYieldAndRrRotatesWhenCharged()
    {
        using var kernel = new KernelScheduler();
        var a = new FiberTask(101, CreateMockProcess(101), new MockEngine(), kernel)
            { Policy = LinuxConstants.SCHED_FIFO, RtPriority = 10 };
        var b = new FiberTask(102, CreateMockProcess(102), new MockEngine(), kernel)
            { Policy = LinuxConstants.SCHED_RR, RtPriority = 10 };
        Assert.Same(a, TryDequeueTask(kernel));
        a.Status = FiberTaskStatus.Running;
        kernel.Schedule(a);
        Assert.Same(a, TryDequeueTask(kernel));
        a.RetainRealtimePosition = false;
        kernel.Schedule(a);
        Assert.Same(b, TryDequeueTask(kernel));
        b.Status = FiberTaskStatus.Running;
        b.AddCpuTime(FiberTask.RoundRobinNs);
        kernel.Schedule(b);
        Assert.Same(a, TryDequeueTask(kernel));
    }

#if FIBER_I386_SMP
    [Fact]
    public void PinnedTasksLeaveOtherCpusAvailable()
    {
        using var kernel = new KernelScheduler(2);
        FiberTask Create(int id, ulong mask) => new(id, CreateMockProcess(id), new MockEngine(), kernel) { Affinity = mask };
        var first = Create(101, 1);
        var blocked = Create(102, 1);
        var other = Create(103, 2);
        Assert.Same(first, TryDequeueTask(kernel));
        Assert.Equal(1, other.PlannedCpu);
        Assert.Equal(-1, blocked.PlannedCpu);
    }
#endif

    private static FiberTask CreateForegroundTask(KernelScheduler kernel, int pid, int tid)
    {
        var process = TestRuntimeFactory.CreateProcess(pid);
        kernel.RegisterProcess(process);
        process.PGID = pid;
        process.SID = pid;

        var tty = new TtyDiscipline(new NoopTtyDriver(), new NoopSignalBroadcaster(), NullLogger.Instance, kernel)
        {
            ForegroundPgrp = pid,
            SessionId = pid
        };
        process.ControllingTty = tty;

        return new FiberTask(tid, process, new MockEngine(), kernel);
    }

    private static bool DrainSchedulerEvents(KernelScheduler scheduler)
    {
        var drainEvents =
            typeof(KernelScheduler).GetMethod("DrainEvents", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(drainEvents);
        return (bool)drainEvents!.Invoke(scheduler, null)!;
    }

    private static FiberTask? TryDequeueTask(KernelScheduler scheduler)
    {
        var method = typeof(KernelScheduler).GetMethod("TryDequeue",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
            null,
            [typeof(FiberTask).MakeByRefType()],
            null);
        Assert.NotNull(method);
        var args = new object?[] { null };
        var dequeued = (bool)method!.Invoke(scheduler, args)!;
        return dequeued ? Assert.IsType<FiberTask>(args[0]) : null;
    }

    private sealed class NoopSignalBroadcaster : ISignalBroadcaster
    {
        public void SignalProcessGroup(FiberTask? task, int pgid, int signal)
        {
        }

        public void SignalForegroundTask(FiberTask? task, int signal)
        {
        }
    }

    private sealed class NoopTtyDriver : ITtyDriver
    {
        public bool CanWrite => true;

        public int Write(TtyEndpointKind kind, ReadOnlySpan<byte> buffer)
        {
            return buffer.Length;
        }

        public void Flush()
        {
        }

        public bool RegisterWriteWait(Action callback, KernelScheduler scheduler)
        {
            return false;
        }
    }

    private class MockEngine : Engine
    {
        public MockEngine() : base(true)
        {
        } // Mock handle

        public override EmuStatus Status => EmuStatus.Running;
        public override uint Eip { get; set; }
        public override uint Eflags { get; set; }

        protected override void Dispose(bool disposing)
        {
        }

        public override void Run(uint endEip = 0, ulong maxInsts = 0)
        {
        }

        public override uint RegRead(Reg reg)
        {
            return 0;
        }

        public override void RegWrite(Reg reg, uint val)
        {
        }
    }
}
