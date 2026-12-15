using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.Syscalls;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Fiberish.Tests.Core;

// Independent regressions for stale lifecycle cleanup and stored-default signal
// disposition. Each assertion exercises externally observable scheduler state.
public class SignalEpochRegressionTests
{
    [Fact]
    public void StaleRegisterProcessCannotReopenOrReplaceLiveGroup()
    {
        using var scheduler = new KernelScheduler();
        var runtime = new TestRuntimeFactory();
        using var oldEngine = runtime.CreateEngine();
        var oldMemory = runtime.CreateAddressSpace();
        var oldProcess = new Process(100, oldMemory, new SyscallManager(oldEngine, oldMemory, 0));
        scheduler.RegisterProcess(oldProcess);
        var oldGroup = oldProcess.LifecycleEpoch;
        Assert.NotEqual(0UL, oldGroup);
        Assert.True(scheduler.UnregisterProcess(oldProcess));

        using var liveEngine = runtime.CreateEngine();
        var liveMemory = runtime.CreateAddressSpace();
        var liveProcess = new Process(100, liveMemory, new SyscallManager(liveEngine, liveMemory, 0));
        scheduler.RegisterProcess(liveProcess);
        var liveGroup = liveProcess.LifecycleEpoch;
        Assert.NotEqual(0UL, liveGroup);
        Assert.NotEqual(oldGroup, liveGroup);
        var liveTask = new FiberTask(1000, liveProcess, liveEngine, scheduler);
        var liveTaskEpoch = liveTask.LifecycleEpoch;
        Assert.True(scheduler.ValidateProcessLifecycle(liveProcess));
        Assert.True(scheduler.ValidateTaskLifecycle(liveTask));

        // A stale Process object must be rejected after its group closed. It may
        // throw or no-op, but it must not replace or reopen the live group.
        var staleRegistration = Record.Exception(() => scheduler.RegisterProcess(oldProcess));
        _ = staleRegistration;

        Assert.Same(liveProcess, scheduler.GetProcess(100));
        Assert.Equal(liveGroup, liveProcess.LifecycleEpoch);
        Assert.True(scheduler.ValidateProcessLifecycle(liveProcess));
        Assert.Equal(liveTaskEpoch, liveTask.LifecycleEpoch);
        Assert.True(scheduler.ValidateTaskLifecycle(liveTask));
        Assert.Same(liveTask, scheduler.GetTask(1000));
        Assert.Contains(liveProcess, scheduler.GetProcessesSnapshot());
    }

    [Fact]
    public void FailedGroupAllocationDoesNotInsertProcess()
    {
        using var scheduler = new KernelScheduler();
        var runtime = new TestRuntimeFactory();
        using var engine = runtime.CreateEngine();
        var memory = runtime.CreateAddressSpace();
        var process = new Process(0, memory, new SyscallManager(engine, memory, 0));

        _ = Record.Exception(() => scheduler.RegisterProcess(process));

        Assert.Equal(0UL, process.LifecycleEpoch);
        Assert.Null(scheduler.GetProcess(0));
        Assert.DoesNotContain(process, scheduler.GetProcessesSnapshot());
    }

    [Fact]
    public void StaleDetachTaskCannotRemoveReplacementTaskWithSameTid()
    {
        using var scheduler = new KernelScheduler();
        var runtime = new TestRuntimeFactory();
        using var oldEngine = runtime.CreateEngine();
        var oldMemory = runtime.CreateAddressSpace();
        var oldProcess = new Process(200, oldMemory, new SyscallManager(oldEngine, oldMemory, 0));
        scheduler.RegisterProcess(oldProcess);
        var oldTask = new FiberTask(900, oldProcess, oldEngine, scheduler);
        scheduler.DetachProcessTasks(oldProcess);
        Assert.True(scheduler.UnregisterProcess(oldProcess));

        using var liveEngine = runtime.CreateEngine();
        var liveMemory = runtime.CreateAddressSpace();
        var liveProcess = new Process(200, liveMemory, new SyscallManager(liveEngine, liveMemory, 0));
        scheduler.RegisterProcess(liveProcess);
        var liveTask = new FiberTask(900, liveProcess, liveEngine, scheduler);
        var liveEpoch = liveTask.LifecycleEpoch;
        Assert.True(scheduler.ValidateTaskLifecycle(liveTask));

        // Late cleanup of the old task must not remove the replacement registry
        // entry merely because the TID matches.
        scheduler.DetachTask(oldTask);

        Assert.Same(liveTask, scheduler.GetTask(900));
        Assert.Equal(liveEpoch, liveTask.LifecycleEpoch);
        Assert.True(scheduler.ValidateTaskLifecycle(liveTask));
        Assert.Contains(liveTask, liveProcess.Threads);
        Assert.True(scheduler.ValidateProcessLifecycle(liveProcess));
    }

