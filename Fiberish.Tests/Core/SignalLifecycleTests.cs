using System.Reflection;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.Syscalls;
using Xunit;

namespace Fiberish.Tests.Core;

public class SignalLifecycleTests
{
    [Fact]
    public void TargetedSignalStaysOnTaskWhileProcessSignalSelectsEligiblePeer()
    {
        using var scheduler = new KernelScheduler();
        var runtime = new TestRuntimeFactory();
        using var leaderEngine = runtime.CreateEngine();
        var memory = runtime.CreateAddressSpace();
        var process = new Process(600, memory, new SyscallManager(leaderEngine, memory, 0))
        {
            PGID = 600,
            SID = 600,
        };
        scheduler.RegisterProcess(process);
        var leader = new FiberTask(600, process, leaderEngine, scheduler);
        using var peerEngine = runtime.CreateEngine();
        var peer = new FiberTask(601, process, peerEngine, scheduler);
        var usr1 = (int)Signal.SIGUSR1;
        var usr2 = (int)Signal.SIGUSR2;
        var peerBit = 1UL << (usr2 - 1);
        leader.SignalMask = 1UL << (usr1 - 1);

        peer.PostSignalInfo(new SigInfo { Signo = usr2, Code = 0, Value = 7 });

        Assert.Equal(peerBit, peer.PendingSignals);
        Assert.Equal(0UL, leader.PendingSignals);

        Assert.True(scheduler.SignalProcess(process.TGID, usr1));
        var processBit = 1UL << (usr1 - 1);
        Assert.NotEqual(0UL, process.PendingProcessSignals & processBit);
        Assert.Equal(usr1, peer.InterruptingSignal);
        Assert.Null(leader.InterruptingSignal);

        peer.PostSignalInfo(new SigInfo { Signo = usr1, Code = 0, Value = 99 });
        Assert.True(peer.PendingSignalQueue.TryTake(process, SignalSelection.Deliver, ulong.MaxValue, out var first));
        Assert.Equal((usr1, 99UL), (first.Signo, first.Value));
        Assert.True(peer.PendingSignalQueue.TryTake(process, SignalSelection.Deliver, ulong.MaxValue, out var second));
        Assert.Equal(usr1, second.Signo);
        Assert.Equal(0UL, second.Value);
        Assert.True(peer.PendingSignalQueue.TryTake(process, SignalSelection.Deliver, ulong.MaxValue, out var third));
        Assert.Equal((usr2, 7UL), (third.Signo, third.Value));
        Assert.Equal(0UL, peer.PendingSignals | process.PendingProcessSignals);
    }

    [Fact]
    public void RestartPolicyComesFromSharedSignalRules()
    {
        const ulong handler = 0x1000;
        Assert.True(NativeSignalRules.NeverRestart(X86SyscallNumbers.nanosleep, 0, 0, false));
        Assert.True(NativeSignalRules.NeverRestart(X86SyscallNumbers.futex_time64, 0,
            LinuxConstants.FUTEX_WAIT, false));
        Assert.False(NativeSignalRules.NeverRestart(X86SyscallNumbers.futex_time64, 0,
            LinuxConstants.FUTEX_WAKE, false));
        Assert.True(NativeSignalRules.NeverRestart(X86SyscallNumbers.ipc, LinuxConstants.SEMOP, 0, false));
        Assert.True(NativeSignalRules.NeverRestart(0, 0, 0, true));
        Assert.True(NativeSignalRules.StopInterrupts(X86SyscallNumbers.epoll_wait, 0, false));
        Assert.False(NativeSignalRules.StopInterrupts(X86SyscallNumbers.pause, 0, false));

        var restart = -(int)Errno.ERESTARTSYS;
        Assert.Equal(1, NativeSignalRules.RestartDecision(restart, handler, LinuxConstants.SA_RESTART,
            neverRestart: false));
        Assert.Equal(2, NativeSignalRules.RestartDecision(restart, handler, 0, neverRestart: false));
        Assert.Equal(1, NativeSignalRules.RestartDecision(-(int)Errno.ERESTARTNOINTR, handler, 0,
            neverRestart: false));
        Assert.Equal(2, NativeSignalRules.RestartDecision(-(int)Errno.ERESTARTNOINTR, handler, 0,
            neverRestart: true));
        Assert.Equal(2, NativeSignalRules.RestartDecision(-(int)Errno.ERESTARTNOHAND, handler,
            LinuxConstants.SA_RESTART, neverRestart: false));
        Assert.Equal(3, NativeSignalRules.RestartDecision(restart, 0, LinuxConstants.SA_RESTART,
            neverRestart: false));
        Assert.Equal(0, NativeSignalRules.RestartDecision(-(int)Errno.EINTR, handler,
            LinuxConstants.SA_RESTART, neverRestart: false));

        var usr1 = (int)Signal.SIGUSR1;
        Assert.True(NativeSignalRules.PtraceRestart(usr1, handler, LinuxConstants.SA_RESTART, restart,
            neverRestart: false, isStop: false, stopInterrupts: false));
        Assert.False(NativeSignalRules.PtraceRestart(usr1, handler, LinuxConstants.SA_RESTART, restart,
            neverRestart: true, isStop: false, stopInterrupts: false));
        Assert.False(NativeSignalRules.PtraceRestart((int)Signal.SIGSTOP, handler,
            LinuxConstants.SA_RESTART, restart, neverRestart: false, isStop: true, stopInterrupts: true));
    }

