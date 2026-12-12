#if FIBER_GUEST_AARCH64
using System.Buffers.Binary;
using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.Syscalls;
using Xunit;

namespace Fiberish.Tests.Snapshots;

public sealed class FutexRealtimeCheckpointTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void AbsoluteWaitCheckpointUsesClockSemantics(bool sleep, bool monotonic)
    {
        const ulong code = 0x10000, data = 0x20000;
        using var image = new MemoryStream();
        using (var source = Runtime())
        using (var scheduler = new KernelScheduler())
        {
            source.Memory.Layout = GuestAddressSpaceLayout.CreateCompat32(new ResourceLimit(8 * 1024 * 1024,
                8 * 1024 * 1024), new byte[24]).WithAArch64AddressLimit();
            Assert.Equal(code, source.Memory.Mmap(code, 4096, Protection.Read | Protection.Write | Protection.Exec,
                MapFlags.Fixed | MapFlags.Private | MapFlags.Anonymous, null, 0, "code", source.Engine));
            Assert.Equal(data, source.Memory.Mmap(data, 4096, Protection.Read | Protection.Write,
                MapFlags.Fixed | MapFlags.Private | MapFlags.Anonymous, null, 0, "data", source.Engine));
            Assert.True(source.Engine.CopyToUser(code, [1, 0, 0, 0xd4, 0, 0, 0, 0x14]));
            var pid = scheduler.AllocateTaskId();
            scheduler.SetInitPid(pid);
            var process = new Process(pid, source.Memory, source.Syscalls);
            scheduler.RegisterProcess(process);
            var task = new FiberTask(pid, process, source.Engine, scheduler) { OwnsCPU = false };
            source.Syscalls.RegisterEngine(task.CPU);
            source.Syscalls.RegisterTaskFileDescriptors(task);
            var deadline = SyscallManager.GetSleepClockNs(monotonic ? LinuxConstants.CLOCK_MONOTONIC : LinuxConstants.CLOCK_REALTIME) + 500_000_000L;
            var timespec = new byte[16];
            BinaryPrimitives.WriteInt64LittleEndian(timespec, deadline / 1_000_000_000L);
            BinaryPrimitives.WriteInt64LittleEndian(timespec.AsSpan(8), deadline % 1_000_000_000L);
            Assert.True(task.CPU.CopyToUser(data + 8, timespec));
            task.CPU.InstructionPointer = code;
            if (sleep)
            {
                task.CPU.WriteArmRegister(8, 115); // clock_nanosleep
                task.CPU.WriteArmRegister(0, (ulong)(monotonic ? LinuxConstants.CLOCK_MONOTONIC : LinuxConstants.CLOCK_REALTIME));
                task.CPU.WriteArmRegister(1, 1); // TIMER_ABSTIME
                task.CPU.WriteArmRegister(2, data + 8);
                task.CPU.WriteArmRegister(3, 0);
            }
            else
            {
                task.CPU.WriteArmRegister(8, 98);
                task.CPU.WriteArmRegister(0, data);
                task.CPU.WriteArmRegister(1, (ulong)(LinuxConstants.FUTEX_WAIT_BITSET | LinuxConstants.FUTEX_PRIVATE_FLAG |
                    (monotonic ? 0 : LinuxConstants.FUTEX_CLOCK_REALTIME)));
                task.CPU.WriteArmRegister(2, 0);
                task.CPU.WriteArmRegister(3, data + 8);
                task.CPU.WriteArmRegister(4, 0);
                task.CPU.WriteArmRegister(5, 1);
            }
            RunUntil(scheduler, () => task.Status == FiberTaskStatus.Waiting && task.PendingSyscall.HasValue);
            var snapshot = GuestProcessGraphCheckpoint.Capture(source, scheduler,
                file => file.TryGetGuestPath(out var path) ? path : throw new InvalidOperationException());
            var wait = Assert.Single(snapshot.Parked).Wait;
            Assert.Equal(deadline, monotonic ? wait.MonotonicDeadlineNs : wait.RealtimeDeadlineNs);
            snapshot.Write(image);
        }
        Thread.Sleep(600);
        using var target = Runtime();
        using var resumed = new KernelScheduler();
        resumed.RebaseGuestMonotonic(resumed.GuestMonotonicNanoseconds + 60_000_000_000L);
        image.Position = 0;
        using var restored = GuestProcessGraphCheckpoint.RestoreInto(GuestProcessGraphSnapshot.Read(image), target,
            resumed, target.Syscalls.ResolveFileSnapshotPath);
        var waiter = Assert.Single(restored.Tasks);
        RunUntil(resumed, () => waiter.PendingSyscall == null);
        Assert.Equal(sleep ? 0UL : unchecked((ulong)-(long)Errno.ETIMEDOUT), waiter.CPU.ReturnValue);
    }

    [Fact]
    public void GuestClockDomainsAreIsolatedPerScheduler()
    {
        using var first = new KernelScheduler();
        using var second = new KernelScheduler();
        var baseline = second.GuestMonotonicNanoseconds;
        first.RebaseGuestMonotonic(baseline + 42_000_000_000L);
        Assert.InRange(first.GuestMonotonicNanoseconds - second.GuestMonotonicNanoseconds,
            41_000_000_000L, 43_000_000_000L);
        Assert.InRange(second.GuestMonotonicNanoseconds - MonotonicClock.Nanoseconds, -1_000_000L, 1_000_000L);
        Assert.NotEqual(ProcFsManager.GenerateUptime(first), ProcFsManager.GenerateUptime(second));
    }

    private static void RunUntil(KernelScheduler scheduler, Func<bool> condition)
    {
        for (var i = 0; i < 50 && !condition(); i++)
            scheduler.Run(scheduler.CurrentTick + scheduler.CurrentRealTick + 25);
        Assert.True(condition());
    }

    private static KernelRuntime Runtime()
    {
        var runtime = KernelRuntime.BootstrapBare(false, null, null, initializeVdso: false);
        runtime.Engine.SelectArchitecture(GuestArchitecture.AArch64);
        runtime.Syscalls.MountRootHostfs(".");
        return runtime;
    }
}
#endif
