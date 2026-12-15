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
    public void Schedule_AfterFormerSlotIsReused_AdmitsOneFreshToken()
    {
        var scheduler = new KernelScheduler();
        var process = TestRuntimeFactory.CreateProcess(392);
        scheduler.RegisterProcess(process);
        var engine = new MockEngine();
        var task = new FiberTask(393, process, engine, scheduler);

        var previous = task.ReadySlot;
        Assert.Same(task, TryDequeueTask(scheduler));
        task.Status = FiberTaskStatus.Waiting;
        var other = new FiberTask(394, process, new MockEngine(), scheduler);
        Assert.Equal(previous, other.ReadySlot);
        Assert.False(task.IsReadyQueued);
        DrainSchedulerEvents(scheduler);

        scheduler.Schedule(task);
        scheduler.Schedule(task);
        Assert.NotEqual(previous, task.ReadySlot);
        Assert.Same(other, TryDequeueTask(scheduler));
        Assert.True(task.IsReadyQueued);

        Assert.Equal(FiberTaskStatus.Ready, task.Status);
        Assert.True(DrainSchedulerEvents(scheduler));

        var dequeued = TryDequeueTask(scheduler);
        Assert.Same(task, dequeued);
        Assert.False(task.IsReadyQueued);
        Assert.Null(TryDequeueTask(scheduler));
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FinalizeAsyncSyscall_ResumesWithExactlyOneRunQueueEntry(bool existingEntry)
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

        if (existingEntry)
        {
            scheduler.Schedule(task);
            Assert.True(DrainSchedulerEvents(scheduler));
            task.Status = FiberTaskStatus.Waiting;
        }
        else
        {
            Assert.Same(task, TryDequeueTask(scheduler));
            DrainSchedulerEvents(scheduler);
        }
        Assert.Equal(existingEntry, task.IsReadyQueued);

        var finalize = typeof(FiberTask).GetMethod("FinalizeAsyncSyscall",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(finalize);

        finalize!.Invoke(task, [123L, null]);

        Assert.Null(task.PendingSyscall);
        Assert.Equal(FiberTaskStatus.Ready, task.Status);
        Assert.True(DrainSchedulerEvents(scheduler));

        var dequeued = TryDequeueTask(scheduler);
        Assert.Same(task, dequeued);
        Assert.Null(TryDequeueTask(scheduler));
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
    public void PendingSyscall_BrowserTaskCompletionPostsToScheduler()
    {
        var scheduler = new KernelScheduler();
        var process = TestRuntimeFactory.CreateProcess(432, CreateFakeSyscallManager());
        scheduler.RegisterProcess(process);
        var engine = new MockEngine();
        var task = new FiberTask(433, process, engine, scheduler);
        var source = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        task.PendingSyscall = new ValueTask<int>(source.Task);

        StartBrowserObserver(task);
        source.SetResult(47);

        // The CLR completion does not require a ThreadPool callback: Post
        // publishes the work to the owning scheduler even with async
        // continuations. Only consumption writes guest registers.
        Assert.Equal(0u, engine.RegRead(Reg.EAX));
        Assert.True(DrainSchedulerEvents(scheduler));
        Assert.Null(task.PendingSyscall);
        Assert.Equal(47u, engine.RegRead(Reg.EAX));
    }

    [Fact]
    public void PendingSyscall_BrowserRetirementStillConsumesLateResult()
    {
        var scheduler = new KernelScheduler();
        var process = TestRuntimeFactory.CreateProcess(434);
        scheduler.RegisterProcess(process);
        var engine = new MockEngine();
        var task = new FiberTask(435, process, engine, scheduler);
        var source = new TrackingSource<int>(runContinuationsAsynchronously: true);
        task.PendingSyscall = source.ValueTask;

        StartBrowserObserver(task);
        Assert.Equal(ValueTaskSourceOnCompletedFlags.UseSchedulingContext, source.ObservedFlags);
        Assert.Same(scheduler.AsyncSyscallCompletionContext, source.ObservedContext);
        Assert.NotSame(task.GetOrCreateSynchronizationContext(), source.ObservedContext);
        scheduler.DetachTask(task);
        DrainSchedulerEvents(scheduler);

        source.Complete(42);
        Assert.Equal(0, source.Consumed);
        DrainSchedulerEvents(scheduler);
        Assert.Equal(1, source.Consumed);
        Assert.Null(task.PendingSyscall);
        Assert.Equal(FiberTaskStatus.Terminated, task.Status);
        Assert.Equal(0u, engine.RegRead(Reg.EAX));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PendingSyscall_WideCompletionPreservesAllBits(bool captureSchedulerContext)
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
        if (captureSchedulerContext)
        {
            StartBrowserObserver(task);
            Assert.Equal(ValueTaskSourceOnCompletedFlags.UseSchedulingContext, wide.ObservedFlags);
            Assert.Same(scheduler.AsyncSyscallCompletionContext, wide.ObservedContext);
        }
        else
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

    private static void StartBrowserObserver(FiberTask task)
    {
        var previous = SynchronizationContext.Current;
        var taskContext = task.GetOrCreateSynchronizationContext();
        SynchronizationContext.SetSynchronizationContext(taskContext);
        try
        {
            task.ObservePendingSyscall(captureSchedulerContext: true);
            Assert.Same(taskContext, SynchronizationContext.Current);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    private sealed class TrackingSource<T> : IValueTaskSource<T>
    {
        private ManualResetValueTaskSourceCore<T> _source;
        public TrackingSource(bool runContinuationsAsynchronously = false) =>
            _source.RunContinuationsAsynchronously = runContinuationsAsynchronously;
        public int Consumed { get; private set; }
        public ValueTaskSourceOnCompletedFlags ObservedFlags { get; private set; }
        public SynchronizationContext? ObservedContext { get; private set; }
        public ValueTask<T> ValueTask => new(this, _source.Version);
        public void Complete(T value) => _source.SetResult(value);
        public ValueTaskSourceStatus GetStatus(short token) => _source.GetStatus(token);
        public T GetResult(short token)
        {
            Consumed++;
            return _source.GetResult(token);
        }
        public void OnCompleted(Action<object?> continuation, object? state, short token,
            ValueTaskSourceOnCompletedFlags flags)
        {
            ObservedFlags = flags;
            ObservedContext = SynchronizationContext.Current;
            _source.OnCompleted(continuation, state, token, flags);
        }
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
        return dequeued ? Assert.IsType<FiberTask>(args[0]) : null;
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
