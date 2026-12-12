using System.Buffers.Binary;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.Syscalls;
using Fiberish.Tests.Syscalls;
using Fiberish.VFS;
using Xunit;

namespace Fiberish.Tests.VFS;

public class EvdevTests
{
    [Fact]
    public void CheckpointCapturesEvdevWatchedByCapturedEpoll()
    {
        using var env = new SyscallTestEnv();
        env.Sm.MountStandardDev();
        var input = new VirtualConsoleInput();
        input.RegisterTouchscreen(env.Sm, env.Scheduler);
        using var file = new LinuxFile(env.Sm.PathWalk("/dev/input/event2"), FileFlags.O_RDONLY | FileFlags.O_NONBLOCK);
        var epoll = new EpollInode(901, env.Sb, env.Scheduler);
        using var epollFile = new LinuxFile(new Dentry("epoll", epoll, env.Sb.Root, env.Sb), FileFlags.O_RDWR, env.Sm.AnonMount);
        Assert.Equal(0, epoll.Ctl(env.Task, LinuxConstants.EPOLL_CTL_ADD, 7, file, LinuxConstants.EPOLLIN, 9));
        var capture = new FileGraphCaptureContext(_ => "/dev/input/event2", syscalls: env.Sm);
        capture.Capture(epollFile);
        var snapshot = capture.Snapshot;
        Assert.Contains(snapshot.Descriptions, item => item.Kind == "fiberish.evdev.touchscreen.v1" && item.PrivateData!.Length > 0);
    }

    [Fact]
    public void CheckpointPreservesPerOpenQueuePositionAndGrab()
    {
        using var env = new SyscallTestEnv();
        var source = new EvdevInode(env.Sb, env.Scheduler, EvdevInode.Kind.Touchscreen);
        var target = new EvdevInode(env.Sb, env.Scheduler, EvdevInode.Kind.Touchscreen);
        using var original = new LinuxFile(new Dentry("event2", source, env.Sb.Root, env.Sb),
            FileFlags.O_RDONLY | FileFlags.O_NONBLOCK, env.Sm.AnonMount);
        using var restored = new LinuxFile(new Dentry("event2", target, env.Sb.Root, env.Sb),
            FileFlags.O_RDONLY | FileFlags.O_NONBLOCK, env.Sm.AnonMount);
        source.PublishTouch((120, 200), true);
        Assert.Throws<NotSupportedException>(() => source.CaptureFilePrivateSnapshot(original));
        source.PublishTouch(null, false);
        Assert.Equal(0, source.Ioctl(original, env.Task, 0x40044590, 1));
        var snapshot = source.CaptureFilePrivateSnapshot(original);
        target.RestoreFilePrivateSnapshot(restored, snapshot);
        Span<byte> expected = stackalloc byte[128];
        Span<byte> actual = stackalloc byte[128];
        int count = source.ReadToHost(env.Task, original, expected, 0);
        Assert.Equal(count, target.ReadToHost(env.Task, restored, actual, 0));
        Assert.Equal(expected[..count].ToArray(), actual[..count].ToArray());
        Assert.Equal(0, target.Ioctl(restored, env.Task, 0x40044590, 0));
        Assert.Throws<InvalidDataException>(() => target.RestoreFilePrivateSnapshot(restored, snapshot[..^1]));
    }

    [Fact]
    public void CheckpointPreservesRevocation()
    {
        using var env = new SyscallTestEnv();
        var source = new EvdevInode(env.Sb, env.Scheduler, EvdevInode.Kind.Keyboard);
        var target = new EvdevInode(env.Sb, env.Scheduler, EvdevInode.Kind.Keyboard);
        using var original = new LinuxFile(new Dentry("event0", source, env.Sb.Root, env.Sb), FileFlags.O_RDONLY, env.Sm.AnonMount);
        using var restored = new LinuxFile(new Dentry("event0", target, env.Sb.Root, env.Sb), FileFlags.O_RDONLY, env.Sm.AnonMount);
        Assert.Equal(0, source.Ioctl(original, env.Task, 0x40044591, 0));
        target.RestoreFilePrivateSnapshot(restored, source.CaptureFilePrivateSnapshot(original));
        Assert.Equal(-((int)Errno.ENODEV), target.ReadToHost(env.Task, restored, new byte[16], 0));
        Assert.NotEqual(0, target.Poll(restored, LinuxConstants.POLLIN));
    }

