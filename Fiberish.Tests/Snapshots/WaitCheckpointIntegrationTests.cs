using Fiberish.Core;
using Fiberish.Core.Net;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.Syscalls;
using Fiberish.VFS;
using Xunit;

namespace Fiberish.Tests.Snapshots;

#if FIBER_GUEST_AARCH64
public sealed class WaitCheckpointIntegrationTests
{
    private const ulong Code = 0x10000, Data = 0x20000;
    private const int Page = LinuxConstants.PageSize;
    private const uint WaitMask = 4;

    [Fact]
    public void TimerInventoryDistinguishesUnknownMissingAndDueCallbacks()
    {
        using var scheduler = new KernelScheduler();
        var unknown = scheduler.ScheduleTimer(1000, DiagnosticTimerCallback);
        var error = Assert.Throws<CheckpointNotQuiescentException>(() =>
            scheduler.CaptureCheckpointTimers([], scheduler.CheckpointTimerNow));
        Assert.Contains("unknown=1", error.Message);
        Assert.Contains(nameof(DiagnosticTimerCallback), error.Message);
        error = Assert.Throws<CheckpointNotQuiescentException>(() =>
            scheduler.CaptureCheckpointTimers([unknown], unknown.ExpirationTick));
        Assert.Contains("due=1", error.Message);
        unknown.Cancel();
        error = Assert.Throws<CheckpointNotQuiescentException>(() =>
            scheduler.CaptureCheckpointTimers([unknown], 0));
        Assert.Contains("missing=1", error.Message);
    }

    private static void DiagnosticTimerCallback() { }

