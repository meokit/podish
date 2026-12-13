using System.Reflection;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.VFS;
using Xunit;

namespace Fiberish.Tests.VFS;

public class FileLockReviewRegressionTests
{
    [Fact]
    public async Task RecordRangesSplitMergeAndUnlockThroughEndOfFile()
    {
        var locks = new FileLockState();
        var owner = new object();
        var peer = new object();
        const short read = FileLockState.F_RDLCK;
        const short write = FileLockState.F_WRLCK;
        const short unlock = FileLockState.F_UNLCK;
        Assert.Equal(0, await locks.SetLockAsync(owner, 123, write, 0, long.MaxValue, false, null));
        Assert.Equal(0, await locks.SetLockAsync(owner, 123, read, 4, 8, false, null));
        Assert.False(locks.GetLock(peer, read, 4, 8).HasConflict);
        Assert.Equal(new RecordLockQueryResult(true, write, 0, 4, 123), locks.GetLock(peer, read, 3, 4));
        Assert.Equal(new RecordLockQueryResult(true, write, 9, 0, 123), locks.GetLock(peer, read, 8, 9));
        Assert.Equal(0, await locks.SetLockAsync(peer, 321, read, 4, 8, false, null));
        Assert.Equal(-(int)Errno.EAGAIN, await locks.SetLockAsync(owner, 123, write, 4, 8, false, null));
        locks.ReleasePosixLocks(peer);
        Assert.Equal(0, await locks.SetLockAsync(owner, 123, write, 4, 8, false, null));
        Assert.Equal(new RecordLockQueryResult(true, write, 0, 0, 123), locks.GetLock(peer, read, 5, 5));
        Assert.Equal(0, await locks.SetLockAsync(owner, 123, unlock, 1, long.MaxValue, false, null));
        Assert.Equal(new RecordLockQueryResult(true, write, 0, 1, 123), locks.GetLock(peer, read, 0, 0));
        Assert.False(locks.GetLock(peer, read, 1, long.MaxValue).HasConflict);
        locks.ReleasePosixLocks(owner);
        Assert.False(locks.HasSnapshotUnsupportedState());
    }

    [Fact]
    public async Task CheckpointRestoresRecordAndFlockOwnersAndCloseReleases()
    {
        var sourceRuntime = new TestRuntimeFactory();
        var targetRuntime = new TestRuntimeFactory();
        var sourceProcess = sourceRuntime.CreateOwnedProcess(100);
        var sourceSecond = sourceRuntime.CreateOwnedProcess(200);
        var targetProcess = targetRuntime.CreateOwnedProcess(100);
        var targetSecond = targetRuntime.CreateOwnedProcess(200);
        var sourceDentry = CreateOverlay(CreateLower()).Root.Inode!.Lookup("file")!;
        var targetDentry = CreateOverlay(CreateLower()).Root.Inode!.Lookup("file")!;
        using var sourceFile = new LinuxFile(sourceDentry, FileFlags.O_RDWR, null);
        var targetFile = new LinuxFile(targetDentry, FileFlags.O_RDWR, null);
        using var contender = new LinuxFile(targetDentry, FileFlags.O_RDWR, null);
        var source = sourceDentry.Inode!.GetOrCreateFileLockState();
        Assert.Equal(0, await source.SetLockAsync(sourceProcess, 100, FileLockState.F_WRLCK, 0, 9, false, null));
        Assert.Equal(0, await source.SetLockAsync(sourceFile, -1, FileLockState.F_RDLCK, 20, 29, false, null));
        Assert.Equal(0, await source.SetLockAsync(sourceSecond, 200, FileLockState.F_RDLCK, 20, 29, false, null));
        Assert.Equal(0, await source.FlockAsync(sourceFile, null, LinuxConstants.LOCK_EX));
        var image = source.CaptureCheckpoint(process => process.TGID, file =>
        {
            Assert.Same(sourceFile, file);
            return 0;
        });
        image = System.Text.Json.JsonSerializer.Deserialize<FileLockCheckpoint>(System.Text.Json.JsonSerializer.Serialize(image))!;
        var restored = targetDentry.Inode!.GetOrCreateFileLockState();
        restored.RestoreCheckpoint(image, id => id == 100 ? targetProcess : id == 200 ? targetSecond : null,
            id => id == 0 ? targetFile : null);
        var firstConflict = restored.GetLock(new object(), FileLockState.F_WRLCK, 20, 29);
        Assert.True(firstConflict.HasConflict);
        Assert.Equal(-1, firstConflict.Pid); // original record insertion order
        Assert.True(restored.GetLock(new object(), FileLockState.F_RDLCK, 0, 9).HasConflict);
        Assert.Equal(-(int)Errno.EAGAIN, await restored.FlockAsync(contender, null, LinuxConstants.LOCK_SH | LinuxConstants.LOCK_NB));
        targetDentry.Inode.ReleasePosixLocks(targetProcess);
        Assert.False(restored.GetLock(new object(), FileLockState.F_RDLCK, 0, 9).HasConflict);
        targetFile.Close();
        var secondConflict = restored.GetLock(new object(), FileLockState.F_WRLCK, 20, 29);
        Assert.True(secondConflict.HasConflict);
        Assert.Equal(200, secondConflict.Pid);
        Assert.Equal(0, await restored.FlockAsync(contender, null, LinuxConstants.LOCK_EX | LinuxConstants.LOCK_NB));
        targetDentry.Inode.ReleasePosixLocks(targetSecond);
        Assert.False(restored.GetLock(new object(), FileLockState.F_WRLCK, 20, 29).HasConflict);
    }

