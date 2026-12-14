#if FIBER_AARCH64_SMP
using System.Buffers.Binary;
using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.Syscalls;
using Fiberish.VFS;
using Xunit;

namespace Fiberish.Tests.Syscalls;

public class ParallelFileSyscallTests
{
    private const int SharedThread = (int)(LinuxConstants.CLONE_VM | LinuxConstants.CLONE_FS |
        LinuxConstants.CLONE_SIGHAND | LinuxConstants.CLONE_THREAD | LinuxConstants.CLONE_FILES);

#if FIBER_NATIVE_KERNEL
    [Fact]
    public void SeekWaitsForSharedOffsetOperationAndUsesCommittedPosition()
    {
        using var env = CreateEnvironment();
        var fd = OpenMemfd(env);
        var file = env.Sm.GetFD(fd, env.Task)!;
        Assert.True(file.TryBeginPosition());
        long result = long.MinValue;
        Exception? error = null;
        var method = typeof(SyscallManager).GetMethod("SeekFileAsync",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        async void RunSeek()
        {
            try
            {
                var pending = (ValueTask<long>)method.Invoke(env.Sm, [env.Engine, fd, 2L, 1])!;
                Assert.False(pending.IsCompleted);
                env.Scheduler.ScheduleTimer(2, () => { file.Position = 11; file.EndPosition(); });
                result = await pending;
            }
            catch (Exception ex) { error = ex; }
            finally { env.Scheduler.Running = false; env.Scheduler.WakeUp(); }
        }
        env.Task.Continuation = RunSeek;
        env.Scheduler.Running = true;
        env.Scheduler.Schedule(env.Task);
        env.Scheduler.Run();
        Assert.Null(error);
        Assert.Equal(13, result);
        Assert.Equal(13, file.Position);
    }
#endif

    [Fact]
    public void AllocationReusesLowestHoleAfterDuplicateCloseRangeCloseAndDrain()
    {
        using var env = CreateEnvironment();
        var file = env.Sm.GetFD(OpenMemfd(env), env.Task)!;
        var table = new SyscallManager.SharedFdTable();
        file.Get();
        Assert.Equal(0, table.Allocate(file, 0, 16, false));
        for (var i = 1; i < 10; i++)
            Assert.Equal(i, table.Duplicate(0, 0, 16, i % 2 == 0));

        Assert.Equal(-(int)Errno.EMFILE, table.Duplicate(0, 0, 5, false));
        Assert.True(table.TryCloseDuplicate(2));
        Assert.Equal(12, table.Duplicate(0, 12, 16, false));
        Assert.Equal(2, table.Duplicate(0, 0, 16, false));
        Assert.Equal(10, table.Duplicate(0, 0, 16, false));
        foreach (var retired in table.ChangeRange(3, 9, markCloseOnExec: false, onlyCloseOnExec: true))
            retired.Close();
        Assert.Equal(4, table.Duplicate(0, 0, 16, false));
        table.Remove(1)!.Close();
        Assert.Equal(1, table.Duplicate(0, 0, 16, false));
        foreach (var retired in table.Drain()) retired.Close();
        Assert.Equal(0, table.Reserve(1));
        table.Unreserve(0);
    }

    [Fact]
    public void BinderReservationHolesAreLocalToTableAndReusedAfterRollback()
    {
        using var env = CreateEnvironment();
        var file = env.Sm.GetFD(OpenMemfd(env), env.Task)!;
        var table = new SyscallManager.SharedFdTable();
        Assert.Equal(0, table.Reserve(3));
        Assert.Equal(1, table.Reserve(3));
        Assert.Equal(2, table.Reserve(3));
        var child = table.Copy();
        Assert.Equal(0, child.Reserve(1));
        child.Unreserve(0);
        table.Unreserve(0);
        Assert.Equal(0, table.Reserve(1));
        file.Get();
        var identity = table.PublishReserved(0, file, true);
        table.Unreserve(0);
        Assert.Equal(3, table.Reserve(4));
        Assert.Null(table.RemoveBinderSlot(0, file, new object()));
        Assert.Equal(-(int)Errno.EMFILE, table.Reserve(4));
        table.RemoveBinderSlot(0, file, identity)!.Close();
        Assert.Equal(0, table.Reserve(4));
        for (var i = 0; i < 4; i++) table.Unreserve(i);
    }

    [Fact]
    public async Task ConcurrentDupAndCloseKeepOneOwnedReferenceAndSeparateDescriptorFlags()
    {
        using var env = CreateEnvironment();
        var fd = (ulong)OpenMemfd(env);
        var file = env.Sm.GetFD((int)fd, env.Task)!;
        var peer = await env.Task.Clone(SharedThread, 0, 0, 0, 0);
        using var peerEngine = peer.CPU;
        peer.Status = FiberTaskStatus.Running;
        var closed = 0;
        file.FinalClosing += () => Interlocked.Increment(ref closed);

        void Exercise(FiberTask task, bool cloexec)
        {
            for (var iteration = 0; iteration < 1000; iteration++)
            {
                var copy = cloexec ? RunWorker(task, 25, fd, 1030, 0) : RunWorker(task, 23, fd);
                Assert.True(copy >= 0 && copy != (long)fd);
                Assert.Same(file, env.Sm.GetFD((int)copy, task));
                Assert.Equal(cloexec ? 1 : 0, RunWorker(task, 25, (ulong)copy, 1));
                Assert.Equal(0, RunWorker(task, 57, (ulong)copy));
            }
        }

        await Task.WhenAll(Task.Run(() => Exercise(env.Task, false)), Task.Run(() => Exercise(peer, true)));
        Assert.Equal(0, closed);
        SetRegisters(env.Engine, 57, fd);
        Assert.False(env.Sm.TryHandleParallelSyscall(env.Engine, env.Task));
        Assert.Equal(0, RunOwner(env.Task, 57, fd));
        Assert.Equal(1, closed);
    }

    [Fact]
    public async Task RacingClosesOfMutualDuplicatesLeaveFinalCloseToOwner()
    {
        using var env = CreateEnvironment();
        var fd = (ulong)OpenMemfd(env);
        var file = env.Sm.GetFD((int)fd, env.Task)!;
        var copy = (ulong)RunWorker(env.Task, 23, fd);
        // dup3 back onto the original makes each slot the other's source.
        Assert.Equal((long)fd, RunOwner(env.Task, 24, copy, fd, 0));
        var peer = await env.Task.Clone(SharedThread, 0, 0, 0, 0);
        using var peerEngine = peer.CPU;
        peer.Status = FiberTaskStatus.Running;
        SetRegisters(env.Engine, 57, fd);
        SetRegisters(peerEngine, 57, copy);
        var handled = await Task.WhenAll(
            Task.Run(() => env.Sm.TryHandleParallelSyscall(env.Engine, env.Task)),
            Task.Run(() => env.Sm.TryHandleParallelSyscall(peerEngine, peer)));

        Assert.NotEqual(handled[0], handled[1]);
        Assert.False(file.IsClosed);
        var remaining = handled[0] ? copy : fd;
        Assert.Same(file, env.Sm.GetFD((int)remaining, env.Task));
        Assert.Equal(0, RunOwner(env.Task, 57, remaining));
        Assert.True(file.IsClosed);
    }

    [Fact]
    public void ReusedSourceAndLockedInodeLeaveCloseToOwner()
    {
        using var env = CreateEnvironment();
        var fd = (ulong)OpenMemfd(env);
        var file = env.Sm.GetFD((int)fd, env.Task)!;
        var copy = (ulong)RunWorker(env.Task, 25, fd, 0, 40);
        Assert.Equal(40UL, copy);
        Assert.Equal(0, RunOwner(env.Task, 57, fd));
        Assert.Equal(fd, (ulong)OpenMemfd(env));
        SetRegisters(env.Engine, 57, copy);
        Assert.False(env.Sm.TryHandleParallelSyscall(env.Engine, env.Task));
        Assert.Equal(copy, env.Engine.ReadArmRegister(0));
        Assert.Same(file, env.Sm.GetFD((int)copy, env.Task));
        Assert.Equal(0, RunOwner(env.Task, 57, copy));
        Assert.True(file.IsClosed);

        var locked = env.Sm.GetFD((int)fd, env.Task)!;
        locked.OpenedInode!.GetOrCreateFileLockState();
        copy = (ulong)RunWorker(env.Task, 23, fd);
        SetRegisters(env.Engine, 57, copy);
        Assert.False(env.Sm.TryHandleParallelSyscall(env.Engine, env.Task));
        Assert.Same(locked, env.Sm.GetFD((int)copy, env.Task));
        Assert.Equal(0, RunOwner(env.Task, 57, copy));
    }

    [Fact]
    public void ParallelDupHonorsDescriptorLimitAndRejectsBadArguments()
    {
        using var env = CreateEnvironment();
        var fd = (ulong)OpenMemfd(env);
        Assert.True(env.Process.TrySetResourceLimit(LinuxConstants.RLIMIT_NOFILE, new ResourceLimit(fd + 1, fd + 1)));
        Assert.Equal(-(long)Errno.EBADF, RunWorker(env.Task, 23, 12345));
        Assert.Equal(-(long)Errno.EINVAL, RunWorker(env.Task, 25, fd, 0, ulong.MaxValue));
        Assert.Equal(-(long)Errno.EINVAL, RunWorker(env.Task, 25, fd, 1030, fd + 1));
        Assert.Equal(-(long)Errno.EMFILE, RunWorker(env.Task, 23, fd));
        var file = env.Sm.GetFD((int)fd, env.Task)!;
        Assert.Equal(0, RunOwner(env.Task, 57, fd));
        Assert.True(file.IsClosed);
    }

    [Fact]
    public async Task SharedHighDescriptorsSurviveCloseReuseAndCloseRangeUnshare()
    {
        using var env = CreateEnvironment();
        Assert.True(env.Process.TrySetResourceLimit(LinuxConstants.RLIMIT_NOFILE, new ResourceLimit(8192, 8192)));
        var fd = OpenMemfd(env);
        var original = env.Sm.GetFD(fd, env.Task)!;
        const int first = 4096;
        const int count = 512;

        // Writers change disjoint slots of the same table concurrently.
        await Task.WhenAll(Enumerable.Range(0, 4).Select(worker => Task.Run(() =>
        {
            for (var i = worker; i < count; i += 4)
            {
                original.Get();
                Assert.Equal(first + i, env.Sm.AllocFD(original, first + i, closeOnExec: true, task: env.Task));
                Assert.Same(original, env.Sm.GetFD(first + i, env.Task));
            }
        })));

        var other = await env.Task.Clone(SharedThread, 0, 0, 0, 0);
        using var otherEngine = other.CPU;
        other.Status = FiberTaskStatus.Running;
        Assert.Equal(1, RunWorker(other, 25, first, 1)); // F_GETFD
        Assert.Equal(0, RunWorker(other, 25, first, 2, 0)); // F_SETFD
        Assert.Equal(0, RunWorker(env.Task, 25, first, 1));
        Assert.Equal(0, RunOwner(other, 436, first, first + count - 1, 2)); // close_range + UNSHARE
        Assert.Equal(-(long)Errno.EBADF, RunWorker(other, 25, first, 1));
        Assert.Equal(0, RunWorker(env.Task, 25, first, 1));
        Assert.Equal(1, RunWorker(env.Task, 25, first + count - 1, 1));

        var reusable = OpenMemfd(env);
        var retired = env.Sm.GetFD(reusable, env.Task)!;
        Assert.True(retired.TryGet());
        Assert.True(env.Sm.TryFreeFD(reusable, env.Task));
        Assert.False(retired.IsClosed);
        Assert.Equal(reusable, OpenMemfd(env));
        Assert.NotSame(retired, env.Sm.GetFD(reusable, env.Task));
        Assert.Equal(0, RunWorker(env.Task, 25, (ulong)reusable, 1));
        retired.Close();
        Assert.True(retired.IsClosed);
        Assert.False(retired.TryGet());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConcurrentAppendSerializesOffsetsAndPositionedIoLeavesThemAlone(bool sharedDescription)
    {
        using var env = CreateEnvironment();
        var fd = (ulong)OpenMemfd(env);
        const ulong input = 0x11000;
        const ulong output = 0x12000;
        Assert.True(env.Engine.CopyToUser(input, [0]));
        Assert.True(env.Engine.CopyToUser(output, [0]));
        Assert.Equal(1, RunOwner(env.Task, 68, fd, input, 1, 0)); // Seed the quota-managed page.
        Assert.True(env.Engine.CopyToUser(input, [90]));
        Assert.Equal(1, RunWorker(env.Task, 68, fd, input, 1, 0));
        Assert.Equal(0, RunWorker(env.Task, 62, fd, 0, 1));
        Assert.Equal(0, RunWorker(env.Task, 25, fd, 4, (ulong)FileFlags.O_APPEND));
        Assert.Equal((long)FileFlags.O_APPEND,
            RunWorker(env.Task, 25, fd, 3) & (long)FileFlags.O_APPEND);
        var otherFd = fd;
        if (!sharedDescription)
        {
            var original = env.Sm.GetFD((int)fd, env.Task)!;
            otherFd = (ulong)env.Sm.AllocFD(new LinuxFile(original.Dentry, FileFlags.O_RDWR | FileFlags.O_APPEND,
                original.Mount), task: env.Task);
            Assert.True(otherFd < int.MaxValue);
        }

        var other = await env.Task.Clone(SharedThread, 0, 0, 0, 0);
        using var otherEngine = other.CPU;
        other.Status = FiberTaskStatus.Running;
        var dispatchedWrites = 0;
        env.Sm.ParallelSyscallDispatching = (_, op) =>
        {
            if (op == X86SyscallNumbers.write) Interlocked.Increment(ref dispatchedWrites);
        };

        using var begin = new Barrier(2);
        var writes = new[] { env.Task, other }.Select((task, index) => Task.Factory.StartNew(() =>
        {
            var buffer = input + (uint)index * LinuxConstants.PageSize;
            Span<byte> record = stackalloc byte[4];
            Assert.True(begin.SignalAndWait(TimeSpan.FromSeconds(10)));
            for (var i = 0; i < 80; i++)
            {
                BinaryPrimitives.WriteInt32LittleEndian(record, 1 + index * 80 + i);
                Assert.True(task.CPU.TryCopyToParallelGuest(buffer, record), $"Worker input 0x{buffer:X} is writable.");
                Assert.Equal(4, RunWorker(task, 64, index == 0 ? fd : otherFd, buffer, 4));
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
        await Task.WhenAll(writes);
        Assert.Equal(160, dispatchedWrites);
        if (sharedDescription) Assert.Equal(641, RunWorker(env.Task, 62, fd, 0, 1)); // SEEK_CUR
        Assert.Equal(641, RunWorker(env.Task, 62, fd, 0, 2)); // SEEK_END

        Assert.Equal(640, RunWorker(env.Task, 67, fd, output, 640, 1));
        var contents = new byte[640];
        Assert.True(env.Engine.CopyFromUser(output, contents));
        Assert.Equal(Enumerable.Range(1, 160), Enumerable.Range(0, 160)
            .Select(i => BinaryPrimitives.ReadInt32LittleEndian(contents.AsSpan(i * 4))).Order());
        Assert.Equal(641, RunWorker(env.Task, 62, fd, 0, 1));

        // Missing destination pages defer before the shared position is changed.
        Assert.Equal(0, RunWorker(other, 62, fd, 0, 0));
        SetRegisters(otherEngine, 63, fd, 0x50000, 4);
        Assert.False(env.Sm.TryHandleParallelSyscall(otherEngine, other));
        Assert.Equal(0, RunWorker(env.Task, 62, fd, 0, 1));
        Assert.Equal(4, RunWorker(env.Task, 63, fd, output, 4));
        Assert.Equal(4, RunWorker(other, 62, fd, 0, 1));

        const ulong alias = 0x18000;
        Assert.Equal((long)alias, RunOwner(env.Task, 222, alias, LinuxConstants.PageSize,
            (ulong)Protection.Read, (ulong)(MapFlags.Shared | MapFlags.Fixed), fd, 0));
        SetRegisters(otherEngine, 68, fd, input, 4, 0);
        Assert.False(env.Sm.TryHandleParallelSyscall(otherEngine, other));
        var firstByte = new byte[1];
        Assert.True(env.Engine.CopyFromUser(alias, firstByte));
        Assert.Equal(90, firstByte[0]);
    }

    [Fact]
    public void BrowserReadGrantPinsResidentMemfdAndRejectsMappedAliases()
    {
        using var env = CreateEnvironment();
        var fd = OpenMemfd(env);
        var file = env.Sm.GetFD(fd, env.Task)!;
        var pins = new HostPageRef[SyscallManager.BrowserReadPageLimit];
        var pages = new ulong[SyscallManager.BrowserReadPageLimit];
        Assert.False(SyscallManager.TryBorrowBrowserReadPages(file, pins, pages, out _));
        const ulong input = 0x11000;
        Assert.True(env.Engine.CopyToUser(input, "page"u8));
        Assert.Equal(4, RunOwner(env.Task, 64, (ulong)fd, input, 4));
        var resident = file.IoInode!.Mapping!.PeekVmPage(0)!.Value.HostPage;
        var before = resident.PinCount;
        try
        {
            Assert.True(SyscallManager.TryBorrowBrowserReadPages(file, pins, pages, out var bytes));
            Assert.True(pins[0].SameSlot(resident));
            Assert.Equal(before + 1, resident.PinCount);
            Assert.Equal((ulong)(nuint)resident.Ptr, pages[0]);
            Assert.Equal(4UL, bytes);
        }
        finally
        {
            foreach (var pin in pins) pin.Unpin();
            Array.Clear(pins);
        }
        Assert.Equal(before, resident.PinCount);

        const ulong alias = 0x18000;
        Assert.Equal((long)alias, RunOwner(env.Task, 222, alias, LinuxConstants.PageSize,
            (ulong)Protection.Read, (ulong)(MapFlags.Shared | MapFlags.Fixed), (ulong)fd, 0));
        Assert.False(SyscallManager.TryBorrowBrowserReadPages(file, pins, pages, out _));
        Assert.All(pages, page => Assert.Equal(0UL, page));
        Assert.Equal(before, resident.PinCount);
    }

    [Fact]
    public void BrowserReadGrantPreservesHolesAndReleasesEveryResidentPage()
    {
        using var env = CreateEnvironment();
        var fd = OpenMemfd(env);
        var file = env.Sm.GetFD(fd, env.Task)!;
        const ulong input = 0x11000;
        const ulong offset = 3 * LinuxConstants.PageSize;
        Assert.True(env.Engine.CopyToUser(input, "edge"u8));
        Assert.Equal(4, RunOwner(env.Task, 68, (ulong)fd, input, 4, 0));
        Assert.Equal(4, RunOwner(env.Task, 68, (ulong)fd, input, 4, offset));
        var mapping = file.IoInode!.Mapping!;
        var first = mapping.PeekVmPage(0)!.Value.HostPage;
        var last = mapping.PeekVmPage(3)!.Value.HostPage;
        var firstPins = first.PinCount;
        var lastPins = last.PinCount;
        var pins = new HostPageRef[SyscallManager.BrowserReadPageLimit];
        var pages = new ulong[SyscallManager.BrowserReadPageLimit];
        try
        {
            Assert.True(SyscallManager.TryBorrowBrowserReadPages(file, pins, pages, out var bytes));
            Assert.Equal(offset + 4, bytes);
            Assert.Equal((ulong)(nuint)first.Ptr, pages[0]);
            Assert.Equal(0UL, pages[1]);
            Assert.Equal(0UL, pages[2]);
            Assert.Equal((ulong)(nuint)last.Ptr, pages[3]);
            Assert.Equal(firstPins + 1, first.PinCount);
            Assert.Equal(lastPins + 1, last.PinCount);
        }
        finally { foreach (var pin in pins) pin.Unpin(); }
        Assert.Equal(firstPins, first.PinCount);
        Assert.Equal(lastPins, last.PinCount);
    }

    [Fact]
    public void GrowSealedWriteAcrossGuestPagesDefersBeforeChangingFile()
    {
        using var env = CreateEnvironment();
        const uint allowSealing = 2, addSeals = 1033, sealGrow = 4;
        var fd = (ulong)OpenMemfd(env, allowSealing);
        const ulong source = 0x11FFF, output = 0x13000;
        Assert.True(env.Engine.CopyToUser(source, new byte[] { 1, 2, 3, 4 }));
        Assert.True(env.Engine.CopyToUser(output, new byte[4]));
        Assert.Equal(4, RunOwner(env.Task, 68, fd, source, 4, 0)); // pwrite64
        Assert.Equal(0, RunOwner(env.Task, 25, fd, addSeals, sealGrow));
        Assert.True(env.Engine.CopyToUser(source, new byte[] { 5, 6 }));
        Assert.Equal(2, RunWorker(env.Task, 68, fd, source, 2, 0));

        SetRegisters(env.Engine, 68, fd, source, 2, 3);
        Assert.False(env.Sm.TryHandleParallelSyscall(env.Engine, env.Task));
        Assert.Equal(fd, env.Engine.ReadArmRegister(0));
        Assert.Equal(-(long)Errno.EPERM, RunOwner(env.Task, 68, fd, source, 2, 3));
        Assert.Equal(4, RunWorker(env.Task, 67, fd, output, 4, 0)); // pread64
        var data = new byte[4];
        Assert.True(env.Engine.CopyFromUser(output, data));
        Assert.Equal(new byte[] { 5, 6, 3, 4 }, data);
    }

    [Theory]
    [InlineData(2048)] // Growth within a resident file page.
    [InlineData(4096)] // Growth into a new file page.
    public void SizeLimitedTmpfsGrowthUsesTheOwnerPath(int offset)
    {
        using var env = CreateEnvironment(context => (TmpfsSuperBlock)new Tmpfs(memoryContext: context)
            .ReadSuper(new FileSystemType { Name = "tmpfs" }, 0, "limited", "size=4k"));
        env.Sm.MemoryContext.MemoryQuotaBytes = 0;
        const ulong source = 0x12000;
        Assert.True(env.Engine.CopyToUser(source, [42]));

        ulong OpenHalfPageFile(string path)
        {
            env.PutString(0x10000, path);
            var opened = RunOwner(env.Task, 56, unchecked((ulong)-100L), 0x10000,
                (ulong)(FileFlags.O_CREAT | FileFlags.O_RDWR), 0x1A4);
            Assert.True(opened >= 0);
            var file = env.Sm.GetFD((int)opened, env.Task)!;
            Assert.Equal(2048, file.OpenedInode!.WriteFromHost(null, file, new byte[2048], 0));
            return (ulong)opened;
        }

        var fd = OpenHalfPageFile("/checked");
        var control = OpenHalfPageFile("/control");
        Assert.Equal(1, RunWorker(env.Task, 68, fd, source, 1, 0));
        SetRegisters(env.Engine, 68, fd, source, 1, (ulong)offset);
        Assert.False(env.Sm.TryHandleParallelSyscall(env.Engine, env.Task));
        Assert.Equal(fd, env.Engine.ReadArmRegister(0));
        Assert.Equal(2048UL, env.Sm.GetFD((int)fd, env.Task)!.OpenedInode!.Size);
        Assert.Equal(4096L, env.Sb.UsedDataBytes);
        Assert.Equal(RunOwner(env.Task, 68, control, source, 1, (ulong)offset),
            RunOwner(env.Task, 68, fd, source, 1, (ulong)offset));
    }

    [Fact]
    public void CachedOverlayLowerReadAvoidsProviderAndDefersWhenCold()
    {
        using var env = CreateEnvironment();
        var index = new LayerIndex();
        index.AddEntry(new LayerIndexEntry("/immutable", InodeType.File, 0x1A4, Size: 10));
        var provider = new CountingLayerProvider("image-data"u8.ToArray());
        MountOverlay(env, index, provider);
        env.PutString(0x10000, "/immutable");
        var opened = RunOwner(env.Task, 56, unchecked((ulong)-100L), 0x10000, 0);
        Assert.True(opened >= 0);
        var fd = (ulong)opened;
        const ulong output = 0x12000;
        Assert.True(env.Engine.CopyToUser(output, "unchanged!"u8));
        SetRegisters(env.Engine, 63, fd, output, 10);
        Assert.False(env.Sm.TryHandleParallelSyscall(env.Engine, env.Task));
        Assert.Equal(0, provider.Calls);
        Assert.Equal(0, RunWorker(env.Task, 62, fd, 0, 1));

        // A live read-only alias warms the immutable pooled backing.
        const ulong alias = 0x18000;
        Assert.Equal((long)alias, RunOwner(env.Task, 222, alias, LinuxConstants.PageSize,
            (ulong)Protection.Read, (ulong)(MapFlags.Shared | MapFlags.Fixed), fd, 0));
        var data = new byte[10];
        Assert.True(env.Engine.CopyFromUser(alias, data));
        var calls = provider.Calls;
        Assert.True(calls > 0);
        Assert.Equal(10, RunWorker(env.Task, 63, fd, output, 10));
        Assert.Equal(calls, provider.Calls);
        Assert.True(env.Engine.CopyFromUser(output, data));
        Assert.Equal("image-data"u8.ToArray(), data);
        Assert.Equal(10, RunWorker(env.Task, 62, fd, 0, 1));
    }

    [Fact]
    public void EmptyPathStatUsesLinkedOverlayLowerAndDefersReusedOrUnlinkedDescriptors()
    {
        using var env = CreateEnvironment();
        var index = new LayerIndex();
        index.AddEntry(new LayerIndexEntry("/immutable", InodeType.File, 0x1A4, Size: 10));
        var provider = new CountingLayerProvider("image-data"u8.ToArray());
        MountOverlay(env, index, provider);
        const ulong atCwd = unchecked((ulong)-100L);
        const ulong flags = LinuxConstants.AT_EMPTY_PATH;
        const ulong high = 1UL << 36;
        const ulong emptyPath = high + LinuxConstants.PageSize - 1;
        const ulong output = high + 2 * LinuxConstants.PageSize;
        Assert.Equal(high, env.Mem.Mmap(high, LinuxConstants.PageSize, Protection.Read | Protection.Write,
            MapFlags.Private | MapFlags.Anonymous | MapFlags.FixedNoReplace, null, 0, "[empty-path]", env.Engine));
        Assert.Equal(output, env.Mem.Mmap(output, LinuxConstants.PageSize, Protection.Read | Protection.Write,
            MapFlags.Private | MapFlags.Anonymous | MapFlags.FixedNoReplace, null, 0, "[stat-output]", env.Engine));
        Assert.True(env.Engine.CopyToUser(emptyPath, [0]));
        env.PutString(0x10000, "/immutable");
        var fd = RunOwner(env.Task, 56, atCwd, 0x10000, 0);
        Assert.True(fd >= 0);

        // A no-fault worker leaves an unresident result alone. The owner can
        // fault it in and supplies the reference representation for both fds.
        AssertDeferred((ulong)fd, emptyPath);
        Assert.Equal(0, RunOwner(env.Task, 79, (ulong)fd, emptyPath, output, flags));
        var expected = ReadStat();
        Assert.Equal(10UL, BinaryPrimitives.ReadUInt64LittleEndian(expected.AsSpan(48)));
        var duplicate = RunOwner(env.Task, 23, (ulong)fd);
        Assert.True(duplicate >= 0 && duplicate != fd);
        Assert.True(env.Engine.CopyToUser(output, new byte[128]));
        Assert.Equal(0, RunWorker(env.Task, 79, (ulong)duplicate, emptyPath, output,
            flags | LinuxConstants.AT_SYMLINK_NOFOLLOW));
        Assert.Equal(expected, ReadStat());
        AssertDeferred((ulong)duplicate, 0x10000);
        AssertDeferred((ulong)duplicate, 0);
        Assert.Equal(expected, ReadStat());
        const ulong partial = output + LinuxConstants.PageSize - 64;
        var sentinel = Enumerable.Repeat((byte)0x5a, 64).ToArray();
        var observed = new byte[sentinel.Length];
        Assert.True(env.Engine.CopyToUser(partial, sentinel));
        AssertDeferred((ulong)duplicate, emptyPath, partial);
        Assert.True(env.Engine.CopyFromUser(partial, observed));
        Assert.Equal(sentinel, observed);

        Assert.Equal(0, RunOwner(env.Task, 57, (ulong)fd));
        Assert.Equal(0, RunOwner(env.Task, 35, atCwd, 0x10000, 0));
        AssertDeferred((ulong)duplicate, emptyPath);
        Assert.Equal(expected, ReadStat());
        Assert.Equal(0, RunOwner(env.Task, 79, (ulong)duplicate, emptyPath, output, flags));
        Assert.Equal(fd, RunOwner(env.Task, 56, atCwd, 0x10000, (ulong)FileFlags.O_CREAT, 0x1a4));
        AssertDeferred((ulong)fd, emptyPath);
        Assert.Equal(0, RunOwner(env.Task, 79, (ulong)fd, emptyPath, output, flags));
        Assert.Equal(0UL, BinaryPrimitives.ReadUInt64LittleEndian(ReadStat().AsSpan(48)));
        Assert.Equal(0, provider.Calls);

        byte[] ReadStat()
        {
            var bytes = new byte[128];
            Assert.True(env.Engine.CopyFromUser(output, bytes));
            return bytes;
        }

        void AssertDeferred(ulong descriptor, ulong path, ulong destination = output)
        {
            SetRegisters(env.Engine, 79, descriptor, path, destination, flags);
            Assert.False(env.Sm.TryHandleParallelSyscall(env.Engine, env.Task));
            Assert.Equal(descriptor, env.Engine.ReadArmRegister(0));
        }
    }

    [Fact]
    public void DuplicateWithPerCloseCallbackMustReturnToOwner()
    {
        using var env = CreateEnvironment();
        var file = new ObservedFile(env.Sm.RootMount!);
        var table = new SyscallManager.SharedFdTable();
        Assert.Equal(0, table.Allocate(file, 0, 2, false));
        Assert.Equal(1, table.Duplicate(0, 0, 2, false));
        Assert.False(table.TryCloseDuplicate(1));
        Assert.Equal(0, file.CloseCalls);
        Assert.Same(file, table.GetFile(1));
        table.Remove(1)!.Close();
        Assert.Equal(1, file.CloseCalls);
        Assert.False(file.IsClosed);
        table.Remove(0)!.Close();
        Assert.Equal(2, file.CloseCalls);
        Assert.True(file.IsClosed);
    }

    private sealed class ObservedFile(Mount mount) : LinuxFile(mount.Root, FileFlags.O_RDONLY, mount)
    {
        public int CloseCalls { get; private set; }

        public override void Close()
        {
            ++CloseCalls;
            base.Close();
        }
    }

    [Fact]
    public void SpecializedFileReleaseDoesNotRunOnWorkerFallback()
    {
        using var env = CreateEnvironment();
        var mount = env.Sm.RootMount!;
        var file = new MountFile(mount);
        var fd = env.Sm.AllocFD(file, task: env.Task);
        Assert.True(fd >= 0);
        SetRegisters(env.Engine, 25, (ulong)fd, 3); // F_GETFL
        Assert.False(env.Sm.TryHandleParallelSyscall(env.Engine, env.Task));
        Assert.Same(mount, file.Mount);
        Assert.Same(file, env.Sm.GetFD(fd, env.Task));
        Assert.Equal(0, RunOwner(env.Task, 25, (ulong)fd, 3));
        Assert.Same(mount, file.Mount);
    }

    [Fact]
    public void CachedReadlinkAtStopsAtNulAndLeavesRegularFileOutputUntouched()
    {
        using var env = CreateEnvironment();
        const ulong atCwd = unchecked((ulong)-100L);
        const ulong output = 0x12000;
        env.PutString(0x10000, "target");
        env.PutString(0x11000, "/a");
        Assert.Equal(0, RunOwner(env.Task, 36, 0x10000, atCwd, 0x11000)); // symlinkat
        env.Sm.WriteFileInDetachedMount(env.Sm.RootMount!, "regular", [1]);
        Assert.True(env.Engine.CopyToUser(output, "......"u8));

        // NUL is the last byte of the final mapped user page. The invalid
        // descriptor is ignored for an absolute pathname.
        const uint pageEndPath = 0x14ffd;
        env.PutString(pageEndPath, "/a");
        Assert.Equal(3, RunWorker(env.Task, 78, ulong.MaxValue, pageEndPath, output, 3));
        var bytes = new byte[6];
        Assert.True(env.Engine.CopyFromUser(output, bytes));
        Assert.Equal("tar..."u8.ToArray(), bytes);

        env.PutString(0x10000, "/regular");
        Assert.True(env.Sm.ResolvePath("/regular").loc.IsValid);
        Assert.Equal(-(long)Errno.EINVAL, RunWorker(env.Task, 78, atCwd, 0x10000, 0x50000, 6));

        SetRegisters(env.Engine, 78, atCwd, pageEndPath, 0x50000, 6);
        Assert.False(env.Sm.TryHandleParallelSyscall(env.Engine, env.Task));
        Assert.Equal(atCwd, env.Engine.ReadArmRegister(0));
        Assert.Equal(-(long)Errno.EFAULT, RunOwner(env.Task, 78, atCwd, pageEndPath, 0x50000, 6));

        env.PutString(0x10000, "target");
        env.PutString(0x11000, "/" + new string('x', 63));
        Assert.Equal(0, RunOwner(env.Task, 36, 0x10000, atCwd, 0x11000));
        SetRegisters(env.Engine, 78, atCwd, 0x11000, output, 6);
        Assert.False(env.Sm.TryHandleParallelSyscall(env.Engine, env.Task));
        Assert.Equal(atCwd, env.Engine.ReadArmRegister(0));
        Assert.Equal(6, RunOwner(env.Task, 78, atCwd, 0x11000, output, 6));
    }

    [Fact]
    public void CachedReadlinkAtDefersMissingOverlayDentriesAndUsesTheWarmedLink()
    {
        using var env = CreateEnvironment();
        const ulong atCwd = unchecked((ulong)-100L);
        const ulong output = 0x12000;
        var index = new LayerIndex();
        index.AddEntry(new LayerIndexEntry("/cold", InodeType.Directory, 0x1ed));
        index.AddEntry(new LayerIndexEntry("/cold/link", InodeType.Symlink, 0x1ff, SymlinkTarget: "backing"));
        var lower = new LayerFileSystem(memoryContext: env.Sm.MemoryContext).ReadSuper(
            new FileSystemType { Name = "layerfs" }, 0, "lower",
            new LayerMountOptions { Index = index, ContentProvider = new CountingLayerProvider([]) });
        var overlay = new OverlayFileSystem(memoryContext: env.Sm.MemoryContext).ReadSuper(
            new FileSystemType { Name = "overlay" }, 0, "overlay",
            new OverlayMountOptions { Lower = lower, Upper = env.Sb });
        env.Sm.MountRoot(overlay);
        env.PutString(0x10000, "/cold/link");
        Assert.True(env.Engine.CopyToUser(output, "unchanged"u8));
        SetRegisters(env.Engine, 78, atCwd, 0x10000, output, 9);
        Assert.False(env.Sm.TryHandleParallelSyscall(env.Engine, env.Task));
        Assert.Equal(atCwd, env.Engine.ReadArmRegister(0));
        Assert.False(env.Sm.ProcessRoot.Dentry!.TryGetCachedChild("cold", out _));
        var bytes = new byte[9];
        Assert.True(env.Engine.CopyFromUser(output, bytes));
        Assert.Equal("unchanged"u8.ToArray(), bytes);

        Assert.Equal(7, RunOwner(env.Task, 78, atCwd, 0x10000, output, 9));
        Assert.Equal(7, RunWorker(env.Task, 78, atCwd, 0x10000, output, 9));
        Assert.True(env.Engine.CopyFromUser(output, bytes));
        Assert.Equal("backinged"u8.ToArray(), bytes);
    }

    [Fact]
    public void CachedReadlinkAtDefersContextualProcSelfEvenWhenWarm()
    {
        using var env = CreateEnvironment();
        const ulong atCwd = unchecked((ulong)-100L);
        const ulong output = 0x12000;
        env.PutString(0x10000, "/proc");
        Assert.Equal(0, RunOwner(env.Task, 34, atCwd, 0x10000, 0x1ed));
        var mountPoint = env.Sm.ResolvePath("/proc").loc;
        var proc = new ProcFileSystem(memoryContext: env.Sm.MemoryContext).ReadSuper(
            new FileSystemType { Name = "proc" }, 0, "proc", env.Sm);
        Assert.Equal(0, env.Sm.AttachDetachedMount(new Mount(proc, proc.Root), mountPoint));
        env.PutString(0x10000, "/proc/self");
        Assert.Equal(3, RunOwner(env.Task, 78, atCwd, 0x10000, output, 8));
        Assert.True(proc.Root.TryGetCachedChild("self", out _));
        Assert.True(env.Engine.CopyToUser(output, "untouched"u8));

        SetRegisters(env.Engine, 78, atCwd, 0x10000, output, 8);
        Assert.False(env.Sm.TryHandleParallelSyscall(env.Engine, env.Task));
        Assert.Equal(atCwd, env.Engine.ReadArmRegister(0));
        Span<byte> bytes = stackalloc byte[9];
        Assert.True(env.Engine.CopyFromUser(output, bytes));
        Assert.True(bytes.SequenceEqual("untouched"u8));
    }

    [Fact]
    public void CachedReadlinkAtUsesLiveDirfdCwdDentriesAndSearchPermission()
    {
        using var env = CreateEnvironment();
        const ulong atCwd = unchecked((ulong)-100L);
        const ulong output = 0x12000;
        AddLink("/first", "1");
        AddLink("/second", "2");
        env.PutString(0x10000, "/first");
        env.PutString(0x11000, "/jump");
        Assert.Equal(0, RunOwner(env.Task, 36, 0x10000, atCwd, 0x11000));
        env.PutString(0x10000, "/jump/link");
        Assert.Equal((byte)'1', ReadLink(atCwd));

        env.PutString(0x10000, "/first");
        var dirfd = RunOwner(env.Task, 56, atCwd, 0x10000, 0);
        Assert.True(dirfd >= 0);
        Assert.Equal(0, RunOwner(env.Task, 49, 0x10000)); // chdir
        env.PutString(0x10000, "./link");
        Assert.Equal((byte)'1', ReadLink(atCwd));

        env.PutString(0x10000, "/second");
        Assert.Equal(0, RunOwner(env.Task, 49, 0x10000));
        env.PutString(0x10000, "../second/link");
        Assert.Equal((byte)'2', ReadLink(atCwd));
        env.PutString(0x10000, "link");
        Assert.Equal((byte)'1', ReadLink((ulong)dirfd));

        env.PutString(0x10000, "/first/link");
        env.PutString(0x11000, "/first/moved");
        Assert.Equal(0, RunOwner(env.Task, 38, atCwd, 0x10000, atCwd, 0x11000)); // renameat
        env.PutString(0x10000, "link");
        SetRegisters(env.Engine, 78, (ulong)dirfd, 0x10000, output, 1);
        Assert.False(env.Sm.TryHandleParallelSyscall(env.Engine, env.Task));
        Assert.Equal(-(long)Errno.ENOENT, RunOwner(env.Task, 78, (ulong)dirfd, 0x10000, output, 1));
        env.PutString(0x10000, "moved");
        Assert.Equal((byte)'1', ReadLink((ulong)dirfd));

        var first = env.Sm.ResolvePath("/first").loc.Dentry!.Inode!;
        first.Mode = 0x1c0; // 0700
        env.Process.FSUID = 1000;
        Assert.Equal(-(long)Errno.EACCES, RunWorker(env.Task, 78, (ulong)dirfd, 0x10000, output, 1));
        Assert.Equal(-(long)Errno.EACCES, RunOwner(env.Task, 78, (ulong)dirfd, 0x10000, output, 1));

        void AddLink(string directory, string target)
        {
            env.PutString(0x10000, directory);
            Assert.Equal(0, RunOwner(env.Task, 34, atCwd, 0x10000, 0x1ed)); // mkdirat
            env.PutString(0x10000, target);
            env.PutString(0x11000, directory + "/link");
            Assert.Equal(0, RunOwner(env.Task, 36, 0x10000, atCwd, 0x11000));
            Assert.Equal(1, RunOwner(env.Task, 78, atCwd, 0x11000, output, 1));
        }

        byte ReadLink(ulong fd)
        {
            Assert.Equal(1, RunWorker(env.Task, 78, fd, 0x10000, output, 1));
            Span<byte> value = stackalloc byte[1];
            Assert.True(env.Engine.CopyFromUser(output, value));
            return value[0];
        }
    }

    private static SyscallTestEnv CreateEnvironment(Func<MemoryRuntimeContext, TmpfsSuperBlock>? createSuperBlock = null)
    {
        var env = new SyscallTestEnv(createSuperBlock, GuestArchitecture.AArch64);
        env.Scheduler.RegisterProcess(env.Process);
        env.Scheduler.RegisterTask(env.Task);
        env.Sm.RegisterTaskFileDescriptors(env.Task);
        env.Task.Status = FiberTaskStatus.Running;
        return env;
    }

    private static int OpenMemfd(SyscallTestEnv env, uint flags = 0)
    {
        env.PutString(0x10000, "parallel");
        var result = RunOwner(env.Task, 279, 0x10000, flags);
        Assert.True(result >= 0);
        return (int)result;
    }

    private static long RunOwner(FiberTask task, uint number, params ulong[] args)
    {
        SetRegisters(task.CPU, number, args);
        Assert.True(task.Process.Syscalls.Handle(task.CPU, 0x80));
        Assert.Null(task.PendingSyscall);
        return (long)task.CPU.ReadArmRegister(0);
    }

    private static long RunWorker(FiberTask task, uint number, params ulong[] args)
    {
        SetRegisters(task.CPU, number, args);
        Assert.True(task.Process.Syscalls.TryHandleParallelSyscall(task.CPU, task));
        return (long)task.CPU.ReadArmRegister(0);
    }

    private static void SetRegisters(Engine engine, uint number, params ulong[] args)
    {
        engine.InstructionPointer = 0x14004;
        engine.WriteArmRegister(8, number);
        for (var i = 0; i < 6; i++)
            engine.WriteArmRegister(i, i < args.Length ? args[i] : 0);
    }

    private static void MountOverlay(SyscallTestEnv env, LayerIndex index, ILayerContentProvider provider)
    {
        var lower = new LayerFileSystem(memoryContext: env.Sm.MemoryContext).ReadSuper(
            new FileSystemType { Name = "layerfs" }, 0, "lower",
            new LayerMountOptions { Index = index, ContentProvider = provider });
        var overlay = new OverlayFileSystem(memoryContext: env.Sm.MemoryContext).ReadSuper(
            new FileSystemType { Name = "overlay" }, 0, "overlay",
            new OverlayMountOptions { Lower = lower, Upper = env.Sb });
        env.Sm.MountRoot(overlay);
    }

    private sealed class CountingLayerProvider(byte[] bytes) : ILayerContentProvider
    {
        public int Calls { get; private set; }

        public bool TryRead(LayerIndexEntry entry, long offset, Span<byte> buffer, out int bytesRead)
        {
            Calls++;
            bytesRead = Math.Min(buffer.Length, bytes.Length - (int)offset);
            bytes.AsSpan((int)offset, bytesRead).CopyTo(buffer);
            return true;
        }
    }
}
#endif
