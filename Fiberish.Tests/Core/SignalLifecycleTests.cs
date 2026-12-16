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
        using var process = new NativeProcess();
        process[NativeProcess.Field.TGID] = 900;
        var group = exit.RegisterGroup(900);
        Assert.NotEqual(0UL, group);
        using var firstTask = new NativeTask(process, 901);
        var first = exit.RegisterTask(901, 900, group, firstTask);
        var captured = exit.TaskEpoch(901);
        Assert.NotEqual(0UL, first);
        Assert.Equal(first, captured);
        Assert.True(exit.TaskValid(901, captured));
        Assert.True(exit.CloseTask(901, first));
        Assert.False(exit.CloseTask(901, first));
        Assert.False(exit.TaskValid(901, captured));
        Assert.Equal(0UL, exit.RegisterTask(901, 900, group, firstTask));

        using var secondTask = new NativeTask(process, 901);
        var second = exit.RegisterTask(901, 900, group, secondTask);
        Assert.NotEqual(0UL, second);
        Assert.NotEqual(first, second);
        Assert.False(exit.TaskValid(901, captured));
        Assert.True(exit.TaskValid(901, second));
        Assert.False(exit.CloseTask(901, first));
        Assert.True(exit.TaskValid(901, second));
        Assert.Equal(1, exit.CloseGroup(900, group));
        Assert.False(exit.GroupValid(900, group));
        Assert.False(exit.TaskValid(901, second));
        using var replacement = new NativeTask(process, 901);
        Assert.Equal(0UL, exit.RegisterTask(901, 900, group, replacement));
        Assert.Equal(0UL, exit.TaskEpoch(901));
    }

    [Fact]
    public void CoordinatorRejectsTaskIdentityMismatchThenRegistersOnRetry()
    {
        using var exit = new NativeExitCoordinator();
        using var process = new NativeProcess();
        process[NativeProcess.Field.TGID] = 910;
        var group = exit.RegisterGroup(910);
        Assert.NotEqual(0UL, group);
        using var task = new NativeTask(process, 912);

        Assert.Equal(0UL, exit.RegisterTask(911, 910, group, task));
        Assert.Equal(0UL, exit.RegisterTask(912, 911, group, task));
        Assert.Equal(0UL, exit.RegisterTask(912, 910, group + 1, task));
        Assert.Equal(0UL, exit.TaskEpoch(912));
        process[NativeProcess.Field.TGID] = 911;
        Assert.Equal(0UL, exit.RegisterTask(912, 910, group, task));
        process[NativeProcess.Field.TGID] = 910;

        var epoch = exit.RegisterTask(912, 910, group, task);
        Assert.NotEqual(0UL, epoch);
        Assert.Equal(epoch, exit.TaskEpoch(912));
        Assert.True(exit.TaskValid(912, epoch));
        Assert.True(exit.CloseTask(912, epoch));

        // A task that captured a different PID cannot claim this group even when
        // its current TGID matches the request.
        using var movedProcess = new NativeProcess();
        movedProcess[NativeProcess.Field.TGID] = 921;
        using var movedTask = new NativeTask(movedProcess, 922);
        var movedGroup = exit.RegisterGroup(920);
        Assert.NotEqual(0UL, movedGroup);
        movedProcess[NativeProcess.Field.TGID] = 920;
        Assert.Equal(0UL, exit.RegisterTask(922, 920, movedGroup, movedTask));
        movedProcess[NativeProcess.Field.TGID] = 921;
        var liveGroup = exit.RegisterGroup(921);
        Assert.NotEqual(0UL, liveGroup);
        var movedEpoch = exit.RegisterTask(922, 921, liveGroup, movedTask);
        Assert.NotEqual(0UL, movedEpoch);
        Assert.True(exit.TaskValid(922, movedEpoch));
        Assert.True(exit.CloseTask(922, movedEpoch));
    }

    [Fact]
    public void CoordinatorRejectsDuplicateAndCrossCoordinatorTaskClaim()
    {
        using var firstExit = new NativeExitCoordinator();
        using var secondExit = new NativeExitCoordinator();
        using var process = new NativeProcess();
        process[NativeProcess.Field.TGID] = 930;
        using var task = new NativeTask(process, 931);
        using var duplicate = new NativeTask(process, 931);
        var firstGroup = firstExit.RegisterGroup(930);
        var secondGroup = secondExit.RegisterGroup(930);
        Assert.NotEqual(0UL, firstGroup);
        Assert.NotEqual(0UL, secondGroup);
        var epoch = firstExit.RegisterTask(931, 930, firstGroup, task);
        Assert.NotEqual(0UL, epoch);

        Assert.Equal(0UL, firstExit.RegisterTask(931, 930, firstGroup, task));
        Assert.Equal(0UL, firstExit.RegisterTask(931, 930, firstGroup, duplicate));
        Assert.Equal(0UL, secondExit.RegisterTask(931, 930, secondGroup, task));
        Assert.True(firstExit.TaskValid(931, epoch));
        Assert.Equal(epoch, firstExit.TaskEpoch(931));
        Assert.Equal(0UL, secondExit.TaskEpoch(931));
        Assert.True(firstExit.CloseTask(931, epoch));
        Assert.Equal(0, firstExit.CloseGroup(930, firstGroup));
        Assert.Equal(0, secondExit.CloseGroup(930, secondGroup));
        Assert.False(firstExit.GroupValid(930, firstGroup));
        Assert.False(secondExit.GroupValid(930, secondGroup));
    }

    [Fact]
    public void DisposingOriginalTaskHandleKeepsRegisteredEpochValidUntilClose()
    {
        using var exit = new NativeExitCoordinator();
        using var process = new NativeProcess();
        process[NativeProcess.Field.TGID] = 950;
        var group = exit.RegisterGroup(950);
        Assert.NotEqual(0UL, group);
        using var task = new NativeTask(process, 951);
        var epoch = exit.RegisterTask(951, 950, group, task);
        Assert.NotEqual(0UL, epoch);

        task.Dispose();
        Assert.True(task.IsClosed);
        Assert.Equal(epoch, exit.TaskEpoch(951));
        Assert.True(exit.TaskValid(951, epoch));
        Assert.True(exit.CloseTask(951, epoch));
        Assert.False(exit.TaskValid(951, epoch));
        Assert.Equal(0, exit.CloseGroup(950, group));
        Assert.False(exit.GroupValid(950, group));
    }

    private static bool DrainSchedulerEvents(KernelScheduler scheduler)
    {
        var drain = typeof(KernelScheduler).GetMethod("DrainEvents", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(drain);
        return (bool)drain!.Invoke(scheduler, null)!;
    }
}
