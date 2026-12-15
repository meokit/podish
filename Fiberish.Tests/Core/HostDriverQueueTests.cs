using System.Buffers.Binary;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.Syscalls;
using Fiberish.VFS;
using Fiberish.X86.Native;
using Xunit;
using DriverHost = Fiberish.Tests.Syscalls.SyscallTestEnv;

namespace Fiberish.Tests.Core;

[Collection("BrowserSchedulerHost")]
public sealed class HostDriverQueueTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "DrainEvents")]
    private static extern bool DrainEvents(KernelScheduler scheduler);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "TryDequeue")]
    private static extern bool TryDequeue(KernelScheduler scheduler, out FiberTask? task);

    private static void PrepareTask(DriverHost env)
    {
        Assert.True(TryDequeue(env.Scheduler, out var task));
        Assert.Same(env.Task, task);
    }

    // Default non-SMP builds target the production queue entry directly.
    private static bool TryQueue(DriverHost env, uint fd, uint request, ulong arg,
        out int result, out ValueTask<int> pending)
    {
        var file = env.Sm.GetFD((int)fd, env.Task);
        Assert.NotNull(file);
        var inode = file!.IoInode;
        Assert.NotNull(inode);
        return env.Scheduler.QueueHostDriverIoctl(env.Task, file, inode!, fd, request, arg,
            out result, out pending);
    }

    private static ValueTask<int> InvokeQueued(DriverHost env, uint fd, uint request, ulong arg)
    {
        Assert.True(TryQueue(env, fd, request, arg, out var result, out var pending));
        Assert.Equal(0, result);
        return pending;
    }

    private static (LinuxFile File, int Fd) OpenInode(DriverHost env, Inode inode, int ino)
    {
        inode.SuperBlock = env.Sb;
        inode.Type = InodeType.CharDev;
        inode.Ino = (uint)ino;
        inode.Mode = 0x1b6;
        var dentry = new Dentry(FsName.FromString($"host-driver-{ino}"), inode, null, env.Sb);
        var file = new LinuxFile(dentry, FileFlags.O_RDWR, env.Sm.AnonMount);
        return (file, env.Sm.AllocFD(file));
    }

    private static void PumpUntil(KernelScheduler scheduler, Func<bool> ready)
    {
        Assert.True(SpinWait.SpinUntil(() =>
        {
            DrainEvents(scheduler);
            return ready();
        }, Timeout), "Scheduler work did not settle in time.");
    }

    private static void SuspendPendingSyscall(FiberTask task, ValueTask<int> pending)
    {
        task.SyscallNr = 99;
        task.SyscallEip = 0x400000;
        task.Status = FiberTaskStatus.Waiting;
        task.ExecutionMode = TaskExecutionMode.WaitingAsyncSyscall;
        task.PendingSyscall = pending;
        task.ObservePendingSyscall(captureSchedulerContext: false);
    }

    [Fact]
    public async Task QueuedIoctl_SaturationIsDeterministicAndFifoCompletesAcceptedWork()
    {
        using var env = new DriverHost();
        PrepareTask(env);
        var driver = new DelayedDriver();
        var inode = new ControlledInode(driver);
        var (file, fd) = OpenInode(env, inode, 100);
        var baseline = file.ReferenceCount;
        var pending = new List<ValueTask<int>>();

        const int depth = 16;
        for (var i = 0; i < depth; i++)
        {
            var op = InvokeQueued(env, (uint)fd, (uint)(0x1000 + i), 0x1234_5678_9abc_def0UL + (ulong)i);
            Assert.False(op.IsCompleted, $"request {i} must be accepted and parked");
            pending.Add(op);
        }
        Assert.False(TryQueue(env, (uint)fd, 99, 99, out var rejectedResult, out _));
        Assert.Equal(-(int)Errno.EAGAIN, rejectedResult);
        Assert.Empty(driver.Calls);
        Assert.Equal(baseline + depth, file.ReferenceCount);

        // The queue pump starts only the head; the rest stay queued in FIFO order.
        Assert.True(DrainEvents(env.Scheduler));
        Assert.Single(driver.Calls);
        Assert.Equal(depth - 1, env.Scheduler.HostDriverQueuedOperations);
        Assert.Equal(1, env.Scheduler.HostDriverActiveOperations);
        Assert.Same(file, driver.Calls[0].File);
        Assert.Same(env.Task, driver.Calls[0].Task);
        Assert.Equal(0x1000u, driver.Calls[0].Request);
        Assert.Equal(0x1234_5678_9abc_def0UL, driver.Calls[0].Arg);

        for (var i = 0; i < depth; i++)
        {
            driver.Completions[i].SetResult(100 + i);
            var expectedCalls = Math.Min(i + 2, depth);
            PumpUntil(env.Scheduler, () => pending[i].IsCompleted && driver.Calls.Count == expectedCalls);
            Assert.Equal(100 + i, await pending[i]);
            Assert.Equal((uint)(0x1000 + i), driver.Calls[i].Request);
            Assert.Equal(0x1234_5678_9abc_def0UL + (ulong)i, driver.Calls[i].Arg);
        }

        PumpUntil(env.Scheduler, () =>
            env.Scheduler.HostDriverQueuedOperations == 0 && env.Scheduler.HostDriverActiveOperations == 0);
        Assert.Equal(depth, driver.Calls.Count);
        Assert.Equal(baseline, file.ReferenceCount);

        Assert.Equal(0, env.Invoke("SysClose", (uint)fd));
        Assert.Equal(0, file.ReferenceCount);
    }

    [Fact]
    public async Task QueuedIoctl_CloseAndFdReuseKeepPinnedFileAndValidateScalarAtStart()
    {
        using var env = new DriverHost();
        PrepareTask(env);
        Assert.True(env.Engine.CopyToUser(0x10000, [0x34, 0x12, 0x00, 0x00]));

        var first = new ReadGuestArgInode();
        var (firstFile, firstFd) = OpenInode(env, first, 110);
        var baseline = firstFile.ReferenceCount;
        var pending = InvokeQueued(env, (uint)firstFd, 0x8004_6201, 0x10000);
        Assert.False(pending.IsCompleted);
        Assert.Equal(baseline + 1, firstFile.ReferenceCount);

        // Close the descriptor before the queued driver starts, then reuse it.
        Assert.Equal(0, env.Invoke("SysClose", (uint)firstFd));
        Assert.Equal(1, firstFile.ReferenceCount);
        Assert.False(firstFile.IsClosed);
        var second = new ReadGuestArgInode();
        var (secondFile, secondFd) = OpenInode(env, second, 111);
        Assert.Equal(firstFd, secondFd);
        Assert.Same(secondFile, env.Sm.GetFD(secondFd, env.Task));

        // The queued call still targets the pinned original description and
        // validates the guest address scalar only when the driver runs.
        PumpUntil(env.Scheduler, () => pending.IsCompleted);
        Assert.Equal(0x1234, await pending);
        Assert.Single(first.Calls);
        Assert.Same(firstFile, first.Calls[0].File);
        Assert.Same(env.Task, first.Calls[0].Task);
        Assert.Equal(0x8004_6201u, first.Calls[0].Request);
        Assert.Equal(0x10000UL, first.Calls[0].Arg);
        Assert.Empty(second.Calls);
        Assert.True(firstFile.IsClosed);
        Assert.Equal(0, firstFile.ReferenceCount);
        Assert.Equal(baseline, secondFile.ReferenceCount);

        Assert.Equal(0, env.Invoke("SysClose", (uint)secondFd));
        Assert.Equal(0, secondFile.ReferenceCount);
    }

    [Fact]
    public void QueuedIoctl_TaskRetirementBeforeStartCancelsQueuedSideEffect()
    {
        using var env = new DriverHost();
        PrepareTask(env);
        var driver = new DelayedDriver();
        var inode = new ControlledInode(driver);
        var (file, fd) = OpenInode(env, inode, 120);
        var baseline = file.ReferenceCount;
        var pending = InvokeQueued(env, (uint)fd, 7, 8);
        Assert.False(pending.IsCompleted);
        SuspendPendingSyscall(env.Task, pending);
        Assert.Equal(baseline + 1, file.ReferenceCount);

        env.Task.OwnsCPU = false;
        env.Scheduler.DetachTask(env.Task);
        Assert.Equal(FiberTaskStatus.Terminated, env.Task.Status);
        Assert.Null(env.Task.PendingSyscall);
        PumpUntil(env.Scheduler, () =>
            env.Scheduler.HostDriverQueuedOperations == 0 && env.Scheduler.HostDriverActiveOperations == 0);
        Assert.Empty(driver.Calls);
        Assert.Equal(0u, env.Engine.RegRead(Reg.EAX));
        Assert.Equal(0, file.ReferenceCount);
        Assert.True(file.IsClosed);
    }

    [Fact]
    public void QueuedIoctl_TaskRetirementAfterStartReclaimsLateResultAndReleasesOnce()
    {
        using var env = new DriverHost();
        PrepareTask(env);
        var driver = new DelayedDriver();
        var inode = new ControlledInode(driver);
        var (file, fd) = OpenInode(env, inode, 130);
        var baseline = file.ReferenceCount;
        var pending = InvokeQueued(env, (uint)fd, 9, 10);
        SuspendPendingSyscall(env.Task, pending);
        Assert.True(DrainEvents(env.Scheduler));
        Assert.Single(driver.Calls);
        Assert.Equal(baseline + 1, file.ReferenceCount);

        env.Task.OwnsCPU = false;
        env.Scheduler.DetachTask(env.Task);
        Assert.Equal(FiberTaskStatus.Terminated, env.Task.Status);
        Assert.True(file.ReferenceCount == 1, "active driver holds its root until late reply");
        Assert.False(file.IsClosed);

        driver.Completions[0].SetResult(77);
        PumpUntil(env.Scheduler, () =>
            env.Scheduler.HostDriverActiveOperations == 0 &&
            env.Scheduler.HostDriverQueuedOperations == 0 &&
            file.ReferenceCount == 0);
        Assert.Single(driver.Calls);
        Assert.Equal(FiberTaskStatus.Terminated, env.Task.Status);
        Assert.Equal(0u, env.Engine.RegRead(Reg.EAX));
        Assert.True(file.IsClosed);
    }

    [Fact]
    public void QueuedIoctl_DriverExceptionMapsOnceThroughPendingSyscall()
    {
        using var env = new DriverHost();
        PrepareTask(env);
        var driver = new DelayedDriver();
        var inode = new ControlledInode(driver);
        var (file, fd) = OpenInode(env, inode, 140);
        var baseline = file.ReferenceCount;
        var pending = InvokeQueued(env, (uint)fd, 11, 12);
        SuspendPendingSyscall(env.Task, pending);
        Assert.True(DrainEvents(env.Scheduler));
        Assert.Single(driver.Calls);

        driver.Completions[0].SetException(new InvalidOperationException("delayed failure"));
        PumpUntil(env.Scheduler, () =>
            env.Task.PendingSyscall == null &&
            env.Scheduler.HostDriverActiveOperations == 0 &&
            file.ReferenceCount == baseline);
        Assert.Single(driver.Calls);
        Assert.Equal(unchecked((uint)-(int)Errno.EFAULT), env.Engine.RegRead(Reg.EAX));
        Assert.Equal(0, env.Invoke("SysClose", (uint)fd));
        Assert.Equal(0, file.ReferenceCount);
    }

    [Fact]
    public void QueuedIoctl_SynchronousDriverThrowMapsOnceAndReleasesRoots()
    {
        using var env = new DriverHost();
        PrepareTask(env);
        var inode = new ThrowingInode();
        var (file, fd) = OpenInode(env, inode, 145);
        var baseline = file.ReferenceCount;
        var pending = InvokeQueued(env, (uint)fd, 31, 32);
        SuspendPendingSyscall(env.Task, pending);
        Assert.True(DrainEvents(env.Scheduler));
        PumpUntil(env.Scheduler, () =>
            env.Task.PendingSyscall == null &&
            env.Scheduler.HostDriverActiveOperations == 0 &&
            env.Scheduler.HostDriverQueuedOperations == 0 &&
            file.ReferenceCount == baseline);
        Assert.Equal(1, inode.Calls);
        Assert.Equal(unchecked((uint)-(int)Errno.EFAULT), env.Engine.RegRead(Reg.EAX));
        Assert.Equal(0, env.Invoke("SysClose", (uint)fd));
        Assert.Equal(0, file.ReferenceCount);
        env.Scheduler.Dispose();
    }

    [Fact]
    public async Task QueuedIoctl_DisposeGuardRequiresDrainAndBalancesCounters()
    {
        using var env = new DriverHost();
        PrepareTask(env);
        var driver = new DelayedDriver();
        var inode = new ControlledInode(driver);
        var (file, fd) = OpenInode(env, inode, 160);
        var baseline = file.ReferenceCount;
        var first = InvokeQueued(env, (uint)fd, 15, 16);
        Assert.True(DrainEvents(env.Scheduler));
        Assert.Single(driver.Calls);
        var second = InvokeQueued(env, (uint)fd, 17, 18);
        Assert.False(second.IsCompleted);
        Assert.Equal(baseline + 2, file.ReferenceCount);

        // Pending host-driver work keeps the existing cooperative disposal guard.
        Assert.Throws<InvalidOperationException>(() => env.Scheduler.Dispose());
        Assert.Equal(1, env.Scheduler.HostDriverActiveOperations);
        Assert.Equal(1, env.Scheduler.HostDriverQueuedOperations);

        driver.Completions[0].SetResult(1);
        PumpUntil(env.Scheduler, () => driver.Calls.Count == 2);
        driver.Completions[1].SetResult(2);
        PumpUntil(env.Scheduler, () =>
            env.Scheduler.HostDriverActiveOperations == 0 &&
            env.Scheduler.HostDriverQueuedOperations == 0 &&
            file.ReferenceCount == baseline);
        Assert.Equal(2, driver.Calls.Count);
        Assert.Equal(1, await first);
        Assert.Equal(2, await second);
        Assert.Equal(0, env.Invoke("SysClose", (uint)fd));
        Assert.Equal(0, file.ReferenceCount);
        env.Scheduler.Dispose();
        Assert.Equal(0, env.Scheduler.HostDriverActiveOperations);
    }

    [Fact]
    public async Task QueuedIoctl_ShutdownCancelsQueuedAndReleasesLateActiveOnce()
    {
        using var env = new DriverHost();
        PrepareTask(env);
        var driver = new DelayedDriver();
        var inode = new ControlledInode(driver);
        var (file, fd) = OpenInode(env, inode, 165);
        var baseline = file.ReferenceCount;
        var first = InvokeQueued(env, (uint)fd, 23, 24);
        Assert.True(DrainEvents(env.Scheduler));
        Assert.Single(driver.Calls);
        var second = InvokeQueued(env, (uint)fd, 25, 26);
        Assert.False(second.IsCompleted);
        Assert.Equal(baseline + 2, file.ReferenceCount);

        env.Scheduler.ShutdownHostDriverQueue();

        Assert.Equal(-(int)Errno.EIO, await second);
        Assert.Equal(1, env.Scheduler.HostDriverActiveOperations);
        Assert.Equal(0, env.Scheduler.HostDriverQueuedOperations);
        Assert.True(file.ReferenceCount == baseline + 1, "active pin survives shutdown");
        Assert.False(TryQueue(env, (uint)fd, 27, 28, out var rejected, out _));
        Assert.Equal(-(int)Errno.EIO, rejected);
        Assert.Equal(baseline + 1, file.ReferenceCount);

        driver.Completions[0].SetResult(55);
        PumpUntil(env.Scheduler, () =>
            env.Scheduler.HostDriverActiveOperations == 0 &&
            env.Scheduler.HostDriverQueuedOperations == 0 &&
            file.ReferenceCount == baseline);
        Assert.Single(driver.Calls);
        Assert.Equal(55, await first);
        Assert.Equal(0, env.Invoke("SysClose", (uint)fd));
        Assert.Equal(0, file.ReferenceCount);
        env.Scheduler.Dispose();
    }

    [Fact]
    public void QueuedIoctl_CheckpointExcludesPendingOperations()
    {
        using var env = new DriverHost();
        PrepareTask(env);
        var driver = new DelayedDriver();
        var inode = new ControlledInode(driver);
        var (file, fd) = OpenInode(env, inode, 170);
        var baseline = file.ReferenceCount;
        var pending = InvokeQueued(env, (uint)fd, 21, 22);
        SuspendPendingSyscall(env.Task, pending);
        Assert.Throws<CheckpointNotQuiescentException>(() => env.Task.AssertCheckpointWaiting());
        Assert.Throws<CheckpointNotQuiescentException>(() => env.Scheduler.CaptureCheckpointRunQueues());

        Assert.True(DrainEvents(env.Scheduler));
        Assert.Single(driver.Calls);
        Assert.Throws<CheckpointNotQuiescentException>(() => env.Task.AssertCheckpointWaiting());
        Assert.Throws<CheckpointNotQuiescentException>(() => env.Scheduler.CaptureCheckpointRunQueues());

        driver.Completions[0].SetResult(0);
        PumpUntil(env.Scheduler, () =>
            env.Task.PendingSyscall == null &&
            env.Task.Status == FiberTaskStatus.Ready &&
            env.Scheduler.HostDriverActiveOperations == 0 &&
            file.ReferenceCount == baseline);
        env.Task.AssertCheckpointRunnable();
        Assert.Equal(0, env.Invoke("SysClose", (uint)fd));
        Assert.Equal(0, file.ReferenceCount);
    }