    [Fact]
    public void StaleUnregisterProcessCannotCloseReplacementGroup()
    {
        using var scheduler = new KernelScheduler();
        var runtime = new TestRuntimeFactory();
        using var oldEngine = runtime.CreateEngine();
        var oldMemory = runtime.CreateAddressSpace();
        var oldProcess = new Process(300, oldMemory, new SyscallManager(oldEngine, oldMemory, 0));
        scheduler.RegisterProcess(oldProcess);
        Assert.True(scheduler.UnregisterProcess(oldProcess));

        using var liveEngine = runtime.CreateEngine();
        var liveMemory = runtime.CreateAddressSpace();
        var liveProcess = new Process(300, liveMemory, new SyscallManager(liveEngine, liveMemory, 0));
        scheduler.RegisterProcess(liveProcess);
        var liveTask = new FiberTask(1300, liveProcess, liveEngine, scheduler);
        var liveGroup = liveProcess.LifecycleEpoch;
        var liveTaskEpoch = liveTask.LifecycleEpoch;

        Assert.False(scheduler.UnregisterProcess(oldProcess));

        Assert.Same(liveProcess, scheduler.GetProcess(300));
        Assert.Equal(liveGroup, liveProcess.LifecycleEpoch);
        Assert.True(scheduler.ValidateProcessLifecycle(liveProcess));
        Assert.Equal(liveTaskEpoch, liveTask.LifecycleEpoch);
        Assert.True(scheduler.ValidateTaskLifecycle(liveTask));
        Assert.Same(liveTask, scheduler.GetTask(1300));
    }

    [Fact]
    public void StaleDetachProcessTasksCannotCloseReplacementGroup()
    {
        using var scheduler = new KernelScheduler();
        var runtime = new TestRuntimeFactory();
        using var oldEngine = runtime.CreateEngine();
        var oldMemory = runtime.CreateAddressSpace();
        var oldProcess = new Process(301, oldMemory, new SyscallManager(oldEngine, oldMemory, 0));
        scheduler.RegisterProcess(oldProcess);
        var oldTask = new FiberTask(1301, oldProcess, oldEngine, scheduler);
        Assert.True(scheduler.UnregisterProcess(oldProcess));

        using var liveEngine = runtime.CreateEngine();
        var liveMemory = runtime.CreateAddressSpace();
        var liveProcess = new Process(301, liveMemory, new SyscallManager(liveEngine, liveMemory, 0));
        scheduler.RegisterProcess(liveProcess);
        var liveTask = new FiberTask(1302, liveProcess, liveEngine, scheduler);
        var liveGroup = liveProcess.LifecycleEpoch;
        var liveTaskEpoch = liveTask.LifecycleEpoch;

        scheduler.DetachProcessTasks(oldProcess);

        Assert.Same(liveProcess, scheduler.GetProcess(301));
        Assert.Equal(liveGroup, liveProcess.LifecycleEpoch);
        Assert.True(scheduler.ValidateProcessLifecycle(liveProcess));
        Assert.Equal(liveTaskEpoch, liveTask.LifecycleEpoch);
        Assert.True(scheduler.ValidateTaskLifecycle(liveTask));
        Assert.Same(liveTask, scheduler.GetTask(1302));
        Assert.Contains(liveTask, liveProcess.Threads);
        Assert.DoesNotContain(oldProcess, scheduler.GetProcessesSnapshot());
    }