    [Fact]
    public void ThreadGroupExitTerminalizesEveryTaskAndRejectsFurtherSignals()
    {
        using var scheduler = new KernelScheduler();
        var runtime = new TestRuntimeFactory();
        using var leaderEngine = runtime.CreateEngine();
        var memory = runtime.CreateAddressSpace();
        var process = new Process(700, memory, new SyscallManager(leaderEngine, memory, 0));
        scheduler.RegisterProcess(process);
        var leader = new FiberTask(700, process, leaderEngine, scheduler);
        using var workerEngine = runtime.CreateEngine();
        var worker = new FiberTask(701, process, workerEngine, scheduler);
        var sig = (int)Signal.SIGUSR1;
        leader.PostSignalInfo(new SigInfo { Signo = sig });
        worker.PostSignalInfo(new SigInfo { Signo = sig });
        Assert.True(process.EnqueueProcessSignal(new SigInfo { Signo = sig }));
        Assert.NotEqual(0UL, leader.PendingSignals | worker.PendingSignals | process.PendingProcessSignals);

        scheduler.BeginThreadGroupExit(leader, 42);

        Assert.True(leader.Exited);
        Assert.True(worker.Exited);
        Assert.Equal(42, leader.ExitStatus);
        Assert.Equal(42, worker.ExitStatus);
        Assert.Equal(0UL, leader.PendingSignals | worker.PendingSignals | process.PendingProcessSignals);
        Assert.False(scheduler.ValidateProcessLifecycle(process));
        Assert.False(scheduler.ValidateTaskLifecycle(worker));

        worker.PostSignalInfo(new SigInfo { Signo = sig });
        Assert.Equal(0UL, worker.PendingSignals);
        Assert.False(process.EnqueueProcessSignal(new SigInfo { Signo = sig }));

        scheduler.DetachProcessTasks(process.TGID);
        Assert.Null(scheduler.GetTask(701));
        Assert.Empty(process.Threads);
    }

    [Fact]
    public void ProcessGroupSignalIngressDoesNotReachReusedPgid()
    {
        using var scheduler = new KernelScheduler();
        var runtime = new TestRuntimeFactory();
        using var oldEngine = runtime.CreateEngine();
        var oldMemory = runtime.CreateAddressSpace();
        var oldProcess = new Process(1000, oldMemory, new SyscallManager(oldEngine, oldMemory, 0))
        {
            PGID = 1000,
            SID = 1000,
        };
        scheduler.RegisterProcess(oldProcess);
        var oldEpoch = oldProcess.LifecycleEpoch;
        Assert.NotEqual(0UL, oldEpoch);
        Assert.Equal(1000, oldProcess.PGID);
        Assert.Contains(oldProcess, scheduler.GetProcessesSnapshot());
        scheduler.Run(); // Bind this thread as owner so the post below queues ingress.

        Task.Run(() => scheduler.SignalProcessGroupFromAnyThread(1000, (int)Signal.SIGUSR1))
            .GetAwaiter().GetResult();
        scheduler.DetachProcessTasks(oldProcess.TGID);
        Assert.True(scheduler.UnregisterProcess(oldProcess.TGID));

        using var newEngine = runtime.CreateEngine();
        var newMemory = runtime.CreateAddressSpace();
        var newProcess = new Process(1000, newMemory, new SyscallManager(newEngine, newMemory, 0))
        {
            PGID = 1000,
            SID = 1000,
        };
        scheduler.RegisterProcess(newProcess);
        Assert.NotEqual(oldEpoch, newProcess.LifecycleEpoch);
        Assert.True(DrainSchedulerEvents(scheduler));
        Assert.Equal(0UL, newProcess.PendingProcessSignals);
        Assert.Equal(0UL, oldProcess.PendingProcessSignals);
    }

