#if FIBER_GUEST_AARCH64
using System.Buffers.Binary;
using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.Syscalls;
using Fiberish.VFS;
using Xunit;

namespace Fiberish.Tests.Snapshots;

public sealed class TimerFdCheckpointTests
{
    [Theory]
    [InlineData(LinuxConstants.CLOCK_MONOTONIC)]
    [InlineData(LinuxConstants.CLOCK_BOOTTIME)]
    [InlineData(LinuxConstants.CLOCK_BOOTTIME_ALARM)]
    public void ArmedTimerFdsRetainAliasesReadinessIntervalAndOrder(int absoluteClock)
    {
        const ulong code = 0x10000;
        using var image = new MemoryStream();
        int firstFd, aliasFd, secondFd;
        long absoluteDeadline = 0;
        using (var source = Runtime())
        using (var scheduler = new KernelScheduler())
        {
            source.Memory.Layout = GuestAddressSpaceLayout.CreateCompat32(new ResourceLimit(8 * 1024 * 1024,
                8 * 1024 * 1024), new byte[24]).WithAArch64AddressLimit();
            Assert.Equal(code, source.Memory.Mmap(code, 4096, Protection.Read | Protection.Write | Protection.Exec,
                MapFlags.Fixed | MapFlags.Private | MapFlags.Anonymous, null, 0, "code", source.Engine));
            Assert.Equal(0x20000UL, source.Memory.Mmap(0x20000, 4096, Protection.Read | Protection.Write,
                MapFlags.Fixed | MapFlags.Private | MapFlags.Anonymous, null, 0, "data", source.Engine));
            Assert.True(source.Engine.CopyToUser(code, [1, 0, 0, 0xd4, 0, 0, 0, 0x14]));
            var pid = scheduler.AllocateTaskId(); scheduler.SetInitPid(pid);
            var process = new Process(pid, source.Memory, source.Syscalls); scheduler.RegisterProcess(process);
            var task = new FiberTask(pid, process, source.Engine, scheduler) { OwnsCPU = false };
            source.Syscalls.RegisterEngine(task.CPU); source.Syscalls.RegisterTaskFileDescriptors(task);
            task.CPU.InstructionPointer = code + 4;
            LinuxFile MakeTimer(int clock = LinuxConstants.CLOCK_MONOTONIC)
            {
                var inode = new TimerFdInode(0, source.Syscalls.MemfdSuperBlock, clock);
                return new LinuxFile(new Dentry(FsName.FromString("timerfd"), inode, null,
                    source.Syscalls.MemfdSuperBlock), FileFlags.O_RDWR | FileFlags.O_NONBLOCK, source.Syscalls.AnonMount);
            }
            var first = MakeTimer(); var second = MakeTimer(absoluteClock);
            firstFd = source.Syscalls.AllocFD(first); first.Get(); aliasFd = source.Syscalls.AllocFD(first);
            secondFd = source.Syscalls.AllocFD(second);
            var timer1 = (TimerFdInode)first.OpenedInode!; var timer2 = (TimerFdInode)second.OpenedInode!;
            timer1.SetTime(task, 0, scheduler.GuestMonotonicMilliseconds + 5000, true);
            var absolute = GuestProcessGraphCheckpoint.Capture(source, scheduler,
                file => file.TryGetGuestPath(out var path) ? path : throw new InvalidOperationException());
            Assert.NotNull(Assert.Single(absolute.Files.AnonymousFiles.Where(x => x.ArmedTimerFd != null)).ArmedTimerFd!.MonotonicDeadlineMs);
            timer1.SetTime(task, 0, 10, false);
            // Advance only this fixture's wheel. Repeated scheduler.Run calls
            // would also execute the guest and charge setup time to the wheel.
            AdvanceUntil(scheduler, () => timer1.Poll(first, LinuxConstants.POLLIN) != 0);
            timer2.SetTime(task, 100, scheduler.GuestMonotonicMilliseconds + 500, true, true);
            Assert.Throws<NotSupportedException>(() => GuestProcessGraphCheckpoint.Capture(source, scheduler,
                file => file.TryGetGuestPath(out var path) ? path : throw new InvalidOperationException()));
            timer2.SetTime(task, 0, 0, false);
            var epoll = new EpollInode(0, source.Syscalls.MemfdSuperBlock, scheduler);
            var epollFile = new LinuxFile(new Dentry(FsName.FromString("epoll"), epoll, null,
                source.Syscalls.MemfdSuperBlock), FileFlags.O_RDWR, source.Syscalls.AnonMount);
            source.Syscalls.AllocFD(epollFile);
            Assert.Equal(0, epoll.Ctl(task, LinuxConstants.EPOLL_CTL_ADD, secondFd, second, LinuxConstants.EPOLLIN, 7));
            var sleep = new byte[16];
            BinaryPrimitives.WriteInt64LittleEndian(sleep, 1);
            Assert.True(task.CPU.CopyToUser(0x20000, sleep));
            task.CPU.InstructionPointer = code;
            task.CPU.WriteArmRegister(8, 101); // nanosleep
            task.CPU.WriteArmRegister(0, 0x20000);
            task.CPU.WriteArmRegister(1, 0);
            var interrupt = task.CPU.InterruptHandler!;
            task.CPU.InterruptHandler = (cpu, vector) =>
            {
                // Run rebases the wheel on the manually advanced tick. Arm the
                // periodic timers on this new axis immediately before nanosleep,
                // so setup time cannot add another expiration to the saved one.
                timer1.SetTime(task, 100, 300, false);
                absoluteDeadline = scheduler.GuestMonotonicMilliseconds + 500;
                timer2.SetTime(task, 100, absoluteDeadline, true);
                var result = interrupt(cpu, vector);
                scheduler.Running = false;
                return result;
            };
            try { scheduler.Run(scheduler.CurrentRealTick + 1000); }
            finally { task.CPU.InterruptHandler = interrupt; }
            Assert.Equal(FiberTaskStatus.Waiting, task.Status);
            Assert.True(task.PendingSyscall.HasValue);
            var snapshot = GuestProcessGraphCheckpoint.Capture(source, scheduler,
                file => file.TryGetGuestPath(out var path) ? path : throw new InvalidOperationException());
            var timers = snapshot.Files.AnonymousFiles.Where(x => x.ArmedTimerFd?.TimerDelay != null).Select(x => x.ArmedTimerFd!).ToArray();
            Assert.Equal(2, timers.Length);
            Assert.Single(timers.Where(x => x.MonotonicDeadlineMs.HasValue));
            Assert.Equal(absoluteDeadline, Assert.Single(timers.Where(x => x.MonotonicDeadlineMs.HasValue)).MonotonicDeadlineMs);
            Assert.Equal(2, Assert.Single(snapshot.Parked).TimerOrder);
            Assert.Equal(new[] { 0, 1 }, timers.Select(x => x.TimerOrder).Order());
            snapshot.Write(image);
        }
        image.Position = 0;
        var malformed = GuestProcessGraphSnapshot.Read(image);
        var badTimers = malformed.Files.AnonymousFiles.Where(x => x.ArmedTimerFd != null).Select(x => x.ArmedTimerFd!).ToArray();
        badTimers[1].TimerOrder = badTimers[0].TimerOrder;
        using (var badTarget = Runtime())
        using (var badScheduler = new KernelScheduler())
            Assert.Throws<InvalidDataException>(() => GuestProcessGraphCheckpoint.RestoreInto(malformed, badTarget,
                badScheduler, badTarget.Syscalls.ResolveFileSnapshotPath));
        using var target = Runtime(); using var resumed = new KernelScheduler();
        resumed.RebaseGuestMonotonic(resumed.GuestMonotonicNanoseconds + 60_000_000_000L);
        image.Position = 0;
        using var restored = GuestProcessGraphCheckpoint.RestoreInto(GuestProcessGraphSnapshot.Read(image), target,
            resumed, target.Syscalls.ResolveFileSnapshotPath);
        var taskRestored = Assert.Single(restored.Tasks);
        var firstFile = target.Syscalls.GetFD(firstFd, taskRestored)!;
        Assert.Same(firstFile, target.Syscalls.GetFD(aliasFd, taskRestored));
        var firstTimer = Assert.IsType<TimerFdInode>(firstFile.OpenedInode);
        var secondFile = target.Syscalls.GetFD(secondFd, taskRestored)!;
        var secondTimer = Assert.IsType<TimerFdInode>(secondFile.OpenedInode);
        Assert.Equal(absoluteDeadline, secondTimer.InspectCheckpointInventory(secondFile).AbsoluteDeadlineMs);
        var bytes = new byte[8];
        Assert.Equal(8, firstTimer.ReadToHost(null, firstFile, bytes, 0));
        Assert.Equal(1UL, BinaryPrimitives.ReadUInt64LittleEndian(bytes));
        Assert.Equal(-(int)Errno.EAGAIN, firstTimer.ReadToHost(null, firstFile, bytes, 0));
        firstTimer.GetTime(taskRestored, out var interval, out var remaining);
        Assert.Equal(100, interval); Assert.InRange(remaining, 1, 300);
        AdvanceUntil(resumed, () => firstTimer.Poll(firstFile, LinuxConstants.POLLIN) != 0);
        Assert.Equal(8, firstTimer.ReadToHost(null, firstFile, bytes, 0));
        Assert.True(BinaryPrimitives.ReadUInt64LittleEndian(bytes) >= 1);
        AdvanceUntil(resumed, () => secondTimer.Poll(secondFile, LinuxConstants.POLLIN) != 0);
        Assert.Equal(8, secondTimer.ReadToHost(null, secondFile, bytes, 0));
        Assert.Equal(1UL, BinaryPrimitives.ReadUInt64LittleEndian(bytes));
        AdvanceUntil(resumed, () => secondTimer.Poll(secondFile, LinuxConstants.POLLIN) != 0);
        Assert.Equal(8, secondTimer.ReadToHost(null, secondFile, bytes, 0));
        Assert.True(BinaryPrimitives.ReadUInt64LittleEndian(bytes) >= 1);
        // Finish the parked nanosleep without waiting a second on the host.
        if (taskRestored.CheckpointWaitTimer is { } sleepTimer)
            resumed.TimerSystem.Advance(sleepTimer.ExpirationTick + 1);
        resumed.Run(resumed.CurrentTick + resumed.CurrentRealTick + 10);
        Assert.Null(taskRestored.PendingSyscall);
    }

    private static void AdvanceUntil(KernelScheduler scheduler, Func<bool> condition)
    {
        for (var i = 0; i < 10 && !condition(); i++)
        {
            var next = scheduler.TimerSystem.GetNextIdleExpiration();
            Assert.NotNull(next);
            scheduler.TimerSystem.Advance(next.Value + 1);
        }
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