    [Fact]
    public void EvdevSeatWithoutFramebuffer_DeliversHostKeyAndPointer()
    {
        using var env = new SyscallTestEnv();
        env.Sm.MountStandardDev();
        var input = new VirtualConsoleInput();
        input.RegisterEvdev(env.Sm, env.Scheduler);
        using var keyboard = new LinuxFile(env.Sm.PathWalk("/dev/input/event0"),
            FileFlags.O_RDONLY | FileFlags.O_NONBLOCK);
        using var pointer = new LinuxFile(env.Sm.PathWalk("/dev/input/event1"),
            FileFlags.O_RDONLY | FileFlags.O_NONBLOCK);
        env.Scheduler.RegisterProcess(env.Process);
        env.Task.Continuation = () =>
        {
            input.PublishKey(30, true);
            input.PublishPointer(0, 0, 0, (100, 75, 201, 151));

            Span<byte> events = stackalloc byte[3 * 16];
            Assert.Equal(2 * 16, keyboard.IoInode!.ReadToHost(env.Task, keyboard, events, 0));
            AssertEvent(events, 0, 1, 30, 1);
            Assert.Equal(3 * 16, pointer.IoInode!.ReadToHost(env.Task, pointer, events, 0));
            AssertEvent(events, 0, 3, 0, EvdevInode.AbsoluteMaximum / 2);
            AssertEvent(events, 1, 3, 1, EvdevInode.AbsoluteMaximum / 2);

            input.Detach();
            input.PublishKey(30, false);
            Assert.Equal(0, keyboard.IoInode.Poll(keyboard, LinuxConstants.POLLIN));
            env.Task.Exited = true;
            env.Task.Status = FiberTaskStatus.Terminated;
        };
        env.Scheduler.RegisterTask(env.Task);
        env.Scheduler.Run(100);
        Assert.True(env.Task.Exited);
    }

    [Fact]
    public void AndroidNavigation_AdvertisesOnlyThreeKeysAndDeliversCompleteTaps()
    {
        using var env = new SyscallTestEnv();
        env.Sm.MountStandardDev();
        var input = new VirtualConsoleInput();
        input.RegisterAndroidNavigation(env.Sm, env.Scheduler);
        using var navigation = new LinuxFile(env.Sm.PathWalk("/dev/input/event3"),
            FileFlags.O_RDONLY | FileFlags.O_NONBLOCK);
        const uint address = 0x10000;
        Span<byte> bits = stackalloc byte[96];
        Assert.Equal(96, navigation.IoInode!.Ioctl(navigation, env.Task, 0x80604521, address));
        Assert.True(env.Engine.CopyFromUser(address, bits));
        for (int code = 0; code < bits.Length * 8; code++)
            Assert.Equal(code is 158 or 172 or 580, (bits[code / 8] & (1 << (code % 8))) != 0);

        env.Scheduler.RegisterProcess(env.Process);
        env.Task.Continuation = () =>
        {
            input.PublishAndroidNavigation(30); // reject arbitrary key injection
            foreach (uint key in new uint[] { 158, 172, 580 })
            {
                input.PublishAndroidNavigation(key);
                Span<byte> events = new byte[4 * 16];
                Assert.Equal(events.Length, navigation.IoInode!.ReadToHost(env.Task, navigation, events, 0));
                AssertEvent(events, 0, 1, (ushort)key, 1);
                AssertEvent(events, 1, 0, 0, 0);
                AssertEvent(events, 2, 1, (ushort)key, 0);
                AssertEvent(events, 3, 0, 0, 0);
            }
            Assert.Equal(0, navigation.IoInode!.Poll(navigation, LinuxConstants.POLLIN));
            env.Task.Exited = true;
            env.Task.Status = FiberTaskStatus.Terminated;
        };
        env.Scheduler.RegisterTask(env.Task);
        env.Scheduler.Run(100);
        Assert.True(env.Task.Exited);
    }

