#if FIBER_NATIVE_KERNEL && !PODISH_BROWSER_SYNC && FIBER_AARCH64_SMP
using System.Buffers.Binary;
using System.Diagnostics;
using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.Syscalls;
using Fiberish.VFS;
using Fiberish.X86.Native;
using Xunit;
using Process = Fiberish.Core.Process;

namespace Fiberish.Tests.Core;

public sealed class NativeCpuRenewalTests
{
    private const ulong Code = 0x100000;
    private const ulong Flag = 0x200000;
    private const uint PageSize = LinuxConstants.PageSize;
    private const long RequiredRenewals = 64;
    private const ulong FiniteIterations = 200_000;
    private static readonly byte[] FlagSet = [1, 0, 0, 0];

    [Fact]
    public void NativeSchedulerRenewsPureCpuLoopsUntilUrgentIngress()
    {
        using var memory = new MemoryRuntimeContext();
        using var firstCpu = new Engine(memory);
        using var secondCpu = new Engine(memory);
        using var scheduler = new KernelScheduler(2);
        var code = PollCode();
        var (_, first, second) = CreateSharedLoops(memory, scheduler, firstCpu, secondCpu, code, counter: 0);
        var ownerThread = Environment.CurrentManagedThreadId;
        var callbackThread = 0;
        var callbackCalls = 0;
        var bothLiveAtIngress = 0;
        var flagWritten = 0;
        var producerTimedOut = 0;
        var scheduled = 0;
        long renewalsAtIngress = 0;

        var producer = new Thread(() =>
        {
            var watch = Stopwatch.StartNew();
            while (scheduler.GuestRenewalAdvances < RequiredRenewals)
            {
                if (watch.Elapsed >= TimeSpan.FromSeconds(4))
                {
                    Volatile.Write(ref producerTimedOut, 1);
                    break;
                }
                Thread.SpinWait(64);
            }
            if (Interlocked.Exchange(ref scheduled, 1) != 0) return;
            scheduler.ScheduleFromAnyThread(() =>
            {
                callbackThread = Environment.CurrentManagedThreadId;
                ++callbackCalls;
                renewalsAtIngress = scheduler.GuestRenewalAdvances;
                bothLiveAtIngress = !first.Exited && !second.Exited &&
                                    first.Status != FiberTaskStatus.Terminated &&
                                    second.Status != FiberTaskStatus.Terminated ? 1 : 0;
                flagWritten = first.CPU.CopyToUser(Flag, FlagSet) ? 1 : 0;
            }, null, urgent: true);
        }) { IsBackground = true };

        producer.Start();
        try
        {
            scheduler.Run(5_000);
        }
        finally
        {
            Assert.True(producer.Join(TimeSpan.FromSeconds(5)));
        }

        Assert.Equal(0, Volatile.Read(ref producerTimedOut));
        Assert.Equal(1, callbackCalls);
        Assert.Equal(ownerThread, callbackThread);
        Assert.Equal(1, bothLiveAtIngress);
        Assert.Equal(1, flagWritten);
        Assert.True(renewalsAtIngress >= RequiredRenewals);
        Assert.True(scheduler.GuestRenewalAdvances >= RequiredRenewals);
        Assert.True(first.Exited);
        Assert.True(second.Exited);
        Assert.Equal(42, first.ExitStatus);
        Assert.Equal(42, second.ExitStatus);
    }

    [Fact]
    public void NativeSchedulerRenewalHonorsExplicitRunDeadline()
    {
        using var memory = new MemoryRuntimeContext();
        using var firstCpu = new Engine(memory);
        using var secondCpu = new Engine(memory);
        using var scheduler = new KernelScheduler(2);
        var code = PollCode();
        var (_, first, second) = CreateSharedLoops(memory, scheduler, firstCpu, secondCpu, code, counter: 0);
        const long Deadline = 250;
        Assert.True(scheduler.CurrentTick < Deadline);
        var finished = 0;
        var watchdogTimedOut = 0;
        var callbackCalls = 0;
        var flagWritten = 0;

        var watchdog = new Thread(() =>
        {
            var watch = Stopwatch.StartNew();
            while (Volatile.Read(ref finished) == 0)
            {
                if (watch.Elapsed >= TimeSpan.FromSeconds(3))
                {
                    Volatile.Write(ref watchdogTimedOut, 1);
                    scheduler.ScheduleFromAnyThread(() =>
                    {
                        ++callbackCalls;
                        flagWritten = first.CPU.CopyToUser(Flag, FlagSet) ? 1 : 0;
                    }, null, urgent: true);
                    return;
                }
                Thread.SpinWait(64);
            }
        }) { IsBackground = true };

        watchdog.Start();
        try
        {
            scheduler.Run(Deadline);
        }
        finally
        {
            Volatile.Write(ref finished, 1);
            Assert.True(watchdog.Join(TimeSpan.FromSeconds(4)));
        }

        Assert.Equal(0, Volatile.Read(ref watchdogTimedOut));
        Assert.True(scheduler.GuestRenewalAdvances > 0);
        Assert.True(scheduler.CurrentTick >= Deadline,
            $"CurrentTick {scheduler.CurrentTick} did not reach deadline {Deadline}");
        Assert.Equal(0, callbackCalls);
        Assert.Equal(0, flagWritten);
        Assert.False(first.Exited);
        Assert.False(second.Exited);

        Assert.True(first.CPU.CopyToUser(Flag, FlagSet));
        scheduler.Running = true;
        scheduler.Run(5_000);
        Assert.True(first.Exited);
        Assert.True(second.Exited);
        Assert.Equal(42, first.ExitStatus);
        Assert.Equal(42, second.ExitStatus);
    }