    [Fact]
    public void CompletedFutexWaitReportsItsQueuedCompletionState()
    {
        using var runtime = CreateRuntime();
        using var scheduler = new KernelScheduler();
        var task = StartGuest(runtime, scheduler);
        task.Process.Name = "diagnostic";
        MapAnonymous(runtime, Data, Protection.Read | Protection.Write);
        WaitOnFutex(task, Data, shared: false);
        RunUntil(scheduler, () => Parked(task));
        Assert.Equal(1, task.Process.Syscalls.Futex.Wake(FutexKey.Private(task.Process.Mem, Data, 0), 1, WaitMask));
        var inode = new InotifyInode(1, runtime.Syscalls.MemfdSuperBlock);
        var fd = runtime.Syscalls.AllocFD(new LinuxFile(new Dentry("inotify", inode, null, runtime.Syscalls.MemfdSuperBlock),
            FileFlags.O_RDONLY, runtime.Syscalls.AnonMount));
        // Probe the normalized read diagnostic independently of the completed
        // futex operation used to force this capture race.
        task.SyscallNr = X86SyscallNumbers.read;
        task.SyscallArg1 = (uint)fd;
        // The outer wait-state guard normally catches an already queued wake;
        // this probes the race where it completes just after that guard.
        var source = typeof(FiberTask).GetField("_simpleSyscallWait",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(task)!;
        var capture = source.GetType().GetMethod("Capture", System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.NonPublic)!;
        Func<FutexKey, CheckpointFutexKey> key = _ => throw new InvalidOperationException();
        var invocation = Assert.Throws<System.Reflection.TargetInvocationException>(() => capture.Invoke(source, [key, null]));
        var error = Assert.IsType<CheckpointNotQuiescentException>(invocation.InnerException);
        Assert.Contains($"pid={task.PID}", error.Message);
        Assert.Contains($"tid={task.TID}", error.Message);
        Assert.Contains("comm=diagnostic", error.Message);
        Assert.Contains("kind=futex", error.Message);
        Assert.Contains("active=False", error.Message);
        Assert.Contains("operationState=1", error.Message);
        Assert.Contains("wakeReason=Event", error.Message);
        Assert.Contains($"ioFd={fd}", error.Message);
        Assert.Contains("openedInode=InotifyInode", error.Message);
        Assert.Contains("ioInode=InotifyInode", error.Message);
        task.SyscallNr = X86SyscallNumbers.futex;
        task.SyscallArg1 = (uint)Data;
        RunUntil(scheduler, () => task.PendingSyscall == null);
        Assert.Equal(0UL, task.CPU.ReturnValue);
    }

    [Fact]
    public void TimerFdClosesOnlyAfterLastDescriptionAndIgnoresRetiredCallback()
    {
        using var runtime = CreateRuntime();
        using var scheduler = new KernelScheduler();
        var task = StartGuest(runtime, scheduler);
        var inode = new TimerFdInode(1, runtime.Syscalls.MemfdSuperBlock);
        var dentry = new Dentry("timerfd", inode, null, runtime.Syscalls.MemfdSuperBlock);
        var first = new LinuxFile(dentry, FileFlags.O_RDWR, runtime.Syscalls.AnonMount);
        var second = new LinuxFile(dentry, FileFlags.O_RDWR, runtime.Syscalls.AnonMount);
        first.Get(); // A duplicate descriptor shares the same description.
        inode.SetTime(task, 200, 5000, false);
        var state = inode.CaptureCheckpoint();
        var timer = Assert.IsType<Fiberish.Core.Timer>(inode.CaptureCheckpointTimer(state, scheduler));
        var stale = Assert.IsType<Action>(timer.Callback);
        first.Close();
        first.Close();
        Assert.False(timer.Canceled);
        Assert.True(inode.CheckpointIsArmed);
        second.Close();
        Assert.True(timer.Canceled);
        Assert.False(inode.CheckpointIsArmed);
        stale(); // A callback already dispatched before close cannot resurrect it.
        Assert.False(inode.CheckpointIsArmed);
        Assert.Empty(scheduler.CaptureCheckpointTimers([], scheduler.CheckpointTimerNow));
    }

    [Fact]
    public void RequeuedFutexWaitersResumeInOrderWithoutRepeatingTheCompare()
    {
        using var image = new MemoryStream();
        int firstTid, secondTid;
        using (var source = CreateRuntime())
        using (var scheduler = new KernelScheduler())
        {
            var first = StartGuest(source, scheduler);
            var second = new FiberTask(scheduler.AllocateTaskId(), first.Process, first.CPU.Clone(true), scheduler);
            source.Syscalls.InheritTaskFileDescriptors(first, second, true);
            source.Syscalls.RegisterEngine(second.CPU);
            firstTid = first.TID;
            secondTid = second.TID;
            MapAnonymous(source, Data, Protection.Read | Protection.Write);
            WaitOnFutex(first, Data, shared: false);
            WaitOnFutex(second, Data, shared: false);
            RunUntil(scheduler, () => Parked(first) && Parked(second));

            var originalKey = FutexKey.Private(source.Memory, Data, 0);
            var newKey = FutexKey.Private(source.Memory, Data, 4);
            Assert.Equal(2, source.Syscalls.Futex.Requeue(originalKey, newKey, 2));
            Assert.True(source.Engine.CopyToUser(Data, [7, 0, 0, 0]));

            var unrelatedTimer = scheduler.ScheduleTimer(10000, () => throw new InvalidOperationException());
            Assert.Throws<CheckpointNotQuiescentException>(() => Capture(source, scheduler));
            unrelatedTimer.Cancel();
            Capture(source, scheduler).Write(image);
        }

        using var target = CreateRuntime();
        using var resumed = new KernelScheduler();
        image.Position = 0;
        using var restored = GuestProcessGraphCheckpoint.RestoreInto(GuestProcessGraphSnapshot.Read(image),
            target, resumed, target.Syscalls.ResolveFileSnapshotPath);
        var firstRestored = restored.Tasks.Single(task => task.TID == firstTid);
        var secondRestored = restored.Tasks.Single(task => task.TID == secondTid);
        var key = FutexKey.Private(target.Memory, Data, 4);
        Assert.True(Parked(firstRestored));
        Assert.True(Parked(secondRestored));
        Assert.False(firstRestored.IsReadyQueued);
        Assert.False(secondRestored.IsReadyQueued);
        Assert.Equal(2, Capture(target, resumed).Parked.Count);
        Assert.Equal(0, target.Syscalls.Futex.Wake(FutexKey.Private(target.Memory, Data, 0), 2));
        Assert.Equal(0, target.Syscalls.Futex.Wake(key, 2, WaitMask << 1));
        Assert.Equal(1, target.Syscalls.Futex.Wake(key, 1, WaitMask));
        Assert.Throws<CheckpointNotQuiescentException>(() => Capture(target, resumed));
        RunUntil(resumed, () => firstRestored.PendingSyscall == null);
        Assert.Equal(0UL, firstRestored.CPU.ReturnValue);
        Assert.True(Parked(secondRestored));
        Assert.Equal(1, target.Syscalls.Futex.Wake(key, 1, WaitMask));
        RunUntil(resumed, () => secondRestored.PendingSyscall == null);
        Assert.Equal(0UL, secondRestored.CPU.ReturnValue);
        Assert.Equal(0, target.Syscalls.Futex.Wake(key, 1, WaitMask));
    }

    [Fact]
    public void EpollWaitRestoresAndWakesOnEventFd()
    {
        using var image = new MemoryStream();
        int epollFd, eventFd;
        using (var source = CreateRuntime())
        using (var scheduler = new KernelScheduler())
        {
            var task = StartGuest(source, scheduler);
            MapAnonymous(source, Data, Protection.Read | Protection.Write);
            var eventInode = new EventFdInode(1, source.Syscalls.MemfdSuperBlock, scheduler, 0, FileFlags.O_RDWR);
            var eventFile = new LinuxFile(new Dentry(FsName.FromString("eventfd"), eventInode, null,
                source.Syscalls.MemfdSuperBlock), FileFlags.O_RDWR | FileFlags.O_NONBLOCK, source.Syscalls.AnonMount);
            eventFd = source.Syscalls.AllocFD(eventFile);
            var epoll = new EpollInode(2, source.Syscalls.MemfdSuperBlock, scheduler);
            var epollFile = new LinuxFile(new Dentry(FsName.FromString("epoll"), epoll, null,
                source.Syscalls.MemfdSuperBlock), FileFlags.O_RDWR, source.Syscalls.AnonMount);
            epollFd = source.Syscalls.AllocFD(epollFile);
            Assert.Equal(0, epoll.Ctl(task, LinuxConstants.EPOLL_CTL_ADD, eventFd, eventFile,
                LinuxConstants.EPOLLIN, 0x12345678));
            task.CPU.InstructionPointer = Code;
            task.CPU.WriteArmRegister(8, 22); // epoll_pwait
            task.CPU.WriteArmRegister(0, (ulong)epollFd);
            task.CPU.WriteArmRegister(1, Data);
            task.CPU.WriteArmRegister(2, 1);
            task.CPU.WriteArmRegister(3, unchecked((ulong)-1L));
            task.CPU.WriteArmRegister(4, 0);
            task.CPU.WriteArmRegister(5, 0);
            RunUntil(scheduler, () => Parked(task));
            Capture(source, scheduler).Write(image);
        }
        using var target = CreateRuntime();
        using var resumed = new KernelScheduler();
        image.Position = 0;
        var snapshot = GuestProcessGraphSnapshot.Read(image);
        Assert.Equal("epoll", Assert.Single(snapshot.Parked).Wait.Kind);
        using var restored = GuestProcessGraphCheckpoint.RestoreInto(snapshot, target, resumed,
            target.Syscalls.ResolveFileSnapshotPath);
        var taskRestored = Assert.Single(restored.Tasks);
        Assert.True(Parked(taskRestored));
        var file = target.Syscalls.GetFD(eventFd, taskRestored)!;
        var eventFdInode = Assert.IsType<EventFdInode>(file.OpenedInode);
        Assert.Equal(8, eventFdInode.WriteFromHost(null, file, [1, 0, 0, 0, 0, 0, 0, 0], 0));
        RunUntil(resumed, () => taskRestored.PendingSyscall == null);
        Assert.Equal(1UL, taskRestored.CPU.ReturnValue);
        Span<byte> data = stackalloc byte[16];
        Assert.True(taskRestored.CPU.CopyFromUser(Data, data));
        Assert.Equal((uint)LinuxConstants.EPOLLIN, System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(data));
        Assert.Equal(0x12345678UL, System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(data[8..]));
    }

    [Fact]
    public void TimedMaskedEpollWaitRestoresDeadlineAndOriginalMask()
    {
        using var image = new MemoryStream();
        const ulong originalMask = (1UL << 9) | (1UL << 14);
        using (var source = CreateRuntime())
        using (var scheduler = new KernelScheduler())
        {
            var task = StartGuest(source, scheduler);
            MapAnonymous(source, Data, Protection.Read | Protection.Write);
            MapAnonymous(source, Data + Page, Protection.Read | Protection.Write);
            MapAnonymous(source, Data + 2 * Page, Protection.Read | Protection.Write);
            task.CPU.StackPointer = Data + 3 * Page;
            var epoll = new EpollInode(2, source.Syscalls.MemfdSuperBlock, scheduler);
            var epollFile = new LinuxFile(new Dentry(FsName.FromString("epoll"), epoll, null,
                source.Syscalls.MemfdSuperBlock), FileFlags.O_RDWR, source.Syscalls.AnonMount);
            var epollFd = source.Syscalls.AllocFD(epollFile);
            task.Process.SignalActions[(int)Signal.SIGUSR1] = new SigAction { Handler = Code + 4 };
            task.SignalMask = originalMask;
            Assert.True(task.CPU.CopyToUser(Data + 64, new byte[8]));
            task.CPU.InstructionPointer = Code;
            task.CPU.WriteArmRegister(8, 22); // epoll_pwait
            task.CPU.WriteArmRegister(0, (ulong)epollFd);
            task.CPU.WriteArmRegister(1, Data);
            task.CPU.WriteArmRegister(2, 1);
            task.CPU.WriteArmRegister(3, 750);
            task.CPU.WriteArmRegister(4, Data + 64);
            task.CPU.WriteArmRegister(5, 8);
            RunUntil(scheduler, () => Parked(task));
            Assert.Equal(0UL, task.SignalMask);
            Capture(source, scheduler).Write(image);
        }
        using var target = CreateRuntime();
        using var resumed = new KernelScheduler();
        image.Position = 0;
        var snapshot = GuestProcessGraphSnapshot.Read(image);
        var wait = Assert.Single(snapshot.Parked);
        Assert.True(wait.Wait.FileTimed);
        var remaining = Assert.IsType<long>(wait.TimerDelay);
        Assert.InRange(remaining, 1, 749);
        using var restored = GuestProcessGraphCheckpoint.RestoreInto(snapshot, target, resumed,
            target.Syscalls.ResolveFileSnapshotPath);
        var taskRestored = Assert.Single(restored.Tasks);
        Assert.Equal(0UL, taskRestored.SignalMask);
        resumed.Run(resumed.CurrentTick + resumed.CurrentRealTick + remaining + 100);
        Assert.Null(taskRestored.PendingSyscall);
        Assert.Equal(0UL, taskRestored.CPU.ReturnValue);
        Assert.Equal(originalMask, taskRestored.SignalMask);

        using var signalTarget = CreateRuntime();
        using var signalScheduler = new KernelScheduler();
        image.Position = 0;
        using var signalRestored = GuestProcessGraphCheckpoint.RestoreInto(GuestProcessGraphSnapshot.Read(image),
            signalTarget, signalScheduler, signalTarget.Syscalls.ResolveFileSnapshotPath);
        var interrupted = Assert.Single(signalRestored.Tasks);
        interrupted.PostSignal((int)Signal.SIGUSR1);
        RunUntil(signalScheduler, () => interrupted.PendingSyscall == null);
        Span<byte> savedResult = stackalloc byte[8];
        Assert.True(interrupted.CPU.CopyFromUser(interrupted.CPU.StackPointer + 312, savedResult));
        Assert.Equal(unchecked((ulong)-(long)Errno.EINTR), System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(savedResult));
        Span<byte> savedMask = stackalloc byte[8];
        Assert.True(interrupted.CPU.CopyFromUser(interrupted.CPU.StackPointer + 168, savedMask));
        Assert.Equal(originalMask, System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(savedMask));
    }

    [Fact]
    public void PpollRestoresDuplicateDescriptorsAndRevents()
    {
        using var image = new MemoryStream();
        int eventFd, aliasFd;
        const ulong oldMask = 1UL << 14;
        using (var source = CreateRuntime())
        using (var scheduler = new KernelScheduler())
        {
            var task = StartGuest(source, scheduler);
            MapAnonymous(source, Data, Protection.Read | Protection.Write);
            var inode = new EventFdInode(1, source.Syscalls.MemfdSuperBlock, scheduler, 0, FileFlags.O_RDWR);
            var file = new LinuxFile(new Dentry(FsName.FromString("eventfd"), inode, null,
                source.Syscalls.MemfdSuperBlock), FileFlags.O_RDWR | FileFlags.O_NONBLOCK, source.Syscalls.AnonMount);
            eventFd = source.Syscalls.AllocFD(file);
            file.Get();
            aliasFd = source.Syscalls.AllocFD(file);
            Span<byte> pollfds = stackalloc byte[24];
            pollfds.Clear();
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(pollfds, eventFd);
            System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(pollfds[4..], (short)LinuxConstants.POLLIN);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(pollfds[8..], aliasFd);
            System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(pollfds[12..], (short)LinuxConstants.POLLIN);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(pollfds[16..], -1);
            Assert.True(task.CPU.CopyToUser(Data, pollfds));
            Span<byte> timeout = stackalloc byte[16];
            timeout.Clear();
            System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(timeout[8..], 750_000_000);
            Assert.True(task.CPU.CopyToUser(Data + 64, timeout));
            Assert.True(task.CPU.CopyToUser(Data + 96, new byte[8]));
            task.SignalMask = oldMask;
            task.CPU.InstructionPointer = Code;
            task.CPU.WriteArmRegister(8, 73); // ppoll
            task.CPU.WriteArmRegister(0, Data);
            task.CPU.WriteArmRegister(1, 3);
            task.CPU.WriteArmRegister(2, Data + 64);
            task.CPU.WriteArmRegister(3, Data + 96);
            task.CPU.WriteArmRegister(4, 8);
            RunUntil(scheduler, () => Parked(task));
            Assert.Equal(0UL, task.SignalMask);
            Capture(source, scheduler).Write(image);
        }
        using var target = CreateRuntime();
        using var resumed = new KernelScheduler();
        image.Position = 0;
        var snapshot = GuestProcessGraphSnapshot.Read(image);
        Assert.Equal("poll", Assert.Single(snapshot.Parked).Wait.Kind);
        using var restored = GuestProcessGraphCheckpoint.RestoreInto(snapshot, target, resumed,
            target.Syscalls.ResolveFileSnapshotPath);
        var taskRestored = Assert.Single(restored.Tasks);
        var fileRestored = target.Syscalls.GetFD(eventFd, taskRestored)!;
        Assert.Same(fileRestored, target.Syscalls.GetFD(aliasFd, taskRestored));
        Assert.Equal(8, Assert.IsType<EventFdInode>(fileRestored.OpenedInode)
            .WriteFromHost(null, fileRestored, [1, 0, 0, 0, 0, 0, 0, 0], 0));
        RunUntil(resumed, () => taskRestored.PendingSyscall == null);
        Assert.Equal(2UL, taskRestored.CPU.ReturnValue);
        Assert.Equal(oldMask, taskRestored.SignalMask);
        Span<byte> result = stackalloc byte[24];
        Assert.True(taskRestored.CPU.CopyFromUser(Data, result));
        Assert.Equal((short)LinuxConstants.POLLIN, System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(result[6..]));
        Assert.Equal((short)LinuxConstants.POLLIN, System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(result[14..]));
        Assert.Equal(0, System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(result[22..]));

        using var timeoutTarget = CreateRuntime();
        using var timeoutScheduler = new KernelScheduler();
        image.Position = 0;
        var timeoutImage = GuestProcessGraphSnapshot.Read(image);
        var delay = Assert.IsType<long>(Assert.Single(timeoutImage.Parked).TimerDelay);
        using var timeoutRestored = GuestProcessGraphCheckpoint.RestoreInto(timeoutImage, timeoutTarget, timeoutScheduler,
            timeoutTarget.Syscalls.ResolveFileSnapshotPath);
        var timeoutTask = Assert.Single(timeoutRestored.Tasks);
        timeoutScheduler.Run(timeoutScheduler.CurrentTick + timeoutScheduler.CurrentRealTick + delay + 100);
        Assert.Null(timeoutTask.PendingSyscall);
        Assert.Equal(0UL, timeoutTask.CPU.ReturnValue);
        Assert.Equal(oldMask, timeoutTask.SignalMask);

        using var malformedTarget = CreateRuntime();
        using var malformedScheduler = new KernelScheduler();
        image.Position = 0;
        var malformed = GuestProcessGraphSnapshot.Read(image);
        var metadata = Assert.Single(malformed.Parked).Wait.FileData!;
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(metadata.AsSpan(29), 1);
        Assert.Throws<InvalidDataException>(() => GuestProcessGraphCheckpoint.RestoreInto(malformed, malformedTarget,
            malformedScheduler, malformedTarget.Syscalls.ResolveFileSnapshotPath));
    }

    [Fact]
    public void PpollOnEpollRestoresSocketWatchAndWakeOrder()
    {
        using var image = new MemoryStream();
        int writerFd, epollFd;
        using (var source = CreateRuntime())
        using (var scheduler = new KernelScheduler())
        {
            var task = StartGuest(source, scheduler);
            MapAnonymous(source, Data, Protection.Read | Protection.Write);
            var writer = new UnixSocketInode(1, source.Syscalls.MemfdSuperBlock, System.Net.Sockets.SocketType.Stream, scheduler);
            var reader = new UnixSocketInode(2, source.Syscalls.MemfdSuperBlock, System.Net.Sockets.SocketType.Stream, scheduler);
            writer.ConnectPair(reader);
            reader.ConnectPair(writer);
            var writerFile = new LinuxFile(new Dentry(FsName.FromString("socket-w"), writer, null,
                source.Syscalls.MemfdSuperBlock), FileFlags.O_RDWR, source.Syscalls.AnonMount);
            var readerFile = new LinuxFile(new Dentry(FsName.FromString("socket-r"), reader, null,
                source.Syscalls.MemfdSuperBlock), FileFlags.O_RDWR, source.Syscalls.AnonMount);
            writerFd = source.Syscalls.AllocFD(writerFile);
            var readerFd = source.Syscalls.AllocFD(readerFile);
            var epoll = new EpollInode(3, source.Syscalls.MemfdSuperBlock, scheduler);
            var epollFile = new LinuxFile(new Dentry(FsName.FromString("epoll"), epoll, null,
                source.Syscalls.MemfdSuperBlock), FileFlags.O_RDWR, source.Syscalls.AnonMount);
            epollFd = source.Syscalls.AllocFD(epollFile);
            Assert.Equal(0, epoll.Ctl(task, LinuxConstants.EPOLL_CTL_ADD, readerFd, readerFile, LinuxConstants.EPOLLIN, 55));
            Span<byte> pollfd = stackalloc byte[8];
            pollfd.Clear();
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(pollfd, epollFd);
            System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(pollfd[4..], (short)LinuxConstants.POLLIN);
            Assert.True(task.CPU.CopyToUser(Data, pollfd));
            task.CPU.InstructionPointer = Code;
            task.CPU.WriteArmRegister(8, 73); // ppoll
            task.CPU.WriteArmRegister(0, Data);
            task.CPU.WriteArmRegister(1, 1);
            task.CPU.WriteArmRegister(2, 0);
            task.CPU.WriteArmRegister(3, 0);
            task.CPU.WriteArmRegister(4, 0);
            RunUntil(scheduler, () => Parked(task));
            Capture(source, scheduler).Write(image);
        }
        using var target = CreateRuntime();
        using var resumed = new KernelScheduler();
        image.Position = 0;
        using var restored = GuestProcessGraphCheckpoint.RestoreInto(GuestProcessGraphSnapshot.Read(image),
            target, resumed, target.Syscalls.ResolveFileSnapshotPath);
        var taskRestored = Assert.Single(restored.Tasks);
        var writerRestored = target.Syscalls.GetFD(writerFd, taskRestored)!;
        Assert.Equal(1, writerRestored.OpenedInode!.WriteFromHost(taskRestored, writerRestored, [42], 0));
        RunUntil(resumed, () => taskRestored.PendingSyscall == null);
        Assert.Equal(1UL, taskRestored.CPU.ReturnValue);
        Span<byte> pollResult = stackalloc byte[8];
        Assert.True(taskRestored.CPU.CopyFromUser(Data, pollResult));
        Assert.Equal((short)LinuxConstants.POLLIN, System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(pollResult[6..]));
        var epollRestored = Assert.IsType<EpollInode>(target.Syscalls.GetFD(epollFd, taskRestored)!.OpenedInode);
        Span<byte> epollResult = stackalloc byte[12];
        Assert.Equal(1, epollRestored.TryHarvestNow(epollResult, 1));
        Assert.Equal(55UL, System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(epollResult[4..]));
    }

    [Fact]
    public void UnixAccept4RestoresAndConsumesNewConnection()
    {
        using var image = new MemoryStream();
        int listenerFd;
        using (var source = CreateRuntime())
        using (var scheduler = new KernelScheduler())
        {
            var task = StartGuest(source, scheduler);
            MapAnonymous(source, Data, Protection.Read | Protection.Write);
            var listener = new UnixSocketInode(1, source.Syscalls.MemfdSuperBlock, System.Net.Sockets.SocketType.Stream, scheduler);
            Assert.Equal(0, listener.Listen(5, new UnixCredentials(task.PID, 0, 0)));
            var listenerFile = new LinuxFile(new Dentry(FsName.FromString("listener"), listener, null,
                source.Syscalls.MemfdSuperBlock), FileFlags.O_RDWR, source.Syscalls.AnonMount);
            listenerFd = source.Syscalls.AllocFD(listenerFile);
            Assert.True(task.CPU.CopyToUser(Data + 96, [16, 0, 0, 0]));
            task.CPU.InstructionPointer = Code;
            task.CPU.WriteArmRegister(8, 242); // accept4
            task.CPU.WriteArmRegister(0, (ulong)listenerFd);
            task.CPU.WriteArmRegister(1, Data + 128);
            task.CPU.WriteArmRegister(2, Data + 96);
            task.CPU.WriteArmRegister(3, LinuxConstants.SOCK_NONBLOCK | LinuxConstants.SOCK_CLOEXEC);
            RunUntil(scheduler, () => Parked(task));
            Capture(source, scheduler).Write(image);
        }
        using var target = CreateRuntime();
        using var resumed = new KernelScheduler();
        image.Position = 0;
        var snapshot = GuestProcessGraphSnapshot.Read(image);
        Assert.Equal("unix-accept", Assert.Single(snapshot.Parked).Wait.Kind);
        using var restored = GuestProcessGraphCheckpoint.RestoreInto(snapshot, target, resumed,
            target.Syscalls.ResolveFileSnapshotPath);
        var taskRestored = Assert.Single(restored.Tasks);
        var restoredListener = Assert.IsType<UnixSocketInode>(target.Syscalls.GetFD(listenerFd, taskRestored)!.OpenedInode);
        var accepted = new UnixSocketInode(2, target.Syscalls.MemfdSuperBlock, System.Net.Sockets.SocketType.Stream, resumed);
        var peer = new UnixSocketInode(3, target.Syscalls.MemfdSuperBlock, System.Net.Sockets.SocketType.Stream, resumed);
        accepted.ConnectPair(peer);
        peer.ConnectPair(accepted);
        accepted.SetPeerSunPathRaw([0, (byte)'p']);
        Assert.Equal(0, restoredListener.EnqueueConnection(accepted));
        RunUntil(resumed, () => taskRestored.PendingSyscall == null);
        var acceptedFd = checked((int)taskRestored.CPU.ReturnValue);
        var acceptedFile = target.Syscalls.GetFD(acceptedFd, taskRestored)!;
        Assert.Same(accepted, acceptedFile.OpenedInode);
        Assert.True((acceptedFile.Flags & FileFlags.O_NONBLOCK) != 0);
        Assert.True((acceptedFile.Flags & FileFlags.O_CLOEXEC) != 0);
        Assert.Equal(-(int)Errno.EAGAIN, restoredListener.TryCheckpointAccept(out _, out _));
        Span<byte> address = stackalloc byte[4];
        Assert.True(taskRestored.CPU.CopyFromUser(Data + 128, address));
        Assert.Equal(new byte[] { 1, 0, 0, (byte)'p' }, address.ToArray());
        Span<byte> length = stackalloc byte[4];
        Assert.True(taskRestored.CPU.CopyFromUser(Data + 96, length));
        Assert.Equal(4, System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(length));
    }

    [Fact]
    public void SignalfdEpollWaitRestoresTaskContextAndConsumesSignal()
    {
        using var image = new MemoryStream();
        int signalFd;
        const ulong mask = 1UL << 9;
        using (var source = CreateRuntime())
        using (var scheduler = new KernelScheduler())
        {
            var task = StartGuest(source, scheduler);
            MapAnonymous(source, Data, Protection.Read | Protection.Write);
            task.SignalMask = mask;
            var signal = new SignalFdInode(1, source.Syscalls.MemfdSuperBlock, mask);
            var signalFile = new LinuxFile(new Dentry(FsName.FromString("signalfd"), signal, null,
                source.Syscalls.MemfdSuperBlock), FileFlags.O_RDWR | FileFlags.O_NONBLOCK, source.Syscalls.AnonMount);
            signalFd = source.Syscalls.AllocFD(signalFile);
            var epoll = new EpollInode(2, source.Syscalls.MemfdSuperBlock, scheduler);
            var epollFile = new LinuxFile(new Dentry(FsName.FromString("epoll"), epoll, null,
                source.Syscalls.MemfdSuperBlock), FileFlags.O_RDWR, source.Syscalls.AnonMount);
            var epollFd = source.Syscalls.AllocFD(epollFile);
            Assert.Equal(0, epoll.Ctl(task, LinuxConstants.EPOLL_CTL_ADD, signalFd, signalFile, LinuxConstants.EPOLLIN, 42));
            task.CPU.InstructionPointer = Code;
            task.CPU.WriteArmRegister(8, 22); // epoll_pwait
            task.CPU.WriteArmRegister(0, (ulong)epollFd);
            task.CPU.WriteArmRegister(1, Data);
            task.CPU.WriteArmRegister(2, 1);
            task.CPU.WriteArmRegister(3, unchecked((ulong)-1L));
            task.CPU.WriteArmRegister(4, 0);
            task.CPU.WriteArmRegister(5, 0);
            RunUntil(scheduler, () => Parked(task));
            Capture(source, scheduler).Write(image);
        }
        using var target = CreateRuntime();
        using var resumed = new KernelScheduler();
        image.Position = 0;
        using var restored = GuestProcessGraphCheckpoint.RestoreInto(GuestProcessGraphSnapshot.Read(image),
            target, resumed, target.Syscalls.ResolveFileSnapshotPath);
        var taskRestored = Assert.Single(restored.Tasks);
        taskRestored.PostSignal((int)Signal.SIGUSR1);
        RunUntil(resumed, () => taskRestored.PendingSyscall == null);
        Assert.Equal(1UL, taskRestored.CPU.ReturnValue);
        Span<byte> result = stackalloc byte[16];
        Assert.True(taskRestored.CPU.CopyFromUser(Data, result));
        Assert.Equal((uint)LinuxConstants.EPOLLIN, System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(result));
        Assert.Equal(42UL, System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(result[8..]));
        var file = target.Syscalls.GetFD(signalFd, taskRestored)!;
        var signalfd = Assert.IsType<SignalFdInode>(file.OpenedInode);
        var signalInfo = new byte[128];
        Assert.Equal(128, signalfd.ReadToHost(taskRestored, file, signalInfo, 0));
        Assert.Equal((uint)Signal.SIGUSR1, System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(signalInfo));
        Assert.Equal(-(int)Errno.EAGAIN, signalfd.ReadToHost(taskRestored, file, signalInfo, 0));
    }

    [Fact]
    public void SignalTimedWaitRestoresSelectedSignalAndTimeout()
    {
        using var image = new MemoryStream();
        const ulong mask = 1UL << 9;
        using (var source = CreateRuntime())
        using (var scheduler = new KernelScheduler())
        {
            var task = StartGuest(source, scheduler);
            MapAnonymous(source, Data, Protection.Read | Protection.Write);
            task.SignalMask = mask;
            task.Process.SignalActions[(int)Signal.SIGUSR2] = new SigAction { Handler = Code + 4 };
            Span<byte> set = stackalloc byte[8];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(set, mask);
            Assert.True(task.CPU.CopyToUser(Data, set));
            Span<byte> timeout = stackalloc byte[16];
            timeout.Clear();
            System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(timeout[8..], 750_000_000);
            Assert.True(task.CPU.CopyToUser(Data + 32, timeout));
            task.CPU.InstructionPointer = Code;
            task.CPU.WriteArmRegister(8, 137); // rt_sigtimedwait
            task.CPU.WriteArmRegister(0, Data);
            task.CPU.WriteArmRegister(1, Data + 128);
            task.CPU.WriteArmRegister(2, Data + 32);
            task.CPU.WriteArmRegister(3, 8);
            RunUntil(scheduler, () => Parked(task));
            Capture(source, scheduler).Write(image);
        }
        using var target = CreateRuntime();
        using var resumed = new KernelScheduler();
        image.Position = 0;
        var snapshot = GuestProcessGraphSnapshot.Read(image);
        var saved = Assert.Single(snapshot.Parked);
        Assert.Equal("signal-wait", saved.Wait.Kind);
        Assert.True(saved.Wait.FileTimed);
        using var restored = GuestProcessGraphCheckpoint.RestoreInto(snapshot, target, resumed,
            target.Syscalls.ResolveFileSnapshotPath);
        var taskRestored = Assert.Single(restored.Tasks);
        taskRestored.PostSignalInfo(new SigInfo { Signo = (int)Signal.SIGUSR1, Code = -1, Pid = 123, Uid = 456 });
        RunUntil(resumed, () => taskRestored.PendingSyscall == null);
        Assert.Equal((ulong)Signal.SIGUSR1, taskRestored.CPU.ReturnValue);
        Assert.Equal(0UL, taskRestored.GetVisiblePendingSignals() & mask);
        Span<byte> info = stackalloc byte[128];
        Assert.True(taskRestored.CPU.CopyFromUser(Data + 128, info));
        Assert.Equal((int)Signal.SIGUSR1, System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(info));
        Assert.Equal(-1, System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(info[8..]));
        Assert.Equal(123, System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(info[16..]));
        Assert.Equal(456u, System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(info[20..]));

        using var timeoutTarget = CreateRuntime();
        using var timeoutScheduler = new KernelScheduler();
        image.Position = 0;
        var timeoutSnapshot = GuestProcessGraphSnapshot.Read(image);
        var delay = Assert.IsType<long>(Assert.Single(timeoutSnapshot.Parked).TimerDelay);
        using var timeoutRestored = GuestProcessGraphCheckpoint.RestoreInto(timeoutSnapshot, timeoutTarget,
            timeoutScheduler, timeoutTarget.Syscalls.ResolveFileSnapshotPath);
        var timeoutTask = Assert.Single(timeoutRestored.Tasks);
        timeoutScheduler.Run(timeoutScheduler.CurrentTick + timeoutScheduler.CurrentRealTick + delay + 100);
        Assert.Null(timeoutTask.PendingSyscall);
        Assert.Equal(unchecked((ulong)-(long)Errno.EAGAIN), timeoutTask.CPU.ReturnValue);

        using var interruptTarget = CreateRuntime();
        using var interruptScheduler = new KernelScheduler();
        image.Position = 0;
        using var interruptRestored = GuestProcessGraphCheckpoint.RestoreInto(GuestProcessGraphSnapshot.Read(image),
            interruptTarget, interruptScheduler, interruptTarget.Syscalls.ResolveFileSnapshotPath);
        var interrupted = Assert.Single(interruptRestored.Tasks);
        interrupted.PostSignal((int)Signal.SIGUSR2);
        RunUntil(interruptScheduler, () => interrupted.PendingSyscall == null);
        Assert.Equal(unchecked((ulong)-(long)Errno.EINTR), interrupted.CPU.ReturnValue);
    }

    [Fact]
    public void SignalSuspendRestoresTemporaryMaskAndSavedSignalFrameMask()
    {
        using var image = new MemoryStream();
        const ulong originalMask = (1UL << 9) | (1UL << 14);
        using (var source = CreateRuntime())
        using (var scheduler = new KernelScheduler())
        {
            var task = StartGuest(source, scheduler);
            MapAnonymous(source, Data, Protection.Read | Protection.Write);
            MapAnonymous(source, Data + Page, Protection.Read | Protection.Write);
            MapAnonymous(source, Data + 2 * Page, Protection.Read | Protection.Write);
            task.CPU.StackPointer = Data + 3 * Page;
            task.Process.SignalActions[(int)Signal.SIGUSR1] = new SigAction { Handler = Code + 4 };
            task.SignalMask = originalMask;
            Assert.True(task.CPU.CopyToUser(Data, new byte[8]));
            task.CPU.InstructionPointer = Code;
            task.CPU.WriteArmRegister(8, 133); // rt_sigsuspend
            task.CPU.WriteArmRegister(0, Data);
            task.CPU.WriteArmRegister(1, 8);
            RunUntil(scheduler, () => Parked(task));
            Assert.Equal(0UL, task.SignalMask);
            Capture(source, scheduler).Write(image);
        }
        using var target = CreateRuntime();
        using var resumed = new KernelScheduler();
        image.Position = 0;
        var snapshot = GuestProcessGraphSnapshot.Read(image);
        Assert.Equal("signal-suspend", Assert.Single(snapshot.Parked).Wait.Kind);
        using var restored = GuestProcessGraphCheckpoint.RestoreInto(snapshot, target, resumed,
            target.Syscalls.ResolveFileSnapshotPath);
        var taskRestored = Assert.Single(restored.Tasks);
        Assert.Equal(0UL, taskRestored.SignalMask);
        taskRestored.PostSignal((int)Signal.SIGUSR1);
        RunUntil(resumed, () => taskRestored.PendingSyscall == null);
        Span<byte> savedResult = stackalloc byte[8];
        Assert.True(taskRestored.CPU.CopyFromUser(taskRestored.CPU.StackPointer + 312, savedResult));
        Assert.Equal(unchecked((ulong)-(long)Errno.EINTR), System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(savedResult));
        Span<byte> savedMask = stackalloc byte[8];
        Assert.True(taskRestored.CPU.CopyFromUser(taskRestored.CPU.StackPointer + 168, savedMask));
        Assert.Equal(originalMask, System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(savedMask));
    }

#if FIBER_NATIVE_KERNEL
    [Fact]
    public void PipeReadKeepsOriginalFileAcrossDescriptorReuse()
    {
        using var runtime = CreateRuntime();
        using var scheduler = new KernelScheduler();
        var task = StartGuest(runtime, scheduler);
        MapAnonymous(runtime, Data, Protection.Read | Protection.Write);
        var pipe = new PipeInode(scheduler) { SuperBlock = runtime.Syscalls.MemfdSuperBlock };
        var reader = new LinuxFile(new Dentry(FsName.FromString("r"), pipe, null, pipe.SuperBlock),
            FileFlags.O_RDONLY, runtime.Syscalls.AnonMount);
        var writer = new LinuxFile(new Dentry(FsName.FromString("w"), pipe, null, pipe.SuperBlock),
            FileFlags.O_WRONLY, runtime.Syscalls.AnonMount);
        var readFd = runtime.Syscalls.AllocFD(reader);
        runtime.Syscalls.AllocFD(writer);
        task.CPU.InstructionPointer = Code;
        task.CPU.WriteArmRegister(8, 63);
        task.CPU.WriteArmRegister(0, (ulong)readFd);
        task.CPU.WriteArmRegister(1, Data);
        task.CPU.WriteArmRegister(2, 1);
        RunUntil(scheduler, () => Parked(task));

        runtime.Syscalls.FreeFD(readFd);
        Assert.False(reader.IsClosed);
        writer.Get();
        Assert.Equal(readFd, runtime.Syscalls.AllocFD(writer));
        Assert.Equal(1, writer.IoInode!.WriteFromHost(task, writer, [42], 0));
        RunUntil(scheduler, () => task.PendingSyscall == null);
        Assert.Equal(1UL, task.CPU.ReturnValue);
        Span<byte> value = stackalloc byte[1];
        Assert.True(task.CPU.CopyFromUser(Data, value));
        Assert.Equal(42, value[0]);
        Assert.True(reader.IsClosed);
    }

#endif
    [Fact]
    public void PipeReadsRestoreWakeOrderDataAndWriterCloseEof()
    {
        using var image = new MemoryStream();
        int firstTid, secondTid, writerFd;
        using (var source = CreateRuntime())
        using (var scheduler = new KernelScheduler())
        {
            var first = StartGuest(source, scheduler);
            firstTid = first.TID;
            MapAnonymous(source, Data, Protection.Read | Protection.Write);
            MapAnonymous(source, Data + Page, Protection.Read | Protection.Write);
            MapAnonymous(source, Data + 2 * Page, Protection.Read | Protection.Write);
            first.Process.SignalActions[(int)Signal.SIGUSR1] = new SigAction { Handler = Code + 4 };
            Assert.True(first.CPU.CopyToUser(Data, new byte[128]));
            var pipe = new PipeInode(scheduler) { SuperBlock = source.Syscalls.MemfdSuperBlock };
            var readFile = new LinuxFile(new Dentry(FsName.FromString("pipe-r"), pipe, null, pipe.SuperBlock),
                FileFlags.O_RDONLY, source.Syscalls.AnonMount);
            var writeFile = new LinuxFile(new Dentry(FsName.FromString("pipe-w"), pipe, null, pipe.SuperBlock),
                FileFlags.O_WRONLY, source.Syscalls.AnonMount);
            var readFd = source.Syscalls.AllocFD(readFile);
            writerFd = source.Syscalls.AllocFD(writeFile);
            void StartRead(FiberTask task, ulong address)
            {
                task.CPU.InstructionPointer = Code;
                task.CPU.WriteArmRegister(8, 63); // read
                task.CPU.WriteArmRegister(0, (ulong)readFd);
                task.CPU.WriteArmRegister(1, address);
                task.CPU.WriteArmRegister(2, 1);
            }
            StartRead(first, Data);
            RunUntil(scheduler, () => Parked(first));
            var second = new FiberTask(scheduler.AllocateTaskId(), first.Process, first.CPU.Clone(true), scheduler);
            source.Syscalls.InheritTaskFileDescriptors(first, second, true);
            source.Syscalls.RegisterEngine(second.CPU);
            secondTid = second.TID;
            second.CPU.StackPointer = Data + 3 * Page;
            StartRead(second, Data + 64);
            RunUntil(scheduler, () => Parked(second));
            var epoll = new EpollInode(3, source.Syscalls.MemfdSuperBlock, scheduler);
            Assert.Equal(0, epoll.Ctl(first, LinuxConstants.EPOLL_CTL_ADD, readFd, readFile, LinuxConstants.EPOLLIN, 0));
            Assert.Throws<NotSupportedException>(() => Capture(source, scheduler));
            Assert.Equal(0, epoll.Ctl(first, LinuxConstants.EPOLL_CTL_DEL, readFd, readFile, 0, 0));
            Capture(source, scheduler).Write(image);
        }
        using var target = CreateRuntime();
        using var resumed = new KernelScheduler();
        image.Position = 0;
        var snapshot = GuestProcessGraphSnapshot.Read(image);
        Assert.All(snapshot.Parked, parked => Assert.Equal("pipe-read", parked.Wait.Kind));
        using var restored = GuestProcessGraphCheckpoint.RestoreInto(snapshot, target, resumed,
            target.Syscalls.ResolveFileSnapshotPath);
        var firstRestored = restored.Tasks.Single(task => task.TID == firstTid);
        var secondRestored = restored.Tasks.Single(task => task.TID == secondTid);
        var writeFileRestored = target.Syscalls.GetFD(writerFd, firstRestored)!;
        Assert.Equal(1, writeFileRestored.IoInode!.WriteFromHost(firstRestored, writeFileRestored, [42], 0));
        RunUntil(resumed, () => secondRestored.PendingSyscall == null);
        Assert.Equal(1UL, secondRestored.CPU.ReturnValue);
        Span<byte> result = stackalloc byte[1];
        Assert.True(secondRestored.CPU.CopyFromUser(Data + 64, result));
        Assert.Equal(42, result[0]);
        Assert.True(Parked(firstRestored));
        target.Syscalls.FreeFD(writerFd);
        RunUntil(resumed, () => firstRestored.PendingSyscall == null);
        Assert.Equal(0UL, firstRestored.CPU.ReturnValue);

        using var signalTarget = CreateRuntime();
        using var signalScheduler = new KernelScheduler();
        image.Position = 0;
        using var signalRestored = GuestProcessGraphCheckpoint.RestoreInto(GuestProcessGraphSnapshot.Read(image),
            signalTarget, signalScheduler, signalTarget.Syscalls.ResolveFileSnapshotPath);
        var signaled = signalRestored.Tasks.Single(task => task.TID == secondTid);
        signaled.PostSignal((int)Signal.SIGUSR1);
        RunUntil(signalScheduler, () => signaled.PendingSyscall == null);
        Span<byte> savedResult = stackalloc byte[8];
        Assert.True(signaled.CPU.CopyFromUser(signaled.CPU.StackPointer + 312, savedResult));
        Assert.Equal(unchecked((ulong)-(long)Errno.EINTR), System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(savedResult));
        Assert.True(Parked(signalRestored.Tasks.Single(task => task.TID == firstTid)));

        using var faultTarget = CreateRuntime();
        using var faultScheduler = new KernelScheduler();
        image.Position = 0;
        using var faultRestored = GuestProcessGraphCheckpoint.RestoreInto(GuestProcessGraphSnapshot.Read(image),
            faultTarget, faultScheduler, faultTarget.Syscalls.ResolveFileSnapshotPath);
        var faulted = faultRestored.Tasks.Single(task => task.TID == secondTid);
        Assert.Equal(0, faultTarget.Memory.Munmap(Data, Page, faulted.CPU));
        var faultWriter = faultTarget.Syscalls.GetFD(writerFd, faulted)!;
        Assert.Equal(1, faultWriter.IoInode!.WriteFromHost(faulted, faultWriter, [77], 0));
        RunUntil(faultScheduler, () => faulted.PendingSyscall == null);
        Assert.Equal(unchecked((ulong)-(long)Errno.EFAULT), faulted.CPU.ReturnValue);
        var pipeAfterFault = Assert.IsType<PipeInode>(faultWriter.IoInode);
        Assert.Equal(1, pipeAfterFault.Peek(result));
        Assert.Equal(77, result[0]);
    }

    [Fact]
    public void PipeReadRestoresMultiPagePartialCopyWithoutLosingData()
    {
        using var image = new MemoryStream();
        int writerFd;
        using (var source = CreateRuntime())
        using (var scheduler = new KernelScheduler())
        {
            var task = StartGuest(source, scheduler);
            MapAnonymous(source, Data, Protection.Read | Protection.Write);
            Assert.True(task.CPU.CopyToUser(Data, [0]));
            var pipe = new PipeInode(scheduler) { SuperBlock = source.Syscalls.MemfdSuperBlock };
            var readFile = new LinuxFile(new Dentry(FsName.FromString("pipe-r"), pipe, null, pipe.SuperBlock),
                FileFlags.O_RDONLY, source.Syscalls.AnonMount);
            var writeFile = new LinuxFile(new Dentry(FsName.FromString("pipe-w"), pipe, null, pipe.SuperBlock),
                FileFlags.O_WRONLY, source.Syscalls.AnonMount);
            var readFd = source.Syscalls.AllocFD(readFile);
            writerFd = source.Syscalls.AllocFD(writeFile);
            task.CPU.InstructionPointer = Code;
            task.CPU.WriteArmRegister(8, 63);
            task.CPU.WriteArmRegister(0, (ulong)readFd);
            task.CPU.WriteArmRegister(1, Data);
            task.CPU.WriteArmRegister(2, Page + 8);
            RunUntil(scheduler, () => Parked(task));
            Capture(source, scheduler).Write(image);
        }
        using var target = CreateRuntime();
        using var resumed = new KernelScheduler();
        image.Position = 0;
        using var restored = GuestProcessGraphCheckpoint.RestoreInto(GuestProcessGraphSnapshot.Read(image),
            target, resumed, target.Syscalls.ResolveFileSnapshotPath);
        var taskRestored = Assert.Single(restored.Tasks);
        var writer = target.Syscalls.GetFD(writerFd, taskRestored)!;
        var data = Enumerable.Repeat((byte)0x5a, Page + 8).ToArray();
        Assert.Equal(data.Length, writer.IoInode!.WriteFromHost(taskRestored, writer, data, 0));
        RunUntil(resumed, () => taskRestored.PendingSyscall == null);
        Assert.Equal((ulong)Page, taskRestored.CPU.ReturnValue);
        var pipeRestored = Assert.IsType<PipeInode>(writer.IoInode);
        Span<byte> remaining = stackalloc byte[16];
        Assert.Equal(8, pipeRestored.Peek(remaining));
        Assert.True(remaining[..8].SequenceEqual(data.AsSpan(Page)));
    }

    [Theory]
    [InlineData(128, 20)]
    [InlineData(8, -(int)Errno.EINVAL)]
    public void InotifyReadResumesFromRestoredWaitOnRealEvent(int count, int result)
    {
        using var image = new MemoryStream();
        int fd;
        using (var source = CreateRuntime())
        using (var scheduler = new KernelScheduler())
        {
            var task = StartGuest(source, scheduler);
            MapAnonymous(source, Data, Protection.Read | Protection.Write);
            var inotify = new InotifyInode(1, source.Syscalls.MemfdSuperBlock);
            fd = source.Syscalls.AllocFD(new LinuxFile(new Dentry(FsName.FromString("inotify"), inotify, null,
                source.Syscalls.MemfdSuperBlock), FileFlags.O_RDONLY, source.Syscalls.AnonMount));
            task.CPU.InstructionPointer = Code;
            task.CPU.WriteArmRegister(8, 63); // read
            task.CPU.WriteArmRegister(0, (ulong)fd);
            task.CPU.WriteArmRegister(1, Data);
            task.CPU.WriteArmRegister(2, (ulong)count);
            RunUntil(scheduler, () => Parked(task));
            Capture(source, scheduler).Write(image);
        }
        using var target = CreateRuntime();
        using var resumed = new KernelScheduler();
        image.Position = 0;
        var snapshot = GuestProcessGraphSnapshot.Read(image);
        Assert.Equal("inotify-read", Assert.Single(snapshot.Parked).Wait.Kind);
        using var restored = GuestProcessGraphCheckpoint.RestoreInto(snapshot, target, resumed,
            target.Syscalls.ResolveFileSnapshotPath);
        var taskRestored = Assert.Single(restored.Tasks);
        var file = target.Syscalls.GetFD(fd, taskRestored)!;
        var inode = Assert.IsType<InotifyInode>(file.OpenedInode);
        var watched = target.Syscalls.MemfdSuperBlock.Root.Inode!;
        var wd = inode.AddWatch(LinuxConstants.IN_CREATE, true, watched.SuperBlock, watched.Ino, watched);
        InotifyEvents.Raise(watched, LinuxConstants.IN_CREATE, "new");
        RunUntil(resumed, () => taskRestored.PendingSyscall == null);
        Assert.Equal(unchecked((ulong)(long)result), taskRestored.CPU.ReturnValue);
        if (result < 0)
        {
            Span<byte> pending = stackalloc byte[32];
            Assert.Equal(20, inode.ReadToHost(taskRestored, file, pending, 0));
            return;
        }
        Span<byte> record = stackalloc byte[20];
        Assert.True(taskRestored.CPU.CopyFromUser(Data, record));
        Assert.Equal(wd, System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(record));
        Assert.Equal((uint)LinuxConstants.IN_CREATE, System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(record[4..]));
        Assert.True(record[16..19].SequenceEqual("new"u8));
    }

    [Fact]
    public void NetstackAcceptRestoresWaitAndAcceptsLateConnection()
    {
        using var image = new MemoryStream();
        int fd, firstTid, secondTid;
        using (var source = CreateRuntime())
        using (var scheduler = new KernelScheduler())
        {
            source.Syscalls.NetworkMode = NetworkMode.Private;
            var ns = source.Syscalls.GetOrCreatePrivateNetNamespace();
            source.Syscalls.GuestNetworkState.SetDnsServers(["1.1.1.1"]);
            ns.EgressPolicy.RequiredSocketMark = 42;
            source.MemoryContext.NetworkSysctls.IpForward = 1;
            source.MemoryContext.NetworkSysctls.FwmarkReflect = 1;
            source.MemoryContext.NetworkSysctls.TcpFwmarkAccept = 1;
            source.MemoryContext.NetworkSysctls.TcpDefaultInitRwnd = 123;
            source.MemoryContext.NetworkSysctls.PingGroupRange = (101, 202);
            source.MemoryContext.NetworkSysctls.SetScopedValue(NetworkSysctlState.ScopeIpv6Conf, "eth0", "forwarding", 1);
            source.MemoryContext.NetworkSysctls.SetScopedValue(NetworkSysctlState.ScopeIpv4Neigh, "lo", "retrans_time_ms", 99);
            source.MemoryContext.NetworkSysctls.SetScopedValue(NetworkSysctlState.ScopeIpv6Neigh, "default", "ucast_solicit", 8);
            source.MemoryContext.NetworkSysctls.SetScopedValue(NetworkSysctlState.ScopeIpv4Conf, "all", "rp_filter", 0);
            var task = StartGuest(source, scheduler);
            MapAnonymous(source, Data, Protection.Read | Protection.Write);
            MapAnonymous(source, Data + Page, Protection.Read | Protection.Write);
            task.Process.SignalActions[(int)Signal.SIGUSR1] = new SigAction { Handler = Code + 4 };
            var listener = new NetstackSocketInode(1, source.Syscalls.MemfdSuperBlock, ns,
                System.Net.Sockets.SocketType.Stream);
            var file = new LinuxFile(new Dentry("listener", listener, null, source.Syscalls.MemfdSuperBlock),
                FileFlags.O_RDWR, source.Syscalls.AnonMount);
            Assert.Equal(0, listener.Bind(file, task, new System.Net.IPEndPoint(System.Net.IPAddress.Any, 5555)));
            Assert.Equal(0, listener.Listen(file, task, 4));
            fd = source.Syscalls.AllocFD(file);
            Span<byte> len = stackalloc byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(len, 16);
            Assert.True(task.CPU.CopyToUser(Data + 32, len));
            task.CPU.InstructionPointer = Code;
            task.CPU.WriteArmRegister(8, 242); // accept4
            task.CPU.WriteArmRegister(0, (ulong)fd);
            task.CPU.WriteArmRegister(1, Data);
            task.CPU.WriteArmRegister(2, Data + 32);
            task.CPU.WriteArmRegister(3, LinuxConstants.SOCK_NONBLOCK | LinuxConstants.SOCK_CLOEXEC);
            RunUntil(scheduler, () => Parked(task));
            firstTid = task.TID;
            var second = new FiberTask(scheduler.AllocateTaskId(), task.Process, task.CPU.Clone(true), scheduler);
            source.Syscalls.InheritTaskFileDescriptors(task, second, true);
            source.Syscalls.RegisterEngine(second.CPU);
            secondTid = second.TID;
            second.CPU.StackPointer = Data + 2 * Page;
            Assert.True(second.CPU.CopyToUser(Data + 96, len));
            second.CPU.InstructionPointer = Code;
            second.CPU.WriteArmRegister(8, 242);
            second.CPU.WriteArmRegister(0, (ulong)fd);
            second.CPU.WriteArmRegister(1, Data + 64);
            second.CPU.WriteArmRegister(2, Data + 96);
            second.CPU.WriteArmRegister(3, 0);
            RunUntil(scheduler, () => Parked(second));
            Assert.Throws<NotSupportedException>(() => GuestProcessGraphCheckpoint.Capture(source, scheduler,
                file => file.TryGetGuestPath(out var path) ? path : throw new InvalidOperationException()));
            using (var mixed = ((ITaskWaitSource)listener).RegisterWaitHandle(file, task, () => { }, LinuxConstants.POLLIN)!)
                Assert.Throws<NotSupportedException>(() => GuestProcessGraphCheckpoint.Capture(source, scheduler,
                    file => file.TryGetGuestPath(out var path) ? path : throw new InvalidOperationException(),
                    isolatedPrivateNetwork: true));
            GuestProcessGraphCheckpoint.Capture(source, scheduler,
                file => file.TryGetGuestPath(out var path) ? path : throw new InvalidOperationException(),
                isolatedPrivateNetwork: true).Write(image);
        }
        using var target = CreateRuntime();
        using var resumed = new KernelScheduler();
        target.Syscalls.NetworkMode = NetworkMode.Private;
        var targetNs = target.Syscalls.GetOrCreatePrivateNetNamespace();
        image.Position = 0;
        var snapshot = GuestProcessGraphSnapshot.Read(image);
        Assert.Equal(2, snapshot.Parked.Count);
        Assert.All(snapshot.Parked, wait => Assert.Equal("netstack-accept", wait.Wait.Kind));
        foreach (var duplicate in new[] { false, true })
        {
            image.Position = 0;
            var malformed = GuestProcessGraphSnapshot.Read(image);
            var entries = malformed.PrivateNetwork!.Sysctls.Scoped;
            var original = entries[0];
            entries.Add(new NetworkScopedSysctlCheckpoint { Scope = duplicate ? original.Scope : "bad/scope",
                Interface = original.Interface, Knob = original.Knob, Value = original.Value });
            using var rejectedTarget = CreateRuntime();
            using var rejectedScheduler = new KernelScheduler();
            rejectedTarget.Syscalls.NetworkMode = NetworkMode.Private;
            var rejectedNs = rejectedTarget.Syscalls.GetOrCreatePrivateNetNamespace();
            Assert.Throws<InvalidDataException>(() => GuestProcessGraphCheckpoint.RestoreInto(malformed, rejectedTarget,
                rejectedScheduler, rejectedTarget.Syscalls.ResolveFileSnapshotPath, isolatedPrivateNetwork: true));
            Assert.Equal(0, rejectedTarget.MemoryContext.NetworkSysctls.IpForward);
            Assert.Null(rejectedNs.EgressPolicy.RequiredSocketMark);
            Assert.Empty(rejectedScheduler.GetProcessesSnapshot());
        }
        using var restored = GuestProcessGraphCheckpoint.RestoreInto(snapshot, target, resumed,
            target.Syscalls.ResolveFileSnapshotPath, isolatedPrivateNetwork: true);
        Assert.Equal(new[] { "1.1.1.1" }, target.Syscalls.GuestNetworkState.DnsServers);
        Assert.Equal(42u, targetNs.EgressPolicy.RequiredSocketMark);
        Assert.Equal(1, target.MemoryContext.NetworkSysctls.IpForward);
        Assert.Equal(1, target.MemoryContext.NetworkSysctls.FwmarkReflect);
        Assert.Equal(1, target.MemoryContext.NetworkSysctls.TcpFwmarkAccept);
        Assert.Equal(123, target.MemoryContext.NetworkSysctls.TcpDefaultInitRwnd);
        Assert.Equal((101, 202), target.MemoryContext.NetworkSysctls.PingGroupRange);
        Assert.Equal(1, target.MemoryContext.NetworkSysctls.GetScopedValue(NetworkSysctlState.ScopeIpv6Conf, "eth0", "forwarding"));
        Assert.Equal(99, target.MemoryContext.NetworkSysctls.GetScopedValue(NetworkSysctlState.ScopeIpv4Neigh, "lo", "retrans_time_ms"));
        Assert.Equal(8, target.MemoryContext.NetworkSysctls.GetScopedValue(NetworkSysctlState.ScopeIpv6Neigh, "default", "ucast_solicit"));
        Assert.Equal(0, target.MemoryContext.NetworkSysctls.GetScopedValue(NetworkSysctlState.ScopeIpv4Conf, "all", "rp_filter"));
        var taskRestored = restored.Tasks.Single(task => task.TID == firstTid);
        var secondRestored = restored.Tasks.Single(task => task.TID == secondTid);
        using var client = targetNs.CreateTcpStream();
        Assert.Equal(0, client.TryConnect(0x0A590002, 5555));
        RunUntil(resumed, () => taskRestored.PendingSyscall == null);
        Assert.True(Parked(secondRestored));
        var accepted = target.Syscalls.GetFD((int)taskRestored.CPU.ReturnValue, taskRestored)!;
        Assert.IsType<NetstackSocketInode>(accepted.OpenedInode);
        Assert.True((accepted.Flags & FileFlags.O_NONBLOCK) != 0);
        Assert.True((accepted.Flags & FileFlags.O_CLOEXEC) != 0);
        Span<byte> address = stackalloc byte[16];
        Assert.True(taskRestored.CPU.CopyFromUser(Data, address));
        Assert.Equal((ushort)LinuxConstants.AF_INET, System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(address));
        using var secondClient = targetNs.CreateTcpStream();
        Assert.Equal(0, secondClient.TryConnect(0x0A590002, 5555));
        RunUntil(resumed, () => secondRestored.PendingSyscall == null);
        Assert.IsType<NetstackSocketInode>(target.Syscalls.GetFD((int)secondRestored.CPU.ReturnValue, secondRestored)!.OpenedInode);

        using var signalTarget = CreateRuntime();
        using var signalScheduler = new KernelScheduler();
        signalTarget.Syscalls.NetworkMode = NetworkMode.Private;
        _ = signalTarget.Syscalls.GetOrCreatePrivateNetNamespace();
        image.Position = 0;
        using var signalRestored = GuestProcessGraphCheckpoint.RestoreInto(GuestProcessGraphSnapshot.Read(image),
            signalTarget, signalScheduler, signalTarget.Syscalls.ResolveFileSnapshotPath, isolatedPrivateNetwork: true);
        var signaled = signalRestored.Tasks.Single(task => task.TID == secondTid);
        signaled.PostSignal((int)Signal.SIGUSR1);
        RunUntil(signalScheduler, () => signaled.PendingSyscall == null);
        Span<byte> savedResult = stackalloc byte[8];
        Assert.True(signaled.CPU.CopyFromUser(signaled.CPU.StackPointer + 312, savedResult));
        Assert.Equal(unchecked((ulong)-(long)Errno.EINTR), System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(savedResult));
        Assert.True(Parked(signalRestored.Tasks.Single(task => task.TID == firstTid)));
    }

    [Fact]
    public async Task AggregatePrivateNetworkRestoresListenerUdpAndLostTcp()
    {
        using var host = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork,
            System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
        host.Bind(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0)); host.Listen(1);
        using var image = new MemoryStream();
        int listenerFd, tcpFd, udpFd, epollFd;
        ushort savedCursor;
        using (var source = CreateRuntime())
        using (var scheduler = new KernelScheduler())
        {
            source.Syscalls.NetworkMode = NetworkMode.Private;
            var ns = source.Syscalls.GetOrCreatePrivateNetNamespace();
            ns.EgressPolicy.AllowHostLoopbackEndpoints = true;
            ns.EgressPolicy.GatewayDnsForwarder = new System.Net.IPEndPoint(System.Net.IPAddress.Parse("8.8.8.8"), 853);
            ns.EgressPolicy.GatewayDnsHostEndpoint = (System.Net.IPEndPoint)host.LocalEndPoint!;
            var task = StartGuest(source, scheduler);
            MapAnonymous(source, Data, Protection.Read | Protection.Write);
            var listener = new NetstackSocketInode(1, source.Syscalls.MemfdSuperBlock, ns, System.Net.Sockets.SocketType.Stream);
            var listenerFile = new LinuxFile(new Dentry("listener", listener, null, source.Syscalls.MemfdSuperBlock),
                FileFlags.O_RDWR, source.Syscalls.AnonMount);
            Assert.Equal(0, listener.Bind(listenerFile, task, new System.Net.IPEndPoint(System.Net.IPAddress.Any, 5555)));
            Assert.Equal(0, listener.Listen(listenerFile, task, 4));
            listenerFd = source.Syscalls.AllocFD(listenerFile);
            var udp = new NetstackSocketInode(2, source.Syscalls.MemfdSuperBlock, ns, System.Net.Sockets.SocketType.Dgram);
            var udpFile = new LinuxFile(new Dentry("udp", udp, null, source.Syscalls.MemfdSuperBlock),
                FileFlags.O_RDWR | FileFlags.O_NONBLOCK, source.Syscalls.AnonMount);
            Assert.Equal(0, await udp.ConnectAsync(udpFile, task, new System.Net.IPEndPoint(System.Net.IPAddress.Parse("8.8.4.4"), 0)));
            udpFd = source.Syscalls.AllocFD(udpFile);
            var tcp = new NetstackSocketInode(3, source.Syscalls.MemfdSuperBlock, ns, System.Net.Sockets.SocketType.Stream);
            var tcpFile = new LinuxFile(new Dentry("tcp", tcp, null, source.Syscalls.MemfdSuperBlock),
                FileFlags.O_RDWR | FileFlags.O_NONBLOCK, source.Syscalls.AnonMount);
            var connect = await tcp.ConnectAsync(tcpFile, task, new System.Net.IPEndPoint(System.Net.IPAddress.Parse("8.8.8.8"), 853));
            Assert.True(connect is 0 or -(int)Errno.EINPROGRESS);
            using var peer = await host.AcceptAsync();
            for (var i = 0; i < 1000 && (tcp.Poll(tcpFile, PollEvents.POLLOUT) & PollEvents.POLLOUT) == 0; i++) await Task.Delay(1);
            tcpFd = source.Syscalls.AllocFD(tcpFile);
            var epoll = new EpollInode(4, source.Syscalls.MemfdSuperBlock, scheduler);
            var epollFile = new LinuxFile(new Dentry("epoll", epoll, null, source.Syscalls.MemfdSuperBlock),
                FileFlags.O_RDWR, source.Syscalls.AnonMount);
            epollFd = source.Syscalls.AllocFD(epollFile);
            Assert.Equal(0, epoll.Ctl(task, LinuxConstants.EPOLL_CTL_ADD, tcpFd, tcpFile,
                LinuxConstants.EPOLLIN | LinuxConstants.EPOLLET, 100));
            Assert.Equal(0, epoll.Ctl(task, LinuxConstants.EPOLL_CTL_ADD, udpFd, udpFile,
                LinuxConstants.EPOLLIN | LinuxConstants.EPOLLET, 200));
            task.CPU.InstructionPointer = Code;
            task.CPU.WriteArmRegister(8, 242); task.CPU.WriteArmRegister(0, (ulong)listenerFd);
            task.CPU.WriteArmRegister(1, 0); task.CPU.WriteArmRegister(2, 0); task.CPU.WriteArmRegister(3, 0);
            RunUntil(scheduler, () => Parked(task));
            Assert.Throws<NotSupportedException>(() => Capture(source, scheduler));
            GuestProcessGraphSnapshot? snapshot = null;
            for (var attempt = 0; attempt < 8 && snapshot == null; attempt++)
            {
                try
                {
                    snapshot = GuestProcessGraphCheckpoint.Capture(source, scheduler,
                        file => file.TryGetGuestPath(out var path) ? path : throw new InvalidOperationException(),
                        isolatedPrivateNetwork: true, allowPrivateNetworkLoss: true);
                }
                catch (CheckpointNotQuiescentException) when (attempt < 7)
                {
                    scheduler.Run(scheduler.CurrentTick + scheduler.CurrentRealTick + 25);
                }
            }
            Assert.NotNull(snapshot);
            savedCursor = Assert.IsType<ushort>(snapshot.PrivateNetwork!.AggregateCursor);
            snapshot.Write(image);
        }
        using var target = CreateRuntime();
        using var resumed = new KernelScheduler();
        target.Syscalls.NetworkMode = NetworkMode.Private;
        var targetNs = target.Syscalls.GetOrCreatePrivateNetNamespace();
        image.Position = 0;
        var restoredImage = GuestProcessGraphSnapshot.Read(image);
        Assert.Equal(savedCursor, restoredImage.Files.AggregatePrivateNetworkCursor);
        Assert.Throws<InvalidDataException>(() => GuestProcessGraphCheckpoint.RestoreInto(restoredImage, target, resumed,
            target.Syscalls.ResolveFileSnapshotPath, isolatedPrivateNetwork: true));
        image.Position = 0;
        var malformed = GuestProcessGraphSnapshot.Read(image);
        malformed.Files.AggregatePrivateNetworkCursor = (ushort)(savedCursor + 1);
        Assert.Throws<InvalidDataException>(() => GuestProcessGraphCheckpoint.RestoreInto(malformed, target, resumed,
            target.Syscalls.ResolveFileSnapshotPath, isolatedPrivateNetwork: true, allowPrivateNetworkLoss: true));
        Assert.Empty(resumed.GetProcessesSnapshot());
        using var restored = GuestProcessGraphCheckpoint.RestoreInto(restoredImage, target, resumed,
            target.Syscalls.ResolveFileSnapshotPath, isolatedPrivateNetwork: true, allowPrivateNetworkLoss: true);
        var restoredTask = Assert.Single(restored.Tasks);
        var restoredTcp = target.Syscalls.GetFD(tcpFd, restoredTask)!;
        var tcpInode = Assert.IsType<NetstackSocketInode>(restoredTcp.OpenedInode);
        Assert.Equal(-(int)Errno.EPIPE, await tcpInode.SendAsync(restoredTcp, restoredTask, new byte[1], LinuxConstants.MSG_NOSIGNAL));
        var error = new byte[4];
        Assert.Equal(0, tcpInode.GetSocketOption(restoredTcp, restoredTask, LinuxConstants.SOL_SOCKET, LinuxConstants.SO_ERROR, error, out _));
        Assert.Equal((int)Errno.ECONNRESET, BitConverter.ToInt32(error));
        var restoredUdp = target.Syscalls.GetFD(udpFd, restoredTask)!;
        Assert.Equal(0, Assert.IsType<NetstackSocketInode>(restoredUdp.OpenedInode).Poll(restoredUdp, PollEvents.POLLIN) & PollEvents.POLLERR);
        var restoredEpoll = Assert.IsType<EpollInode>(target.Syscalls.GetFD(epollFd, restoredTask)!.OpenedInode);
        var events = new byte[12];
        Assert.Equal(1, restoredEpoll.TryHarvestNow(events, 1));
        Assert.Equal(100UL, System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(events.AsSpan(4)));
        Assert.True(targetNs.TryAllocateEphemeralPort(out var nextPort));
        Assert.Equal(savedCursor, nextPort);
        targetNs.ReleaseTcpPort(nextPort);
        using var client = targetNs.CreateTcpStream();
        Assert.Equal(0, client.TryConnect(0x0a590002, 5555));
        RunUntil(resumed, () => restoredTask.PendingSyscall == null);
        Assert.IsType<NetstackSocketInode>(target.Syscalls.GetFD((int)restoredTask.CPU.ReturnValue, restoredTask)!.OpenedInode);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void UnixRecvFromRestoresAndConsumesPeerDataOnce(int scenario)
    {
        using var image = new MemoryStream();
        int writerFd, readerFd;
        using (var source = CreateRuntime())
        using (var scheduler = new KernelScheduler())
        {
            var task = StartGuest(source, scheduler);
            MapAnonymous(source, Data, Protection.Read | Protection.Write);
            MapAnonymous(source, Data + Page, Protection.Read | Protection.Write);
            if (scenario == 2)
            {
                task.Process.SignalActions[(int)Signal.SIGUSR1] = new SigAction { Handler = Code + 4 };
                task.CPU.StackPointer = Data + 2 * Page;
            }
            var writer = new UnixSocketInode(1, source.Syscalls.MemfdSuperBlock, System.Net.Sockets.SocketType.Stream, scheduler);
            var reader = new UnixSocketInode(2, source.Syscalls.MemfdSuperBlock, System.Net.Sockets.SocketType.Stream, scheduler);
            writer.ConnectPair(reader); reader.ConnectPair(writer);
            writerFd = source.Syscalls.AllocFD(new LinuxFile(new Dentry("writer", writer, null, source.Syscalls.MemfdSuperBlock),
                FileFlags.O_RDWR, source.Syscalls.AnonMount));
            readerFd = source.Syscalls.AllocFD(new LinuxFile(new Dentry("reader", reader, null, source.Syscalls.MemfdSuperBlock),
                FileFlags.O_RDWR, source.Syscalls.AnonMount));
            Span<byte> length = stackalloc byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(length, 16);
            Assert.True(task.CPU.CopyToUser(Data + 32, length));
            task.CPU.InstructionPointer = Code;
            task.CPU.WriteArmRegister(8, 207); // recvfrom
            task.CPU.WriteArmRegister(0, (ulong)readerFd);
            task.CPU.WriteArmRegister(1, Data + Page);
            task.CPU.WriteArmRegister(2, 4);
            task.CPU.WriteArmRegister(3, 0);
            task.CPU.WriteArmRegister(4, Data);
            task.CPU.WriteArmRegister(5, Data + 32);
            RunUntil(scheduler, () => Parked(task));
            // recvfrom validates socklen at entry but reads its current value
            // again after the actual receive.
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(length, 1);
            Assert.True(task.CPU.CopyToUser(Data + 32, length));
            Capture(source, scheduler).Write(image);
        }
        using var target = CreateRuntime();
        using var resumed = new KernelScheduler();
        image.Position = 0;
        var snapshot = GuestProcessGraphSnapshot.Read(image);
        Assert.Equal("unix-recvfrom", Assert.Single(snapshot.Parked).Wait.Kind);
        using var restored = GuestProcessGraphCheckpoint.RestoreInto(snapshot, target, resumed,
            target.Syscalls.ResolveFileSnapshotPath);
        var taskRestored = Assert.Single(restored.Tasks);
        if (scenario == 1) Assert.Equal(0, target.Memory.Munmap(Data + Page, Page, taskRestored.CPU));
        var writerFile = target.Syscalls.GetFD(writerFd, taskRestored)!;
        if (scenario == 2)
        {
            taskRestored.PostSignal((int)Signal.SIGUSR1);
            RunUntil(resumed, () => taskRestored.PendingSyscall == null);
            Span<byte> saved = stackalloc byte[8];
            Assert.True(taskRestored.CPU.CopyFromUser(taskRestored.CPU.StackPointer + 312, saved));
            Assert.Equal(unchecked((ulong)-(long)Errno.EINTR), System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(saved));
            Assert.Equal(4, writerFile.OpenedInode!.WriteFromHost(taskRestored, writerFile, [1, 2, 3, 4], 0));
            var unconsumed = target.Syscalls.GetFD(readerFd, taskRestored)!;
            Span<byte> queued = stackalloc byte[4];
            Assert.Equal(4, unconsumed.OpenedInode!.ReadToHost(taskRestored, unconsumed, queued, 0));
            Assert.True(queued.SequenceEqual(new byte[] { 1, 2, 3, 4 }));
            return;
        }
        Assert.Equal(4, writerFile.OpenedInode!.WriteFromHost(taskRestored, writerFile, [1, 2, 3, 4], 0));
        RunUntil(resumed, () => taskRestored.PendingSyscall == null);
        Assert.Equal(scenario == 1 ? unchecked((ulong)-(long)Errno.EFAULT) : 4UL, taskRestored.CPU.ReturnValue);
        var readerFile = target.Syscalls.GetFD(readerFd, taskRestored)!;
        Span<byte> leftover = stackalloc byte[4];
        Assert.Equal(-(int)Errno.EAGAIN, readerFile.OpenedInode!.ReadToHost(taskRestored, readerFile, leftover, 0));
        if (scenario == 0)
        {
            Assert.True(taskRestored.CPU.CopyFromUser(Data + Page, leftover));
            Assert.True(leftover.SequenceEqual(new byte[] { 1, 2, 3, 4 }));
            Span<byte> address = stackalloc byte[2];
            Assert.True(taskRestored.CPU.CopyFromUser(Data, address));
            Assert.Equal((byte)LinuxConstants.AF_UNIX, address[0]);
            Span<byte> length = stackalloc byte[4];
            Assert.True(taskRestored.CPU.CopyFromUser(Data + 32, length));
            Assert.Equal(2, System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(length));
        }
    }

    [Theory]
    [InlineData(0)] // Complete after a second fragment.
    [InlineData(1)] // EOF after a partial receive.
    [InlineData(2)] // Signal after a partial receive.
    [InlineData(3)] // A passed descriptor ends the receive and is discarded.
    public void UnixRecvFromWaitAllRestoresAndHandlesFragmentedData(int scenario)
    {
        using var image = new MemoryStream();
        int writerFd;
        using (var source = CreateRuntime())
        using (var scheduler = new KernelScheduler())
        {
            var task = StartGuest(source, scheduler);
            MapAnonymous(source, Data, Protection.Read | Protection.Write);
            MapAnonymous(source, Data + Page, Protection.Read | Protection.Write);
            if (scenario == 2)
            {
                task.Process.SignalActions[(int)Signal.SIGUSR1] = new SigAction { Handler = Code + 4 };
                task.CPU.StackPointer = Data + 2 * Page;
            }
            var writer = new UnixSocketInode(1, source.Syscalls.MemfdSuperBlock, System.Net.Sockets.SocketType.Stream, scheduler);
            var reader = new UnixSocketInode(2, source.Syscalls.MemfdSuperBlock, System.Net.Sockets.SocketType.Stream, scheduler);
            writer.ConnectPair(reader); reader.ConnectPair(writer);
            writerFd = source.Syscalls.AllocFD(new LinuxFile(new Dentry("writer", writer, null, source.Syscalls.MemfdSuperBlock), FileFlags.O_RDWR, source.Syscalls.AnonMount));
            var readerFd = source.Syscalls.AllocFD(new LinuxFile(new Dentry("reader", reader, null, source.Syscalls.MemfdSuperBlock), FileFlags.O_RDWR, source.Syscalls.AnonMount));
            task.CPU.InstructionPointer = Code;
            task.CPU.WriteArmRegister(8, 207);
            task.CPU.WriteArmRegister(0, (ulong)readerFd);
            task.CPU.WriteArmRegister(1, Data);
            task.CPU.WriteArmRegister(2, 4);
            task.CPU.WriteArmRegister(3, LinuxConstants.MSG_WAITALL);
            task.CPU.WriteArmRegister(4, 0);
            task.CPU.WriteArmRegister(5, 0);
            RunUntil(scheduler, () => Parked(task));
            Capture(source, scheduler).Write(image);
        }
        using var target = CreateRuntime();
        using var resumed = new KernelScheduler();
        image.Position = 0;
        var snapshot = GuestProcessGraphSnapshot.Read(image);
        Assert.Equal("unix-recvfrom", Assert.Single(snapshot.Parked).Wait.Kind);
        using var restored = GuestProcessGraphCheckpoint.RestoreInto(snapshot, target, resumed, target.Syscalls.ResolveFileSnapshotPath);
        var taskRestored = Assert.Single(restored.Tasks);
        var writerFile = target.Syscalls.GetFD(writerFd, taskRestored)!;
        Assert.Equal(2, writerFile.OpenedInode!.WriteFromHost(taskRestored, writerFile, [1, 2], 0));
        resumed.Run(resumed.CurrentTick + resumed.CurrentRealTick + 25);
        Assert.NotNull(taskRestored.PendingSyscall);
        Assert.Throws<CheckpointNotQuiescentException>(() => Capture(target, resumed));
        if (scenario == 0)
            Assert.Equal(2, writerFile.OpenedInode!.WriteFromHost(taskRestored, writerFile, [3, 4], 0));
        else if (scenario == 1)
            Assert.True(target.Syscalls.TryFreeFD(writerFd));
        else if (scenario == 2)
            taskRestored.PostSignal((int)Signal.SIGUSR1);
        else
        {
            var writer = Assert.IsType<UnixSocketInode>(writerFile.OpenedInode);
            Assert.Equal(1, writer.SendMessageAsync(writerFile, taskRestored, [3], [writerFile], 0).GetAwaiter().GetResult());
        }
        RunUntil(resumed, () => taskRestored.PendingSyscall == null);
        if (scenario == 2)
        {
            Span<byte> saved = stackalloc byte[8];
            Assert.True(taskRestored.CPU.CopyFromUser(taskRestored.CPU.StackPointer + 312, saved));
            Assert.Equal(2UL, System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(saved));
        }
        else Assert.Equal(scenario == 0 ? 4UL : scenario == 3 ? 3UL : 2UL, taskRestored.CPU.ReturnValue);
        Span<byte> bytes = stackalloc byte[4];
        Assert.True(taskRestored.CPU.CopyFromUser(Data, bytes));
        Assert.Equal((byte)1, bytes[0]); Assert.Equal((byte)2, bytes[1]);
        if (scenario is 0 or 3) Assert.Equal((byte)3, bytes[2]);
        if (scenario == 0) Assert.Equal((byte)4, bytes[3]);
        if (scenario == 3)
        {
            Assert.True(target.Syscalls.TryFreeFD(writerFd));
            Assert.True(writerFile.IsClosed);
        }
    }

    [Theory]
    [InlineData(0)] // Read coalesces available stream messages.
    [InlineData(1)] // EOF before data.
    [InlineData(2)] // Interrupted before data.
    [InlineData(3)] // Received rights are discarded.
    [InlineData(4)] // Guest buffer disappears before completion.
    public void UnixStreamReadRestoresIntoFreshGraph(int scenario)
    {
        using var image = new MemoryStream();
        int writerFd;
        using (var source = CreateRuntime())
        using (var scheduler = new KernelScheduler())
        {
            var task = StartGuest(source, scheduler);
            MapAnonymous(source, Data, Protection.Read | Protection.Write);
            MapAnonymous(source, Data + Page, Protection.Read | Protection.Write);
            if (scenario == 2)
            {
                task.Process.SignalActions[(int)Signal.SIGUSR1] = new SigAction { Handler = Code + 4 };
                task.CPU.StackPointer = Data + 2 * Page;
            }
            var writer = new UnixSocketInode(1, source.Syscalls.MemfdSuperBlock, System.Net.Sockets.SocketType.Stream, scheduler);
            var reader = new UnixSocketInode(2, source.Syscalls.MemfdSuperBlock, System.Net.Sockets.SocketType.Stream, scheduler);
            writer.ConnectPair(reader); reader.ConnectPair(writer);
            writerFd = source.Syscalls.AllocFD(new LinuxFile(new Dentry("writer", writer, null, source.Syscalls.MemfdSuperBlock), FileFlags.O_RDWR, source.Syscalls.AnonMount));
            var readerFd = source.Syscalls.AllocFD(new LinuxFile(new Dentry("reader", reader, null, source.Syscalls.MemfdSuperBlock), FileFlags.O_RDWR, source.Syscalls.AnonMount));
            task.CPU.InstructionPointer = Code;
            task.CPU.WriteArmRegister(8, 63); // AArch64 read; canonical syscall 3.
            task.CPU.WriteArmRegister(0, (ulong)readerFd);
            task.CPU.WriteArmRegister(1, Data);
            task.CPU.WriteArmRegister(2, 4);
            RunUntil(scheduler, () => Parked(task));
            Capture(source, scheduler).Write(image);
        }
        using var target = CreateRuntime();
        using var resumed = new KernelScheduler();
        image.Position = 0;
        var snapshot = GuestProcessGraphSnapshot.Read(image);
        Assert.Equal("unix-read", Assert.Single(snapshot.Parked).Wait.Kind);
        using var restored = GuestProcessGraphCheckpoint.RestoreInto(snapshot, target, resumed, target.Syscalls.ResolveFileSnapshotPath);
        var taskRestored = Assert.Single(restored.Tasks);
        var writerFile = target.Syscalls.GetFD(writerFd, taskRestored)!;
        if (scenario == 1) Assert.True(target.Syscalls.TryFreeFD(writerFd));
        else if (scenario == 2) taskRestored.PostSignal((int)Signal.SIGUSR1);
        else if (scenario == 3)
        {
            var writer = Assert.IsType<UnixSocketInode>(writerFile.OpenedInode);
            Assert.Equal(1, writer.SendMessageAsync(writerFile, taskRestored, [7], [writerFile], 0).GetAwaiter().GetResult());
        }
        else
        {
            if (scenario == 4) Assert.Equal(0, target.Memory.Munmap(Data, Page, taskRestored.CPU));
            Assert.Equal(2, writerFile.OpenedInode!.WriteFromHost(taskRestored, writerFile, [1, 2], 0));
            Assert.Equal(2, writerFile.OpenedInode!.WriteFromHost(taskRestored, writerFile, [3, 4], 0));
        }
        RunUntil(resumed, () => taskRestored.PendingSyscall == null);
        if (scenario == 2)
        {
            Span<byte> saved = stackalloc byte[8];
            Assert.True(taskRestored.CPU.CopyFromUser(taskRestored.CPU.StackPointer + 312, saved));
            Assert.Equal(unchecked((ulong)-(long)Errno.EINTR), System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(saved));
        }
        else Assert.Equal(scenario switch { 0 => 4UL, 1 => 0UL, 3 => 1UL, _ => unchecked((ulong)-(long)Errno.EFAULT) }, taskRestored.CPU.ReturnValue);
        if (scenario is 0 or 3)
        {
            Span<byte> bytes = stackalloc byte[4];
            Assert.True(taskRestored.CPU.CopyFromUser(Data, bytes));
            if (scenario == 0) Assert.True(bytes.SequenceEqual(new byte[] { 1, 2, 3, 4 }));
            else
            {
                Assert.Equal((byte)7, bytes[0]);
                Assert.True(target.Syscalls.TryFreeFD(writerFd));
                Assert.True(writerFile.IsClosed);
            }
        }
    }

    [Fact]
    public void UnixRecvFromAndRecvMsgRestoreOneSharedQueue()
    {
        using var image = new MemoryStream();
        int writerFd, firstTid, secondTid;
        using (var source = CreateRuntime())
        using (var scheduler = new KernelScheduler())
        {
            var first = StartGuest(source, scheduler);
            MapAnonymous(source, Data, Protection.Read | Protection.Write);
            var writer = new UnixSocketInode(1, source.Syscalls.MemfdSuperBlock, System.Net.Sockets.SocketType.Stream, scheduler);
            var reader = new UnixSocketInode(2, source.Syscalls.MemfdSuperBlock, System.Net.Sockets.SocketType.Stream, scheduler);
            writer.ConnectPair(reader); reader.ConnectPair(writer);
            writerFd = source.Syscalls.AllocFD(new LinuxFile(new Dentry("writer", writer, null, source.Syscalls.MemfdSuperBlock),
                FileFlags.O_RDWR, source.Syscalls.AnonMount));
            var readerFd = source.Syscalls.AllocFD(new LinuxFile(new Dentry("reader", reader, null, source.Syscalls.MemfdSuperBlock),
                FileFlags.O_RDWR, source.Syscalls.AnonMount));
            Span<byte> header = stackalloc byte[56]; header.Clear();
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(header[16..], Data + 96);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(header[24..], 1);
            Assert.True(first.CPU.CopyToUser(Data, header));
            Span<byte> vector = stackalloc byte[16]; vector.Clear();
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(vector, Data + 256);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(vector[8..], 1);
            Assert.True(first.CPU.CopyToUser(Data + 96, vector));
            first.CPU.InstructionPointer = Code;
            first.CPU.WriteArmRegister(8, 212); first.CPU.WriteArmRegister(0, (ulong)readerFd);
            first.CPU.WriteArmRegister(1, Data); first.CPU.WriteArmRegister(2, 0);
            RunUntil(scheduler, () => Parked(first)); firstTid = first.TID;
            var second = new FiberTask(scheduler.AllocateTaskId(), first.Process, first.CPU.Clone(true), scheduler);
            source.Syscalls.InheritTaskFileDescriptors(first, second, true);
            source.Syscalls.RegisterEngine(second.CPU); secondTid = second.TID;
            second.CPU.InstructionPointer = Code;
            second.CPU.WriteArmRegister(8, 207); second.CPU.WriteArmRegister(0, (ulong)readerFd);
            second.CPU.WriteArmRegister(1, Data + 300); second.CPU.WriteArmRegister(2, 1);
            second.CPU.WriteArmRegister(3, 0); second.CPU.WriteArmRegister(4, 0); second.CPU.WriteArmRegister(5, 0);
            RunUntil(scheduler, () => Parked(second));
            var snapshot = Capture(source, scheduler);
            Assert.Equal(new[] { "unix-recvmsg", "unix-recvfrom" },
                snapshot.Parked.OrderBy(item => item.Wait.Ordinal).Select(item => item.Wait.Kind));
            snapshot.Write(image);
        }
        using var target = CreateRuntime(); using var resumed = new KernelScheduler();
        image.Position = 0;
        using var restored = GuestProcessGraphCheckpoint.RestoreInto(GuestProcessGraphSnapshot.Read(image),
            target, resumed, target.Syscalls.ResolveFileSnapshotPath);
        var firstRestored = restored.Tasks.Single(task => task.TID == firstTid);
        var secondRestored = restored.Tasks.Single(task => task.TID == secondTid);
        var writerFile = target.Syscalls.GetFD(writerFd, firstRestored)!;
        Assert.Equal(1, writerFile.OpenedInode!.WriteFromHost(firstRestored, writerFile, [42], 0));
        RunUntil(resumed, () => secondRestored.PendingSyscall == null);
        Assert.True(Parked(firstRestored));
        Assert.Equal(1, writerFile.OpenedInode.WriteFromHost(firstRestored, writerFile, [43], 0));
        RunUntil(resumed, () => firstRestored.PendingSyscall == null);
        Span<byte> result = stackalloc byte[1];
        Assert.True(firstRestored.CPU.CopyFromUser(Data + 256, result)); Assert.Equal(43, result[0]);
        Assert.True(secondRestored.CPU.CopyFromUser(Data + 300, result)); Assert.Equal(42, result[0]);
    }

    [Fact]
    public void UnixRecvMsgRestoresEntryVectorsAndConsumesDataOnce()
    {
        using var image = new MemoryStream();
        int writerFd;
        using (var source = CreateRuntime())
        using (var scheduler = new KernelScheduler())
        {
            var task = StartGuest(source, scheduler);
            MapAnonymous(source, Data, Protection.Read | Protection.Write);
            var writer = new UnixSocketInode(1, source.Syscalls.MemfdSuperBlock, System.Net.Sockets.SocketType.Stream, scheduler);
            var reader = new UnixSocketInode(2, source.Syscalls.MemfdSuperBlock, System.Net.Sockets.SocketType.Stream, scheduler);
            writer.ConnectPair(reader);
            reader.ConnectPair(writer);
            writerFd = source.Syscalls.AllocFD(new LinuxFile(new Dentry(FsName.FromString("writer"), writer, null,
                source.Syscalls.MemfdSuperBlock), FileFlags.O_RDWR, source.Syscalls.AnonMount));
            var readerFd = source.Syscalls.AllocFD(new LinuxFile(new Dentry(FsName.FromString("reader"), reader, null,
                source.Syscalls.MemfdSuperBlock), FileFlags.O_RDWR, source.Syscalls.AnonMount));
            Span<byte> header = stackalloc byte[56];
            header.Clear();
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(header[16..], Data + 64);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(header[24..], 2);
            Assert.True(task.CPU.CopyToUser(Data, header));
            Span<byte> vectors = stackalloc byte[32];
            vectors.Clear();
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(vectors, Data + 256);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(vectors[8..], 4);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(vectors[16..], Data + 264);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(vectors[24..], 4);
            Assert.True(task.CPU.CopyToUser(Data + 64, vectors));
            task.CPU.InstructionPointer = Code;
            task.CPU.WriteArmRegister(8, 212);
            task.CPU.WriteArmRegister(0, (ulong)readerFd);
            task.CPU.WriteArmRegister(1, Data);
            task.CPU.WriteArmRegister(2, 0);
            RunUntil(scheduler, () => Parked(task));
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(vectors, Data + 320);
            Assert.True(task.CPU.CopyToUser(Data + 64, vectors));
            Capture(source, scheduler).Write(image);
        }
        using var target = CreateRuntime();
        using var resumed = new KernelScheduler();
        image.Position = 0;
        var snapshot = GuestProcessGraphSnapshot.Read(image);
        Assert.Equal("unix-recvmsg", Assert.Single(snapshot.Parked).Wait.Kind);
        using var restored = GuestProcessGraphCheckpoint.RestoreInto(snapshot, target, resumed,
            target.Syscalls.ResolveFileSnapshotPath);
        var taskRestored = Assert.Single(restored.Tasks);
        var writerRestored = target.Syscalls.GetFD(writerFd, taskRestored)!;
        Assert.Equal(8, writerRestored.OpenedInode!.WriteFromHost(taskRestored, writerRestored, [1, 2, 3, 4, 5, 6, 7, 8], 0));
        RunUntil(resumed, () => taskRestored.PendingSyscall == null);
        Assert.Equal(8UL, taskRestored.CPU.ReturnValue);
        Span<byte> copied = stackalloc byte[4];
        Assert.True(taskRestored.CPU.CopyFromUser(Data + 256, copied));
        Assert.True(copied.SequenceEqual(new byte[] { 1, 2, 3, 4 }));
        Assert.True(taskRestored.CPU.CopyFromUser(Data + 264, copied));
        Assert.True(copied.SequenceEqual(new byte[] { 5, 6, 7, 8 }));
        Assert.True(taskRestored.CPU.CopyFromUser(Data + 320, copied));
        Assert.Equal(0u, System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(copied));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NetlinkRecvMsgRestoresEntryVectorsAndConsumesPacketOnce(bool managedNat)
    {
        using var image = new MemoryStream();
        int socketFd;
        using (var source = CreateRuntime())
        using (var scheduler = new KernelScheduler())
        {
            if (managedNat)
            {
                source.Syscalls.NetworkMode = NetworkMode.Private;
                _ = source.Syscalls.GetOrCreatePrivateNetNamespace();
            }
            var task = StartGuest(source, scheduler);
            MapAnonymous(source, Data, Protection.Read | Protection.Write);
            var inode = new NetlinkSocketInode(1, source.Syscalls.MemfdSuperBlock, scheduler, source.Syscalls.GuestNetworkState);
            var file = new LinuxFile(new Dentry(FsName.FromString("netlink"), inode, null, source.Syscalls.MemfdSuperBlock),
                FileFlags.O_RDWR, source.Syscalls.AnonMount);
            if (managedNat) Assert.Equal(0, inode.Bind(task, new NetlinkSocketAddress(333, LinuxConstants.RTMGRP_LINK)));
            socketFd = source.Syscalls.AllocFD(file);
            Span<byte> header = stackalloc byte[56];
            header.Clear();
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(header, Data + 400);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(header[8..], 12);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(header[16..], Data + 64);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(header[24..], 2);
            Assert.True(task.CPU.CopyToUser(Data, header));
            Span<byte> vectors = stackalloc byte[32];
            vectors.Clear();
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(vectors, Data + 256);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(vectors[8..], 4);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(vectors[16..], Data + 264);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(vectors[24..], 4);
            Assert.True(task.CPU.CopyToUser(Data + 64, vectors));
            task.CPU.InstructionPointer = Code;
            task.CPU.WriteArmRegister(8, 212); // recvmsg
            task.CPU.WriteArmRegister(0, (ulong)socketFd);
            task.CPU.WriteArmRegister(1, Data);
            task.CPU.WriteArmRegister(2, LinuxConstants.MSG_TRUNC);
            RunUntil(scheduler, () => Parked(task));
            // Another thread could change these user descriptors while the syscall sleeps;
            // the entered receive retains its original vectors.
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(vectors, Data + 320);
            Assert.True(task.CPU.CopyToUser(Data + 64, vectors));
            if (managedNat) GuestProcessGraphCheckpoint.Capture(source, scheduler,
                f => f.TryGetGuestPath(out var path) ? path : throw new InvalidOperationException(), isolatedPrivateNetwork: true).Write(image);
            else Capture(source, scheduler).Write(image);
        }
        using var target = CreateRuntime();
        using var resumed = new KernelScheduler();
        if (managedNat)
        {
            target.Syscalls.NetworkMode = NetworkMode.Private;
            _ = target.Syscalls.GetOrCreatePrivateNetNamespace();
        }
        image.Position = 0;
        var snapshot = GuestProcessGraphSnapshot.Read(image);
        Assert.Equal("netlink-recvmsg", Assert.Single(snapshot.Parked).Wait.Kind);
        using var restored = GuestProcessGraphCheckpoint.RestoreInto(snapshot, target, resumed,
            target.Syscalls.ResolveFileSnapshotPath, isolatedPrivateNetwork: managedNat);
        var taskRestored = Assert.Single(restored.Tasks);
        var fileRestored = target.Syscalls.GetFD(socketFd, taskRestored)!;
        var socket = Assert.IsType<NetlinkSocketInode>(fileRestored.OpenedInode);
        Span<byte> request = stackalloc byte[16];
        request.Clear();
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(request, 16);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(request[4..], LinuxConstants.RTM_GETLINK);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(request[6..], LinuxConstants.NLM_F_REQUEST | LinuxConstants.NLM_F_DUMP);
        if (managedNat) Assert.Equal(0, target.Syscalls.GuestNetworkState.SetInterfaceMtu("lo", 1500));
        else Assert.Equal(16, socket.WriteFromHost(taskRestored, fileRestored, request, 0));
        RunUntil(resumed, () => taskRestored.PendingSyscall == null);
        Assert.True(taskRestored.CPU.ReturnValue > 8);
        Span<byte> copied = stackalloc byte[4];
        Assert.True(taskRestored.CPU.CopyFromUser(Data + 256, copied));
        Assert.Equal(taskRestored.CPU.ReturnValue, (ulong)System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(copied));
        Assert.True(taskRestored.CPU.CopyFromUser(Data + 320, copied));
        Assert.Equal(0u, System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(copied));
        Span<byte> flags = stackalloc byte[4];
        Assert.True(taskRestored.CPU.CopyFromUser(Data + 48, flags));
        Assert.True((System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(flags) & LinuxConstants.MSG_TRUNC) != 0);
        Span<byte> name = stackalloc byte[12];
        Assert.True(taskRestored.CPU.CopyFromUser(Data + 400, name));
        Assert.Equal((ushort)LinuxConstants.AF_NETLINK, System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(name));
    }

    [Fact]
    public void RelativeSleepRestoresTheSavedDelayAndRejectsAMissingTimer()
    {
        using var image = new MemoryStream();
        using (var source = CreateRuntime())
        using (var scheduler = new KernelScheduler())
        {
            var sleeper = StartGuest(source, scheduler);
            MapAnonymous(source, Data, Protection.Read | Protection.Write);
            Span<byte> request = stackalloc byte[16];
            request.Clear();
            System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(request[8..], 750_000_000);
            Assert.True(source.Engine.CopyToUser(Data, request));
            sleeper.CPU.InstructionPointer = Code;
            sleeper.CPU.WriteArmRegister(8, 101); // nanosleep
            sleeper.CPU.WriteArmRegister(0, Data);
            sleeper.CPU.WriteArmRegister(1, 0);
            RunUntil(scheduler, () => Parked(sleeper));
            Capture(source, scheduler).Write(image);
        }

        image.Position = 0;
        var malformed = GuestProcessGraphSnapshot.Read(image);
        var invalidWait = Assert.Single(malformed.Parked);
        invalidWait.TimerDelay = null;
        invalidWait.TimerOrder = -1;
        using (var failedTarget = CreateRuntime())
        using (var failedScheduler = new KernelScheduler())
        {
            malformed.Version = 1;
            Assert.Throws<InvalidDataException>(() => GuestProcessGraphCheckpoint.RestoreInto(malformed, failedTarget,
                failedScheduler, failedTarget.Syscalls.ResolveFileSnapshotPath));
            malformed.Version = 2;
            Assert.Throws<InvalidDataException>(() => GuestProcessGraphCheckpoint.RestoreInto(malformed, failedTarget,
                failedScheduler, failedTarget.Syscalls.ResolveFileSnapshotPath));
            Assert.Empty(failedScheduler.GetProcessesSnapshot());
            Assert.Null(failedScheduler.TimerSystem.GetNextExpiration());
        }

        using var target = CreateRuntime();
        using var resumed = new KernelScheduler();
        image.Position = 0;
        var snapshot = GuestProcessGraphSnapshot.Read(image);
        var wait = Assert.Single(snapshot.Parked);
        Assert.Equal("sleep", wait.Wait.Kind);
        var remaining = Assert.IsType<long>(wait.TimerDelay);
        Assert.InRange(remaining, 1, 749);
        var earliestRearm = resumed.CheckpointTimerNow;
        using var restored = GuestProcessGraphCheckpoint.RestoreInto(snapshot, target, resumed,
            target.Syscalls.ResolveFileSnapshotPath);
        var task = Assert.Single(restored.Tasks);
        Assert.True(Parked(task));
        Assert.InRange(task.CheckpointWaitTimer!.ExpirationTick - remaining, earliestRearm, resumed.CheckpointTimerNow);
        resumed.Run(resumed.CurrentTick + resumed.CurrentRealTick + remaining + 100);
        Assert.Null(task.PendingSyscall);
        Assert.Equal(0UL, task.CPU.ReturnValue);
    }

    [Fact]
    public async Task SharedFutexOnMountedTmpfsRestoresAliasesAndFileOffset()
    {
        const ulong peerAddress = 0x30000;
        using var image = new MemoryStream();
        int waiterTid, peerTid;
        var (sourceRuntime, sourceBaseline) = CreateFutexMountRuntime();
        using (var source = sourceRuntime)
        using (var scheduler = new KernelScheduler())
        {
            var root = source.Syscalls.RootMount!;
            var fsType = FileSystemRegistry.Get("tmpfs")!;
            var sb = fsType.CreateFileSystem(source.Syscalls.DeviceNumbers, source.MemoryContext).ReadSuper(fsType, 0, "", null);
            var mount = new Mount(sb, sb.Root) { FsType = "tmpfs", Source = "tmpfs", Options = "rw" };
            source.Syscalls.RegisterMount(mount, root, root.Root.Inode!.Lookup("mnt")!);
            var alias = mount.Clone(mount.Root); alias.Source = "/mnt"; alias.FsType = "none";
            source.Syscalls.RegisterMount(alias, root, root.Root.Inode.Lookup("alias")!);
            var dentry = new Dentry(FsName.FromString("data"), null, mount.Root, sb);
            Assert.Equal(0, mount.Root.Inode!.Create(dentry, 420, 0, 0));
            Assert.Equal(0, dentry.Inode!.Truncate(2 * Page));
            var firstFile = new LinuxFile(source.Syscalls.PathWalk("/mnt/data"), FileFlags.O_RDWR);
            var secondFile = new LinuxFile(source.Syscalls.PathWalk("/alias/data"), FileFlags.O_RDWR);
            Assert.Same(firstFile.OpenedInode, secondFile.OpenedInode);
            var waiter = StartGuest(source, scheduler);
            source.Syscalls.AllocFD(firstFile); source.Syscalls.AllocFD(secondFile);
            firstFile.Get();
            Assert.Equal(Data, source.Memory.Mmap(Data, Page, Protection.Read | Protection.Write,
                MapFlags.Shared | MapFlags.Fixed, firstFile, Page, "mounted-futex", source.Engine));
            var peer = await waiter.Clone(0, 0, 0, 0, 0);
            waiterTid = waiter.TID; peerTid = peer.TID;
            peer.CPU.InstructionPointer = Code + 4;
            secondFile.Get();
            Assert.Equal(peerAddress, peer.Process.Mem.Mmap(peerAddress, Page, Protection.Read | Protection.Write,
                MapFlags.Shared | MapFlags.Fixed, secondFile, Page, "alias-futex", peer.CPU));
            Assert.Equal(0, peer.Process.Mem.Munmap(Data, Page, peer.CPU));
            WaitOnFutex(waiter, Data, shared: true);
            RunUntil(scheduler, () => Parked(waiter));
            var snapshot = GuestProcessGraphCheckpoint.Capture(source, scheduler,
                file => file.TryGetGuestPath(out var path) ? path : throw new InvalidOperationException(), sourceBaseline);
            Assert.Equal("shared-file", Assert.Single(snapshot.Parked).Wait.FutexKey!.Kind);
            Assert.Single(snapshot.Files.SharedFutexFiles);
            snapshot.Write(image);
        }
        var (targetRuntime, targetBaseline) = CreateFutexMountRuntime();
        using var target = targetRuntime;
        using var resumed = new KernelScheduler();
        image.Position = 0;
        var snapshotRestored = GuestProcessGraphSnapshot.Read(image);
        foreach (var duplicate in new[] { false, true })
        {
            image.Position = 0;
            var malformed = GuestProcessGraphSnapshot.Read(image);
            var group = Assert.Single(malformed.Files.SharedFutexFiles);
            Assert.True(group.Count >= 2);
            if (duplicate) malformed.Files.SharedFutexFiles.Add([group[0]]);
            else group.RemoveAt(0);
            var (rejectedRuntime, rejectedBaseline) = CreateFutexMountRuntime();
            using var rejected = rejectedRuntime; using var rejectedScheduler = new KernelScheduler();
            Assert.Throws<InvalidDataException>(() => GuestProcessGraphCheckpoint.RestoreInto(malformed, rejected,
                rejectedScheduler, rejected.Syscalls.ResolveFileSnapshotPath, rejectedBaseline));
            Assert.Empty(rejectedScheduler.GetProcessesSnapshot());
        }
        using var restored = GuestProcessGraphCheckpoint.RestoreInto(snapshotRestored, target, resumed,
            target.Syscalls.ResolveFileSnapshotPath, targetBaseline);
        var restoredWaiter = restored.Tasks.Single(task => task.TID == waiterTid);
        var restoredPeer = restored.Tasks.Single(task => task.TID == peerTid);
        Assert.Same(target.Memory.FindVmArea(Data)!.File!.OpenedInode,
            restoredPeer.Process.Mem.FindVmArea(peerAddress)!.File!.OpenedInode);
        restoredPeer.CPU.InstructionPointer = Code;
        restoredPeer.CPU.WriteArmRegister(8, 98); // futex
        restoredPeer.CPU.WriteArmRegister(0, peerAddress);
        restoredPeer.CPU.WriteArmRegister(1, LinuxConstants.FUTEX_WAKE);
        restoredPeer.CPU.WriteArmRegister(2, 1);
        restoredPeer.CPU.WriteArmRegister(3, 0);
        restoredPeer.CPU.WriteArmRegister(4, 0);
        restoredPeer.CPU.WriteArmRegister(5, 0);
        RunUntil(resumed, () => restoredWaiter.PendingSyscall == null);
        Assert.Equal(1UL, restoredPeer.CPU.ReturnValue);
        Assert.Equal(0UL, restoredWaiter.CPU.ReturnValue);
    }

    [Fact]
    public async Task SharedFutexOnOverlayUpperPreservesDescriptionIdentity()
    {
        const ulong peerAddress = 0x30000;
        static (KernelRuntime Runtime, CheckpointMountBaseline Baseline, OverlayCheckpointRestore? Restore) Runtime(OverlayCheckpoint? state = null)
        {
            var runtime = KernelRuntime.BootstrapBare(false, null, null, initializeVdso: false);
            runtime.Engine.SelectArchitecture(GuestArchitecture.AArch64);
            var layerType = FileSystemRegistry.Get("layerfs")!;
            var tmpType = FileSystemRegistry.Get("tmpfs")!;
            var overlayType = FileSystemRegistry.Get("overlay")!;
            var lower = (LayerSuperBlock)layerType.CreateFileSystem(runtime.Syscalls.DeviceNumbers, runtime.MemoryContext)
                .ReadSuper(layerType, 0, "", new LayerMountOptions { Index = new LayerIndex() });
            var upper = (TmpfsSuperBlock)tmpType.CreateFileSystem(runtime.Syscalls.DeviceNumbers, runtime.MemoryContext)
                .ReadSuper(tmpType, 0, "", null);
            var restored = state?.Restore([lower], overlayType, tmpType, runtime.Syscalls.DeviceNumbers, runtime.MemoryContext);
            var overlay = restored?.SuperBlock ?? (OverlaySuperBlock)overlayType.CreateFileSystem(runtime.Syscalls.DeviceNumbers, runtime.MemoryContext)
                .ReadSuper(overlayType, 0, "", new OverlayMountOptions { Lower = lower, Upper = upper });
            runtime.Syscalls.MountRoot(overlay, new SyscallManager.RootMountOptions { Source = "overlay", FsType = "overlay" });
            return (runtime, runtime.Syscalls.CaptureCheckpointMountBaseline(), restored);
        }
        using var image = new MemoryStream();
        int waiterTid, peerTid;
        var (sourceRuntime, baseline, _) = Runtime();
        using (var source = sourceRuntime)
        using (var scheduler = new KernelScheduler())
        {
            var root = source.Syscalls.RootMount!.Root;
            var entry = new Dentry("shared", null, root, root.SuperBlock);
            Assert.Equal(0, root.Inode!.Create(entry, 420, 0, 0));
            Assert.Equal(0, entry.Inode!.Truncate(Page));
            var first = new LinuxFile(source.Syscalls.PathWalk("/shared"), FileFlags.O_RDWR);
            var second = new LinuxFile(source.Syscalls.PathWalk("/shared"), FileFlags.O_RDWR);
            Assert.Same(first.OpenedInode, second.OpenedInode);
            var waiter = StartGuest(source, scheduler);
            source.Syscalls.AllocFD(first); source.Syscalls.AllocFD(second);
            first.Get();
            Assert.Equal(Data, source.Memory.Mmap(Data, Page, Protection.Read | Protection.Write,
                MapFlags.Shared | MapFlags.Fixed, first, 0, "upper-futex", source.Engine));
            var peer = await waiter.Clone(0, 0, 0, 0, 0);
            waiterTid = waiter.TID; peerTid = peer.TID;
            peer.CPU.InstructionPointer = Code + 4;
            second.Get();
            Assert.Equal(peerAddress, peer.Process.Mem.Mmap(peerAddress, Page, Protection.Read | Protection.Write,
                MapFlags.Shared | MapFlags.Fixed, second, 0, "upper-alias-futex", peer.CPU));
            Assert.Equal(0, peer.Process.Mem.Munmap(Data, Page, peer.CPU));
            WaitOnFutex(waiter, Data, shared: true);
            RunUntil(scheduler, () => Parked(waiter));
            GuestProcessGraphCheckpoint.Capture(source, scheduler,
                file => file.TryGetGuestPath(out var path) ? path : throw new InvalidOperationException(), baseline).Write(image);
        }
        image.Position = 0;
        var snapshot = GuestProcessGraphSnapshot.Read(image);
        var (targetRuntime, targetBaseline, overlay) = Runtime(snapshot.RootOverlay);
        using var target = targetRuntime; using var staged = overlay; using var resumed = new KernelScheduler();
        using var restored = GuestProcessGraphCheckpoint.RestoreInto(snapshot, target, resumed,
            target.Syscalls.ResolveFileSnapshotPath, targetBaseline, staged);
        var waiterRestored = restored.Tasks.Single(task => task.TID == waiterTid);
        var peerRestored = restored.Tasks.Single(task => task.TID == peerTid);
        var peerInode = peerRestored.Process.Mem.FindVmArea(peerAddress)!.File!.OpenedInode!;
        Assert.Same(target.Memory.FindVmArea(Data)!.File!.OpenedInode, peerInode);
        Assert.Equal(1, peerRestored.Process.Syscalls.Futex.Wake(FutexKey.SharedFile(peerInode, 0, 0), 1, WaitMask));
        RunUntil(resumed, () => waiterRestored.PendingSyscall == null);
        Assert.Equal(0UL, waiterRestored.CPU.ReturnValue);
    }

    private static (KernelRuntime Runtime, CheckpointMountBaseline Baseline) CreateFutexMountRuntime()
    {
        var runtime = KernelRuntime.BootstrapBare(false, null, null, initializeVdso: false);
        runtime.Engine.SelectArchitecture(GuestArchitecture.AArch64);
        var type = FileSystemRegistry.Get("tmpfs")!;
        var root = type.CreateFileSystem(runtime.Syscalls.DeviceNumbers, runtime.MemoryContext).ReadSuper(type, 0, "", null);
        runtime.Syscalls.MountRoot(root, new SyscallManager.RootMountOptions { Source = "root", FsType = "tmpfs" });
        foreach (var name in new[] { "mnt", "alias" })
        {
            var directory = new Dentry(FsName.FromString(name), null, root.Root, root);
            Assert.Equal(0, root.Root.Inode!.Mkdir(directory, 493, 0, 0));
        }
        return (runtime, runtime.Syscalls.CaptureCheckpointMountBaseline());
    }

    [Fact]
    public async Task SharedFutexRestoresAsTheSameWaitObjectAcrossProcesses()
    {
        const ulong remappedData = 0x30000;
        using var image = new MemoryStream();
        int waiterTid, peerTid;
        using (var source = CreateRuntime())
        using (var scheduler = new KernelScheduler())
        {
            var waiter = StartGuest(source, scheduler);
            var file = source.MemoryContext.CreateMemfdFile("futex", FileFlags.O_RDWR, 0x180, 0, 0,
                true, false, false, source.Syscalls.AnonMount);
            Assert.Equal(0, file.OpenedInode!.Truncate(Page));
            Assert.True(source.Syscalls.AllocFD(file) >= 0);
            file.Get();
            Assert.Equal(Data, source.Memory.Mmap(Data, Page, Protection.Read | Protection.Write,
                MapFlags.Shared | MapFlags.Fixed, file, 0, "futex", source.Engine));
            var peer = await waiter.Clone(0, 0, 0, 0, 0);
            waiterTid = waiter.TID;
            peerTid = peer.TID;
            peer.CPU.InstructionPointer = Code + 4;
            file.Get();
            Assert.Equal(remappedData, peer.Process.Mem.Mmap(remappedData, Page, Protection.Read | Protection.Write,
                MapFlags.Shared | MapFlags.Fixed, file, 0, "peer-futex", peer.CPU));
            Assert.Equal(0, peer.Process.Mem.Munmap(Data, Page, peer.CPU));
            WaitOnFutex(waiter, Data, shared: true);
            RunUntil(scheduler, () => Parked(waiter));
            Capture(source, scheduler).Write(image);
        }

        using var target = CreateRuntime();
        using var resumed = new KernelScheduler();
        image.Position = 0;
        using var restored = GuestProcessGraphCheckpoint.RestoreInto(GuestProcessGraphSnapshot.Read(image),
            target, resumed, target.Syscalls.ResolveFileSnapshotPath);
        var restoredWaiter = restored.Tasks.Single(task => task.TID == waiterTid);
        var restoredPeer = restored.Tasks.Single(task => task.TID == peerTid);
        Assert.True(Parked(restoredWaiter));
        var peerInode = restoredPeer.Process.Mem.FindVmArea(remappedData)!.LogicalInode;
        Assert.NotNull(peerInode);
        Assert.Same(target.Memory.FindVmArea(Data)!.LogicalInode, peerInode);
        Assert.Equal(1, restoredPeer.Process.Syscalls.Futex.Wake(FutexKey.SharedFile(peerInode, 0, 0), 1, WaitMask));
        RunUntil(resumed, () => restoredWaiter.PendingSyscall == null);
        Assert.Equal(0UL, restoredWaiter.CPU.ReturnValue);
    }

    private static bool Parked(FiberTask task) => task.Status == FiberTaskStatus.Waiting && task.PendingSyscall.HasValue;

    private static void RunUntil(KernelScheduler scheduler, Func<bool> condition)
    {
        for (int attempt = 0; attempt < 20 && !condition(); attempt++)
            scheduler.Run(scheduler.CurrentTick + scheduler.CurrentRealTick + 25);
        Assert.True(condition(), string.Join("\n", scheduler.GetProcessesSnapshot().SelectMany(process => process.Threads)
            .Select(task => $"TID={task.TID} status={task.Status} mode={task.ExecutionMode} " +
                $"PC=0x{task.CPU.InstructionPointer:x} return=0x{task.CPU.ReturnValue:x}")));
    }

    private static GuestProcessGraphSnapshot Capture(KernelRuntime runtime, KernelScheduler scheduler) =>
        GuestProcessGraphCheckpoint.Capture(runtime, scheduler,
            file => file.TryGetGuestPath(out var path) ? path : throw new InvalidOperationException("Unexpected unnamed file."));

    private static FiberTask StartGuest(KernelRuntime runtime, KernelScheduler scheduler)
    {
        runtime.Memory.Layout = GuestAddressSpaceLayout.CreateCompat32(
            new ResourceLimit(8 * 1024 * 1024, 8 * 1024 * 1024), new byte[24]).WithAArch64AddressLimit();
        MapAnonymous(runtime, Code, Protection.Read | Protection.Write | Protection.Exec);
        Assert.True(runtime.Engine.CopyToUser(Code, [0x01, 0, 0, 0xd4, 0, 0, 0, 0x14])); // svc #0; b .
        var pid = scheduler.AllocateTaskId();
        scheduler.SetInitPid(pid);
        var process = new Process(pid, runtime.Memory, runtime.Syscalls);
        scheduler.RegisterProcess(process);
        var task = new FiberTask(pid, process, runtime.Engine, scheduler) { OwnsCPU = false };
        runtime.Syscalls.RegisterEngine(task.CPU);
        runtime.Syscalls.RegisterTaskFileDescriptors(task);
        return task;
    }

    private static void WaitOnFutex(FiberTask task, ulong address, bool shared)
    {
        var cpu = task.CPU;
        cpu.InstructionPointer = Code;
        cpu.WriteArmRegister(8, 98); // futex
        cpu.WriteArmRegister(0, address);
        cpu.WriteArmRegister(1, LinuxConstants.FUTEX_WAIT_BITSET | (shared ? 0u : LinuxConstants.FUTEX_PRIVATE_FLAG));
        cpu.WriteArmRegister(2, 0);
        cpu.WriteArmRegister(3, 0);
        cpu.WriteArmRegister(4, 0);
        cpu.WriteArmRegister(5, WaitMask);
    }

    private static KernelRuntime CreateRuntime()
    {
        var runtime = KernelRuntime.BootstrapBare(false, null, null, initializeVdso: false);
        runtime.Engine.SelectArchitecture(GuestArchitecture.AArch64);
        runtime.Syscalls.MountRootHostfs(".");
        return runtime;
    }

    private static void MapAnonymous(KernelRuntime runtime, ulong address, Protection protection) =>
        Assert.Equal(address, runtime.Memory.Mmap(address, Page, protection,
            MapFlags.Private | MapFlags.Anonymous | MapFlags.Fixed, null, 0, "test", runtime.Engine));
}
#endif
