using System.Buffers.Binary;
using System.Net.Sockets;
using System.Reflection;
using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.Syscalls;
using Fiberish.VFS;
using Xunit;

namespace Fiberish.Tests.VFS;

public class NetworkTests
{
    [Fact]
    public async Task EpollInode_ConsumingPoll_BlockedWaitDoesNotPollInNotificationOrLtRequeue()
    {
        using var env = new TestEnv();
        var source = new ConsumingPollInode { SuperBlock = env.MemfdSuperBlock, Type = InodeType.File };
        var epoll = new EpollInode(1, env.MemfdSuperBlock, env.Scheduler);
        var result = await env.StartOnScheduler(async () =>
        {
            // Open/close watches on their owning scheduler, including exception cleanup.
            using var file = new LinuxFile(new Dentry("consume-poll", source, null, env.MemfdSuperBlock),
                FileFlags.O_RDONLY, null);
            using var epFile = new LinuxFile(new Dentry("epoll", epoll, null, env.MemfdSuperBlock), FileFlags.O_RDWR, null);
            Assert.Equal(0, epoll.Ctl(env.Task, LinuxConstants.EPOLL_CTL_ADD, 8, file, LinuxConstants.EPOLLPRI, 17));
            env.Scheduler.ScheduleTimer(1, source.Change);
            var buffer = new byte[12];
            var count = await epoll.WaitAsync(env.Task, buffer, 1, 100);
            var pollsAtDelivery = source.PollCount;
            Assert.Equal(0, epoll.TryHarvestNow(new byte[12], 1));
            return (count, pollsAtDelivery, buffer);
        }).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, result.count);
        Assert.Equal(2, result.pollsAtDelivery); // ADD + final delivery, no callback/requeue Poll.
        AssertEpollEvent(result.buffer, LinuxConstants.EPOLLPRI | LinuxConstants.EPOLLERR, 17);
    }

    [Fact]
    public void EpollInode_RotatesLevelCandidatesAndDropsRetiredTokenOnFdReuse()
    {
        using var env = new TestEnv();
        BindSchedulerForCloseTest(env.Scheduler);
        var source = new ConsumingPollInode
            { SuperBlock = env.MemfdSuperBlock, Type = InodeType.File, KeepReady = true };
        using var file = new LinuxFile(new Dentry("level-source", source, null, env.MemfdSuperBlock),
            FileFlags.O_RDONLY, null);
        var epoll = new EpollInode(1, env.MemfdSuperBlock, env.Scheduler);
        using var epFile = new LinuxFile(new Dentry("epoll", epoll, null, env.MemfdSuperBlock), FileFlags.O_RDWR, null);
        source.Change();
        Assert.Equal(0, epoll.Ctl(env.Task, LinuxConstants.EPOLL_CTL_ADD, 8, file, LinuxConstants.EPOLLPRI, 8));
        Assert.Equal(0, epoll.Ctl(env.Task, LinuxConstants.EPOLL_CTL_ADD, 9, file, LinuxConstants.EPOLLPRI, 9));
        var buffer = new byte[12];
        void Take(ulong expected)
        {
            Assert.Equal(1, epoll.TryHarvestNow(buffer, 1));
            AssertEpollEvent(buffer, LinuxConstants.EPOLLPRI | LinuxConstants.EPOLLERR, expected);
        }
        Take(8);
        Take(9);
        Assert.Equal(0, epoll.Ctl(env.Task, LinuxConstants.EPOLL_CTL_DEL, 8, file, 0, 0));
        var oneshot = LinuxConstants.EPOLLPRI | LinuxConstants.EPOLLONESHOT;
        Assert.Equal(0, epoll.Ctl(env.Task, LinuxConstants.EPOLL_CTL_ADD, 8, file, oneshot, ulong.MaxValue));
        Take(9);
        Take(ulong.MaxValue);
        Take(9);
        Take(9);
        Assert.Equal(0, epoll.Ctl(env.Task, LinuxConstants.EPOLL_CTL_MOD, 8, file, oneshot, 88));
        Take(9);
        Take(88);
    }

    private sealed class ConsumingPollInode : Inode, IPollNotificationSource
    {
        private readonly PollNotificationQueue _notifications = new();
        private bool _changed;
        public bool KeepReady { get; init; }
        public bool Released { get; private set; }
        public Action? BeforePoll { get; set; }
        public int PollCount { get; private set; }
        public void Change()
        {
            _changed = true;
            _notifications.Signal(PollEvents.POLLPRI | PollEvents.POLLERR);
        }
        public override short Poll(LinuxFile file, short events)
        {
            BeforePoll?.Invoke();
            if (Released) throw new InvalidOperationException("Poll after final inode release");
            PollCount++;
            if (!_changed) return 0;
            if (!KeepReady) _changed = false;
            return PollEvents.POLLPRI | PollEvents.POLLERR;
        }
        public IDisposable SubscribePoll(LinuxFile file, IReadyDispatcher dispatcher, Func<short, bool> notify,
            short interests, bool exclusive) => _notifications.Subscribe(dispatcher, notify, interests, exclusive);
        public override void Release(LinuxFile file) => Released = true;
        public IDisposable SubscribeProbe(Func<short, bool> callback) =>
            _notifications.Subscribe(new SchedulerReadyDispatcher(null), callback, PollEvents.POLLPRI, false);
    }

    [Fact]
    public void EpollInode_ForeignFinalTargetClose_DefersListCleanupButNeverPollsReleasedTarget()
    {
        using var env = new TestEnv();
        BindSchedulerForCloseTest(env.Scheduler);
        var source = new ConsumingPollInode { SuperBlock = env.MemfdSuperBlock, Type = InodeType.File };
        var file = new LinuxFile(new Dentry("close-target", source, null, env.MemfdSuperBlock), FileFlags.O_RDONLY, null);
        var epoll = new EpollInode(1, env.MemfdSuperBlock, env.Scheduler);
        using var epFile = new LinuxFile(new Dentry("epoll", epoll, null, env.MemfdSuperBlock), FileFlags.O_RDWR, null);
        Assert.Equal(0, epoll.Ctl(env.Task, LinuxConstants.EPOLL_CTL_ADD, 8, file, LinuxConstants.EPOLLPRI, 17));
        file.Get(); // A dup's close is not the last open-file close.
        CloseOnForeignThread(file);
        Assert.False(source.Released);
        source.Change();
        Assert.Equal(1, epoll.TryHarvestNow(new byte[12], 1));
        source.Change();
        CloseOnForeignThread(file);
        Assert.True(source.Released);
        var polls = source.PollCount;
        Assert.Equal(0, epoll.TryHarvestNow(new byte[12], 1));
        Assert.Equal(polls, source.PollCount);
        env.DrainEvents();
        Assert.Equal(0, WatchCount(epoll));
        Assert.Equal(0, epoll.TryHarvestNow(new byte[12], 1));
    }

    [Fact]
    public void EpollInode_ForeignFinalEpollClose_CancelsLeaseEvenWhenItsDispatcherIsStopped()
    {
        using var env = new TestEnv();
        BindSchedulerForCloseTest(env.Scheduler);
        var source = new ConsumingPollInode { SuperBlock = env.MemfdSuperBlock, Type = InodeType.File };
        using var file = new LinuxFile(new Dentry("epoll-close-source", source, null, env.MemfdSuperBlock), FileFlags.O_RDONLY, null);
        var epoll = new EpollInode(1, env.MemfdSuperBlock, env.Scheduler);
        var epFile = new LinuxFile(new Dentry("epoll", epoll, null, env.MemfdSuperBlock), FileFlags.O_RDWR, null);
        Assert.Equal(0, epoll.Ctl(env.Task, LinuxConstants.EPOLL_CTL_ADD, 8, file, LinuxConstants.EPOLLPRI, 17));
        var liveCalls = 0;
        using var live = source.SubscribeProbe(_ => { liveCalls++; return false; });
        typeof(KernelScheduler).GetField("_isInsideRunLoop", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(env.Scheduler, false);
        source.Change(); // Publication is now waiting for epoll's stopped dispatcher.
        Assert.Equal(0, liveCalls);
        CloseOnForeignThread(epFile);
        Assert.Equal(1, liveCalls); // Closing cancels without needing the stopped dispatcher.
        var polls = source.PollCount;
        typeof(KernelScheduler).GetField("_isInsideRunLoop", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(env.Scheduler, true);
        env.DrainEvents(); // Includes the stale notification posted before close.
        Assert.Equal(0, WatchCount(epoll));
        Assert.Equal(polls, source.PollCount);
        Assert.Equal(0, epoll.TryHarvestNow(new byte[12], 1));
        source.Change();
        Assert.Equal(2, liveCalls);
    }

    private static void BindSchedulerForCloseTest(KernelScheduler scheduler) =>
        typeof(KernelScheduler).GetField("_ownerThreadId", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(scheduler, Environment.CurrentManagedThreadId);

    private static int WatchCount(EpollInode epoll) =>
        ((System.Collections.IDictionary)typeof(EpollInode).GetField("_watches", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(epoll)!).Count;

    private static void CloseOnForeignThread(LinuxFile file)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { file.Close(); }
            catch (Exception exception) { error = exception; }
        }) { IsBackground = true };
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(5)));
        Assert.Null(error);
    }

    [Fact]
    public void EpollInode_TargetFinalClose_WaitsForInFlightPollBeforeReleasingTheInode()
    {
        using var env = new TestEnv();
        using var entered = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        using var closeStarted = new ManualResetEventSlim();
        using var closed = new ManualResetEventSlim();
        var source = new ConsumingPollInode { SuperBlock = env.MemfdSuperBlock, Type = InodeType.File };
        var file = new LinuxFile(new Dentry("in-flight-poll", source, null, env.MemfdSuperBlock), FileFlags.O_RDONLY, null);
        Exception? ownerError = null;
        Exception? closeError = null;
        var owner = new Thread(() =>
        {
            try
            {
                BindSchedulerForCloseTest(env.Scheduler);
                var epoll = new EpollInode(1, env.MemfdSuperBlock, env.Scheduler);
                using var epFile = new LinuxFile(new Dentry("epoll", epoll, null, env.MemfdSuperBlock), FileFlags.O_RDWR, null);
                Assert.Equal(0, epoll.Ctl(env.Task, LinuxConstants.EPOLL_CTL_ADD, 8, file, LinuxConstants.EPOLLPRI, 17));
                source.BeforePoll = () =>
                {
                    entered.Set();
                    Assert.True(resume.Wait(TimeSpan.FromSeconds(5)));
                    Assert.False(source.Released);
                };
                source.Change();
                Assert.Equal(1, epoll.TryHarvestNow(new byte[12], 1));
            }
            catch (Exception error) { ownerError = error; }
        }) { IsBackground = true };
        var closer = new Thread(() =>
        {
            closeStarted.Set();
            try { file.Close(); }
            catch (Exception error) { closeError = error; }
            finally { closed.Set(); }
        }) { IsBackground = true };
        owner.Start();
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            closer.Start();
            Assert.True(closeStarted.Wait(TimeSpan.FromSeconds(5)));
            Assert.False(closed.Wait(TimeSpan.FromMilliseconds(50)));
            Assert.False(source.Released);
        }
        finally
        {
            resume.Set();
            Assert.True(owner.Join(TimeSpan.FromSeconds(5)));
            if ((closer.ThreadState & System.Threading.ThreadState.Unstarted) != 0) closer.Start();
            Assert.True(closer.Join(TimeSpan.FromSeconds(5)));
        }
        Assert.Null(ownerError);
        Assert.Null(closeError);
        Assert.True(source.Released);
    }

    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 1)]
    public void EpollInode_SharedWaiters_LevelReadinessHandsOffButEdgeDoesNotBroadcast(bool edge, int expected)
    {
        using var env = new TestEnv();
        var source = new ConsumingPollInode
            { SuperBlock = env.MemfdSuperBlock, Type = InodeType.File, KeepReady = true };
        using var file = new LinuxFile(new Dentry("level-source", source, null, env.MemfdSuperBlock),
            FileFlags.O_RDONLY, null);
        var epoll = new EpollInode(1, env.MemfdSuperBlock, env.Scheduler);
        using var epFile = new LinuxFile(new Dentry("epoll", epoll, null, env.MemfdSuperBlock), FileFlags.O_RDWR, null);
        var interests = LinuxConstants.EPOLLPRI | (edge ? LinuxConstants.EPOLLET : 0);
        Assert.Equal(0, epoll.Ctl(env.Task, LinuxConstants.EPOLL_CTL_ADD, 8, file, interests, 17));
        var runtime = new TestRuntimeFactory();
        var first = new FiberTask(101, env.Process, runtime.CreateEngine(), env.Scheduler);
        var second = new FiberTask(102, env.Process, runtime.CreateEngine(), env.Scheduler);
        var one = new EpollInode.EpollAwaitState(first, epoll, new byte[12], 1, -1, 0);
        var two = new EpollInode.EpollAwaitState(second, epoll, new byte[12], 1, -1, 0);
        var delivered = new List<int>();
        try
        {
            one.OnCompleted(() => delivered.Add(one.GetResult()));
            two.OnCompleted(() => delivered.Add(two.GetResult()));
            source.Change();
            // Run the actual ingress continuations, without executing the fake tasks' empty CPUs.
            env.DrainEvents();
            Assert.Equal(Enumerable.Repeat(1, expected), delivered);
        }
        finally
        {
            first.BeginTaskRetirement();
            second.BeginTaskRetirement();
        }
    }

    private static readonly MethodInfo DrainEventsMethod =
        typeof(KernelScheduler).GetMethod("DrainEvents", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static void AssertEpollEvent(byte[] buffer, uint expectedEvents, ulong expectedData)
    {
        Assert.Equal(expectedEvents, BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(0, 4)));
        Assert.Equal(expectedData, BinaryPrimitives.ReadUInt64LittleEndian(buffer.AsSpan(4, 8)));
    }

    [Fact]
    public async Task EpollInode_ShouldRegisterAndTriggerEvents()
    {
        using var env = new TestEnv();
        var epoll = new EpollInode(1, env.MemfdSuperBlock, env.Scheduler);

        // Dummy eventfd as the target
        var eventFd = new EventFdInode(2, env.MemfdSuperBlock, env.Scheduler, 0, FileFlags.O_RDWR);
        var fileDentry = new Dentry(FsName.FromString("eventfd"), eventFd, null, env.MemfdSuperBlock);
        var file = new LinuxFile(fileDentry, FileFlags.O_RDWR | FileFlags.O_NONBLOCK, null!);

        // Register file into epoll via EPOLL_CTL_ADD
        var events = (uint)LinuxConstants.POLLIN;
        ulong data = 42;
        var res = epoll.Ctl(env.Task, LinuxConstants.EPOLL_CTL_ADD, 8, file, events, data);
        Assert.Equal(0, res);

        // Trigger eventfd
        var writeBuf = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(writeBuf, 1);
        eventFd.WriteFromHost(null, file, writeBuf, 0); // This signals POLLIN

        // Read Epoll
        var buffer = new byte[16];
        var readEvents = await env.StartOnScheduler(async () => await epoll.WaitAsync(env.Task, buffer, 1, 0));
        Assert.Equal(1, readEvents);

        var eventsRead = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(0, 4));
        var dataRead = BinaryPrimitives.ReadUInt64LittleEndian(buffer.AsSpan(4, 8));

        Assert.Equal((uint)LinuxConstants.POLLIN, eventsRead);
        Assert.Equal(42ul, dataRead);
    }

    [Fact]
    public async Task EpollInode_EventFdEdgeTriggeredRead_RearmsOnlyAfterDrainAndNewWrite()
    {
        using var env = new TestEnv();
        var epoll = new EpollInode(1, env.MemfdSuperBlock, env.Scheduler);
        var eventFd = new EventFdInode(2, env.MemfdSuperBlock, env.Scheduler, 0, FileFlags.O_RDWR);
        var file = new LinuxFile(new Dentry(FsName.FromString("eventfd"), eventFd, null, env.MemfdSuperBlock),
            FileFlags.O_RDWR | FileFlags.O_NONBLOCK, null!);

        const ulong data = 0xAABBCCDDUL;
        Assert.Equal(0, epoll.Ctl(env.Task, LinuxConstants.EPOLL_CTL_ADD, 8, file,
            LinuxConstants.EPOLLIN | LinuxConstants.EPOLLET, data));

        var writeBuf = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(writeBuf, 1);
        Assert.Equal(8, eventFd.WriteFromHost(null, file, writeBuf, 0));
        env.DrainEvents();

        var result = await env.StartOnScheduler(async () =>
        {
            var firstBuffer = new byte[12];
            var firstRc = await epoll.WaitAsync(env.Task, firstBuffer, 1, 0);

            var secondBuffer = new byte[12];
            var secondRc = await epoll.WaitAsync(env.Task, secondBuffer, 1, 0);

            var readBuf = new byte[8];
            Assert.Equal(8, eventFd.ReadToHost(null, file, readBuf, 0));

            Assert.Equal(8, eventFd.WriteFromHost(null, file, writeBuf, 0));

            var thirdBuffer = new byte[12];
            var thirdRc = await epoll.WaitAsync(env.Task, thirdBuffer, 1, -1);

            return (firstRc, secondRc, thirdRc, firstBuffer, thirdBuffer, readBuf);
        }).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, result.firstRc);
        Assert.Equal(0, result.secondRc);
        Assert.Equal(1, result.thirdRc);
        AssertEpollEvent(result.firstBuffer, LinuxConstants.EPOLLIN, data);
        Assert.Equal(1UL, BinaryPrimitives.ReadUInt64LittleEndian(result.readBuf));
        AssertEpollEvent(result.thirdBuffer, LinuxConstants.EPOLLIN, data);
    }

    [Fact]
    public void EpollCheckpoint_OnlyCapturedEpollRegistrationsAreAllowed()
    {
        using var env = new TestEnv();
        var epoll = new EpollInode(1, env.MemfdSuperBlock, env.Scheduler);
        var other = new EpollInode(2, env.MemfdSuperBlock, env.Scheduler);
        var eventFd = new EventFdInode(3, env.MemfdSuperBlock, env.Scheduler, 0, FileFlags.O_RDWR);
        var file = new LinuxFile(new Dentry(FsName.FromString("eventfd"), eventFd, null, env.MemfdSuperBlock),
            FileFlags.O_RDWR | FileFlags.O_NONBLOCK, null!);
        Assert.Equal(0, epoll.Ctl(env.Task, LinuxConstants.EPOLL_CTL_ADD, 8, file, LinuxConstants.EPOLLIN, 1));
        Assert.Throws<NotSupportedException>(() => eventFd.CaptureCheckpoint());
        using (EpollCheckpointRegistrations.CaptureScope(new HashSet<EpollInode> { other }))
            Assert.Throws<NotSupportedException>(() => eventFd.CaptureCheckpoint());
        using (EpollCheckpointRegistrations.CaptureScope(new HashSet<EpollInode> { epoll }))
            Assert.NotNull(eventFd.CaptureCheckpoint());
        file.Close();
    }

    [Fact]
    public void InotifyCheckpoint_RejectsUnownedWaitersAndUnidentifiedWatches()
    {
        using var env = new TestEnv();
        var inotify = new InotifyInode(1, env.MemfdSuperBlock);
        var file = new LinuxFile(new Dentry(FsName.FromString("inotify"), inotify, null, env.MemfdSuperBlock),
            FileFlags.O_RDWR | FileFlags.O_NONBLOCK, null!);
        using (inotify.RegisterWaitHandle(file, () => { }, LinuxConstants.POLLIN))
            Assert.Throws<NotSupportedException>(() => inotify.ValidateCheckpointWaiters());
        var epoll = new EpollInode(2, env.MemfdSuperBlock, env.Scheduler);
        Assert.Equal(0, epoll.Ctl(env.Task, LinuxConstants.EPOLL_CTL_ADD, 8, file, LinuxConstants.EPOLLIN, 1));
        using (EpollCheckpointRegistrations.CaptureScope(new HashSet<EpollInode> { epoll }))
            inotify.ValidateCheckpointWaiters();
        Assert.Equal(1, inotify.AddWatch(LinuxConstants.IN_CREATE, true, env.MemfdSuperBlock, 99));
        Assert.Throws<NotSupportedException>(() => inotify.CaptureCheckpoint(_ => new CheckpointMountedInode(1, 99)));
        file.Close();
    }

    [Fact]
    public void InotifyCheckpoint_RestoresWatchesQueueOverflowAndDescriptorSequence()
    {
        using var source = new TestEnv();
        using var target = new TestEnv();
        source.MemfdSuperBlock.MemoryContext.Inotify.MaxQueuedEvents = 2;
        target.MemfdSuperBlock.MemoryContext.Inotify.MaxQueuedEvents = 2;
        var watched = new TmpfsInode(11, source.MemfdSuperBlock) { Type = InodeType.Directory };
        var sourceInotify = new InotifyInode(1, source.MemfdSuperBlock);
        var sourceFile = new LinuxFile(new Dentry(FsName.FromString("inotify"), sourceInotify, null, source.MemfdSuperBlock),
            FileFlags.O_RDWR | FileFlags.O_NONBLOCK, null!);
        Assert.Equal(1, sourceInotify.AddWatch(LinuxConstants.IN_CREATE, true, watched.SuperBlock, watched.Ino, watched));
        InotifyEvents.Raise(watched, LinuxConstants.IN_CREATE, "one");
        InotifyEvents.Raise(watched, LinuxConstants.IN_CREATE, "two");
        InotifyEvents.Raise(watched, LinuxConstants.IN_CREATE, "overflow");
        var snapshot = sourceInotify.CaptureCheckpoint(inode =>
        {
            Assert.Same(watched, inode);
            return new CheckpointMountedInode(1, 11);
        });
        var restoredWatch = new TmpfsInode(11, target.MemfdSuperBlock) { Type = InodeType.Directory };
        var restored = InotifyInode.CreateCheckpoint(target.MemfdSuperBlock, snapshot);
        var restoredFile = new LinuxFile(new Dentry(FsName.FromString("inotify"), restored, null, target.MemfdSuperBlock),
            FileFlags.O_RDWR | FileFlags.O_NONBLOCK, null!);
        restored.RestoreCheckpointWatches(snapshot, _ => restoredWatch);
        var payload = new byte[256];
        var read = restored.ReadToHost(null, restoredFile, payload, 0);
        Assert.Equal(56, read); // two 20-byte named records and one 16-byte overflow
        Assert.Equal(1, BinaryPrimitives.ReadInt32LittleEndian(payload));
        Assert.Equal(1, BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(20)));
        Assert.Equal(-1, BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(40)));
        Assert.Equal(LinuxConstants.IN_Q_OVERFLOW, BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(44)));
        Assert.Equal(-(int)Errno.EAGAIN, restored.ReadToHost(null, restoredFile, payload, 0));
        InotifyEvents.Raise(restoredWatch, LinuxConstants.IN_CREATE, "next");
        Assert.Equal(24, restored.ReadToHost(null, restoredFile, payload, 0));
        Assert.Equal(1, BinaryPrimitives.ReadInt32LittleEndian(payload));
        var another = new TmpfsInode(12, target.MemfdSuperBlock) { Type = InodeType.File };
        Assert.Equal(2, restored.AddWatch(LinuxConstants.IN_MODIFY, false, another.SuperBlock, another.Ino, another));
        sourceFile.Close();
        restoredFile.Close();
    }

    [Fact]
    public void SignalFdCheckpoint_RejectsUnownedAndStaleMaskWaiters()
    {
        using var env = new TestEnv();
        var signal = new SignalFdInode(1, env.MemfdSuperBlock, 1UL << 9);
        using (signal.RegisterWaitHandle(env.Task, () => { }, LinuxConstants.POLLIN))
            Assert.Throws<NotSupportedException>(() => signal.ValidateCheckpointWaiters());
        var epoll = new EpollInode(2, env.MemfdSuperBlock, env.Scheduler);
        var file = new LinuxFile(new Dentry(FsName.FromString("signalfd"), signal, null, env.MemfdSuperBlock),
            FileFlags.O_RDWR | FileFlags.O_NONBLOCK, null!);
        Assert.Equal(0, epoll.Ctl(env.Task, LinuxConstants.EPOLL_CTL_ADD, 8, file, LinuxConstants.EPOLLIN, 1));
        using (EpollCheckpointRegistrations.CaptureScope(new HashSet<EpollInode> { epoll }))
        {
            signal.ValidateCheckpointWaiters();
            signal.SetMask(1UL << 14);
            Assert.Throws<NotSupportedException>(() => signal.ValidateCheckpointWaiters());
        }
        file.Close();
    }

    [Fact]
    public void EpollCheckpoint_PreservesConsumedEdge()
    {
        using var source = new TestEnv();
        using var destination = new TestEnv();
        var epoll = new EpollInode(1, source.MemfdSuperBlock, source.Scheduler);
        var sourceEvent = new EventFdInode(2, source.MemfdSuperBlock, source.Scheduler, 1, FileFlags.O_RDWR);
        var sourceFile = new LinuxFile(new Dentry(FsName.FromString("eventfd"), sourceEvent, null, source.MemfdSuperBlock),
            FileFlags.O_RDWR | FileFlags.O_NONBLOCK, null!);
        Assert.Equal(0, epoll.Ctl(source.Task, LinuxConstants.EPOLL_CTL_ADD, 8, sourceFile,
            LinuxConstants.EPOLLIN | LinuxConstants.EPOLLET, 7));
        var buffer = new byte[12];
        Assert.Equal(1, epoll.TryHarvestNow(buffer, 1));
        var state = epoll.CaptureCheckpoint(_ => 5);
        var destinationEvent = new EventFdInode(2, destination.MemfdSuperBlock, destination.Scheduler, 1, FileFlags.O_RDWR);
        var destinationFile = new LinuxFile(new Dentry(FsName.FromString("eventfd"), destinationEvent, null, destination.MemfdSuperBlock),
            FileFlags.O_RDWR | FileFlags.O_NONBLOCK, null!);
        var restored = new EpollInode(1, destination.MemfdSuperBlock, destination.Scheduler);
        restored.RestoreCheckpoint(state, _ => destinationFile);
        Assert.Equal(0, restored.TryHarvestNow(buffer, 1));
        Assert.Equal(8, destinationEvent.ReadToHost(null, destinationFile, new byte[8], 0));
        Assert.Equal(8, destinationEvent.WriteFromHost(null, destinationFile, [1, 0, 0, 0, 0, 0, 0, 0], 0));
        destination.DrainEvents();
        Assert.Equal(1, restored.TryHarvestNow(buffer, 1));
        AssertEpollEvent(buffer, LinuxConstants.EPOLLIN, 7);
        sourceFile.Close();
        destinationFile.Close();
    }

    [Fact]
    public void EpollCheckpoint_RestoresReadyOrderAndDuplicatedDescriptionKeys()
    {
        using var source = new TestEnv();
        using var destination = new TestEnv();
        var epoll = new EpollInode(1, source.MemfdSuperBlock, source.Scheduler);
        var sourceEvent = new EventFdInode(2, source.MemfdSuperBlock, source.Scheduler, 1, FileFlags.O_RDWR);
        var sourceFile = new LinuxFile(new Dentry(FsName.FromString("eventfd"), sourceEvent, null, source.MemfdSuperBlock),
            FileFlags.O_RDWR | FileFlags.O_NONBLOCK, null!);
        Assert.Equal(0, epoll.Ctl(source.Task, LinuxConstants.EPOLL_CTL_ADD, 8, sourceFile, LinuxConstants.EPOLLIN | LinuxConstants.EPOLLONESHOT, 11));
        Assert.Equal(0, epoll.Ctl(source.Task, LinuxConstants.EPOLL_CTL_ADD, 9, sourceFile, LinuxConstants.EPOLLIN | LinuxConstants.EPOLLONESHOT, 22));
        var state = epoll.CaptureCheckpoint(_ => 5);
        var destinationEvent = new EventFdInode(2, destination.MemfdSuperBlock, destination.Scheduler, 1, FileFlags.O_RDWR);
        var destinationFile = new LinuxFile(new Dentry(FsName.FromString("eventfd"), destinationEvent, null, destination.MemfdSuperBlock),
            FileFlags.O_RDWR | FileFlags.O_NONBLOCK, null!);
        var restored = new EpollInode(1, destination.MemfdSuperBlock, destination.Scheduler);
        restored.RestoreCheckpoint(state, id => { Assert.Equal(5, id); return destinationFile; });
        var buffer = new byte[12];
        Assert.Equal(1, restored.TryHarvestNow(buffer, 1));
        AssertEpollEvent(buffer, LinuxConstants.EPOLLIN, 11);
        Assert.Equal(1, restored.TryHarvestNow(buffer, 1));
        AssertEpollEvent(buffer, LinuxConstants.EPOLLIN, 22);
        Assert.Equal(0, restored.TryHarvestNow(buffer, 1));
        Assert.Equal(0, restored.Ctl(destination.Task, LinuxConstants.EPOLL_CTL_MOD, 9, destinationFile, LinuxConstants.EPOLLIN, 33));
        Assert.Equal(1, restored.TryHarvestNow(buffer, 1));
        AssertEpollEvent(buffer, LinuxConstants.EPOLLIN, 33);
        sourceFile.Close();
        destinationFile.Close();
    }

    [Fact]
    public async Task EpollInode_EventFdLevelTriggeredRead_RemainsReadableUntilDrain()
    {
        using var env = new TestEnv();
        var epoll = new EpollInode(1, env.MemfdSuperBlock, env.Scheduler);
        var eventFd = new EventFdInode(2, env.MemfdSuperBlock, env.Scheduler, 0, FileFlags.O_RDWR);
        var file = new LinuxFile(new Dentry(FsName.FromString("eventfd"), eventFd, null, env.MemfdSuperBlock),
            FileFlags.O_RDWR | FileFlags.O_NONBLOCK, null!);

        const ulong data = 0x11223344UL;
        Assert.Equal(0, epoll.Ctl(env.Task, LinuxConstants.EPOLL_CTL_ADD, 8, file, LinuxConstants.EPOLLIN, data));

        var writeBuf = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(writeBuf, 1);
        Assert.Equal(8, eventFd.WriteFromHost(null, file, writeBuf, 0));
        env.DrainEvents();

        var result = await env.StartOnScheduler(async () =>
        {
            var firstBuffer = new byte[12];
            var firstRc = await epoll.WaitAsync(env.Task, firstBuffer, 1, 0);

            var secondBuffer = new byte[12];
            var secondRc = await epoll.WaitAsync(env.Task, secondBuffer, 1, 0);

            return (firstRc, firstBuffer, secondRc, secondBuffer);
        }).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, result.firstRc);
        AssertEpollEvent(result.firstBuffer, LinuxConstants.EPOLLIN, data);
        Assert.Equal(1, result.secondRc);
        AssertEpollEvent(result.secondBuffer, LinuxConstants.EPOLLIN, data);
    }

    [Fact]
    public async Task EpollInode_EventFdOneShot_FalseAlarmDoesNotDisarmWatch()
    {
        using var env = new TestEnv();
        var epoll = new EpollInode(1, env.MemfdSuperBlock, env.Scheduler);
        var eventFd = new EventFdInode(2, env.MemfdSuperBlock, env.Scheduler, 0, FileFlags.O_RDWR);
        var file = new LinuxFile(new Dentry(FsName.FromString("eventfd"), eventFd, null, env.MemfdSuperBlock),
            FileFlags.O_RDWR | FileFlags.O_NONBLOCK, null!);

        const ulong data = 0x1122334455667788UL;
        Assert.Equal(0, epoll.Ctl(env.Task, LinuxConstants.EPOLL_CTL_ADD, 8, file,
            LinuxConstants.EPOLLIN | LinuxConstants.EPOLLONESHOT, data));

        var writeBuf = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(writeBuf, 1);
        Assert.Equal(8, eventFd.WriteFromHost(null, file, writeBuf, 0));
        env.DrainEvents();

        var result = await env.StartOnScheduler(async () =>
        {
            var readBuf = new byte[8];
            Assert.Equal(8, eventFd.ReadToHost(null, file, readBuf, 0));

            var staleReadyBuffer = new byte[12];
            var staleRc = await epoll.WaitAsync(env.Task, staleReadyBuffer, 1, 0);

            Assert.Equal(8, eventFd.WriteFromHost(null, file, writeBuf, 0));

            var nextBuffer = new byte[12];
            var nextRc = await epoll.WaitAsync(env.Task, nextBuffer, 1, -1);

            var afterDeliveryBuffer = new byte[12];
            var afterRc = await epoll.WaitAsync(env.Task, afterDeliveryBuffer, 1, 0);

            return (staleRc, nextRc, afterRc, nextBuffer);
        }).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(0, result.staleRc);
        Assert.Equal(1, result.nextRc);
        Assert.Equal(0, result.afterRc);
        AssertEpollEvent(result.nextBuffer, LinuxConstants.EPOLLIN, data);
    }

    [Fact]
    public async Task EpollInode_NestedEpollReadableEvent_WakesOuterEpoll()
    {
        using var env = new TestEnv();
        var innerEpoll = new EpollInode(1, env.MemfdSuperBlock, env.Scheduler);
        var outerEpoll = new EpollInode(2, env.MemfdSuperBlock, env.Scheduler);
        var eventFd = new EventFdInode(3, env.MemfdSuperBlock, env.Scheduler, 0, FileFlags.O_RDWR);

        var eventFile = new LinuxFile(new Dentry(FsName.FromString("eventfd"), eventFd, null, env.MemfdSuperBlock),
            FileFlags.O_RDWR | FileFlags.O_NONBLOCK, null!);
        var innerFile = new LinuxFile(new Dentry(FsName.FromString("epoll-inner"), innerEpoll, null, env.MemfdSuperBlock),
            FileFlags.O_RDWR | FileFlags.O_NONBLOCK, null!);

        const ulong innerData = 0x1122UL;
        const ulong outerData = 0x3344UL;

        Assert.Equal(0, innerEpoll.Ctl(env.Task, LinuxConstants.EPOLL_CTL_ADD, 8, eventFile,
            LinuxConstants.EPOLLIN, innerData));
        Assert.Equal(0, outerEpoll.Ctl(env.Task, LinuxConstants.EPOLL_CTL_ADD, 9, innerFile,
            LinuxConstants.EPOLLIN, outerData));

        var writeBuf = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(writeBuf, 1);
        Assert.Equal(8, eventFd.WriteFromHost(null, eventFile, writeBuf, 0));
        env.DrainEvents();

        var result = await env.StartOnScheduler(async () =>
        {
            var outerBuffer = new byte[12];
            var outerRc = await outerEpoll.WaitAsync(env.Task, outerBuffer, 1, 0);

            var innerBuffer = new byte[12];
            var innerRc = await innerEpoll.WaitAsync(env.Task, innerBuffer, 1, 0);

            return (outerRc, innerRc, outerBuffer, innerBuffer);
        }).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, result.outerRc);
        Assert.Equal(1, result.innerRc);
        AssertEpollEvent(result.outerBuffer, LinuxConstants.EPOLLIN, outerData);
        AssertEpollEvent(result.innerBuffer, LinuxConstants.EPOLLIN, innerData);
    }

    [Fact]
    public async Task UnixSocketInode_ShouldPassDataAndFds()
    {
        using var env = new TestEnv();
        var sock1 = new UnixSocketInode(1, env.MemfdSuperBlock, SocketType.Dgram, env.Scheduler);
        var sock2 = new UnixSocketInode(2, env.MemfdSuperBlock, SocketType.Dgram, env.Scheduler);
        sock1.ConnectPair(sock2);
        sock2.ConnectPair(sock1);

        var file1 = new LinuxFile(new Dentry(FsName.FromString("s1"), sock1, null, env.MemfdSuperBlock), FileFlags.O_RDWR,
            null!);
        var file2 = new LinuxFile(new Dentry(FsName.FromString("s2"), sock2, null, env.MemfdSuperBlock), FileFlags.O_RDWR,
            null!);

        // Dummy FD to pass
        var dummyFdNode = new EventFdInode(3, env.MemfdSuperBlock, env.Scheduler, 0, FileFlags.O_RDWR);
        var dummyFile = new LinuxFile(new Dentry(FsName.FromString("d"), dummyFdNode, null, env.MemfdSuperBlock),
            FileFlags.O_RDWR, null!);

        var fdsToPass = new List<LinuxFile> { dummyFile };
        byte[] payload = { 1, 2, 3, 4 };

        var sent = await sock1.SendMessageAsync(file1, env.Task, payload, fdsToPass, 0);
        Assert.Equal(4, sent);

        var recvBuf = new byte[10];
        // The receive is async, but data is already there so it completes synchronously essentially
        var recvRes = await sock2.RecvMessageAsync(file2, env.Task, recvBuf, 0);
        Assert.Equal(4, recvRes.BytesRead);
        Assert.NotNull(recvRes.Fds);
        Assert.Single(recvRes.Fds);
        Assert.Equal(dummyFile, recvRes.Fds[0]);
    }

    [Fact]
    public async Task UnixSocketInode_RecvMessageAsync_ShouldResetReadWaitQueueWhenDrained()
    {
        using var env = new TestEnv();
        var sock1 = new UnixSocketInode(1, env.MemfdSuperBlock, SocketType.Dgram, env.Scheduler);
        var sock2 = new UnixSocketInode(2, env.MemfdSuperBlock, SocketType.Dgram, env.Scheduler);
        sock1.ConnectPair(sock2);
        sock2.ConnectPair(sock1);

        var file1 = new LinuxFile(new Dentry(FsName.FromString("s1"), sock1, null, env.MemfdSuperBlock), FileFlags.O_RDWR,
            null!);
        var file2 = new LinuxFile(new Dentry(FsName.FromString("s2"), sock2, null, env.MemfdSuperBlock), FileFlags.O_RDWR,
            null!);

        var readWaitField =
            typeof(UnixSocketInode).GetField("_readWaitQueue", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(readWaitField);
        var readWaitQueue = Assert.IsType<AsyncWaitQueue>(readWaitField!.GetValue(sock2));

        var sent = await sock1.SendMessageAsync(file1, env.Task, [0x2A], null, 0);
        Assert.Equal(1, sent);
        Assert.True(readWaitQueue.IsSignaled);

        var recv = await sock2.RecvMessageAsync(file2, env.Task, new byte[8], 0);
        Assert.Equal(1, recv.BytesRead);

        // After draining the only queued packet, future waits must block until new data arrives.
        Assert.False(readWaitQueue.IsSignaled);
    }

    [Fact]
    public void UnixSocketInode_RegisterWaitHandle_StaleReadableSignal_DoesNotSpuriouslyFire()
    {
        using var env = new TestEnv();
        var sock1 = new UnixSocketInode(1, env.MemfdSuperBlock, SocketType.Dgram, env.Scheduler);
        var sock2 = new UnixSocketInode(2, env.MemfdSuperBlock, SocketType.Dgram, env.Scheduler);
        sock1.ConnectPair(sock2);
        sock2.ConnectPair(sock1);

        var file2 = new LinuxFile(new Dentry(FsName.FromString("s2"), sock2, null, env.MemfdSuperBlock), FileFlags.O_RDWR, null!);

        var readWaitField =
            typeof(UnixSocketInode).GetField("_readWaitQueue", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(readWaitField);
        var readWaitQueue = Assert.IsType<AsyncWaitQueue>(readWaitField!.GetValue(sock2));

        readWaitQueue.Signal();
        Assert.True(readWaitQueue.IsSignaled);

        var fired = 0;
        using var reg = sock2.RegisterWaitHandle(file2, env.Task, () => fired++, PollEvents.POLLIN);
        env.DrainEvents();

        Assert.NotNull(reg);
        Assert.False(readWaitQueue.IsSignaled);
        Assert.Equal(0, fired);
    }

    [Fact]
    public async Task UnixSocketInode_RecvMessageAsync_DefaultIgnoredSignal_MustNotInterruptWait()
    {
        using var env = new TestEnv();
        var sock1 = new UnixSocketInode(1, env.MemfdSuperBlock, SocketType.Dgram, env.Scheduler);
        var sock2 = new UnixSocketInode(2, env.MemfdSuperBlock, SocketType.Dgram, env.Scheduler);
        sock1.ConnectPair(sock2);
        sock2.ConnectPair(sock1);

        var file2 = new LinuxFile(new Dentry(FsName.FromString("s2"), sock2, null, env.MemfdSuperBlock), FileFlags.O_RDWR, null!);

        var pending = env.StartOnScheduler(() => sock2.RecvMessageAsync(file2, env.Task, new byte[8], 0));
        await env.WaitForBackgroundSchedulerAsync();
        Assert.False(pending.IsCompleted);

        await env.PostSignalAsync((int)Signal.SIGWINCH);
        Assert.False(pending.IsCompleted);

        await env.InvokeOnSchedulerAsync(() => sock2.EnqueueMessage(new UnixMessage { Data = [0x7F] }));

        var result = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, result.BytesRead);
    }

    [Fact]
    public async Task UnixSocketInode_RecvMessageAsync_InterruptingSignal_MustReturnErestartsys()
    {
        using var env = new TestEnv();
        var sock1 = new UnixSocketInode(1, env.MemfdSuperBlock, SocketType.Dgram, env.Scheduler);
        var sock2 = new UnixSocketInode(2, env.MemfdSuperBlock, SocketType.Dgram, env.Scheduler);
        sock1.ConnectPair(sock2);
        sock2.ConnectPair(sock1);

        var file2 = new LinuxFile(new Dentry(FsName.FromString("s2"), sock2, null, env.MemfdSuperBlock), FileFlags.O_RDWR, null!);

        var pending = env.StartOnScheduler(() => sock2.RecvMessageAsync(file2, env.Task, new byte[8], 0));
        await env.WaitForBackgroundSchedulerAsync();
        Assert.False(pending.IsCompleted);

        await env.PostSignalAsync((int)Signal.SIGUSR1);

        var result = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(-(int)Errno.ERESTARTSYS, result.BytesRead);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnixSocketInode_BlockedStreamOperationHonorsSocketTimeout(bool send)
    {
        using var env = new TestEnv();
        var result = await env.StartOnScheduler(async () =>
        {
            var socket = new UnixSocketInode(1, env.MemfdSuperBlock, SocketType.Stream, env.Scheduler);
            var peer = new UnixSocketInode(2, env.MemfdSuperBlock, SocketType.Stream, env.Scheduler);
            socket.ConnectPair(peer);
            peer.ConnectPair(socket);
            using var file = new LinuxFile(new Dentry("socket", socket, null, env.MemfdSuperBlock),
                FileFlags.O_RDWR, null);
            using var peerFile = new LinuxFile(new Dentry("peer", peer, null, env.MemfdSuperBlock),
                FileFlags.O_RDWR, null);

            var timeval = new byte[16];
            BinaryPrimitives.WriteInt64LittleEndian(timeval.AsSpan(8), 20_000);
            Assert.Equal(0, socket.SetSocketOption(file, env.Task, LinuxConstants.SOL_SOCKET,
                send ? LinuxConstants.SO_SNDTIMEO_NEW : LinuxConstants.SO_RCVTIMEO_NEW, timeval));

            if (send)
                peer.EnqueueMessage(new UnixMessage { Data = new byte[262_144] });

            var start = env.Scheduler.CurrentRealTick;
            var buffer = new byte[1];
            var rc = send
                ? await socket.SendAsync(file, env.Task, buffer, 0)
                : await socket.RecvAsync(file, env.Task, buffer, 0);
            return (rc, elapsed: env.Scheduler.CurrentRealTick - start);
        }).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(-(int)Errno.EAGAIN, result.rc);
        Assert.True(result.elapsed >= 20, $"Socket timed out after {result.elapsed} ms");
    }

    [Fact]
    public async Task EpollInode_UnixSocketReadableEvent_CanWakeRepeatedly()
    {
        using var env = new TestEnv();
        var sock1 = new UnixSocketInode(1, env.MemfdSuperBlock, SocketType.Stream, env.Scheduler);
        var sock2 = new UnixSocketInode(2, env.MemfdSuperBlock, SocketType.Stream, env.Scheduler);
        sock1.ConnectPair(sock2);
        sock2.ConnectPair(sock1);

        var file1 = new LinuxFile(new Dentry(FsName.FromString("s1"), sock1, null, env.MemfdSuperBlock), FileFlags.O_RDWR, null!);
        var file2 = new LinuxFile(new Dentry(FsName.FromString("s2"), sock2, null, env.MemfdSuperBlock), FileFlags.O_RDWR, null!);

        var epoll = new EpollInode(3, env.MemfdSuperBlock, env.Scheduler);
        const ulong data = 0x55667788UL;
        Assert.Equal(0, epoll.Ctl(env.Task, LinuxConstants.EPOLL_CTL_ADD, 9, file2, LinuxConstants.EPOLLIN, data));

        var firstWaitReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondWaitReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var pending = env.StartOnScheduler(async () =>
        {
            static (uint Events, ulong Data) ReadEvent(byte[] eventBuffer)
            {
                return (
                    BinaryPrimitives.ReadUInt32LittleEndian(eventBuffer.AsSpan(0, 4)),
                    BinaryPrimitives.ReadUInt64LittleEndian(eventBuffer.AsSpan(4, 8))
                );
            }

            var firstBuffer = new byte[12];
            firstWaitReady.TrySetResult();
            var firstRc = await epoll.WaitAsync(env.Task, firstBuffer, 1, -1);
            Assert.Equal(1, firstRc);
            var firstEvent = ReadEvent(firstBuffer);

            var firstRecv = await sock2.RecvMessageAsync(file2, env.Task, new byte[8], 0);
            Assert.Equal(1, firstRecv.BytesRead);

            var secondBuffer = new byte[12];
            secondWaitReady.TrySetResult();
            var secondRc = await epoll.WaitAsync(env.Task, secondBuffer, 1, -1);
            Assert.Equal(1, secondRc);
            var secondEvent = ReadEvent(secondBuffer);

            var secondRecv = await sock2.RecvMessageAsync(file2, env.Task, new byte[8], 0);
            Assert.Equal(1, secondRecv.BytesRead);

            return (firstEvent, secondEvent);
        });

        await firstWaitReady.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await env.WaitForBackgroundSchedulerAsync();
        await env.InvokeOnSchedulerAsync(async () =>
        {
            Assert.Equal(1, await sock1.SendMessageAsync(file1, env.Task, [0x2A], null, 0));
        }).WaitAsync(TimeSpan.FromSeconds(5));

        await secondWaitReady.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await env.InvokeOnSchedulerAsync(async () =>
        {
            Assert.Equal(1, await sock1.SendMessageAsync(file1, env.Task, [0x2B], null, 0));
        }).WaitAsync(TimeSpan.FromSeconds(5));

        var result = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(LinuxConstants.EPOLLIN, result.firstEvent.Events);
        Assert.Equal(data, result.firstEvent.Data);
        Assert.Equal(LinuxConstants.EPOLLIN, result.secondEvent.Events);
        Assert.Equal(data, result.secondEvent.Data);
    }

    [Fact]
    public async Task EpollInode_UnixSocketReadableEdgeTriggeredEvent_RearmsAfterDrain()
    {
        using var env = new TestEnv();
        var sock1 = new UnixSocketInode(1, env.MemfdSuperBlock, SocketType.Stream, env.Scheduler);
        var sock2 = new UnixSocketInode(2, env.MemfdSuperBlock, SocketType.Stream, env.Scheduler);
        sock1.ConnectPair(sock2);
        sock2.ConnectPair(sock1);

        var file1 = new LinuxFile(new Dentry(FsName.FromString("s1"), sock1, null, env.MemfdSuperBlock),
            FileFlags.O_RDWR, null!);
        var file2 = new LinuxFile(new Dentry(FsName.FromString("s2"), sock2, null, env.MemfdSuperBlock),
            FileFlags.O_RDWR, null!);

        var epoll = new EpollInode(3, env.MemfdSuperBlock, env.Scheduler);
        const ulong data = 0xCAFEBABEUL;
        Assert.Equal(0, epoll.Ctl(env.Task, LinuxConstants.EPOLL_CTL_ADD, 9, file2,
            LinuxConstants.EPOLLIN | LinuxConstants.EPOLLET, data));

        var firstWaitReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thirdWaitReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var pending = env.StartOnScheduler(async () =>
        {
            static (uint Events, ulong Data) ReadEvent(byte[] eventBuffer)
            {
                return (
                    BinaryPrimitives.ReadUInt32LittleEndian(eventBuffer.AsSpan(0, 4)),
                    BinaryPrimitives.ReadUInt64LittleEndian(eventBuffer.AsSpan(4, 8))
                );
            }

            var firstBuffer = new byte[12];
            firstWaitReady.TrySetResult();
            var firstRc = await epoll.WaitAsync(env.Task, firstBuffer, 1, -1);
            Assert.Equal(1, firstRc);
            var firstEvent = ReadEvent(firstBuffer);

            var secondBuffer = new byte[12];
            var secondRc = await epoll.WaitAsync(env.Task, secondBuffer, 1, 0);
            Assert.Equal(0, secondRc);

            var recv = await sock2.RecvMessageAsync(file2, env.Task, new byte[8], 0);
            Assert.Equal(1, recv.BytesRead);

            var thirdBuffer = new byte[12];
            thirdWaitReady.TrySetResult();
            var thirdRc = await epoll.WaitAsync(env.Task, thirdBuffer, 1, -1);
            Assert.Equal(1, thirdRc);
            var thirdEvent = ReadEvent(thirdBuffer);

            return (firstEvent, thirdEvent);
        });

        await firstWaitReady.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await env.WaitForBackgroundSchedulerAsync();
        await env.InvokeOnSchedulerAsync(async () =>
        {
            Assert.Equal(1, await sock1.SendMessageAsync(file1, env.Task, [0x2A], null, 0));
        }).WaitAsync(TimeSpan.FromSeconds(5));

        await thirdWaitReady.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await env.InvokeOnSchedulerAsync(async () =>
        {
            Assert.Equal(1, await sock1.SendMessageAsync(file1, env.Task, [0x2B], null, 0));
        }).WaitAsync(TimeSpan.FromSeconds(5));

        var result = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(LinuxConstants.EPOLLIN, result.firstEvent.Events);
        Assert.Equal(data, result.firstEvent.Data);
        Assert.Equal(LinuxConstants.EPOLLIN, result.thirdEvent.Events);
        Assert.Equal(data, result.thirdEvent.Data);
    }

    [Fact]
    public void UnixSocketInode_Poll_FreshSocket_DoesNotReportHangup()
    {
        using var env = new TestEnv();
        var sock = new UnixSocketInode(1, env.MemfdSuperBlock, SocketType.Stream, env.Scheduler);
        var file = new LinuxFile(new Dentry(FsName.FromString("s"), sock, null, env.MemfdSuperBlock), FileFlags.O_RDWR,
            null!);

        var revents = sock.Poll(file, PollEvents.POLLIN | PollEvents.POLLOUT | PollEvents.POLLHUP);
        Assert.Equal(0, revents & PollEvents.POLLHUP);
    }

    [Fact]
    public async Task UnixSocketInode_StreamSocket_NonBlockingReadExact_MustObserveSequentialWrites()
    {
        using var env = new TestEnv();
        var sock1 = new UnixSocketInode(1, env.MemfdSuperBlock, SocketType.Stream, env.Scheduler);
        var sock2 = new UnixSocketInode(2, env.MemfdSuperBlock, SocketType.Stream, env.Scheduler);
        sock1.ConnectPair(sock2);
        sock2.ConnectPair(sock1);

        var file1 = new LinuxFile(new Dentry(FsName.FromString("s1"), sock1, null, env.MemfdSuperBlock), FileFlags.O_RDWR,
            null!);
        var file2 = new LinuxFile(new Dentry(FsName.FromString("s2"), sock2, null, env.MemfdSuperBlock),
            FileFlags.O_RDWR | FileFlags.O_NONBLOCK, null!);

        static async ValueTask ReadExactAsync(
            UnixSocketInode socket,
            LinuxFile file,
            FiberTask task,
            KernelScheduler scheduler,
            int bytesNeeded)
        {
            var buffer = new byte[bytesNeeded];
            var total = 0;
            while (total < bytesNeeded)
            {
                var scratch = new byte[bytesNeeded - total];
                var read = await socket.RecvAsync(file, task, scratch, 0, scratch.Length);
                if (read == -(int)Errno.EAGAIN)
                {
                    await new SleepAwaitable(1, task, scheduler);
                    continue;
                }

                Assert.True(read > 0, $"Unexpected read result {read} while waiting for {bytesNeeded} bytes.");
                Buffer.BlockCopy(scratch, 0, buffer, total, read);
                total += read;
            }
        }

        var receiver = env.StartOnScheduler(async () =>
        {
            await ReadExactAsync(sock2, file2, env.Task, env.Scheduler, 20);
            await ReadExactAsync(sock2, file2, env.Task, env.Scheduler, 16384);
            await ReadExactAsync(sock2, file2, env.Task, env.Scheduler, 20);
            await ReadExactAsync(sock2, file2, env.Task, env.Scheduler, 16384);
            return 1;
        });

        await env.WaitForBackgroundSchedulerAsync();

        await env.InvokeOnSchedulerAsync(async () =>
        {
            Assert.Equal(20, await sock1.SendAsync(file1, env.Task, new byte[20], 0));
            Assert.Equal(16384, await sock1.SendAsync(file1, env.Task, new byte[16384], 0));
            Assert.Equal(20, await sock1.SendAsync(file1, env.Task, new byte[20], 0));
            Assert.Equal(16384, await sock1.SendAsync(file1, env.Task, new byte[16384], 0));
        });

        var result = await receiver.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, result);
    }

    [Fact]
    public void UnixSocketInode_Ioctl_Fionbio_TogglesNonBlockingFlag()
    {
        using var env = new TestEnv();
        var sock = new UnixSocketInode(1, env.MemfdSuperBlock, SocketType.Stream, env.Scheduler);
        var file = new LinuxFile(new Dentry(FsName.FromString("s"), sock, null, env.MemfdSuperBlock), FileFlags.O_RDWR,
            null!);

        const uint argAddr = 0x41000000;
        env.MapWritablePage(argAddr);

        env.WriteUserInt32(argAddr, 1);
        Assert.Equal(0, sock.Ioctl(file, env.Task, LinuxConstants.FIONBIO, argAddr));
        Assert.True((file.Flags & FileFlags.O_NONBLOCK) != 0);

        env.WriteUserInt32(argAddr, 0);
        Assert.Equal(0, sock.Ioctl(file, env.Task, LinuxConstants.FIONBIO, argAddr));
        Assert.False((file.Flags & FileFlags.O_NONBLOCK) != 0);
    }

    [Fact]
    public async Task UnixSocketInode_Ioctl_Fionread_StreamSocket_ReportsQueuedBytes()
    {
        using var env = new TestEnv();
        var sock1 = new UnixSocketInode(1, env.MemfdSuperBlock, SocketType.Stream, env.Scheduler);
        var sock2 = new UnixSocketInode(2, env.MemfdSuperBlock, SocketType.Stream, env.Scheduler);
        sock1.ConnectPair(sock2);
        sock2.ConnectPair(sock1);

        var file1 = new LinuxFile(new Dentry(FsName.FromString("s1"), sock1, null, env.MemfdSuperBlock), FileFlags.O_RDWR,
            null!);
        var file2 = new LinuxFile(new Dentry(FsName.FromString("s2"), sock2, null, env.MemfdSuperBlock), FileFlags.O_RDWR,
            null!);

        const uint argAddr = 0x41001000;
        env.MapWritablePage(argAddr);

        Assert.Equal(5, await sock1.SendAsync(file1, env.Task, "hello"u8.ToArray(), 0));

        Assert.Equal(0, sock2.Ioctl(file2, env.Task, LinuxConstants.FIONREAD, argAddr));
        Assert.Equal(5, env.ReadUserInt32(argAddr));

        var readBuf = new byte[2];
        Assert.Equal(2, await sock2.RecvAsync(file2, env.Task, readBuf, 0, readBuf.Length));

        Assert.Equal(0, sock2.Ioctl(file2, env.Task, LinuxConstants.FIONREAD, argAddr));
        Assert.Equal(3, env.ReadUserInt32(argAddr));
    }

    private class TestEnv : IDisposable
    {
        public TestEnv()
        {
            Scheduler = new KernelScheduler();


            var fs = new Tmpfs();
            MemfdSuperBlock = fs.ReadSuper(new FileSystemType { Name = "tmpfs" }, 0, "", null);

            var runtime = new TestRuntimeFactory();
            var vma = runtime.CreateAddressSpace();
            var engine = runtime.CreateEngine();
            Process = new Process(100, vma, null!);
            Task = new FiberTask(100, Process, engine, Scheduler);

            typeof(KernelScheduler).GetProperty("CurrentTask")!.SetValue(Scheduler, Task);
        }

        public KernelScheduler Scheduler { get; }
        public Process Process { get; }
        public FiberTask Task { get; }
        public SuperBlock MemfdSuperBlock { get; }

        public void MapWritablePage(uint addr)
        {
            Process.Mem.Mmap(addr, LinuxConstants.PageSize, Protection.Read | Protection.Write,
                MapFlags.Private | MapFlags.Fixed, null, 0, "network-test-page", Task.CPU);
        }

        public void WriteUserInt32(uint addr, int value)
        {
            Span<byte> buffer = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(buffer, value);
            Assert.True(Task.CPU.CopyToUser(addr, buffer.ToArray()));
        }

        public int ReadUserInt32(uint addr)
        {
            Span<byte> buffer = stackalloc byte[4];
            Assert.True(Task.CPU.CopyFromUser(addr, buffer));
            return BinaryPrimitives.ReadInt32LittleEndian(buffer);
        }

        public void Dispose()
        {
        }

        public void DrainEvents()
        {
            _ = (bool)DrainEventsMethod.Invoke(Scheduler, null)!;
        }

        public Task<T> StartOnScheduler<T>(Func<ValueTask<T>> action)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);

            _ = System.Threading.Tasks.Task.Run(() =>
            {
                async void Entry()
                {
                    try
                    {
                        var result = await action();
                        tcs.TrySetResult(result);
                    }
                    catch (Exception ex)
                    {
                        tcs.TrySetException(ex);
                    }
                    finally
                    {
                        Scheduler.Running = false;
                        Scheduler.WakeUp();
                    }
                }

                Task.Continuation = Entry;
                Scheduler.Running = true;
                Scheduler.Schedule(Task);
                try { Scheduler.Run(); }
                catch (Exception ex) { tcs.TrySetException(ex); }
            });

            return tcs.Task;
        }

        public Task InvokeOnSchedulerAsync(Action action)
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            Scheduler.ScheduleFromAnyThread(() =>
            {
                try
                {
                    action();
                    tcs.TrySetResult();
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            });

            return tcs.Task;
        }

        public Task InvokeOnSchedulerAsync(Func<ValueTask> action)
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            Scheduler.ScheduleFromAnyThread(() =>
            {
                async void Entry()
                {
                    try
                    {
                        await action();
                        tcs.TrySetResult();
                    }
                    catch (Exception ex)
                    {
                        tcs.TrySetException(ex);
                    }
                }

                Entry();
            });

            return tcs.Task;
        }

        public Task PostSignalAsync(int signal)
        {
            return InvokeOnSchedulerAsync(() => Task.PostSignal(signal));
        }

        public async Task WaitForBackgroundSchedulerAsync(int maxIterations = 50)
        {
            for (var i = 0; i < maxIterations && Scheduler.OwnerThreadId == 0; i++)
                await System.Threading.Tasks.Task.Delay(5);

            Assert.NotEqual(0, Scheduler.OwnerThreadId);

            await InvokeOnSchedulerAsync(() => { });
        }
    }
}