    [Fact]
    public void NativeSchedulerRenewalDoesNotEngageWithQueuedReadyWork()
    {
        using var memory = new MemoryRuntimeContext();
        using var firstCpu = new Engine(memory);
        using var secondCpu = new Engine(memory);
        using var thirdCpu = new Engine(memory);
        using var scheduler = new KernelScheduler(2);
        var code = FiniteCode();
        var (process, first, second) = CreateSharedLoops(memory, scheduler, firstCpu, secondCpu, code, FiniteIterations);
        thirdCpu.SelectArchitecture(GuestArchitecture.AArch64);
        var third = new FiberTask(202, process, thirdCpu, scheduler);
        process.Syscalls.RegisterEngine(thirdCpu);
        Assert.Equal(first.CPU.CurrentMmuIdentityInternal, third.CPU.CurrentMmuIdentityInternal);
        thirdCpu.InstructionPointer = Code;
        thirdCpu.WriteArmRegister(9, FiniteIterations);
        long renewalsAtFirstRetiring = -1;
        var retiringCaptured = 0;
        void CaptureRetiring(FiberTask _)
        {
            if (Interlocked.Exchange(ref retiringCaptured, 1) == 0)
                Interlocked.Exchange(ref renewalsAtFirstRetiring,
                    scheduler.GuestRenewalAdvances);
        }
        first.Retiring += CaptureRetiring;
        second.Retiring += CaptureRetiring;
        third.Retiring += CaptureRetiring;

        scheduler.Run(5_000);

        Assert.Equal(1, Volatile.Read(ref retiringCaptured));
        Assert.Equal(0L, Interlocked.Read(ref renewalsAtFirstRetiring));
        Assert.True(first.Exited);
        Assert.True(second.Exited);
        Assert.True(third.Exited);
        Assert.Equal(42, first.ExitStatus);
        Assert.Equal(42, second.ExitStatus);
        Assert.Equal(42, third.ExitStatus);
    }

    internal static (Fiberish.Core.Process Process, FiberTask First, FiberTask Second) CreateSharedLoops(
        MemoryRuntimeContext memory, KernelScheduler scheduler, Engine firstCpu, Engine secondCpu,
        byte[] code, ulong counter, int firstTid = 200)
    {
        firstCpu.SelectArchitecture(GuestArchitecture.AArch64);
        secondCpu.SelectArchitecture(GuestArchitecture.AArch64);
        var mm = new VMAManager(memory);
        var process = new Process(firstTid, mm, new SyscallManager(firstCpu, mm, 0));
        scheduler.RegisterProcess(process);
        var first = new FiberTask(firstTid, process, firstCpu, scheduler);
        var second = new FiberTask(firstTid + 1, process, secondCpu, scheduler);
        process.Syscalls.RegisterEngine(secondCpu);
        Assert.NotSame(first.CPU, second.CPU);
        Assert.Same(process.Mem, first.Process.Mem);
        Assert.Same(process.Mem, second.Process.Mem);
        Assert.True(first.CPU.CurrentMmuIdentityInternal != 0);
        Assert.Equal(first.CPU.CurrentMmuIdentityInternal, process.Mem.AddressSpaceIdentity);
        Assert.Equal(first.CPU.CurrentMmuIdentityInternal, second.CPU.CurrentMmuIdentityInternal);
        Assert.Equal((ulong)Code, mm.Mmap(Code, PageSize, Protection.Read | Protection.Write,
            MapFlags.Private | MapFlags.Anonymous | MapFlags.FixedNoReplace, null, 0, "[renewal-code]", firstCpu));
        Assert.True(firstCpu.CopyToUser(Code, code));
        Assert.Equal(0, ProcessAddressSpaceSync.Mprotect(mm, firstCpu, Code, PageSize,
            Protection.Read | Protection.Exec, process));
        Assert.Equal((ulong)Flag, mm.Mmap(Flag, PageSize, Protection.Read | Protection.Write,
            MapFlags.Private | MapFlags.Anonymous | MapFlags.FixedNoReplace, null, 0, "[renewal-flag]", firstCpu));
        Assert.True(firstCpu.CopyToUser(Flag, new byte[8]));
        firstCpu.InstructionPointer = Code;
        secondCpu.InstructionPointer = Code;
        firstCpu.WriteArmRegister(20, Flag);
        secondCpu.WriteArmRegister(20, Flag);
        if (counter != 0)
        {
            firstCpu.WriteArmRegister(9, counter);
            secondCpu.WriteArmRegister(9, counter);
        }
        return (process, first, second);
    }

    private static byte[] PollCode() => Words(
        0xb9400289, // ldr w9, [x20]
        0x34ffffe9, // cbz w9, back to ldr
        0xd2800540, // mov x0, #42
        0xd2800ba8, // mov x8, #93 (exit)
        0xd4000001  // svc #0
    );

    private static byte[] FiniteCode() => Words(
        0x9100058c, // add x12, x12, #1
        0xf1000529, // subs x9, x9, #1
        0x54ffffc1, // b.ne loop
        0xd2800540, // mov x0, #42
        0xd2800ba8, // mov x8, #93 (exit)
        0xd4000001  // svc #0
    );

    private static byte[] Words(params uint[] instructions)
    {
        var bytes = new byte[instructions.Length * sizeof(uint)];
        for (var index = 0; index < instructions.Length; ++index)
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(index * sizeof(uint)), instructions[index]);
        return bytes;
    }
}
#endif
