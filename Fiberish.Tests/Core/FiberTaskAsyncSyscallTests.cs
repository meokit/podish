using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;
using Fiberish.Core;
using Fiberish.Core.VFS.TTY;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.Syscalls;
using Microsoft.Extensions.Logging.Abstractions;
using Fiberish.X86.Native;
using Xunit;

namespace Fiberish.Tests.Core;

public class FiberTaskAsyncSyscallTests
{
    [Fact]
    public void Schedule_WhenTaskReusesReservedRunQueueToken_MustEmitFreshSchedulerWake()
    {
        var scheduler = new KernelScheduler();
        var process = TestRuntimeFactory.CreateProcess(390);
        scheduler.RegisterProcess(process);
        var engine = new MockEngine();
        var task = new FiberTask(391, process, engine, scheduler);

        scheduler.Schedule(task);
        Assert.True(DrainSchedulerEvents(scheduler));

        task.Status = FiberTaskStatus.Waiting;

        scheduler.Schedule(task);

        Assert.Equal(FiberTaskStatus.Ready, task.Status);
        Assert.True(DrainSchedulerEvents(scheduler));
        Assert.False(DrainSchedulerEvents(scheduler));
    }

    [Fact]
    public void Schedule_WhenReadyQueuedStateDriftsWithoutActualRunQueueEntry_MustRepairByReenqueuingTask()
    {
        var scheduler = new KernelScheduler();
        var process = TestRuntimeFactory.CreateProcess(392);
        scheduler.RegisterProcess(process);
        var engine = new MockEngine();
        var task = new FiberTask(393, process, engine, scheduler);

        SetIsReadyQueued(task, true);
        task.Status = FiberTaskStatus.Waiting;

        scheduler.Schedule(task);

        Assert.Equal(FiberTaskStatus.Ready, task.Status);
        Assert.True(DrainSchedulerEvents(scheduler));

        var dequeued = TryDequeueTask(scheduler);
        Assert.Same(task, dequeued);
        Assert.False(task.IsReadyQueued);
    }

    [Fact]
    public async Task HandleAsyncSyscall_WhenPendingSyscallThrows_MapsToEfaultAndClearsPendingSyscall()
    {
        var scheduler = new KernelScheduler();
        var process = TestRuntimeFactory.CreateProcess(400);
        scheduler.RegisterProcess(process);
        var engine = new MockEngine();
        var task = new FiberTask(401, process, engine, scheduler);
        task.PendingSyscall = new ValueTask<int>(Task.FromException<int>(new InvalidOperationException("boom")));

        await InvokeAndDrainAsyncSyscall(task, scheduler);

        Assert.Null(task.PendingSyscall);
        Assert.Equal(unchecked((uint)-(int)Errno.EFAULT), engine.RegRead(Reg.EAX));
    }

    [Fact]
    public async Task HandleAsyncSyscall_WhenPendingSyscallThrowsOutOfMemory_MapsToEnomemAndClearsPendingSyscall()
    {
        var scheduler = new KernelScheduler();
        var process = TestRuntimeFactory.CreateProcess(410);
        scheduler.RegisterProcess(process);
        var engine = new MockEngine();
        var task = new FiberTask(411, process, engine, scheduler);
        task.PendingSyscall = new ValueTask<int>(Task.FromException<int>(new OutOfMemoryException("oom")));

        await InvokeAndDrainAsyncSyscall(task, scheduler);

        Assert.Null(task.PendingSyscall);
        Assert.Equal(unchecked((uint)-(int)Errno.ENOMEM), engine.RegRead(Reg.EAX));
    }