    [Fact]
    public void StartupTaskIngressIsQueuedAndCannotReachReplacement()
    {
        using var scheduler = new KernelScheduler();
        var runtime = new TestRuntimeFactory();
        using var oldEngine = runtime.CreateEngine();
        var oldMemory = runtime.CreateAddressSpace();
        var oldProcess = new Process(500, oldMemory, new SyscallManager(oldEngine, oldMemory, 0));
        scheduler.RegisterProcess(oldProcess);
        var oldTask = new FiberTask(1500, oldProcess, oldEngine, scheduler);
        var sig = (int)Signal.SIGUSR1;

        // The scheduler has no bound owner yet. Host ingress must queue instead
        // of mutating the group/task synchronously on the caller.
        scheduler.SignalTaskFromAnyThread(oldTask, sig);
        scheduler.PostSignalInfoFromAnyThread(oldTask, new SigInfo { Signo = (int)Signal.SIGUSR2 });
        Assert.Equal(0UL, oldTask.PendingSignals);
        Assert.Null(oldTask.InterruptingSignal);
        Assert.Equal(0UL, oldProcess.PendingProcessSignals);

        scheduler.DetachProcessTasks(oldProcess);
        Assert.True(scheduler.UnregisterProcess(oldProcess));

        using var liveEngine = runtime.CreateEngine();
        var liveMemory = runtime.CreateAddressSpace();
        var liveProcess = new Process(500, liveMemory, new SyscallManager(liveEngine, liveMemory, 0));
        scheduler.RegisterProcess(liveProcess);
        var liveTask = new FiberTask(1500, liveProcess, liveEngine, scheduler);
        Assert.True(scheduler.ValidateTaskLifecycle(liveTask));
        liveTask.Status = FiberTaskStatus.Waiting;

        DrainIngress(scheduler, liveTask);

        Assert.Equal(0UL, liveTask.PendingSignals);
        Assert.Null(liveTask.InterruptingSignal);
        Assert.Equal(0UL, liveProcess.PendingProcessSignals);
        Assert.Same(liveTask, scheduler.GetTask(1500));
    }

    [Fact]
    public void StartupGroupIngressIsQueuedAndCannotReachReplacement()
    {
        using var scheduler = new KernelScheduler();
        var runtime = new TestRuntimeFactory();
        using var oldEngine = runtime.CreateEngine();
        var oldMemory = runtime.CreateAddressSpace();
        var oldProcess = new Process(600, oldMemory, new SyscallManager(oldEngine, oldMemory, 0))
        {
            PGID = 600,
            SID = 600,
        };
        scheduler.RegisterProcess(oldProcess);
        var oldTask = new FiberTask(1600, oldProcess, oldEngine, scheduler);

        scheduler.SignalProcessGroupFromAnyThread(600, (int)Signal.SIGUSR1);
        Assert.Equal(0UL, oldProcess.PendingProcessSignals);
        Assert.Equal(0UL, oldTask.PendingSignals);
        Assert.Null(oldTask.InterruptingSignal);

        scheduler.DetachProcessTasks(oldProcess);
        Assert.True(scheduler.UnregisterProcess(oldProcess));

        using var liveEngine = runtime.CreateEngine();
        var liveMemory = runtime.CreateAddressSpace();
        var liveProcess = new Process(600, liveMemory, new SyscallManager(liveEngine, liveMemory, 0))
        {
            PGID = 600,
            SID = 600,
        };
        scheduler.RegisterProcess(liveProcess);
        var liveTask = new FiberTask(1600, liveProcess, liveEngine, scheduler);
        Assert.True(scheduler.ValidateTaskLifecycle(liveTask));
        liveTask.Status = FiberTaskStatus.Waiting;

        DrainIngress(scheduler, liveTask);

        Assert.Equal(0UL, liveProcess.PendingProcessSignals);
        Assert.Equal(0UL, liveTask.PendingSignals);
        Assert.Null(liveTask.InterruptingSignal);
        Assert.Same(liveTask, scheduler.GetTask(1600));
    }