    [Fact]
    public void SysExitGroupTerminalizesAndDetachesEveryThread()
    {
        using var scheduler = new KernelScheduler();
        var runtime = new TestRuntimeFactory();
        using var leaderEngine = runtime.CreateEngine();
        var memory = runtime.CreateAddressSpace();
        var syscalls = new SyscallManager(leaderEngine, memory, 0);
        var process = new Process(950, memory, syscalls);
        scheduler.RegisterProcess(process);
        var leader = new FiberTask(950, process, leaderEngine, scheduler);
        leaderEngine.Owner = leader;
        using var workerEngine = runtime.CreateEngine();
        var worker = new FiberTask(951, process, workerEngine, scheduler);
        var sig = (int)Signal.SIGUSR1;
        leader.PostSignalInfo(new SigInfo { Signo = sig });
        worker.PostSignalInfo(new SigInfo { Signo = sig });
        Assert.True(process.EnqueueProcessSignal(new SigInfo { Signo = sig }));

        var exitGroup = typeof(SyscallManager).GetMethod("SysExitGroup",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(exitGroup);
        var pending = (ValueTask<int>)exitGroup!.Invoke(syscalls,
            [leaderEngine, 37u, 0u, 0u, 0u, 0u, 0u])!;
        Assert.Equal(0, pending.GetAwaiter().GetResult());

        Assert.True(leader.Exited);
        Assert.True(worker.Exited);
        Assert.Equal(37, leader.ExitStatus);
        Assert.Equal(37, worker.ExitStatus);
        Assert.Equal(0UL, leader.PendingSignals | worker.PendingSignals | process.PendingProcessSignals);
        Assert.Null(scheduler.GetTask(951));
        Assert.Empty(process.Threads);
        Assert.False(scheduler.ValidateProcessLifecycle(process));
    }

    [Fact]
    public void QueuedIngressCannotReachReusedTidOrProcessAfterReuse()
    {
        using var scheduler = new KernelScheduler();
        var runtime = new TestRuntimeFactory();
        using var oldEngine = runtime.CreateEngine();
        var oldMemory = runtime.CreateAddressSpace();
        var oldProcess = new Process(800, oldMemory, new SyscallManager(oldEngine, oldMemory, 0));
        scheduler.RegisterProcess(oldProcess);
        var oldTask = new FiberTask(801, oldProcess, oldEngine, scheduler);
        scheduler.QueueTaskSignal(oldTask, (int)Signal.SIGUSR1);
        scheduler.QueueProcessSignal(oldProcess.TGID, (int)Signal.SIGUSR2);

        scheduler.DetachProcessTasks(oldProcess.TGID);
        Assert.True(scheduler.UnregisterProcess(oldProcess.TGID));

        using var newEngine = runtime.CreateEngine();
        var newMemory = runtime.CreateAddressSpace();
        var newProcess = new Process(800, newMemory, new SyscallManager(newEngine, newMemory, 0));
        scheduler.RegisterProcess(newProcess);
        var replacement = new FiberTask(801, newProcess, newEngine, scheduler);

        Assert.NotEqual(0UL, oldProcess.LifecycleEpoch);
        Assert.NotEqual(oldProcess.LifecycleEpoch, newProcess.LifecycleEpoch);
        Assert.NotEqual(oldTask.LifecycleEpoch, replacement.LifecycleEpoch);
        Assert.False(scheduler.ValidateTaskLifecycle(oldTask));
        Assert.True(scheduler.ValidateTaskLifecycle(replacement));

        Assert.True(DrainSchedulerEvents(scheduler));

        Assert.Equal(0UL, replacement.PendingSignals);
        Assert.Equal(0UL, newProcess.PendingProcessSignals);
        Assert.Equal(0UL, oldTask.PendingSignals);
        Assert.Equal(0UL, oldProcess.PendingProcessSignals);
    }

    [Fact]
    public void StaleProcessEpochRegistrationCannotRebindOrReopenRecycledGroup()
    {
        using var scheduler = new KernelScheduler();
        var runtime = new TestRuntimeFactory();
        using var oldEngine = runtime.CreateEngine();
        var oldMemory = runtime.CreateAddressSpace();
        var staleProcess = new Process(970, oldMemory, new SyscallManager(oldEngine, oldMemory, 0));
        scheduler.RegisterProcess(staleProcess);
        var oldTask = new FiberTask(970, staleProcess, oldEngine, scheduler);
        var staleGroup = staleProcess.LifecycleEpoch;
        scheduler.DetachProcessTasks(staleProcess.TGID);
        Assert.True(scheduler.UnregisterProcess(staleProcess.TGID));

        using var newEngine = runtime.CreateEngine();
        var newMemory = runtime.CreateAddressSpace();
        var liveProcess = new Process(970, newMemory, new SyscallManager(newEngine, newMemory, 0));
        scheduler.RegisterProcess(liveProcess);
        var liveTask = new FiberTask(971, liveProcess, newEngine, scheduler);
        var liveGroup = liveProcess.LifecycleEpoch;
        var liveEpoch = liveTask.LifecycleEpoch;
        Assert.NotEqual(staleGroup, liveGroup);
        Assert.NotEqual(0UL, liveEpoch);

        using var staleEngine = runtime.CreateEngine();
        Assert.Throws<InvalidOperationException>(() =>
            new FiberTask(972, staleProcess, staleEngine, scheduler));

        Assert.Equal(liveGroup, liveProcess.LifecycleEpoch);
        Assert.Equal(liveEpoch, liveTask.LifecycleEpoch);
        Assert.True(scheduler.ValidateProcessLifecycle(liveProcess));
        Assert.True(scheduler.ValidateTaskLifecycle(liveTask));
        Assert.Null(scheduler.GetTask(972));
        Assert.Null(staleEngine.Owner);
        Assert.Empty(staleProcess.Threads);
        Assert.DoesNotContain(oldTask, staleProcess.Threads);

        // A previously detached task cannot be re-registered into the recycled
        // group or terminalize the live replacement.
        scheduler.RegisterTask(oldTask);
        Assert.Equal(liveGroup, liveProcess.LifecycleEpoch);
        Assert.True(scheduler.ValidateTaskLifecycle(liveTask));
        Assert.Null(scheduler.GetTask(oldTask.TID));
        Assert.Contains(liveTask, liveProcess.Threads);
    }

    [Fact]
    public void InvalidTaskIdRegistrationFailsClosedWithoutChangingLiveGroup()
    {
        using var scheduler = new KernelScheduler();
        var runtime = new TestRuntimeFactory();
        using var engine = runtime.CreateEngine();
        var memory = runtime.CreateAddressSpace();
        var process = new Process(980, memory, new SyscallManager(engine, memory, 0));
        scheduler.RegisterProcess(process);
        var live = new FiberTask(981, process, engine, scheduler);
        var group = process.LifecycleEpoch;
        var liveEpoch = live.LifecycleEpoch;

        using var badEngine = runtime.CreateEngine();
        Assert.Throws<InvalidOperationException>(() =>
            new FiberTask(0, process, badEngine, scheduler));
        Assert.Throws<InvalidOperationException>(() =>
            new FiberTask(981, process, badEngine, scheduler));

        Assert.Equal(group, process.LifecycleEpoch);
        Assert.Equal(liveEpoch, live.LifecycleEpoch);
        Assert.True(scheduler.ValidateProcessLifecycle(process));
        Assert.True(scheduler.ValidateTaskLifecycle(live));
        Assert.False(live.Exited);
        Assert.Same(live, scheduler.GetTask(981));
        Assert.Null(scheduler.GetTask(0));
        Assert.Null(badEngine.Owner);
        Assert.Contains(live, process.Threads);
        Assert.Single(process.Threads);
    }

    [Fact]
    public void CoordinatorRejectsStaleEpochAfterTidReuse()
    {
        using var exit = new NativeExitCoordinator();
        var group = exit.RegisterGroup(900);
        Assert.NotEqual(0UL, group);
        var first = exit.RegisterTask(901, 900, group);
        var captured = exit.TaskEpoch(901);
        Assert.NotEqual(0UL, first);
        Assert.Equal(first, captured);
        Assert.True(exit.TaskValid(901, captured));
        Assert.True(exit.CloseTask(901, first));
        Assert.False(exit.TaskValid(901, captured));

        var second = exit.RegisterTask(901, 900, group);
        Assert.NotEqual(first, second);
        Assert.False(exit.TaskValid(901, captured));
        Assert.True(exit.TaskValid(901, second));
        Assert.Equal(1, exit.CloseGroup(900, group));
        Assert.False(exit.GroupValid(900, group));
        Assert.False(exit.TaskValid(901, second));
    }

    private static bool DrainSchedulerEvents(KernelScheduler scheduler)
    {
        var drain = typeof(KernelScheduler).GetMethod("DrainEvents", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(drain);
        return (bool)drain!.Invoke(scheduler, null)!;
    }
}