#if FIBER_AARCH64_SMP || FIBER_I386_SMP
    private const ulong SmpCode = 0x100000;
    private const ulong SmpData = 0x200000;
    private const uint SmpPageSize = LinuxConstants.PageSize;

    [Fact(Timeout = 15000)]
    public void QueuedIoctl_StalledDriverAllowsUnrelatedGuestCpuProgressAndDeliversOnce()
    {
        using var memory = new MemoryRuntimeContext();
        using var scheduler = new KernelScheduler(2);
        var driver = new DelayedDriver();
        using var driverStarted = new ManualResetEventSlim();
        using var unrelatedExited = new ManualResetEventSlim();
        uint callerCounter = uint.MaxValue;
        var callerExitCalls = 0;

        void ObserveCallerExit(FiberTask task)
        {
            var original = task.CPU.InterruptHandler!;
            task.CPU.InterruptHandler = (engine, vector) =>
            {
#if FIBER_AARCH64_SMP
                var isExit = engine.IsAArch64 && engine.ReadArmRegister(8) == 93;
#else
                var isExit = !engine.IsAArch64 && engine.RegRead(Reg.EAX) == X86SyscallNumbers.exit;
#endif
                if (isExit)
                {
                    ++callerExitCalls;
                    Span<byte> word = stackalloc byte[4];
                    if (engine.CopyFromUser(SmpData, word))
                        callerCounter = BinaryPrimitives.ReadUInt32LittleEndian(word);
                }
                return original(engine, vector);
            };
        }

        FiberTask caller;
        FiberTask unrelated;
#if FIBER_AARCH64_SMP
        caller = CreateSmpGuest(memory, scheduler, 300, SmpWords(
            0xd4000001, // svc #0: ioctl, result in x0
            0xd2a0040a, // movz x10, #0x20, lsl #16 (Data)
            0xb940014b, // ldr w11, [x10]
            0x1100056b, // add w11, w11, #1
            0xb900014b, // str w11, [x10]
            0xd2800ba8, // mov x8, #93 (exit)
            0xd4000001), // svc #0 -> exit(result)
            task =>
            {
                var sys = task.Process.Syscalls;
                var inode = new ControlledInode(driver) { SuperBlock = sys.MemfdSuperBlock, Type = InodeType.CharDev, Ino = 0x300, Mode = 0x1b6 };
                var file = new LinuxFile(new Dentry(FsName.FromString("host-smp"), inode, null, sys.MemfdSuperBlock), FileFlags.O_RDWR, sys.AnonMount);
                int fd = sys.AllocFD(file);
                task.CPU.WriteArmRegister(0, (ulong)fd);
                task.CPU.WriteArmRegister(1, 0x1234);
                task.CPU.WriteArmRegister(2, 0);
                task.CPU.WriteArmRegister(8, 29);
                ObserveCallerExit(task);
            });
        unrelated = CreateSmpGuest(memory, scheduler, 301, SmpWords(
            0x9100058c, // add x12, x12, #1
            0xf1000529, // subs x9, x9, #1
            0x54ffffc1, // b.ne loop
            0xd2800540, // mov x0, #42
            0xd2800ba8, // mov x8, #93
            0xd4000001), // svc #0
            task => task.CPU.WriteArmRegister(9, 0x40000));
#else
        caller = CreateSmpGuest(memory, scheduler, 300,
        [
            0xcd, 0x80,                         // int 0x80: ioctl, result in EAX
            0x89, 0xc6,                         // mov esi, eax
            0xb8, 0x00, 0x00, 0x20, 0x00,       // mov eax, Data
            0x8b, 0x18,                         // mov ebx, [eax]
            0x43,                               // inc ebx
            0x89, 0x18,                         // mov [eax], ebx
            0x89, 0xf3,                         // mov ebx, esi
            0xb8, 0x01, 0x00, 0x00, 0x00,       // mov eax, 1 (exit)
            0xcd, 0x80
        ], task =>
        {
            var sys = task.Process.Syscalls;
            var inode = new ControlledInode(driver) { SuperBlock = sys.MemfdSuperBlock, Type = InodeType.CharDev, Ino = 0x300, Mode = 0x1b6 };
            var file = new LinuxFile(new Dentry(FsName.FromString("host-smp"), inode, null, sys.MemfdSuperBlock), FileFlags.O_RDWR, sys.AnonMount);
            int fd = sys.AllocFD(file);
            task.CPU.RegWrite(Reg.EBX, (uint)fd);
            task.CPU.RegWrite(Reg.ECX, 0x1234);
            task.CPU.RegWrite(Reg.EDX, 0);
            task.CPU.RegWrite(Reg.EAX, X86SyscallNumbers.ioctl);
            ObserveCallerExit(task);
        });
        unrelated = CreateSmpGuest(memory, scheduler, 301,
        [
            0xb9, 0x00, 0x00, 0x04, 0x00, // mov ecx, 0x40000
            0x49,                         // dec ecx
            0x75, 0xfd,                   // jnz loop
            0xbb, 42, 0, 0, 0,            // mov ebx, 42
            0xb8, 1, 0, 0, 0,             // mov eax, 1
            0xcd, 0x80
        ], null);
#endif

        // Keep the unrelated guest unrunnable until the stalled driver starts.
        Assert.True(TryDequeue(scheduler, out var dequeued));
        Assert.Same(caller, dequeued);
        Assert.True(TryDequeue(scheduler, out dequeued));
        Assert.Same(unrelated, dequeued);
        Assert.False(caller.IsReadyQueued);
        Assert.False(unrelated.IsReadyQueued);
        unrelated.Retiring += _ => unrelatedExited.Set();
        scheduler.Schedule(caller);
        driver.Started = () =>
        {
            driverStarted.Set();
            scheduler.Schedule(unrelated);
        };

        Exception? watchdogError = null;
        var watchdog = new Thread(() =>
        {
            try
            {
                if (!driverStarted.Wait(Timeout))
                    throw new TimeoutException("Stalled driver did not start.");
                if (!unrelatedExited.Wait(Timeout))
                    throw new TimeoutException("Unrelated guest CPU did not exit while the driver was pending.");
            }
            catch (Exception error)
            {
                watchdogError = error;
            }
            finally
            {
                // Always release a started driver so a failed wait cannot
                // strand the caller or the test scheduler.
                driver.TryComplete(0, watchdogError == null ? 7 : -(int)Errno.EIO);
            }
        }) { IsBackground = true, Name = "HostDriverQueueWatchdog" };
        watchdog.Start();
        try
        {
            scheduler.Run(5_000);
        }
        finally
        {
            Assert.True(watchdog.Join(Timeout));
        }

        if (watchdogError != null)
        {
            scheduler.ShutdownHostDriverQueue();
            driver.TryComplete(0, -(int)Errno.EIO);
            for (var i = 0; i < 100 &&
                 (scheduler.HostDriverActiveOperations != 0 || scheduler.HostDriverQueuedOperations != 0); i++)
                DrainEvents(scheduler);
            ExceptionDispatchInfo.Capture(watchdogError).Throw();
        }
        PumpUntil(scheduler, () =>
            scheduler.HostDriverActiveOperations == 0 && scheduler.HostDriverQueuedOperations == 0);
        Assert.True(caller.Exited);
        Assert.True(unrelated.Exited);
        Assert.Equal(7, caller.ExitStatus);
        Assert.Equal(42, unrelated.ExitStatus);
        Assert.Equal(1, callerExitCalls);
        Assert.Equal(1u, callerCounter);
        Assert.Single(driver.Calls);
        Assert.Equal(0, scheduler.HostDriverActiveOperations);
        Assert.Equal(0, scheduler.HostDriverQueuedOperations);
    }

    private static byte[] SmpWords(params uint[] instructions)
    {
        var bytes = new byte[instructions.Length * sizeof(uint)];
        for (var i = 0; i < instructions.Length; ++i)
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * sizeof(uint)), instructions[i]);
        return bytes;
    }

    private static FiberTask CreateSmpGuest(MemoryRuntimeContext memory, KernelScheduler scheduler, int tid,
        byte[] code, Action<FiberTask>? configure)
    {
        var cpu = new Engine(memory);
        cpu.SelectArchitecture(
#if FIBER_AARCH64_SMP
            GuestArchitecture.AArch64
#else
            GuestArchitecture.I386
#endif
        );
        var mm = new VMAManager(memory);
        var sys = new SyscallManager(cpu, mm, 0);
        var process = new Process(tid, mm, sys);
        scheduler.RegisterProcess(process);
        var task = new FiberTask(tid, process, cpu, scheduler);
        Assert.Equal(SmpCode, mm.Mmap(SmpCode, SmpPageSize, Protection.Read | Protection.Write,
            MapFlags.Private | MapFlags.Anonymous | MapFlags.FixedNoReplace, null, 0, "[host-driver-code]", cpu));
        Assert.True(cpu.CopyToUser(SmpCode, code));
        Assert.Equal(0, ProcessAddressSpaceSync.Mprotect(mm, cpu, SmpCode, SmpPageSize,
            Protection.Read | Protection.Exec, process));
        Assert.Equal(SmpData, mm.Mmap(SmpData, SmpPageSize, Protection.Read | Protection.Write,
            MapFlags.Private | MapFlags.Anonymous | MapFlags.FixedNoReplace, null, 0, "[host-driver-data]", cpu));
        Assert.True(cpu.CopyToUser(SmpData, new byte[8]));
        cpu.InstructionPointer = SmpCode;
        configure?.Invoke(task);
        return task;
    }
