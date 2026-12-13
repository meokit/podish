#if FIBER_NATIVE_KERNEL
using Fiberish.Native;
using Fiberish.Syscalls;
using Xunit;

namespace Fiberish.Tests.Syscalls;

public sealed class NativeDescriptorTableTests
{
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