    [Fact]
    public void FailedTaskConstructionLeavesNoRegisteredTask()
    {
        using var scheduler = new KernelScheduler();
        var runtime = new TestRuntimeFactory();
        var memory = runtime.CreateAddressSpace();
        var process = new Process(700, memory, null!);
        scheduler.RegisterProcess(process);
        using var validEngine = runtime.CreateEngine();

        // Null CPU is rejected before registration and before any task state is
        // created, so the TID remains immediately reusable.
        _ = Assert.Throws<ArgumentNullException>(() =>
            new FiberTask(1700, process, null!, scheduler));
        Assert.Null(scheduler.GetTask(1700));
        // Drain any stale ready/scheduling work left by failed construction
        // before proving the TID is reusable.
        DrainIngress(scheduler);
        Assert.Null(scheduler.GetTask(1700));

        var replacement = new FiberTask(1700, process, validEngine, scheduler);
        Assert.Same(replacement, scheduler.GetTask(1700));
        Assert.True(scheduler.ValidateTaskLifecycle(replacement));
        Assert.Single(process.Threads);
        Assert.Same(replacement, process.Threads[0]);
        Assert.Same(replacement, validEngine.Owner);
    }

    [Fact]
    public void FailedPostRegistrationInitializationRollsBackAllTaskState()
    {
        using var scheduler = new KernelScheduler();
        var runtime = new TestRuntimeFactory();
        using var sourceEngine = runtime.CreateEngine();
        using var engine = runtime.CreateEngine();
        var memory = runtime.CreateAddressSpace();
        memory.BindOrAssertAddressSpaceHandle(sourceEngine);
        var attachedIdentity = memory.AddressSpaceIdentity;
        var process = new Process(710, memory, new SyscallManager(engine, memory, 0));
        scheduler.RegisterProcess(process);
        using var markerEngine = runtime.CreateEngine();
        engine.ShareMmuFrom(markerEngine);
        var priorIdentity = engine.CurrentMmuIdentityInternal;
        Assert.NotEqual(priorIdentity, attachedIdentity);
        var priorOwner = new object();
        engine.Owner = priorOwner;
        Action<Engine, int, string> priorLogHandler = (_, _, _) => { };
        Func<ulong, bool, bool> priorPageFaultResolver = (_, _) => false;
        Func<Engine, uint, bool> priorInterruptHandler = (_, _) => false;
        Func<Engine, ulong, NativeFaultAccess, bool> priorExtendedFaultHandler = (_, _, _) => false;
        engine.LogHandler = priorLogHandler;
        engine.PageFaultResolver = priorPageFaultResolver;
        engine.InterruptHandler = priorInterruptHandler;
        engine.ExtendedFaultHandler = priorExtendedFaultHandler;

        const int tid = 1710;
        var originalLoggerFactory = scheduler.LoggerFactory;
        var throwingFactory = new ThrowingLoggerFactory(() =>
        {
            var registered = scheduler.GetTask(tid);
            Assert.NotNull(registered);
            Assert.Equal(tid, registered.TID);
            Assert.Same(process, registered.Process);
            Assert.Contains(registered, process.Threads);
            Assert.Equal(attachedIdentity, engine.CurrentMmuIdentityInternal);
        });
        scheduler.LoggerFactory = throwingFactory;

        _ = Assert.Throws<LoggerFactoryProbeException>(() =>
            new FiberTask(tid, process, engine, scheduler));

        scheduler.LoggerFactory = originalLoggerFactory;
        Assert.Null(scheduler.GetTask(tid));
        Assert.Empty(process.Threads);
        Assert.DoesNotContain(scheduler.RegisteredThreads, task => task.TID == tid);
        DrainIngress(scheduler);
        Assert.Null(scheduler.GetTask(tid));
        Assert.Empty(process.Threads);
        Assert.Same(process, scheduler.GetProcess(process.TGID));
        Assert.Same(priorOwner, engine.Owner);
        Assert.Equal(priorIdentity, engine.CurrentMmuIdentityInternal);
        Assert.Equal(attachedIdentity, memory.AddressSpaceIdentity);
        Assert.Same(priorLogHandler, engine.LogHandler);
        Assert.Same(priorPageFaultResolver, engine.PageFaultResolver);
        Assert.Same(priorInterruptHandler, engine.InterruptHandler);
        Assert.Same(priorExtendedFaultHandler, engine.ExtendedFaultHandler);

        var replacement = new FiberTask(tid, process, engine, scheduler);
        Assert.Same(replacement, scheduler.GetTask(tid));
        Assert.True(scheduler.ValidateTaskLifecycle(replacement));
        Assert.Single(process.Threads);
        Assert.Same(replacement, process.Threads[0]);
        Assert.Same(replacement, engine.Owner);
    }

