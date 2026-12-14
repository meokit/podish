#if FIBER_NATIVE_KERNEL
using Fiberish.Native;
using Fiberish.Core;
using Fiberish.Syscalls;
using Fiberish.VFS;
using Xunit;

namespace Fiberish.Tests.Syscalls;

public sealed class NativeDescriptorTableTests
{
    [Fact]
    public void TaskTablesShareUnshareAndRetireIndependently()
    {
        using var env = new SyscallTestEnv();
        using var siblingEngine = new Engine(env.Mem.MemoryContext);
        var sibling = new FiberTask(101, env.Process, siblingEngine, env.Scheduler);
        var fd = env.Invoke("SysEventFd2");
        var file = env.Sm.GetFD(fd, env.Task);
        Assert.NotNull(file);
        env.Sm.InheritTaskFileDescriptors(env.Task, sibling, true);
        Assert.True(env.Sm.CheckpointTasksShareFileTable([env.Task, sibling]));
        Assert.Same(file, env.Sm.GetFD(fd, sibling));
        env.Sm.UnshareFdTable(sibling);
        Assert.False(env.Sm.CheckpointTasksShareFileTable([env.Task, sibling]));
        env.Sm.ReleaseTaskFileDescriptors(sibling);
        Assert.Same(file, env.Sm.GetFD(fd, env.Task));
        Assert.True(env.Sm.CheckpointTasksShareFileTable([env.Task]));
        Assert.Equal(0, env.Invoke("SysClose", (uint)fd));
    }
    [Fact]
    public void SparseReplacementDoesNotReviveBinderIdentityOrModifyFork()
    {
        using var env = new SyscallTestEnv();
        var original = env.Invoke("SysEventFd2");
        var file = env.Sm.GetFD(original, env.Task)!;
        var finalCloses = 0;
        file.FinalClosing += () => finalCloses++;
        var table = new SyscallManager.SharedFdTable();
        file.Get();
        var fd = table.Reserve(4);
        Assert.Equal(0, fd);
        var identity = table.PublishReserved(fd, file, true);
        table.Unreserve(fd);
        Assert.Equal(int.MaxValue, table.Duplicate(fd, int.MaxValue, ulong.MaxValue, false));
        Assert.Equal(1, table.Reserve(2));
        var child = table.Copy();
        Assert.Equal(1, child.Duplicate(fd, 0, 2, false));
        Assert.Equal(-(int)Errno.EBUSY, table.DuplicateTo(fd, 1, false, out _));
        table.Unreserve(1);

        Assert.Equal(fd, table.DuplicateTo(int.MaxValue, fd, false, out var retired));
        Assert.Same(file, retired);
        retired!.Close();
        Assert.Null(table.RemoveBinderSlot(fd, file, identity));
        Assert.Empty(table.CloseOnExecDescriptors());
        Assert.Equal(new[] { fd }, child.CloseOnExecDescriptors());
        Assert.Same(file, table.GetFile(fd));
        Assert.Equal(0, env.Invoke("SysClose", (uint)original));
        foreach (var entry in table.Drain()) entry.Close();
        Assert.Equal(0, finalCloses);
        foreach (var entry in child.ChangeRange(0, uint.MaxValue, false, true)) entry.Close();
        Assert.Equal(2, child.Fds.Count);
        foreach (var entry in child.Drain()) entry.Close();
        Assert.Equal(1, finalCloses);
    }

    [Fact]
    public void PairPinSurvivesRemovalAndSameDescriptionIsReleasedOnce()
    {
        using var env = new SyscallTestEnv();
        var original = env.Invoke("SysEventFd2");
        var file = env.Sm.GetFD(original, env.Task)!;
        var closes = 0;
        file.FinalClosing += () => Interlocked.Increment(ref closes);
        var table = new SyscallManager.SharedFdTable();
        file.Get();
        Assert.Equal(0, table.Allocate(file, 0, 8, false));
        Assert.Equal(1, table.Duplicate(0, 0, 8, false));
        Assert.True(table.PinPair(0, 1, out var first, out var second, out var rollback));
        Assert.Null(rollback);
        Assert.Same(first, second);
        Assert.Equal(0, env.Invoke("SysClose", (uint)original));
        foreach (var retired in table.Drain()) retired.Close();
        Assert.Equal(0, closes);
        first!.Close();
        Assert.Equal(1, closes);
    }

    [Fact]
    public void DuplicatePinnedNeverRetargetsReusedDescriptor()
    {
        using var env = new SyscallTestEnv();
        var firstFd = env.Invoke("SysEventFd2");
        var secondFd = env.Invoke("SysEventFd2");
        var first = env.Sm.GetFD(firstFd, env.Task)!;
        var second = env.Sm.GetFD(secondFd, env.Task)!;
        var table = new SyscallManager.SharedFdTable();
        first.Get();
        Assert.Equal(0, table.Allocate(first, 0, 8, false));
        var pin = table.PinFile(0)!;
        second.Get();
        Assert.Same(first, table.Install(0, second));
        first.Close();
        Assert.Equal(1, table.DuplicatePinned(pin, 1, 8, true));
        Assert.Same(second, table.GetFile(0));
        Assert.Same(first, table.GetFile(1));
        Assert.Equal(1, table.GetFlags(1));
        pin.Close();
        foreach (var file in table.Drain()) file.Close();
        Assert.Equal(0, env.Invoke("SysClose", (uint)firstFd));
        Assert.Equal(0, env.Invoke("SysClose", (uint)secondFd));
    }

    [Fact]
    public void MountFileKeepsMountUntilLastReferenceCloses()
    {
        var fs = FileSystemRegistry.Get("tmpfs")!;
        var sb = fs.CreateAnonymousFileSystem().ReadSuper(fs, 0, "pin-mount", null);
        var mount = new Mount(sb, sb.Root);
        var file = new MountFile(mount);
        var table = new SyscallManager.SharedFdTable();
        Assert.Equal(0, table.Allocate(file, 0, 4, false));
        var pin = table.PinFile(0);
        Assert.Same(file, pin);
        table.Remove(0)!.Close();
        Assert.Same(mount, file.Mount);
        Assert.Equal(1, mount.RefCount);
        pin!.Close();
        Assert.Null(file.Mount);
        Assert.Equal(0, mount.RefCount);
    }

    [Fact]
    public void ConcurrentCopiesKeepDriverPinnedAcrossReplacementAndRangeClose()
    {
        using var env = new SyscallTestEnv();
        var original = env.Invoke("SysEventFd2");
        var file = env.Sm.GetFD(original, env.Task)!;
        var finalCloses = 0;
        file.FinalClosing += () => Interlocked.Increment(ref finalCloses);
        var table = new SyscallManager.SharedFdTable();
        file.Get();
        Assert.Equal(0, table.Allocate(file, 0, 4, false));
        Assert.Equal(0, env.Invoke("SysClose", (uint)original));

        Parallel.For(0, 512, i =>
        {
            Assert.Equal(1, table.DuplicateTo(0, 1, (i & 1) == 0, out var old));
            old?.Close();
            var pinned = table.PinFile(1);
            var copy = table.Copy();
            foreach (var entry in table.ChangeRange(1, 1, false)) entry.Close();
            foreach (var entry in copy.Drain()) entry.Close();
            pinned?.Close();
        });
        Assert.Equal(0, finalCloses);
        foreach (var entry in table.Drain()) entry.Close();
        Assert.Equal(1, finalCloses);
    }
}
#endif