    [Fact]
    public void FinalizeAsyncSyscall_WhenStaleReadyQueuedFlagExists_MustForceFreshRunQueueEntry()
    {
        var scheduler = new KernelScheduler();
        var engine = new MockEngine();
        var fakeSyscalls = CreateFakeSyscallManager();
        var process = TestRuntimeFactory.CreateProcess(420, fakeSyscalls);
        scheduler.RegisterProcess(process);
        var task = new FiberTask(421, process, engine, scheduler)
        {
            PendingSyscall = new ValueTask<int>(0),
            Status = FiberTaskStatus.Waiting
        };

        SetIsReadyQueued(task, true);

        var finalize = typeof(FiberTask).GetMethod("FinalizeAsyncSyscall",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(finalize);

        finalize!.Invoke(task, [123L, null]);

        Assert.Null(task.PendingSyscall);
        Assert.Equal(FiberTaskStatus.Ready, task.Status);
        Assert.True(DrainSchedulerEvents(scheduler));

        var dequeued = TryDequeueTask(scheduler);
        Assert.Same(task, dequeued);
        Assert.False(task.IsReadyQueued);
        Assert.Equal(123u, engine.RegRead(Reg.EAX));
    }

    [Fact]
    public async Task PendingSyscall_ExternalCompletionConsumesOnceOnScheduler()
    {
        var scheduler = new KernelScheduler();
        var process = TestRuntimeFactory.CreateProcess(430, CreateFakeSyscallManager());
        scheduler.RegisterProcess(process);
        var engine = new MockEngine();
        var task = new FiberTask(431, process, engine, scheduler);
        var source = new TrackingSource<int>();
        task.PendingSyscall = source.ValueTask;
        StartObserver(task);
        await Task.Run(() => source.Complete(42));

        // The foreign thread only queues a completion; it cannot write guest state.
        Assert.Equal(0, source.Consumed);
        Assert.Equal(0u, engine.RegRead(Reg.EAX));
        DrainSchedulerEvents(scheduler);
        Assert.Equal(1, source.Consumed);
        Assert.Null(task.PendingSyscall);
        Assert.Equal(42u, engine.RegRead(Reg.EAX));

        var second = new TrackingSource<int>();
        task.PendingSyscall = second.ValueTask;
        StartObserver(task);
        await Task.Run(() => second.Complete(43));
        task.CompletePendingSyscall(1); // delayed work item for the first syscall
        Assert.Equal(0, second.Consumed);
        DrainSchedulerEvents(scheduler);
        Assert.Equal(1, second.Consumed);
        Assert.Equal(43u, engine.RegRead(Reg.EAX));
    }

    [Fact]
    public async Task PendingSyscall_WideCompletionPreservesAllBits()
    {
        var scheduler = new KernelScheduler();
        var runtime = new TestRuntimeFactory();
        var engine = runtime.CreateEngine();
        engine.SelectArchitecture(GuestArchitecture.AArch64);
        var memory = runtime.CreateAddressSpace();
        var syscalls = new SyscallManager(engine, memory, 0);
        var process = new Process(440, memory, syscalls);
        scheduler.RegisterProcess(process);
        var task = new FiberTask(441, process, engine, scheduler);
        var wide = new TrackingSource<long>();
        task.PendingSyscall = ValueTask.FromResult(0);
        task.PendingWideSyscall = wide.ValueTask;
        StartObserver(task);
        const long result = 0x123456789abc;
        await Task.Run(() => wide.Complete(result));
        DrainSchedulerEvents(scheduler);
        Assert.Equal(1, wide.Consumed);
        Assert.Equal((ulong)result, engine.ReturnValue);
        Assert.Null(task.PendingWideSyscall);
        scheduler.DetachTask(task);
        DrainSchedulerEvents(scheduler);
    }

    [Fact]
    public async Task PendingSyscall_RetirementConsumesLateExternalResultWithoutResuming()
    {
        var scheduler = new KernelScheduler();
        var process = TestRuntimeFactory.CreateProcess(450);
        scheduler.RegisterProcess(process);
        var engine = new MockEngine();
        var task = new FiberTask(451, process, engine, scheduler);
        var source = new TrackingSource<int>();
        task.PendingSyscall = source.ValueTask;
        StartObserver(task);
        scheduler.DetachTask(task);
        DrainSchedulerEvents(scheduler);

        await Task.Run(() => source.Complete(42));
        DrainSchedulerEvents(scheduler);
        Assert.Equal(1, source.Consumed);
        Assert.Null(task.PendingSyscall);
        Assert.Equal(FiberTaskStatus.Terminated, task.Status);
        Assert.Equal(0u, engine.RegRead(Reg.EAX));
    }

    [Fact]
    public void PendingSyscall_PtraceStopsAtDeferredSyscallExit()
    {
        var scheduler = new KernelScheduler();
        var process = TestRuntimeFactory.CreateProcess(460, CreateFakeSyscallManager());
        var tracerProcess = TestRuntimeFactory.CreateProcess(470);
        scheduler.RegisterProcess(process);
        scheduler.RegisterProcess(tracerProcess);
        var engine = new MockEngine();
        var task = new FiberTask(461, process, engine, scheduler);
        var tracer = new FiberTask(471, tracerProcess, new MockEngine(), scheduler);
        PtraceState.Attach(tracer, task, true, PtraceOptions.Sysgood);
        task.Ptrace!.SyscallTracing = true;
        var source = new TrackingSource<int>();
        task.PendingSyscall = source.ValueTask;
        StartObserver(task);
        source.Complete(44);
        DrainSchedulerEvents(scheduler);
        Assert.Null(task.PendingSyscall);
        Assert.Equal(44u, engine.RegRead(Reg.EAX));
        Assert.Equal(PtraceStop.SyscallExit, task.Ptrace.StopKind);
        Assert.Equal(FiberTaskStatus.Waiting, task.Status);
    }

    [Fact]
    public async Task SimpleFutex_WakeWinsPendingSignalAndOldTimerCannotResumeNextWait()
    {
        var scheduler = new KernelScheduler();
        var process = TestRuntimeFactory.CreateProcess(480);
        scheduler.RegisterProcess(process);
        var task = new FiberTask(481, process, new MockEngine(), scheduler);
        var futex = new FutexManager();
        var key = FutexKey.Private(process.Mem, 0x1000, 0);
        var waiter = futex.PrepareWait(key);
        Assert.True(task.TryWaitFutex(waiter, futex.CreateWaitRegistration(key, waiter), 20, out var first));
        Assert.True(task.TrySetActiveWaitReason(WakeReason.Signal));
        Assert.Equal(1, futex.Wake(key, 1));
        DrainSchedulerEvents(scheduler);
        Assert.True(first.IsCompleted);
        Assert.Equal(0, await first);

        waiter = futex.PrepareWait(key);
        Assert.True(task.TryWaitFutex(waiter, futex.CreateWaitRegistration(key, waiter), null, out var second));
        var wheel = (TimeWheel)typeof(KernelScheduler).GetField("_timerSystem",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(scheduler)!;
        wheel.Advance(wheel.CurrentTick + 100);
        DrainSchedulerEvents(scheduler);
        Assert.False(second.IsCompleted);
        Assert.Equal(1, futex.GetWaiterCount(key));
        Assert.True(task.TrySetActiveWaitReason(WakeReason.Signal));
        DrainSchedulerEvents(scheduler);
        Assert.True(second.IsCompleted);
        Assert.Equal(-(int)Errno.ERESTARTSYS, await second);
        Assert.Equal(0, futex.GetWaiterCount(key));
    }

    [Fact]
    public async Task SimpleFutex_SignalAndTimeoutRespectFirstWaitReason()
    {
        var scheduler = new KernelScheduler();
        var process = TestRuntimeFactory.CreateProcess(485);
        scheduler.RegisterProcess(process);
        var task = new FiberTask(486, process, new MockEngine(), scheduler);
        var futex = new FutexManager();
        var key = FutexKey.Private(process.Mem, 0x1000, 0);
        var wheel = (TimeWheel)typeof(KernelScheduler).GetField("_timerSystem",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(scheduler)!;

        var waiter = futex.PrepareWait(key);
        Assert.True(task.TryWaitFutex(waiter, futex.CreateWaitRegistration(key, waiter), 1, out var pending));
        Assert.True(task.TrySetActiveWaitReason(WakeReason.Signal));
        wheel.Advance(wheel.CurrentTick + 100);
        DrainSchedulerEvents(scheduler);
        Assert.True(pending.IsCompleted);
        Assert.Equal(-(int)Errno.ERESTARTSYS, await pending);
        Assert.Equal(0, futex.GetWaiterCount(key));

        waiter = futex.PrepareWait(key);
        Assert.True(task.TryWaitFutex(waiter, futex.CreateWaitRegistration(key, waiter), 1, out pending));
        wheel.Advance(wheel.CurrentTick + 100);
        Assert.False(task.TrySetActiveWaitReason(WakeReason.Signal));
        DrainSchedulerEvents(scheduler);
        Assert.True(pending.IsCompleted);
        Assert.Equal(-(int)Errno.ETIMEDOUT, await pending);
        Assert.Equal(0, futex.GetWaiterCount(key));
    }

    [Fact]
    public void SimpleFutex_RetirementDetachesWaiterAndTimer()
    {
        var scheduler = new KernelScheduler();
        var process = TestRuntimeFactory.CreateProcess(490);
        scheduler.RegisterProcess(process);
        var task = new FiberTask(491, process, new MockEngine(), scheduler);
        var futex = new FutexManager();
        var key = FutexKey.Private(process.Mem, 0x1000, 0);
        var waiter = futex.PrepareWait(key);
        Assert.True(task.TryWaitFutex(waiter, futex.CreateWaitRegistration(key, waiter), 20, out var pending));
        task.PendingSyscall = pending;
        StartObserver(task);
        scheduler.DetachTask(task);
        DrainSchedulerEvents(scheduler);
        Assert.Equal(0, futex.GetWaiterCount(key));
        Assert.Null(task.PendingSyscall);
        Assert.Equal(FiberTaskStatus.Terminated, task.Status);
    }

    private static void StartObserver(FiberTask task)
    {
        typeof(FiberTask).GetMethod("HandleAsyncSyscall", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(task, null);
    }

    private sealed class TrackingSource<T> : IValueTaskSource<T>
    {
        private ManualResetValueTaskSourceCore<T> _source;
        public int Consumed { get; private set; }
        public ValueTask<T> ValueTask => new(this, _source.Version);
        public void Complete(T value) => _source.SetResult(value);
        public ValueTaskSourceStatus GetStatus(short token) => _source.GetStatus(token);
        public T GetResult(short token)
        {
            Consumed++;
            return _source.GetResult(token);
        }
        public void OnCompleted(Action<object?> continuation, object? state, short token,
            ValueTaskSourceOnCompletedFlags flags) => _source.OnCompleted(continuation, state, token, flags);
    }

    private static async Task InvokeAndDrainAsyncSyscall(FiberTask task, KernelScheduler scheduler)
    {
        var method =
            typeof(FiberTask).GetMethod("HandleAsyncSyscallAsync", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? typeof(FiberTask).GetMethod("HandleAsyncSyscall", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        var result = method!.Invoke(task, null);
        if (result is ValueTask vt)
            await vt;

        var drainEvents =
            typeof(KernelScheduler).GetMethod("DrainEvents", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(drainEvents);

        for (var i = 0; i < 100 && task.PendingSyscall != null; i++)
        {
            _ = (bool)drainEvents!.Invoke(scheduler, null)!;
            await Task.Delay(10);
        }
    }

    private static bool DrainSchedulerEvents(KernelScheduler scheduler)
    {
        var drainEvents =
            typeof(KernelScheduler).GetMethod("DrainEvents", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(drainEvents);
        return (bool)drainEvents!.Invoke(scheduler, null)!;
    }

    private static FiberTask? TryDequeueTask(KernelScheduler scheduler)
    {
        var method = typeof(KernelScheduler).GetMethod("TryDequeue", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        var args = new object?[] { null };
        var dequeued = (bool)method!.Invoke(scheduler, args)!;
        Assert.True(dequeued);
        return Assert.IsType<FiberTask>(args[0]);
    }

    private static void SetIsReadyQueued(FiberTask task, bool value)
    {
        var property = typeof(FiberTask).GetProperty("IsReadyQueued",
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        Assert.NotNull(property);
        property!.SetValue(task, value);
    }

    private static SyscallManager CreateFakeSyscallManager()
    {
        var syscalls = (SyscallManager)RuntimeHelpers.GetUninitializedObject(typeof(SyscallManager));
        var memoryContext = new MemoryRuntimeContext();
        syscalls.Mem = new VMAManager(memoryContext);
        syscalls.Strace = false;

        var memoryContextField = typeof(SyscallManager).GetField("<MemoryContext>k__BackingField",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(memoryContextField);
        memoryContextField!.SetValue(syscalls, memoryContext);

        var ptyManagerField = typeof(SyscallManager).GetField("<PtyManager>k__BackingField",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(ptyManagerField);
        ptyManagerField!.SetValue(syscalls, new PtyManager(NullLogger.Instance));

        return syscalls;
    }

    private sealed class MockEngine : Engine
    {
        private readonly Dictionary<Reg, uint> _regs = new();

        public MockEngine() : base(true)
        {
        }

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
            return _regs.TryGetValue(reg, out var value) ? value : 0;
        }

        public override void RegWrite(Reg reg, uint val)
        {
            _regs[reg] = val;
        }
    }
}