    [Theory]
    [InlineData((int)Signal.SIGCHLD, 0)]
    [InlineData((int)Signal.SIGURG, LinuxConstants.SA_RESETHAND)]
    [InlineData((int)Signal.SIGWINCH, 0)]
    public void StoredDefaultDispositionForDefaultIgnoreSignalsIsDiscarded(int sig, uint flags)
    {
        var (scheduler, engine, process, task) = CreateSignalTask(800 + sig, 1800 + sig);
        using (scheduler)
        using (engine)
        {
            process.SignalActions[sig] = new SigAction { Handler = 0, Flags = flags };
            Assert.True(task.IsSignalIgnored(sig));
            Assert.True(task.IsSignalIgnoredOrBlocked(sig));

            task.PostSignalInfo(new SigInfo { Signo = sig, Code = 0 });
            Assert.Equal(0UL, task.PendingSignals);
            Assert.Null(task.InterruptingSignal);

            Assert.True(scheduler.SignalProcessInfo(process.TGID, sig, new SigInfo { Signo = sig }));
            Assert.Equal(0UL, task.PendingSignals);
            Assert.Null(task.InterruptingSignal);
            Assert.Equal(0UL, process.PendingProcessSignals);
        }
    }

    [Fact]
    public void BlockedStoredDefaultDispositionForDefaultIgnoreSignalRemainsPending()
    {
        const int sig = (int)Signal.SIGCHLD;
        var (scheduler, engine, process, task) = CreateSignalTask(900, 1900);
        using (scheduler)
        using (engine)
        {
            var bit = 1UL << (sig - 1);
            process.SignalActions[sig] = new SigAction
            {
                Handler = 0,
                Flags = LinuxConstants.SA_RESETHAND,
            };
            task.SignalMask = bit;

            Assert.True(task.IsSignalIgnored(sig));
            Assert.True(task.IsSignalIgnoredOrBlocked(sig));
            task.PostSignalInfo(new SigInfo { Signo = sig, Code = 0 });
            Assert.Equal(bit, task.PendingSignals);
            Assert.Null(task.InterruptingSignal);

            Assert.True(scheduler.SignalProcessInfo(process.TGID, sig, new SigInfo { Signo = sig }));
            Assert.NotEqual(0UL, process.PendingProcessSignals & bit);
        }
    }

    private static (KernelScheduler Scheduler, Engine Engine, Process Process, FiberTask Task)
        CreateSignalTask(int pid, int tid)
    {
        var scheduler = new KernelScheduler();
        var runtime = new TestRuntimeFactory();
        var engine = runtime.CreateEngine();
        var memory = runtime.CreateAddressSpace();
        var process = new Process(pid, memory, new SyscallManager(engine, memory, 0));
        scheduler.RegisterProcess(process);
        var task = new FiberTask(tid, process, engine, scheduler);
        return (scheduler, engine, process, task);
    }

    private sealed class LoggerFactoryProbeException : Exception
    {
    }

    private sealed class ThrowingLoggerFactory(Action onCreate) : ILoggerFactory
    {
        public ILogger CreateLogger(string categoryName)
        {
            onCreate();
            throw new LoggerFactoryProbeException();
        }

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }
    }

    // Flush already-queued ingress deterministically by placing a sentinel
    // after it on the same channel. The sentinel retires an optional idle
    // replacement so Run exits without a timing-based wait.
    private static void DrainIngress(KernelScheduler scheduler, FiberTask? replacement = null)
    {
        var reached = false;
        scheduler.ScheduleFromAnyThread(() =>
        {
            if (replacement != null)
                replacement.Status = FiberTaskStatus.Terminated;
            reached = true;
        });
        scheduler.Run();
        Assert.True(reached);
    }
}
