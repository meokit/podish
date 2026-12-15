#if FIBER_AARCH64_SMP
using System.Buffers.Binary;
using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.Syscalls;
using Fiberish.VFS;
using Xunit;

namespace Fiberish.Tests.Core;

public sealed class KernelSchedulerUrgentIngressTests
{
    private const ulong Code = 0x100000;
    private const ulong Clock = 0x200000;
    private const uint PageSize = LinuxConstants.PageSize;

    [Theory]
    [InlineData(false)]
#if FIBER_GUEST_I386
    [InlineData(true)]
#endif
    public void UrgentIngressDuringWorkerSvcIsServicedOnceBeforeTheWorkerUsesItsSlice(bool mixedOwner)
    {
        using var memory = new MemoryRuntimeContext();
        using var scheduler = new KernelScheduler(2);
        using var workerEntered = new ManualResetEventSlim();
        using var ingressPosted = new ManualResetEventSlim();
        var ownerThread = Environment.CurrentManagedThreadId;
        var owner = mixedOwner
            ? CreateTask(memory, scheduler, 200, GuestArchitecture.I386,
                [0xb9, 0x00, 0x00, 0x04, 0x00, 0x49, 0x75, 0xfd, // mov ecx, #0x40000; dec ecx; jnz dec
                 0xbb, 42, 0, 0, 0, 0xb8, 1, 0, 0, 0, 0xcd, 0x80])
            : CreateTask(memory, scheduler, 200, GuestArchitecture.AArch64, Words(
                0x9100058c, 0xf1000529, 0x54ffffc1, // add x12,x12,#1; subs x9,x9,#1; b.ne loop
                0xd2800540, 0xd2800ba8, 0xd4000001)); // exit(42)
        if (!mixedOwner) owner.CPU.WriteArmRegister(9, 0x40000);

        var worker = CreateTask(memory, scheduler, 201, GuestArchitecture.AArch64, Words(
            0xd2800e28, 0xd4000001, // clock_gettime(CLOCK_MONOTONIC, Clock)
            0x9100058c, 0xf1000529, 0x54ffffc1, // add x12,x12,#1; subs x9,x9,#1; b.ne loop
            0xf940002a, 0xb100055f, // ldr x10,[x1]; cmn x10,#1
            0xd28002e0, 0x54000040, 0xd2800c60, // exit status 23 if sentinel survived, else 99
            0xd2800ba8, 0xd4000001));
        Map(worker, Clock);
        Assert.True(worker.CPU.CopyToUser(Clock, new byte[16]));
        worker.CPU.WriteArmRegister(0, 1);
        worker.CPU.WriteArmRegister(1, Clock);
        worker.CPU.WriteArmRegister(9, 0x40000);

        var workerSvcCalls = 0;
        var ingressCalls = 0;
        var callbackSawCompletedSvc = false;
        var producerSawWorker = false;
        var progressAtIngress = ulong.MaxValue;
        var pcAtIngress = ulong.MaxValue;
        worker.Process.Syscalls.ParallelSyscallDispatching = (_, operation) =>
        {
            if (operation != X86SyscallNumbers.clock_gettime64) return;
            Interlocked.Increment(ref workerSvcCalls);
            workerEntered.Set();
            if (!ingressPosted.Wait(TimeSpan.FromSeconds(3)))
                throw new TimeoutException("The external producer did not publish urgent ingress.");
        };
        var producer = new Thread(() =>
        {
            producerSawWorker = workerEntered.Wait(TimeSpan.FromSeconds(3));
            if (producerSawWorker)
                scheduler.ScheduleFromAnyThread(() =>
                {
                    Assert.Equal(ownerThread, Environment.CurrentManagedThreadId);
                    ++ingressCalls;
                    progressAtIngress = worker.CPU.ReadArmRegister(12);
                    pcAtIngress = worker.CPU.InstructionPointer;
                    callbackSawCompletedSvc = worker.CPU.ReadArmRegister(0) == 0;
                    // A repeated clock_gettime, including one replayed on the
                    // owner, would overwrite this impossible clock value.
                    Span<byte> sentinel = stackalloc byte[sizeof(long)];
                    BinaryPrimitives.WriteInt64LittleEndian(sentinel, -1);
                    Assert.True(worker.CPU.CopyToUser(Clock, sentinel));
                }, null, urgent: true);
            ingressPosted.Set();
        }) { IsBackground = true };
        producer.Start();
        try
        {
            scheduler.Run(5_000);
        }
        finally
        {
            ingressPosted.Set();
            Assert.True(producer.Join(TimeSpan.FromSeconds(4)));
        }

        Assert.True(producerSawWorker);
        Assert.Equal(1, workerSvcCalls);
        Assert.Equal(1, ingressCalls);
        Assert.True(callbackSawCompletedSvc);
        Assert.InRange(pcAtIngress, Code + 8, Code + 16);
        Assert.True(progressAtIngress < 4096,
            $"The worker ran {progressAtIngress} loop iterations before servicing queued urgent work.");
#if !FIBER_I386_SMP
        if (mixedOwner)
        {
            Assert.Equal(0, owner.LastVirtualCpu);
            Assert.Equal(ownerThread, owner.LastGuestHostThreadId);
        }
#endif
        Assert.True(owner.Exited);
        Assert.True(worker.Exited);
        Assert.Equal(42, owner.ExitStatus);
        Assert.Equal(23, worker.ExitStatus);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExternalSigcontResumesAStoppedGuestWithDefaultDisposition(bool processDirected)
    {
        using var memory = new MemoryRuntimeContext();
        using var scheduler = new KernelScheduler(2);
        using var stopped = new ManualResetEventSlim();
        var task = CreateTask(memory, scheduler, 200, GuestArchitecture.AArch64,
            Words(0xd28002e0, 0xd2800ba8, 0xd4000001)); // exit(23)
        var currentThread = Environment.CurrentManagedThreadId;
        var continueThread = 0;
        var initiallyStopped = false;
        task.Process.StateChangeEvent.Register(() =>
        {
            initiallyStopped = task.Process.State == ProcessState.Stopped &&
                               task.Process.StopSignal == (int)Signal.SIGSTOP &&
                               task.CPU.InstructionPointer == Code;
            stopped.Set();
        }, scheduler);
        task.SignalPosted += signal =>
        {
            if (signal == (int)Signal.SIGCONT) continueThread = Environment.CurrentManagedThreadId;
        };
        scheduler.QueueTaskSignal(task, (int)Signal.SIGSTOP);

        var producer = new Thread(() =>
        {
            if (!stopped.Wait(TimeSpan.FromSeconds(3))) return;
            if (processDirected)
                scheduler.QueueProcessSignal(task.Process.TGID, (int)Signal.SIGCONT);
            else
                scheduler.SignalTaskFromAnyThread(task, (int)Signal.SIGCONT);
        }) { IsBackground = true };
        producer.Start();
        try
        {
            scheduler.Run(5_000);
        }
        finally
        {
            Assert.True(producer.Join(TimeSpan.FromSeconds(4)));
        }

        Assert.True(initiallyStopped);
        Assert.Equal(currentThread, continueThread);
        Assert.True(task.Exited);
        Assert.Equal(23, task.ExitStatus);
    }

    private static byte[] Words(params uint[] instructions)
    {
        var bytes = new byte[instructions.Length * sizeof(uint)];
        for (var index = 0; index < instructions.Length; ++index)
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(index * sizeof(uint)), instructions[index]);
        return bytes;
    }

    private static FiberTask CreateTask(MemoryRuntimeContext memory, KernelScheduler scheduler, int tid,
        GuestArchitecture architecture, byte[] code)
    {
        var cpu = new Engine(memory);
        cpu.SelectArchitecture(architecture);
        var mm = new VMAManager(memory);
        var process = new Process(tid, mm, new SyscallManager(cpu, mm, 0));
        scheduler.RegisterProcess(process);
        var task = new FiberTask(tid, process, cpu, scheduler);
        Map(task, Code);
        Assert.True(cpu.CopyToUser(Code, code));
        Assert.Equal(0, ProcessAddressSpaceSync.Mprotect(mm, cpu, Code, PageSize,
            Protection.Read | Protection.Exec, process));
        cpu.InstructionPointer = Code;
        return task;
    }

    private static void Map(FiberTask task, ulong address) =>
        Assert.Equal(address, task.Process.Mem.Mmap(address, PageSize, Protection.Read | Protection.Write,
            MapFlags.Private | MapFlags.Anonymous | MapFlags.FixedNoReplace, null, 0, "[urgent-ingress]", task.CPU));
}
#endif