    [Fact]
    public async Task CheckpointRestoresMultipleSharedFlocksIndependently()
    {
        var sourceDentry = CreateOverlay(CreateLower()).Root.Inode!.Lookup("file")!;
        var targetDentry = CreateOverlay(CreateLower()).Root.Inode!.Lookup("file")!;
        using var sourceFirst = new LinuxFile(sourceDentry, FileFlags.O_RDWR, null);
        using var sourceSecond = new LinuxFile(sourceDentry, FileFlags.O_RDWR, null);
        var targetFirst = new LinuxFile(targetDentry, FileFlags.O_RDWR, null);
        var targetSecond = new LinuxFile(targetDentry, FileFlags.O_RDWR, null);
        using var contender = new LinuxFile(targetDentry, FileFlags.O_RDWR, null);
        var original = sourceDentry.Inode!.GetOrCreateFileLockState();
        Assert.Equal(0, await original.FlockAsync(sourceFirst, null, LinuxConstants.LOCK_SH));
        Assert.Equal(0, await original.FlockAsync(sourceSecond, null, LinuxConstants.LOCK_SH));
        var state = original.CaptureCheckpoint(_ => throw new InvalidOperationException(),
            file => ReferenceEquals(file, sourceFirst) ? 0 : ReferenceEquals(file, sourceSecond) ? 1 : -1);
        var restored = targetDentry.Inode!.GetOrCreateFileLockState();
        restored.RestoreCheckpoint(state, _ => null, id => id == 0 ? targetFirst : id == 1 ? targetSecond : null);
        Assert.Equal(-(int)Errno.EAGAIN, await restored.FlockAsync(contender, null, LinuxConstants.LOCK_EX | LinuxConstants.LOCK_NB));
        targetFirst.Close();
        Assert.Equal(-(int)Errno.EAGAIN, await restored.FlockAsync(contender, null, LinuxConstants.LOCK_EX | LinuxConstants.LOCK_NB));
        targetSecond.Close();
        Assert.Equal(0, await restored.FlockAsync(contender, null, LinuxConstants.LOCK_EX | LinuxConstants.LOCK_NB));
    }

