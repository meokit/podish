using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.Syscalls;
using Xunit;

namespace Fiberish.Tests.Core;

public class KernelSchedulerSignalRoutingTests
{
    [Fact]
    public async Task QueuedHostSignalsWaitForOwnerBindingAndPreserveTheirTargets()
    {
        using var scheduler = new KernelScheduler();
        var runtime = new TestRuntimeFactory();
        using var engine = runtime.CreateEngine();
        var memory = runtime.CreateAddressSpace();
        var process = new Process(500, memory, new SyscallManager(engine, memory, 0));
        scheduler.RegisterProcess(process);
        var task = new FiberTask(500, process, engine, scheduler);
        var processSignal = (int)Signal.SIGUSR1;
        var taskSignal = (int)Signal.SIGUSR2;
        var processBit = 1UL << (processSignal - 1);
        var taskBit = 1UL << (taskSignal - 1);
        task.SignalMask = processBit | taskBit;
        var posted = new List<(int Signal, int Thread)>();
        task.SignalPosted += signal => posted.Add((signal, Environment.CurrentManagedThreadId));
        task.Continuation = () =>
        {
            task.Exited = true;
            task.Status = FiberTaskStatus.Terminated;
        };

        await Task.Run(() =>
        {
            scheduler.QueueProcessSignal(process.TGID, processSignal);
            scheduler.QueueTaskSignal(task, taskSignal);
        });
        Assert.Empty(posted);
        Assert.Equal(0, scheduler.OwnerThreadId);
        Assert.Equal(0UL, task.GetVisiblePendingSignals());

        var ownerThread = Environment.CurrentManagedThreadId;
        scheduler.Run();

        Assert.Equal([(processSignal, ownerThread), (taskSignal, ownerThread)], posted);
        Assert.Equal(processBit, process.PendingProcessSignals);
        Assert.Equal(taskBit, task.PendingSignals);
    }

    [Fact]
    public void SignalProcess_LeaderGone_FallsBackToAnotherThread()
    {
        var scheduler = new KernelScheduler();
        var runtime = new TestRuntimeFactory();
        var leaderEngine = runtime.CreateEngine();
        var vma = runtime.CreateAddressSpace();
        var sm = new SyscallManager(leaderEngine, vma, 0);
        var process = new Process(500, vma, sm)
        {
            PGID = 500,
            SID = 500
        };
        scheduler.RegisterProcess(process);

        var leader = new FiberTask(500, process, leaderEngine, scheduler);
        var workerEngine = runtime.CreateEngine();
        var worker = new FiberTask(501, process, workerEngine, scheduler);

        scheduler.DetachTask(leader);

        var delivered = scheduler.SignalProcess(process.TGID, (int)Signal.SIGUSR1);
        Assert.True(delivered);

        var sigMask = 1UL << ((int)Signal.SIGUSR1 - 1);
        Assert.True((process.PendingProcessSignals & sigMask) != 0);
        Assert.True((worker.GetVisiblePendingSignals() & sigMask) != 0);
        Assert.Equal((int)Signal.SIGUSR1, worker.InterruptingSignal);
    }
}