#endif

    private sealed class ControlledInode : Inode, IAsyncIoctl
    {
        private readonly DelayedDriver _driver;
        internal ControlledInode(DelayedDriver driver) => _driver = driver;
        public override int Ioctl(LinuxFile file, FiberTask task, uint request, ulong arg) => -(int)Errno.ENOTTY;
        public ValueTask<int> IoctlAsync(LinuxFile file, FiberTask task, uint request, ulong arg) =>
            _driver.IoctlAsync(file, task, request, arg);
    }

    private sealed class DelayedDriver : IAsyncIoctl
    {
        internal readonly record struct Call(LinuxFile File, FiberTask Task, uint Request, ulong Arg);
        internal readonly List<Call> Calls = [];
        internal readonly List<TaskCompletionSource<int>> Completions = [];
        internal Action? Started { get; set; }

        public ValueTask<int> IoctlAsync(LinuxFile file, FiberTask task, uint request, ulong arg)
        {
            var completion = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (this)
            {
                Calls.Add(new Call(file, task, request, arg));
                Completions.Add(completion);
            }
            Started?.Invoke();
            return new ValueTask<int>(completion.Task);
        }

        internal bool TryComplete(int index, int result)
        {
            lock (this)
                return index < Completions.Count && Completions[index].TrySetResult(result);
        }
    }

    private sealed class ThrowingInode : Inode, IAsyncIoctl
    {
        internal int Calls;
        public override int Ioctl(LinuxFile file, FiberTask task, uint request, ulong arg) => -(int)Errno.ENOTTY;
        public ValueTask<int> IoctlAsync(LinuxFile file, FiberTask task, uint request, ulong arg)
        {
            Calls++;
            throw new InvalidOperationException("synchronous driver failure");
        }
    }

    private sealed class ReadGuestArgInode : Inode, IAsyncIoctl
    {
        internal readonly record struct Call(LinuxFile File, FiberTask Task, uint Request, ulong Arg);
        internal readonly List<Call> Calls = [];

        public override int Ioctl(LinuxFile file, FiberTask task, uint request, ulong arg) => -(int)Errno.ENOTTY;

        public ValueTask<int> IoctlAsync(LinuxFile file, FiberTask task, uint request, ulong arg)
        {
            Calls.Add(new Call(file, task, request, arg));
            Span<byte> word = stackalloc byte[4];
            if (arg == 0 || !task.CPU.CopyFromUser(arg, word))
                return ValueTask.FromResult(-(int)Errno.EFAULT);
            return ValueTask.FromResult(BinaryPrimitives.ReadInt32LittleEndian(word));
        }
    }
}