    [Fact]
    public async Task CheckpointRejectsActiveWaitersAndMalformedConflicts()
    {
        var runtime = new TestRuntimeFactory();
        using var cpu = runtime.CreateEngine();
        using var scheduler = new KernelScheduler();
        var owner = runtime.CreateOwnedProcess(100);
        var waiterProcess = runtime.CreateOwnedProcess(200);
        var waiter = new FiberTask(200, waiterProcess, cpu, scheduler);
        var state = new FileLockState();
        Assert.Equal(0, await state.SetLockAsync(owner, 100, FileLockState.F_WRLCK, 0, 9, false, null));
        var blocked = state.SetLockAsync(waiterProcess, 200, FileLockState.F_WRLCK, 0, 9, true, waiter).AsTask();
        Assert.False(blocked.IsCompleted);
        Assert.Throws<NotSupportedException>(() => state.CaptureCheckpoint(p => p.TGID, _ => 0));
        state.ReleasePosixLocks(owner);
        var drain = typeof(KernelScheduler).GetMethod("DrainEvents", BindingFlags.Instance | BindingFlags.NonPublic)!;
        for (var i = 0; i < 50 && !blocked.IsCompleted; i++)
        {
            drain.Invoke(scheduler, null);
            await Task.Delay(1);
        }
        Assert.Equal(0, await blocked);
        var bad = new FileLockCheckpoint { Records = [
            new() { OwnerKind = "posix", OwnerId = 100, Pid = 100, Start = 0, End = 9, Type = FileLockState.F_WRLCK },
            new() { OwnerKind = "posix", OwnerId = 200, Pid = 200, Start = 5, End = 15, Type = FileLockState.F_RDLCK }] };
        Assert.Throws<InvalidDataException>(() => FileLockState.ValidateCheckpoint(bad));
    }

    // Review #5: data copy-up must not change the identity used by any lock flavor.
    [Theory]
    [InlineData("flock")]
    [InlineData("posix")]
    [InlineData("ofd")]
    public async Task Overlay_CopyUp_PreservesLockConflictsAndUnlocks(string kind)
    {
        var lower = CreateLower();
        var sb = CreateOverlay(lower);
        var dentry = sb.Root.Inode!.Lookup("file")!;
        var inode = Assert.IsType<OverlayInode>(dentry.Inode);
        using var first = new LinuxFile(dentry, FileFlags.O_RDWR, null);
        using var second = new LinuxFile(dentry, FileFlags.O_RDWR, null);
        var owner = new object();
        var before = inode.GetOrCreateFileLockState();
        Assert.Equal(0, await Acquire(kind, inode, first, owner));
        Assert.Null(inode.UpperDentry);
        Assert.Equal(1, inode.WriteFromHost(null, first, new byte[] { 42 }, 0));
        Assert.NotNull(inode.UpperDentry);
        Assert.Same(before, inode.GetOrCreateFileLockState());
        Assert.Equal(-(int)Errno.EAGAIN, await Acquire(kind, inode, second, new object()));
        if (kind == "flock")
            Assert.Equal(0, inode.Flock(first, LinuxConstants.LOCK_UN));
        else
            Assert.Equal(0, await before.SetLockAsync(kind == "ofd" ? first : owner, 100,
                FileLockState.F_UNLCK, 0, 9, false, null));
        Assert.Equal(0, await Acquire(kind, inode, second, new object()));
    }

    [Fact]
    public void Overlay_IndependentOverlaysDoNotShareLocksThroughTheLowerLayer()
    {
        var lower = CreateLower();
        var firstSb = CreateOverlay(lower);
        var secondSb = CreateOverlay(lower);
        var firstDentry = firstSb.Root.Inode!.Lookup("file")!;
        var secondDentry = secondSb.Root.Inode!.Lookup("file")!;
        using var first = new LinuxFile(firstDentry, FileFlags.O_RDWR, null);
        using var second = new LinuxFile(secondDentry, FileFlags.O_RDWR, null);
        Assert.Equal(0, firstDentry.Inode!.Flock(first, LinuxConstants.LOCK_EX | LinuxConstants.LOCK_NB));
        Assert.Equal(0, secondDentry.Inode!.Flock(second, LinuxConstants.LOCK_EX | LinuxConstants.LOCK_NB));
    }