    [Fact]
    public void AbsoluteMouse_ReportsPositionBeforeButtonAndKeepsWheelEvents()
    {
        using var env = new SyscallTestEnv();
        var mouse = new EvdevInode(env.Sb, env.Scheduler, EvdevInode.Kind.Mouse);
        using var file = new LinuxFile(new Dentry("event1", mouse, env.Sb.Root, env.Sb),
            FileFlags.O_RDONLY | FileFlags.O_NONBLOCK, env.Sm.AnonMount);
        const uint address = 0x10000;
        Span<byte> info = stackalloc byte[24];

        Assert.Equal(2, mouse.Ioctl(file, env.Task, 0x80024522, address)); // EVIOCGBIT(EV_REL)
        Assert.True(env.Engine.CopyFromUser(address, info[..2]));
        Assert.Equal(0x40, info[0]); // REL_HWHEEL and no REL_X or REL_Y
        Assert.Equal(1, info[1]); // REL_WHEEL

        mouse.PublishPointer((120, 200), buttons: 1);
        mouse.PublishWheel(0, -1);
        mouse.PublishPointer((120, 200), buttons: 0);
        Span<byte> events = stackalloc byte[9 * 16];
        Assert.Equal(events.Length, mouse.ReadToHost(env.Task, file, events, 0));
        AssertEvent(events, 0, 3, 0, 120);
        AssertEvent(events, 1, 3, 1, 200);
        AssertEvent(events, 2, 0, 0, 0);
        AssertEvent(events, 3, 1, 0x110, 1);
        AssertEvent(events, 4, 0, 0, 0);
        AssertEvent(events, 5, 2, 8, -1);
        AssertEvent(events, 6, 0, 0, 0);
        AssertEvent(events, 7, 1, 0x110, 0);
        AssertEvent(events, 8, 0, 0, 0);

        Assert.Equal(0, mouse.Ioctl(file, env.Task, 0x80184541, address)); // EVIOCGABS(ABS_Y)
        Assert.True(env.Engine.CopyFromUser(address, info));
        Assert.Equal(200, BinaryPrimitives.ReadInt32LittleEndian(info));
        Assert.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(info[4..]));
        Assert.Equal(EvdevInode.AbsoluteMaximum, BinaryPrimitives.ReadInt32LittleEndian(info[8..]));
    }

    [Fact]
    public void Touchscreen_ReportsDirectAbsoluteTouchAndRelease()
    {
        using var env = new SyscallTestEnv();
        var touch = new EvdevInode(env.Sb, env.Scheduler, EvdevInode.Kind.Touchscreen);
        using var file = new LinuxFile(new Dentry("event2", touch, env.Sb.Root, env.Sb),
            FileFlags.O_RDONLY | FileFlags.O_NONBLOCK, env.Sm.AnonMount);
        const uint address = 0x10000;
        Span<byte> info = stackalloc byte[96];
        Assert.Equal(4, touch.Ioctl(file, env.Task, 0x80044509, address)); // EVIOCGPROP
        Assert.True(env.Engine.CopyFromUser(address, info[..4]));
        Assert.Equal(2, info[0]); // INPUT_PROP_DIRECT
        Assert.Equal(4, touch.Ioctl(file, env.Task, 0x80044520, address)); // EVIOCGBIT(0)
        Assert.True(env.Engine.CopyFromUser(address, info[..4]));
        Assert.Equal(11, info[0]); // EV_SYN, EV_KEY and EV_ABS
        Assert.Equal(96, touch.Ioctl(file, env.Task, 0x80604521, address)); // EVIOCGBIT(EV_KEY)
        Assert.True(env.Engine.CopyFromUser(address, info));
        Assert.NotEqual(0, info[0x14a / 8] & (1 << (0x14a % 8)));

        touch.PublishTouch((120, 200), true);
        touch.PublishTouch((140, 220), true);
        touch.PublishTouch((140, 220), true); // unchanged state must not create another event
        touch.PublishTouch(null, false);
        Span<byte> events = stackalloc byte[9 * 16];
        Assert.Equal(events.Length, touch.ReadToHost(env.Task, file, events, 0));
        AssertEvent(events, 0, 1, 0x14a, 1);
        AssertEvent(events, 1, 3, 0, 120);
        AssertEvent(events, 2, 3, 1, 200);
        AssertEvent(events, 3, 0, 0, 0);
        AssertEvent(events, 4, 3, 0, 140);
        AssertEvent(events, 5, 3, 1, 220);
        AssertEvent(events, 6, 0, 0, 0);
        AssertEvent(events, 7, 1, 0x14a, 0);
        AssertEvent(events, 8, 0, 0, 0);
        Assert.Equal(0, touch.Poll(file, LinuxConstants.POLLIN));
    }

    private static void AssertEvent(ReadOnlySpan<byte> events, int index, ushort type, ushort code, int value)
    {
        var record = events.Slice(index * 16, 16);
        Assert.Equal(type, BinaryPrimitives.ReadUInt16LittleEndian(record[8..]));
        Assert.Equal(code, BinaryPrimitives.ReadUInt16LittleEndian(record[10..]));
        Assert.Equal(value, BinaryPrimitives.ReadInt32LittleEndian(record[12..]));
    }
}
