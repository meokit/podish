#if FIBER_NATIVE_KERNEL
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.X86.Native;
using Xunit;

namespace Fiberish.Tests.Core;

[Collection("BrowserSchedulerHost")]
public class NativeHostIoSchedulerTests
{
    [Fact(Timeout = 5000)]
    public void NativeHostIo_CompletionResumesOnSchedulerThread()
    {
        using var scheduler = new KernelScheduler();
        using var transport = new NativeHostIoTransport();
        using var queue = new HostIoQueue(transport);
        var process = TestRuntimeFactory.CreateProcess(900);
        scheduler.RegisterProcess(process);
        var task = new FiberTask(901, process, new MockEngine(), scheduler);

        var result = int.MinValue;
        var resumedOnSchedulerThread = false;

        async void Entry()
        {
            result = await queue.ExecuteAsync(task, HostIoOperation.Flush, 1, 0, default, default,
                nativeOperation: (_, _) => 0);
            resumedOnSchedulerThread = scheduler.IsSchedulerThread;
            task.Exited = true;
            task.Status = FiberTaskStatus.Terminated;
        }

        task.Continuation = Entry;
        scheduler.RegisterTask(task);
        scheduler.Run(1000);

        Assert.Equal(0, result);
        Assert.True(resumedOnSchedulerThread);
    }

    [Fact(Timeout = 5000)]
    public void NativeHostIo_SignalInterruptsWait_AndLateCompletionDoesNotDoubleResume()
    {
        using var scheduler = new KernelScheduler();
        using var transport = new NativeHostIoTransport();
        using var queue = new HostIoQueue(transport);
        var process = TestRuntimeFactory.CreateProcess(910);
        scheduler.RegisterProcess(process);
        var task = new FiberTask(911, process, new MockEngine(), scheduler);

        using var workerStarted = new ManualResetEventSlim(false);
        using var workerRelease = new ManualResetEventSlim(false);
        var result = int.MinValue;
        var resumed = 0;

        async void Entry()
        {
            result = await queue.ExecuteAsync(task, HostIoOperation.Read, 1, 0, default, new byte[1],
                nativeOperation: (_, _) =>
                {
                    workerStarted.Set();
                    // Post from the worker instead of racing a 1 ms timer against
                    // worker startup. The worker must exist before interruption.
                    scheduler.ScheduleFromAnyThread(() => task.PostSignal((int)Signal.SIGUSR1), task);
                    if (!workerRelease.Wait(3000)) return -(int)Errno.EIO;
                    return 0;
                });
            Interlocked.Increment(ref resumed);
            workerRelease.Set();
            task.Exited = true;
            task.Status = FiberTaskStatus.Terminated;
        }

        task.Continuation = Entry;
        scheduler.RegisterTask(task);
        scheduler.Run(1000);

        workerRelease.Set();
        transport.Drain();
        Assert.True(workerStarted.IsSet);
        Assert.Equal(-(int)Errno.ERESTARTSYS, result);
        Assert.Equal(1, Volatile.Read(ref resumed));
    }

    [Fact(Timeout = 5000)]
    public void NativeHostIo_TaskRetirementCancelsPendingWait()
    {
        using var scheduler = new KernelScheduler();
        using var transport = new NativeHostIoTransport();
        using var queue = new HostIoQueue(transport);
        var process = TestRuntimeFactory.CreateProcess(920);
        scheduler.RegisterProcess(process);
        var task = new FiberTask(921, process, new MockEngine(), scheduler);

        using var workerStarted = new ManualResetEventSlim(false);
        using var workerRelease = new ManualResetEventSlim(false);
        var resumed = 0;

        var awaiter = queue.ExecuteAsync(task, HostIoOperation.Read, 1, 0, default, new byte[1],
            nativeOperation: (_, _) =>
            {
                workerStarted.Set();
                if (!workerRelease.Wait(3000)) return -(int)Errno.EIO;
                return 0;
            }).GetAwaiter();

        awaiter.OnCompleted(() => Interlocked.Increment(ref resumed));
        Assert.True(workerStarted.Wait(1000), "Worker did not start in time.");

        scheduler.DetachTask(task);
        workerRelease.Set();
        transport.Drain();
        scheduler.Run(100);

        Assert.Equal(0, Volatile.Read(ref resumed));
    }

    private sealed class MockEngine : Engine
    {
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
            return 0;
        }

        public override void RegWrite(Reg reg, uint val)
        {
        }
    }
}
#endif