    [Fact]
    public void Overlay_CopyUp_NewUpperOnlyAliasFindsTheOriginalLocks()
    {
        var sb = CreateOverlay(CreateLower());
        var original = sb.Root.Inode!.Lookup("file")!;
        var inode = Assert.IsType<OverlayInode>(original.Inode);
        using var first = new LinuxFile(original, FileFlags.O_RDWR, null);
        Assert.Equal(0, inode.Flock(first, LinuxConstants.LOCK_EX | LinuxConstants.LOCK_NB));
        Assert.Equal(1, inode.WriteFromHost(null, first, new byte[] { 42 }, 0));
        var aliasInode = new OverlayInode(sb, (Dentry?)null, inode.UpperDentry);
        var alias = new Dentry(FsName.FromString("alias"), aliasInode, sb.Root, sb);
        using var second = new LinuxFile(alias, FileFlags.O_RDWR, null);
        Assert.Same(inode.GetOrCreateFileLockState(), aliasInode.GetOrCreateFileLockState());
        Assert.Equal(-(int)Errno.EAGAIN, aliasInode.Flock(second, LinuxConstants.LOCK_EX | LinuxConstants.LOCK_NB));
        Assert.Equal(0, inode.Flock(first, LinuxConstants.LOCK_UN));
        Assert.Equal(0, aliasInode.Flock(second, LinuxConstants.LOCK_EX | LinuxConstants.LOCK_NB));
    }

    // Review #7: two hostfs mounts of a host file have distinct guest inode objects.
    [Theory]
    [InlineData("flock")]
    [InlineData("posix")]
    [InlineData("ofd")]
    public async Task Hostfs_SeparateMounts_CoordinateLocksByHostFileIdentity(string kind)
    {
        var root = TestWorkspace.CreateUniqueDirectory("host-lock-review-");
        try
        {
            File.WriteAllText(Path.Combine(root, "file"), "data");
            var type = new FileSystemType { Name = "hostfs" };
            var firstSb = new HostSuperBlock(type, root, HostfsMountOptions.Parse("rw"));
            var secondSb = new HostSuperBlock(type, root, HostfsMountOptions.Parse("rw"));
            firstSb.Root = firstSb.GetDentry(root, FsName.Empty, null)!;
            secondSb.Root = secondSb.GetDentry(root, FsName.Empty, null)!;
            var firstDentry = firstSb.Root.Inode!.Lookup("file")!;
            var secondDentry = secondSb.Root.Inode!.Lookup("file")!;
            Assert.NotSame(firstDentry.Inode, secondDentry.Inode);
            using var first = new LinuxFile(firstDentry, FileFlags.O_RDWR, null);
            using var second = new LinuxFile(secondDentry, FileFlags.O_RDWR, null);
            var owner = new object();
            Assert.Equal(0, await Acquire(kind, firstDentry.Inode!, first, owner));
            Assert.Same(firstDentry.Inode!.GetOrCreateFileLockState(), secondDentry.Inode!.GetOrCreateFileLockState());
            Assert.Equal(-(int)Errno.EAGAIN, await Acquire(kind, secondDentry.Inode, second, new object()));
            if (kind == "posix")
                secondDentry.Inode.GetOrCreateFileLockState().ReleasePosixLocks(owner);
            else
                firstDentry.Inode.ReleaseFileDescriptorLocks(first);
            Assert.Equal(0, await Acquire(kind, secondDentry.Inode, second, new object()));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static ValueTask<int> Acquire(string kind, Inode inode, LinuxFile file, object owner)
    {
        if (kind == "flock")
            return ValueTask.FromResult(inode.Flock(file, LinuxConstants.LOCK_EX | LinuxConstants.LOCK_NB));
        return inode.GetOrCreateFileLockState().SetLockAsync(kind == "ofd" ? file : owner, 100,
            FileLockState.F_WRLCK, 0, 9, false, null);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SharedLockState_WaitersOnDifferentSchedulers_AreBothWoken(bool record)
    {
        var runtime = new TestRuntimeFactory();
        using var firstCpu = runtime.CreateEngine();
        using var secondCpu = runtime.CreateEngine();
        var firstScheduler = new KernelScheduler();
        var secondScheduler = new KernelScheduler();
        var firstTask = new FiberTask(100, runtime.CreateOwnedProcess(100), firstCpu, firstScheduler);
        var secondTask = new FiberTask(200, runtime.CreateOwnedProcess(200), secondCpu, secondScheduler);
        var lower = CreateLower();
        var dentry = lower.Root.Inode!.Lookup("file")!;
        using var holder = new LinuxFile(dentry, FileFlags.O_RDONLY, null);
        using var first = new LinuxFile(dentry, FileFlags.O_RDONLY, null);
        using var second = new LinuxFile(dentry, FileFlags.O_RDONLY, null);
        var state = new FileLockState();
        var owner = new object();
        if (record)
            Assert.Equal(0, await state.SetLockAsync(owner, 1, FileLockState.F_WRLCK, 0, 9, false, null));
        else
            Assert.Equal(0, await state.FlockAsync(holder, null, LinuxConstants.LOCK_EX));
        var firstWait = (record
            ? state.SetLockAsync(firstTask.Process, 100, FileLockState.F_RDLCK, 0, 9, true, firstTask)
            : state.FlockAsync(first, firstTask, LinuxConstants.LOCK_SH)).AsTask();
        var secondWait = (record
            ? state.SetLockAsync(secondTask.Process, 200, FileLockState.F_RDLCK, 0, 9, true, secondTask)
            : state.FlockAsync(second, secondTask, LinuxConstants.LOCK_SH)).AsTask();
        Assert.False(firstWait.IsCompleted);
        Assert.False(secondWait.IsCompleted);
        if (record)
            Assert.Equal(0, await state.SetLockAsync(owner, 1, FileLockState.F_UNLCK, 0, 9, false, null));
        else
            Assert.Equal(0, await state.FlockAsync(holder, null, LinuxConstants.LOCK_UN));
        var drain = typeof(KernelScheduler).GetMethod("DrainEvents", BindingFlags.Instance | BindingFlags.NonPublic)!;
        for (var i = 0; i < 50 && (!firstWait.IsCompleted || !secondWait.IsCompleted); i++)
        {
            drain.Invoke(firstScheduler, null);
            drain.Invoke(secondScheduler, null);
            await Task.Delay(1);
        }
        Assert.True(firstWait.IsCompleted);
        Assert.True(secondWait.IsCompleted);
        Assert.Equal(0, await firstWait);
        Assert.Equal(0, await secondWait);
    }

    private static SuperBlock CreateLower()
    {
        return new LayerFileSystem().ReadSuper(new FileSystemType { Name = "layerfs" }, 0, "review-lower",
            new LayerMountOptions { Root = LayerNode.Directory("/").AddChild(LayerNode.File("file", [])) });
    }

    private static OverlaySuperBlock CreateOverlay(SuperBlock lower)
    {
        var upper = new Tmpfs().ReadSuper(new FileSystemType { Name = "tmpfs" }, 0, "review-upper", null);
        return (OverlaySuperBlock)new OverlayFileSystem().ReadSuper(new FileSystemType { Name = "overlay" },
            0, "review-overlay", new OverlayMountOptions { Lower = lower, Upper = upper });
    }
}
