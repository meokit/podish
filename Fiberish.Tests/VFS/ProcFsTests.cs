using System.Reflection;
using System.Text;
using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.Syscalls;
using Fiberish.VFS;
using Xunit;

namespace Fiberish.Tests.VFS;

[Collection("ExternalPageManagerSerial")]
public class ProcFsTests
{
    [Fact]
    public void ProcStatCheckpointStagesBeforeProcessAndPreservesSample()
    {
        using var source = CreateTmpfsProcRuntime();
        var task = AttachTaskContext(source, 0, true);
        var root = source.Syscalls.PathWalk("/proc");
        var dir = Lookup(task, root.Dentry!, task.PID.ToString())!;
        var stat = Lookup(task, dir, "stat")!;
        using var original = new LinuxFile(stat, FileFlags.O_RDONLY, root.Mount!);
        BindTaskContext(original, task);
        var record = ProcStatCheckpoint.Capture(original);
        original.Position = 5;
        var expected = new byte[512];
        var count = original.OpenedInode!.ReadToHost(task, original, expected, original.Position);
        using var target = CreateTmpfsProcRuntime();
        using var restored = ProcStatCheckpoint.OpenStaged(target.Syscalls.PathWalk("/proc"), FileFlags.O_RDONLY, record);
        using var missing = new KernelScheduler();
        Assert.Throws<InvalidDataException>(() => ProcStatCheckpoint.Bind(restored, missing));
        var targetTask = AttachTaskContext(target, 0, true);
        targetTask.Process.Name = "changed";
        ProcStatCheckpoint.Bind(restored, targetTask.CommonKernel);
        restored.Position = original.Position;
        var actual = new byte[512];
        Assert.Equal(count, restored.OpenedInode!.ReadToHost(targetTask, restored, actual, restored.Position));
        Assert.Equal(expected.AsSpan(0, count).ToArray(), actual.AsSpan(0, count).ToArray());
        Assert.Throws<InvalidDataException>(() => ProcStatCheckpoint.OpenStaged(target.Syscalls.PathWalk("/proc"), FileFlags.O_PATH, record));
    }

    [Theory]
    [InlineData("/proc/mounts")]
    [InlineData("/proc/self/mounts")]
    [InlineData("/proc/self/mountinfo")]
    public void ProcMounts_PollConsumesButReadAndSeekDoNot(string path)
    {
        using var runtime = CreateTmpfsProcRuntime();
        var task = AttachTaskContext(runtime, 0, true);
        var sm = runtime.Syscalls;
        var loc = sm.PathWalkWithFlags(path, LookupFlags.FollowSymlink);
        Assert.True(loc.IsValid);
        using var file = new LinuxFile(loc, FileFlags.O_RDONLY);
        using var other = new LinuxFile(loc, FileFlags.O_RDONLY);
        BindTaskContext(file, task);
        BindTaskContext(other, task);
        var inode = file.OpenedInode!;
        const short priority = PollEvents.POLLPRI | PollEvents.POLLERR;
        Assert.Equal(0, inode.Poll(file, 0) & priority);
        MountPollTmpfs(sm);
        var bytes = new byte[128];
        long offset = 0;
        int n;
        do
        {
            n = inode.ReadToHost(task, file, bytes, offset);
            Assert.True(n >= 0);
            offset += n;
        } while (n != 0);
        file.Position = 0;
        Assert.Equal(priority, inode.Poll(file, 0) & priority);
        Assert.Equal(0, inode.Poll(file, 0) & priority);
        Assert.Equal(priority, inode.Poll(other, 0) & priority);
        file.Get();
        file.Close(); // A surviving dup still uses the SAME poll cursor.
        Assert.Equal(0, inode.Poll(file, 0) & priority);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ProcMountsCheckpointRetainsBufferAndPollCursor(bool changed)
    {
        using var source = CreateTmpfsProcRuntime();
        var sourceTask = AttachTaskContext(source, 0, true);
        using var original = new LinuxFile(source.Syscalls.PathWalk("/proc/mounts"), FileFlags.O_RDONLY);
        BindTaskContext(original, sourceTask);
        var prefix = new byte[9];
        Assert.Equal(prefix.Length, original.OpenedInode!.ReadToHost(sourceTask, original, prefix, 0));
        original.Position = prefix.Length;
        if (changed) MountPollTmpfs(source.Syscalls);
        var expected = new byte[256];
        var expectedCount = original.OpenedInode.ReadToHost(sourceTask, original, expected, original.Position);
        var data = ProcMountsCheckpoint.Capture(original);

        using var target = CreateTmpfsProcRuntime();
        var targetTask = AttachTaskContext(target, 0, true);
        using var restored = new LinuxFile(target.Syscalls.PathWalk("/proc/mounts"), FileFlags.O_RDONLY)
            { Position = original.Position };
        ProcMountsCheckpoint.Stage(restored, data);
        ProcMountsCheckpoint.Bind(restored, targetTask.CommonKernel);
        // Simulate the consuming poll performed while epoll registrations are rebuilt.
        _ = restored.OpenedInode!.Poll(restored, 0);
        ProcMountsCheckpoint.Finish(restored);
        var actual = new byte[256];
        Assert.Equal(expectedCount, restored.OpenedInode.ReadToHost(targetTask, restored, actual, restored.Position));
        Assert.Equal(expected.AsSpan(0, expectedCount).ToArray(), actual.AsSpan(0, expectedCount).ToArray());
        const short priority = PollEvents.POLLPRI | PollEvents.POLLERR;
        Assert.Equal(changed ? priority : 0, restored.OpenedInode.Poll(restored, 0) & priority);
        Assert.Equal(0, restored.OpenedInode.Poll(restored, 0) & priority);
        MountPollTmpfs(target.Syscalls);
        Assert.Equal(priority, restored.OpenedInode.Poll(restored, 0) & priority);
        var corrupt = data.ToArray(); corrupt[4] = 9;
        using var invalid = new LinuxFile(target.Syscalls.PathWalk("/proc/mounts"), FileFlags.O_RDONLY);
        Assert.Throws<InvalidDataException>(() => ProcMountsCheckpoint.Stage(invalid, corrupt));
    }

    [Fact]
    public void ProcMountsCheckpointRetainsUngeneratedState()
    {
        using var source = CreateTmpfsProcRuntime();
        var sourceTask = AttachTaskContext(source, 0, true);
        using var file = new LinuxFile(source.Syscalls.PathWalk("/proc/mounts"), FileFlags.O_RDONLY);
        BindTaskContext(file, sourceTask);
        var data = ProcMountsCheckpoint.Capture(file);
        Assert.Equal(-1, System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(10)));
        using var target = CreateTmpfsProcRuntime();
        var targetTask = AttachTaskContext(target, 0, true);
        using var restored = new LinuxFile(target.Syscalls.PathWalk("/proc/mounts"), FileFlags.O_RDONLY);
        ProcMountsCheckpoint.Stage(restored, data);
        ProcMountsCheckpoint.Bind(restored, targetTask.CommonKernel);
        ProcMountsCheckpoint.Finish(restored);
        Assert.Equal(-1, System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(
            ProcMountsCheckpoint.Capture(restored).AsSpan(10)));
        var buffer = new byte[8];
        Assert.True(restored.OpenedInode!.ReadToHost(targetTask, restored, buffer, 0) > 0);
        Assert.True(System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(
            ProcMountsCheckpoint.Capture(restored).AsSpan(10)) > 0);
    }

    [Theory]
    [InlineData(LinuxConstants.EPOLLPRI, LinuxConstants.EPOLLPRI | LinuxConstants.EPOLLERR)]
    [InlineData(0u, LinuxConstants.EPOLLERR)]
    [InlineData(LinuxConstants.EPOLLPRI | LinuxConstants.EPOLLET, LinuxConstants.EPOLLPRI | LinuxConstants.EPOLLERR)]
    public void ProcMounts_EpollDeliversExactlyOneConsumingPollPerChange(uint interests, uint expected)
    {
        using var runtime = CreateTmpfsProcRuntime();
        var task = AttachTaskContext(runtime, 0, true);
        var sm = runtime.Syscalls;
        var file = new LinuxFile(sm.PathWalkWithFlags("/proc/mounts", LookupFlags.FollowSymlink), FileFlags.O_RDONLY);
        var closed = false;
        try
        {
            BindTaskContext(file, task);
            var epoll = new EpollInode(800, sm.MemfdSuperBlock, task.CommonKernel);
            using var epFile = new LinuxFile(new Dentry("[test-epoll]", epoll, null, sm.MemfdSuperBlock), FileFlags.O_RDWR, null);
            Assert.Equal(0, epoll.Ctl(task, LinuxConstants.EPOLL_CTL_ADD, 8, file, interests, 42));
            var buffer = new byte[12];
            Assert.Equal(0, epoll.TryHarvestNow(buffer, 1));
            var mounted = MountPollTmpfs(sm);
            DrainPollNotifications(task);
            Assert.Equal(1, epoll.TryHarvestNow(buffer, 1));
            Assert.Equal(expected, System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(buffer));
            Assert.Equal(0, epoll.TryHarvestNow(buffer, 1));
            sm.UnregisterMount(mounted);
            DrainPollNotifications(task);
            Assert.Equal(1, epoll.TryHarvestNow(buffer, 1));
            Assert.Equal(expected, System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(buffer));
            Assert.Equal(0, epoll.TryHarvestNow(buffer, 1));
            sm.MountNamespace.NotifyChanged();
            file.Close(); // Unsubscribe even if a publication was already queued.
            closed = true;
            DrainPollNotifications(task);
            Assert.Equal(0, epoll.TryHarvestNow(buffer, 1));
        }
        finally
        {
            if (!closed) file.Close();
        }
    }

    [Fact]
    public void ProcMounts_OpenPinsNamespaceAndOriginalRootUntilLastClose()
    {
        using var runtime = CreateTmpfsProcRuntime();
        var task = AttachTaskContext(runtime, 0, true);
        var sm = runtime.Syscalls;
        EnsureDirectory(sm, "/confined");
        var ns = sm.MountNamespace;
        var originalRefs = ns.RefCount;
        using var file = new LinuxFile(sm.PathWalkWithFlags("/proc/mounts", LookupFlags.FollowSymlink), FileFlags.O_RDONLY);
        BindTaskContext(file, task);
        Assert.Equal(originalRefs + 1, ns.RefCount);
        sm.UpdateProcessRoot(sm.PathWalkWithFlags("/confined", LookupFlags.FollowSymlink), "test-chroot");
        var bytes = new byte[4096];
        var count = file.OpenedInode!.ReadToHost(task, file, bytes, 0);
        Assert.Contains(" /proc proc ", Encoding.UTF8.GetString(bytes, 0, count));
        file.Get();
        file.Close();
        Assert.Equal(originalRefs + 1, ns.RefCount);
    }

    [Fact]
    public void Mountinfo_ReportsDistinctParentsForSharedDentryAliases()
    {
        using var runtime = CreateTmpfsProcRuntime();
        var task = AttachTaskContext(runtime, 0, true);
        var sm = runtime.Syscalls;
        foreach (var path in new[] { "/mnt", "/mnt/user", "/mnt/user/child", "/storage", "/media" })
            EnsureDirectory(sm, path);
        PathLocation Walk(string path) => sm.PathWalkWithFlags(path, LookupFlags.FollowSymlink);
        var alias = Walk("/mnt/user").Mount!.Clone(Walk("/mnt/user").Dentry);
        Assert.Equal(0, sm.AttachDetachedMount(alias, Walk("/storage")));
        var first = Walk("/storage/child");
        var second = Walk("/mnt/user/child");
        Assert.Same(first.Dentry, second.Dentry);
        var source = Walk("/media");
        var firstMount = source.Mount!.Clone(source.Dentry);
        var secondMount = source.Mount.Clone(source.Dentry);
        Assert.Equal(0, sm.AttachDetachedMount(firstMount, first));
        Assert.Equal(0, sm.AttachDetachedMount(secondMount, second));
        using var file = new LinuxFile(Walk("/proc/self/mountinfo"), FileFlags.O_RDONLY);
        BindTaskContext(file, task);
        var data = new byte[4096];
        var n = file.OpenedInode!.ReadToHost(task, file, data, 0);
        Assert.True(n > 0);
        var lines = Encoding.UTF8.GetString(data, 0, n).Split('\n');
        Assert.Contains(lines, line => line.StartsWith($"{firstMount.Id} {first.Mount!.Id} ") &&
                                       line.Split(' ')[4] == "/storage/child");
        Assert.Contains(lines, line => line.StartsWith($"{secondMount.Id} {second.Mount!.Id} ") &&
                                       line.Split(' ')[4] == "/mnt/user/child");
    }

    private static Mount MountPollTmpfs(SyscallManager sm)
    {
        EnsureDirectory(sm, "/poll-mount");
        var type = FileSystemRegistry.Get("tmpfs")!;
        var sb = type.CreateAnonymousFileSystem(sm.MemoryContext).ReadSuper(type, 0, "poll-tmpfs", null);
        var mount = new Mount(sb, sb.Root) { Source = "poll-tmpfs", FsType = "tmpfs", Options = "rw" };
        Assert.Equal(0, sm.AttachDetachedMount(mount, sm.PathWalkWithFlags("/poll-mount", LookupFlags.FollowSymlink)));
        return mount;
    }

    private static void DrainPollNotifications(FiberTask task) =>
        typeof(KernelScheduler).GetMethod("DrainEvents", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(task.CommonKernel, null);

    [Fact]
    public void DefaultByteRevalidate_ShouldNotAllocate()
    {
        var inode = new NoOpInode();
        var name = "child"u8;

        _ = inode.RevalidateCachedChild(null!, name, null!);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 256; i++)
            _ = inode.RevalidateCachedChild(null!, name, null!);
        var after = GC.GetAllocatedBytesForCurrentThread();

        Assert.Equal(0, after - before);
    }

    [Fact]
    public void ProcRootLookup_CachedStaticEntry_ShouldNotAllocate()
    {
        using var ctx = new ProcTestContext();

        var fs = new ProcFileSystem();
        var sb = (ProcSuperBlock)fs.ReadSuper(new FileSystemType { Name = "proc" }, 0, "proc", ctx.SyscallManager);
        var contextual = Assert.IsAssignableFrom<IContextualDirectoryInode>(sb.Root.Inode);

        var first = contextual.Lookup(ctx.Task, "mounts"u8);
        Assert.NotNull(first);

        _ = contextual.Lookup(ctx.Task, "mounts"u8);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 256; i++)
        {
            var hit = contextual.Lookup(ctx.Task, "mounts"u8);
            Assert.Same(first, hit);
        }

        var after = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(0, after - before);
    }

    [Fact]
    public void ProcMounts_ShouldReflectNewMountsDynamically()
    {
        var rootDir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        var hostMountDir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Directory.CreateDirectory(rootDir);
        Directory.CreateDirectory(hostMountDir);

        try
        {
            var runtime = KernelRuntime.Bootstrap(rootDir, false, false);
            var sm = runtime.Syscalls;
            var task = AttachTaskContext(runtime, 0, true);

            var mountsBefore = ReadAll(task, sm.PathWalk("/proc/mounts"));
            Assert.DoesNotContain(" /tests hostfs ", mountsBefore);
            Assert.DoesNotContain(" //tests hostfs ", mountsBefore);

            sm.MountHostfs(hostMountDir, "/tests");

            var mountsAfter = ReadAll(task, sm.PathWalk("/proc/mounts"));
            Assert.True(
                mountsAfter.Contains(" /tests hostfs ", StringComparison.Ordinal) ||
                mountsAfter.Contains(" //tests hostfs ", StringComparison.Ordinal));
            Assert.Contains(hostMountDir.Replace("\\", "\\134").Replace(" ", "\\040"), mountsAfter);
        }
        finally
        {
            TestWorkspace.DeleteDirectory(rootDir);
            TestWorkspace.DeleteDirectory(hostMountDir);
        }
    }

    [Fact]
    public void ProcPidFiles_ShouldBeGeneratedFromProcessState()
    {
        using var ctx = new ProcTestContext();

        var process = TestRuntimeFactory.CreateProcess(4242);
        process.PPID = 1;
        process.PGID = 4242;
        process.SID = 4242;
        process.State = ProcessState.Running;
        ctx.Scheduler.RegisterProcess(process);

        var fs = new ProcFileSystem();
        var sb = (ProcSuperBlock)fs.ReadSuper(new FileSystemType { Name = "proc" }, 0, "proc", ctx.SyscallManager);
        var mount = new Mount(sb, sb.Root)
        {
            Source = "proc",
            FsType = "proc",
            Options = "rw,relatime"
        };

        var pidDir = Lookup(ctx.Task, sb.Root, "4242");
        Assert.NotNull(pidDir);
        Assert.Equal(InodeType.Directory, pidDir!.Inode!.Type);

        var status = Lookup(ctx.Task, pidDir, "status");
        var stat = Lookup(ctx.Task, pidDir, "stat");
        var cmdline = Lookup(ctx.Task, pidDir, "cmdline");
        Assert.NotNull(status);
        Assert.NotNull(stat);
        Assert.NotNull(cmdline);

        var statusText = ReadAll(ctx.Task, status!, mount);
        var statText = ReadAll(ctx.Task, stat!, mount);
        var cmdlineText = ReadAll(ctx.Task, cmdline!, mount);

        Assert.Contains("Pid:\t4242", statusText);
        Assert.StartsWith("4242 (process) R 1 4242 4242", statText);
        Assert.Equal(string.Empty, cmdlineText);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProcStatus_ReportsCredentialsForAnUnprivilegedReader(bool threadStatus)
    {
        using var runtime = CreateTmpfsProcRuntime();
        var task = AttachTaskContext(runtime, 2000, grantCapSysAdmin: false);
        var process = task.Process;
        process.EUID = 2001;
        process.SUID = 2002;
        process.FSUID = 2003;
        process.GID = 3000;
        process.EGID = 3001;
        process.SGID = 3002;
        process.FSGID = 3003;

        const uint pathAddress = 0x10000;
        const uint bufferAddress = 0x11000;
        MapUserPage(runtime, pathAddress);
        MapUserPage(runtime, bufferAddress);
        var path = threadStatus
            ? $"/proc/{process.TGID}/task/{task.TID}/status"
            : $"/proc/{process.TGID}/status";
        WriteCString(runtime, pathAddress, path);
        var fd = await CallSyscall(runtime.Syscalls, "SysOpen", pathAddress, (uint)FileFlags.O_RDONLY);
        Assert.True(fd >= 0);
        try
        {
            var length = await CallSyscall(runtime.Syscalls, "SysRead", (uint)fd, (ulong)bufferAddress, 512u);
            Assert.InRange(length, 1, 512);
            var bytes = new byte[length];
            Assert.True(runtime.Engine.CopyFromUser(bufferAddress, bytes));
            var status = Encoding.UTF8.GetString(bytes);
            Assert.Contains("\nUid:\t2000\t2001\t2002\t2003\n", status);
            Assert.Contains("\nGid:\t3000\t3001\t3002\t3003\n", status);
        }
        finally
        {
            Assert.Equal(0, await CallSyscall(runtime.Syscalls, "SysClose", (uint)fd));
        }
    }

    [Fact]
    public void ProcPidStat_ShouldReflectCpuAccountingFields()
    {
        using var ctx = new ProcTestContext();

        var process = TestRuntimeFactory.CreateProcess(4343);
        process.PPID = 1;
        process.PGID = 4343;
        process.SID = 4343;
        process.State = ProcessState.Running;
        process.AccumulateExitedThreadCpuTime(new CpuTimeSnapshot(70_000_000, 0));
        process.AccumulateChildrenCpuTime(new CpuTimeSnapshot(30_000_000, 0));
        ctx.Scheduler.RegisterProcess(process);

        var fs = new ProcFileSystem();
        var sb = (ProcSuperBlock)fs.ReadSuper(new FileSystemType { Name = "proc" }, 0, "proc", ctx.SyscallManager);
        var mount = new Mount(sb, sb.Root)
        {
            Source = "proc",
            FsType = "proc",
            Options = "rw,relatime"
        };

        var pidDir = Lookup(ctx.Task, sb.Root, "4343");
        Assert.NotNull(pidDir);

        var statText = ReadAll(ctx.Task, Lookup(ctx.Task, pidDir!, "stat")!, mount);
        var fields = statText.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal("7", fields[13]);
        Assert.Equal("0", fields[14]);
        Assert.Equal("3", fields[15]);
        Assert.Equal("0", fields[16]);
    }

    [Fact]
    public void ProcSystemFiles_ShouldExposeStatUptimeLoadavgAndSysctl()
    {
        using var ctx = new ProcTestContext();

        var fs = new ProcFileSystem();
        var sb = (ProcSuperBlock)fs.ReadSuper(new FileSystemType { Name = "proc" }, 0, "proc", ctx.SyscallManager);
        var mount = new Mount(sb, sb.Root)
        {
            Source = "proc",
            FsType = "proc",
            Options = "rw,relatime"
        };

        Assert.Contains("btime ", ReadAll(ctx.Task, Lookup(ctx.Task, sb.Root, "stat")!, mount));
        Assert.Contains("/", ReadAll(ctx.Task, Lookup(ctx.Task, sb.Root, "loadavg")!, mount));
        Assert.Contains(" ", ReadAll(ctx.Task, Lookup(ctx.Task, sb.Root, "uptime")!, mount));

        var sys = Lookup(ctx.Task, sb.Root, "sys");
        Assert.NotNull(sys);
        var kernel = Lookup(ctx.Task, sys!, "kernel");
        Assert.NotNull(kernel);
        Assert.Equal("x86emu\n", ReadAll(ctx.Task, Lookup(ctx.Task, kernel!, "hostname")!, mount));
    }

    [Fact]
    public void ProcPidLookup_ShouldDisappearAfterReap()
    {
        using var ctx = new ProcTestContext();

        var child = TestRuntimeFactory.CreateProcess(5555);
        child.State = ProcessState.Zombie;
        ctx.Scheduler.RegisterProcess(child);

        var fs = new ProcFileSystem();
        var sb = (ProcSuperBlock)fs.ReadSuper(new FileSystemType { Name = "proc" }, 0, "proc", ctx.SyscallManager);

        var first = Lookup(ctx.Task, sb.Root, "5555");
        Assert.NotNull(first);

        ctx.Scheduler.UnregisterProcess(5555);

        var second = Lookup(ctx.Task, sb.Root, "5555");
        Assert.Null(second);
    }

    [Fact]
    public void ProcPidSymlinksAndFd_ShouldExposeExeCwdRootFdAndFdinfo()
    {
        var rootDir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Directory.CreateDirectory(rootDir);

        using var ctx = new ProcTestContext();

        try
        {
            var runtime = KernelRuntime.Bootstrap(rootDir, false, false);
            var process = new Process(7777, runtime.Memory, runtime.Syscalls)
            {
                PPID = 1,
                PGID = 7777,
                SID = 7777
            };

            var exeProp = typeof(Process).GetProperty(nameof(Process.ExecutablePathRaw),
                BindingFlags.Instance | BindingFlags.Public);
            Assert.NotNull(exeProp);
            exeProp!.SetValue(process, FsEncoding.EncodeUtf8("/bin/test-app"));

            var stdinLoc = runtime.Syscalls.PathWalk("/");
            Assert.True(stdinLoc.IsValid);
            var stdinFile = new LinuxFile(stdinLoc.Dentry!, FileFlags.O_RDONLY, stdinLoc.Mount!);
            process.Syscalls.AllocFD(stdinFile);

            ctx.Scheduler.RegisterProcess(process);

            var fs = new ProcFileSystem();
            var sb = (ProcSuperBlock)fs.ReadSuper(new FileSystemType { Name = "proc" }, 0, "proc", ctx.SyscallManager);
            var mount = new Mount(sb, sb.Root)
            {
                Source = "proc",
                FsType = "proc",
                Options = "rw,relatime"
            };

            var pidDir = Lookup(ctx.Task, sb.Root, "7777");
            Assert.NotNull(pidDir);

            var exe = Lookup(ctx.Task, pidDir!, "exe");
            var cwd = Lookup(ctx.Task, pidDir, "cwd");
            var root = Lookup(ctx.Task, pidDir, "root");
            Assert.NotNull(exe);
            Assert.NotNull(cwd);
            Assert.NotNull(root);
            Assert.Equal("/bin/test-app", Readlink(ctx.Task, exe!));
            Assert.Equal("/", Readlink(ctx.Task, cwd!));
            Assert.Equal("/", Readlink(ctx.Task, root!));

            var fdDir = Lookup(ctx.Task, pidDir, "fd");
            var fdInfoDir = Lookup(ctx.Task, pidDir, "fdinfo");
            Assert.NotNull(fdDir);
            Assert.NotNull(fdInfoDir);

            var fd0 = Lookup(ctx.Task, fdDir!, "0");
            Assert.NotNull(fd0);
            var fd0Target = Readlink(ctx.Task, fd0!);
            Assert.False(string.IsNullOrWhiteSpace(fd0Target));

            var fdInfo0 = Lookup(ctx.Task, fdInfoDir!, "0");
            Assert.NotNull(fdInfo0);
            var infoText = ReadAll(ctx.Task, fdInfo0!, mount);
            Assert.Contains("pos:\t", infoText);
            Assert.Contains("flags:\t0", infoText);
            Assert.Contains("mnt_id:\t", infoText);
        }
        finally
        {
            TestWorkspace.DeleteDirectory(rootDir);
        }
    }

    [Fact]
    public void ProcSelf_ShouldResolveToCurrentSchedulerTaskProcess()
    {
        using var ctx = new ProcTestContext();

        var process2 = new Process(2, ctx.Memory, ctx.SyscallManager)
        {
            PPID = 1,
            PGID = 2,
            SID = 2
        };
        ctx.Scheduler.RegisterProcess(process2);

        var runtime = new TestRuntimeFactory();
        using var engine2 = runtime.CreateEngine();
        var task2 = new FiberTask(2, process2, engine2, ctx.Scheduler);

        var fs = new ProcFileSystem();
        var sb = (ProcSuperBlock)fs.ReadSuper(new FileSystemType { Name = "proc" }, 0, "proc", ctx.SyscallManager);

        var self = Lookup(ctx.Task, sb.Root, "self");
        Assert.NotNull(self);

        Assert.Equal("2", Readlink(task2, self!));
        Assert.Equal("1", Readlink(ctx.Task, self));
    }

    [Fact]
    public void ProcMemInfo_ShouldUseLiveMemoryStats()
    {
        using var ctx = new ProcTestContext();
        var oldQuota = ctx.SyscallManager.MemoryContext.MemoryQuotaBytes;
        var allocated = default(BackingPageHandle);
        ctx.SyscallManager.MemoryContext.MemoryQuotaBytes = 64L * 1024 * 1024;
        try
        {
            Assert.True(
                ctx.SyscallManager.MemoryContext.BackingPagePool.TryAllocAnonPageMayFail(out allocated,
                    AllocationClass.Anonymous));
            var text = ProcFsManager.GenerateMemInfo(ctx.SyscallManager);

            var total = ParseMemInfoKiB(text, "MemTotal");
            var free = ParseMemInfoKiB(text, "MemFree");
            var available = ParseMemInfoKiB(text, "MemAvailable");
            var mapped = ParseMemInfoKiB(text, "Mapped");
            var hostMapped = ParseMemInfoKiB(text, "HostMapped");
            var shmem = ParseMemInfoKiB(text, "Shmem");
            var writeback = ParseMemInfoKiB(text, "Writeback");
            var committed = ParseMemInfoKiB(text, "Committed_AS");
            var active = ParseMemInfoKiB(text, "Active");
            var inactive = ParseMemInfoKiB(text, "Inactive");
            var activeAnon = ParseMemInfoKiB(text, "Active(anon)");
            var inactiveAnon = ParseMemInfoKiB(text, "Inactive(anon)");
            var activeFile = ParseMemInfoKiB(text, "Active(file)");
            var inactiveFile = ParseMemInfoKiB(text, "Inactive(file)");

            Assert.True(total > 0);
            Assert.InRange(free, 0, total);
            Assert.InRange(available, 0, total);
            Assert.True(mapped > 0);
            Assert.True(hostMapped >= 0);
            Assert.True(shmem >= 0);
            Assert.True(writeback >= 0);
            Assert.True(committed >= 0);
            Assert.True(active >= 0);
            Assert.True(inactive >= 0);
            Assert.True(activeAnon >= 0);
            Assert.True(inactiveAnon >= 0);
            Assert.True(activeFile >= 0);
            Assert.True(inactiveFile >= 0);
        }
        finally
        {
            BackingPageHandle.Release(ref allocated);
            ctx.SyscallManager.MemoryContext.MemoryQuotaBytes = oldQuota;
        }
    }

    [Fact]
    public void ProcSysVmDropCaches_WriteShouldReclaimPageCache()
    {
        var rootDir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Directory.CreateDirectory(rootDir);
        AddressSpace? cache = null;

        try
        {
            var runtime = KernelRuntime.Bootstrap(rootDir, false, false);
            var sm = runtime.Syscalls;
            var task = AttachTaskContext(runtime, 0, true);
            var loc = sm.PathWalk("/proc/sys/vm/drop_caches");
            Assert.True(loc.IsValid);
            Assert.Equal("0\n", ReadAll(task, loc));

            cache = new AddressSpace(runtime.MemoryContext, AddressSpaceKind.File);
            runtime.MemoryContext.AddressSpacePolicy.TrackAddressSpace(cache);
            var page = cache.GetOrCreatePage(0, _ => true, out _, true, AllocationClass.PageCache);
            Assert.NotEqual(IntPtr.Zero, page);
            Assert.True(cache.PageCount > 0);

            Assert.Equal(-(int)Errno.EINVAL, WriteAll(task, loc, "9\n"));
            Assert.Equal(2, WriteAll(task, loc, "1\n"));
            Assert.Equal(0, cache.PageCount);
        }
        finally
        {
            cache?.Release();
            TestWorkspace.DeleteDirectory(rootDir);
        }
    }

    [Fact]
    public void ProcSysVmDropCaches_Mode2_ShouldDropDentryCacheAndSweepUnusedInodes()
    {
        var rootDir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Directory.CreateDirectory(rootDir);

        try
        {
            var runtime = KernelRuntime.Bootstrap(rootDir, false, false);
            var sm = runtime.Syscalls;
            var task = AttachTaskContext(runtime, 0, true);

            var dropLoc = sm.PathWalk("/proc/sys/vm/drop_caches");
            Assert.True(dropLoc.IsValid);

            // Warm proc dentry caches.
            var procRoot = sm.PathWalk("/proc");
            Assert.True(procRoot.IsValid);
            var procRootDentry = procRoot.Dentry!;
            Assert.NotNull(Lookup(task, procRootDentry, "sys"));
            Assert.True(procRootDentry.Children.TryGetValue("sys"u8, out _));
            var procSb = procRoot.Mount!.SB;
            var procTrackedBefore = procSb.Inodes.Count;

            var shmLoc = sm.PathWalk("/dev/shm");
            if (!shmLoc.IsValid)
            {
                sm.MountStandardShm();
                shmLoc = sm.PathWalk("/dev/shm");
            }

            Assert.True(shmLoc.IsValid);
            var shmDir = shmLoc.Dentry!;
            var tmp = new Dentry(FsName.FromString("drop_inode.tmp"), null, shmDir, shmDir.SuperBlock);
            shmDir.Inode!.Create(tmp, 0x1A4, 0, 0);
            shmDir.Inode.Unlink("drop_inode.tmp");

            Assert.Equal(2, WriteAll(task, dropLoc, "2\n"));

            Assert.False(procRootDentry.Children.TryGetValue("sys"u8, out _));
            Assert.True(procSb.Inodes.Count <= procTrackedBefore);

            var rematerialized = sm.PathWalk("/proc/sys/vm");
            Assert.True(rematerialized.IsValid);
        }
        finally
        {
            TestWorkspace.DeleteDirectory(rootDir);
        }
    }

    [Fact]
    public void ProcSysVmDropCaches_Mode3_ShouldReclaimPagecacheAndVfsCaches()
    {
        var rootDir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Directory.CreateDirectory(rootDir);
        AddressSpace? cache = null;

        try
        {
            var runtime = KernelRuntime.Bootstrap(rootDir, false, false);
            var sm = runtime.Syscalls;
            var task = AttachTaskContext(runtime, 0, true);

            var dropLoc = sm.PathWalk("/proc/sys/vm/drop_caches");
            Assert.True(dropLoc.IsValid);

            var procRoot = sm.PathWalk("/proc");
            Assert.True(procRoot.IsValid);
            var procRootDentry = procRoot.Dentry!;
            Assert.NotNull(Lookup(task, procRootDentry, "sys"));
            Assert.True(procRootDentry.TryGetCachedChild("sys", out _));

            cache = new AddressSpace(runtime.MemoryContext, AddressSpaceKind.File);
            runtime.MemoryContext.AddressSpacePolicy.TrackAddressSpace(cache);
            var page = cache.GetOrCreatePage(0, _ => true, out _, true, AllocationClass.PageCache);
            Assert.NotEqual(IntPtr.Zero, page);
            Assert.True(cache.PageCount > 0);

            var shmLoc = sm.PathWalk("/dev/shm");
            if (!shmLoc.IsValid)
            {
                sm.MountStandardShm();
                shmLoc = sm.PathWalk("/dev/shm");
            }

            Assert.True(shmLoc.IsValid);
            var shmDir = shmLoc.Dentry!;
            var tmp = new Dentry(FsName.FromString("drop_mode3.tmp"), null, shmDir, shmDir.SuperBlock);
            shmDir.Inode!.Create(tmp, 0x1A4, 0, 0);
            shmDir.Inode.Unlink("drop_mode3.tmp");

            Assert.Equal(2, WriteAll(task, dropLoc, "3\n"));

            Assert.Equal(0, cache.PageCount);
            Assert.False(procRootDentry.TryGetCachedChild("sys", out _));
        }
        finally
        {
            cache?.Release();
            TestWorkspace.DeleteDirectory(rootDir);
        }
    }

    [Fact]
    public void ProcSysVmDropCaches_Mode1_ShouldTrimHostfsMappedWindows_WhenInactive()
    {
        var hostRoot = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Directory.CreateDirectory(hostRoot);
        File.WriteAllBytes(Path.Combine(hostRoot, "data.bin"), new byte[LinuxConstants.PageSize * 2]);

        try
        {
            var runtime = KernelRuntime.Bootstrap(hostRoot, false, false);
            var sm = runtime.Syscalls;
            var task = AttachTaskContext(runtime, 0, true);
            MountHostfsAt(sm, hostRoot, "/mnt");

            var dropLoc = sm.PathWalk("/proc/sys/vm/drop_caches");
            var loc = sm.PathWalkWithFlags("/mnt/data.bin", LookupFlags.FollowSymlink);
            Assert.True(loc.IsValid);

            var file = new LinuxFile(loc.Dentry!, FileFlags.O_RDWR, loc.Mount!);
            loc.Dentry!.Inode!.Open(file);
            const uint mapAddr = 0x4A000000;
            runtime.Memory.Mmap(mapAddr, LinuxConstants.PageSize, Protection.Read | Protection.Write,
                MapFlags.Shared | MapFlags.Fixed, file, 0, "HOSTFS_DROP_INACTIVE", runtime.Engine);
            Assert.True(runtime.Memory.HandleFault(mapAddr, true, runtime.Engine));
            runtime.Memory.Munmap(mapAddr, LinuxConstants.PageSize, runtime.Engine);

            var inode = Assert.IsType<HostInode>(loc.Dentry!.Inode);
            var cache = Assert.IsType<AddressSpace>(inode.Mapping);
            Assert.True(cache.PageCount > 0);
            Assert.True(inode.GetMappedPageCacheDiagnostics().WindowBytes > 0);

            var before = sm.MemoryContext.CaptureMemoryStats(sm);
            Assert.True(before.HostMappedWindowBytes > 0);

            Assert.Equal(2, WriteAll(task, dropLoc, "1\n"));

            Assert.Equal(0, cache.PageCount);
            Assert.Equal(0, inode.GetMappedPageCacheDiagnostics().WindowBytes);
            var after = sm.MemoryContext.CaptureMemoryStats(sm);
            Assert.Equal(0, after.HostMappedWindowBytes);
            sm.Close();
        }
        finally
        {
            TestWorkspace.DeleteDirectory(hostRoot);
        }
    }

    [Fact]
    public void ProcSysVmDropCaches_Mode1_ShouldPreserveHostfsMappedWindows_WhenActive()
    {
        var hostRoot = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Directory.CreateDirectory(hostRoot);
        File.WriteAllBytes(Path.Combine(hostRoot, "data.bin"), new byte[LinuxConstants.PageSize * 2]);

        try
        {
            var runtime = KernelRuntime.Bootstrap(hostRoot, false, false);
            var sm = runtime.Syscalls;
            var task = AttachTaskContext(runtime, 0, true);
            MountHostfsAt(sm, hostRoot, "/mnt");

            var dropLoc = sm.PathWalk("/proc/sys/vm/drop_caches");
            var loc = sm.PathWalkWithFlags("/mnt/data.bin", LookupFlags.FollowSymlink);
            Assert.True(loc.IsValid);

            var file = new LinuxFile(loc.Dentry!, FileFlags.O_RDWR, loc.Mount!);
            loc.Dentry!.Inode!.Open(file);
            const uint mapAddr = 0x4A100000;
            runtime.Memory.Mmap(mapAddr, LinuxConstants.PageSize, Protection.Read | Protection.Write,
                MapFlags.Shared | MapFlags.Fixed, file, 0, "HOSTFS_DROP_ACTIVE", runtime.Engine);
            Assert.True(runtime.Memory.HandleFault(mapAddr, true, runtime.Engine));

            var inode = Assert.IsType<HostInode>(loc.Dentry!.Inode);
            var beforeDiag = inode.GetMappedPageCacheDiagnostics();
            Assert.True(beforeDiag.WindowBytes > 0);

            Assert.Equal(2, WriteAll(task, dropLoc, "1\n"));

            var afterDiag = inode.GetMappedPageCacheDiagnostics();
            Assert.Equal(beforeDiag.WindowBytes, afterDiag.WindowBytes);
            Assert.True(runtime.Engine.CopyToUser(mapAddr, "AB"u8.ToArray()));

            runtime.Memory.Munmap(mapAddr, LinuxConstants.PageSize, runtime.Engine);
        }
        finally
        {
            TestWorkspace.DeleteDirectory(hostRoot);
        }
    }

    [Fact]
    public void ProcSysVmDropCaches_Mode1_ShouldTrimSilkMappedWindows_WhenInactive()
    {
        var silkRoot = Path.Combine(Path.GetTempPath(), $"silkfs-drop-{Guid.NewGuid():N}");

        try
        {
            using var runtime = CreateTmpfsProcRuntime();
            var sm = runtime.Syscalls;
            var task = AttachTaskContext(runtime, 0, true);
            MountSilkfsAt(sm, silkRoot, "/mnt");

            var dropLoc = sm.PathWalk("/proc/sys/vm/drop_caches");
            var loc = sm.PathWalkWithFlags("/mnt", LookupFlags.FollowSymlink);
            Assert.True(loc.IsValid);
            var silkSb = Assert.IsType<SilkSuperBlock>(loc.Dentry!.SuperBlock);

            var file = new Dentry(FsName.FromString("data.bin"), null, loc.Dentry, loc.Dentry!.SuperBlock);
            loc.Dentry.Inode!.Create(file, 0x1A4, 0, 0);
            var wf = new LinuxFile(file, FileFlags.O_WRONLY, loc.Mount!);
            Assert.Equal(LinuxConstants.PageSize * 2,
                file.Inode!.WriteFromHost(null, wf, new byte[LinuxConstants.PageSize * 2], 0));
            wf.Close();

            var mappedFile = new LinuxFile(file, FileFlags.O_RDWR, loc.Mount!);
            file.Inode!.Open(mappedFile);
            const uint mapAddr = 0x4A200000;
            runtime.Memory.Mmap(mapAddr, LinuxConstants.PageSize, Protection.Read | Protection.Write,
                MapFlags.Shared | MapFlags.Fixed, mappedFile, 0, "SILKFS_DROP_INACTIVE", runtime.Engine);
            Assert.True(runtime.Memory.HandleFault(mapAddr, true, runtime.Engine));
            runtime.Memory.Munmap(mapAddr, LinuxConstants.PageSize, runtime.Engine);

            var inode = Assert.IsType<SilkInode>(file.Inode);
            var cache = Assert.IsType<AddressSpace>(inode.Mapping);
            Assert.True(cache.PageCount > 0);
            Assert.True(inode.GetMappedPageCacheDiagnostics().WindowBytes >= 0);

            var before = sm.MemoryContext.CaptureMemoryStats(sm);
            Assert.True(before.HostMappedWindowBytes >= 0);

            Assert.Equal(2, WriteAll(task, dropLoc, "1\n"));

            Assert.Equal(0, cache.PageCount);
            Assert.Equal(0, inode.GetMappedPageCacheDiagnostics().WindowBytes);
            var after = sm.MemoryContext.CaptureMemoryStats(sm);
            Assert.Equal(0, after.HostMappedWindowBytes);
            sm.UnregisterMount(loc.Mount!);
            loc.Mount!.SB.Put();
            sm.Close();
            silkSb.Dispose();
        }
        finally
        {
            TestWorkspace.DeleteDirectoryOrDeferOnProcessExit(silkRoot);
        }
    }

    [Fact]
    public void ProcSysVmDropCaches_Mode1_ShouldPreserveSilkMappedWindows_WhenActive()
    {
        var silkRoot = Path.Combine(Path.GetTempPath(), $"silkfs-drop-{Guid.NewGuid():N}");

        try
        {
            using var runtime = CreateTmpfsProcRuntime();
            var sm = runtime.Syscalls;
            var task = AttachTaskContext(runtime, 0, true);
            MountSilkfsAt(sm, silkRoot, "/mnt");

            var dropLoc = sm.PathWalk("/proc/sys/vm/drop_caches");
            var loc = sm.PathWalkWithFlags("/mnt", LookupFlags.FollowSymlink);
            Assert.True(loc.IsValid);
            var silkSb = Assert.IsType<SilkSuperBlock>(loc.Dentry!.SuperBlock);

            var file = new Dentry(FsName.FromString("active.bin"), null, loc.Dentry, loc.Dentry!.SuperBlock);
            loc.Dentry.Inode!.Create(file, 0x1A4, 0, 0);
            var wf = new LinuxFile(file, FileFlags.O_WRONLY, loc.Mount!);
            Assert.Equal(LinuxConstants.PageSize * 2,
                file.Inode!.WriteFromHost(null, wf, new byte[LinuxConstants.PageSize * 2], 0));
            wf.Close();

            var mappedFile = new LinuxFile(file, FileFlags.O_RDWR, loc.Mount!);
            file.Inode!.Open(mappedFile);
            const uint mapAddr = 0x4A300000;
            runtime.Memory.Mmap(mapAddr, LinuxConstants.PageSize, Protection.Read | Protection.Write,
                MapFlags.Shared | MapFlags.Fixed, mappedFile, 0, "SILKFS_DROP_ACTIVE", runtime.Engine);
            Assert.True(runtime.Memory.HandleFault(mapAddr, true, runtime.Engine));

            var inode = Assert.IsType<SilkInode>(file.Inode);
            var cache = Assert.IsType<AddressSpace>(inode.Mapping);
            Assert.True(cache.PageCount > 0);
            var beforeDiag = inode.GetMappedPageCacheDiagnostics();
            Assert.True(beforeDiag.WindowBytes >= 0);

            Assert.Equal(2, WriteAll(task, dropLoc, "1\n"));

            var afterDiag = inode.GetMappedPageCacheDiagnostics();
            Assert.True(cache.PageCount > 0);
            Assert.True(afterDiag.WindowBytes >= 0);
            Assert.True(runtime.Engine.CopyToUser(mapAddr, "CD"u8.ToArray()));

            var verify = new byte[2];
            Assert.True(runtime.Engine.CopyFromUser(mapAddr, verify));
            Assert.Equal("CD", Encoding.ASCII.GetString(verify));

            runtime.Memory.Munmap(mapAddr, LinuxConstants.PageSize, runtime.Engine);
            sm.UnregisterMount(loc.Mount!);
            loc.Mount!.SB.Put();
            sm.Close();
            silkSb.Dispose();
        }
        finally
        {
            TestWorkspace.DeleteDirectoryOrDeferOnProcessExit(silkRoot);
        }
    }

    [Fact]
    public void ProcSysVmDropCaches_Mode2_ShouldNotBreakTmpfsNamespaceData()
    {
        var rootDir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Directory.CreateDirectory(rootDir);

        try
        {
            var runtime = KernelRuntime.Bootstrap(rootDir, false, false);
            var sm = runtime.Syscalls;
            var task = AttachTaskContext(runtime, 0, true);

            var dropLoc = sm.PathWalk("/proc/sys/vm/drop_caches");
            Assert.True(dropLoc.IsValid);

            var shmLoc = sm.PathWalk("/dev/shm");
            if (!shmLoc.IsValid)
            {
                sm.MountStandardShm();
                shmLoc = sm.PathWalk("/dev/shm");
            }

            Assert.True(shmLoc.IsValid);
            var shmDir = shmLoc.Dentry!;
            var fileDentry = new Dentry(FsName.FromString("stable.tmp"), null, shmDir, shmDir.SuperBlock);
            shmDir.Inode!.Create(fileDentry, 0x1A4, 0, 0);

            var file = new LinuxFile(fileDentry, FileFlags.O_RDWR, shmLoc.Mount!);
            var payload = Encoding.UTF8.GetBytes("keep-tmpfs");
            Assert.Equal(payload.Length, fileDentry.Inode!.WriteFromHost(null, file, payload, 0));
            file.Close();

            Assert.Equal(2, WriteAll(task, dropLoc, "2\n"));

            var rel = sm.PathWalk("/dev/shm/stable.tmp");
            Assert.True(rel.IsValid);
            var readBack = ReadAll(rel);
            Assert.Equal("keep-tmpfs", readBack);
        }
        finally
        {
            TestWorkspace.DeleteDirectory(rootDir);
        }
    }

    [Fact]
    public void ProcSysVmDropCaches_Mode2_ShouldPreserveNestedMountCrossing()
    {
        var rootDir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        var mountSource = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Directory.CreateDirectory(rootDir);
        Directory.CreateDirectory(mountSource);
        File.WriteAllText(Path.Combine(mountSource, "hello.txt"), "hello");

        try
        {
            var runtime = KernelRuntime.Bootstrap(rootDir, false, false);
            var sm = runtime.Syscalls;
            var task = AttachTaskContext(runtime, 0, true);

            var root = sm.Root.Dentry!;
            var hold = Lookup(task, root, "hold");
            if (hold == null)
            {
                var holdDentry = new Dentry(FsName.FromString("hold"), null, root, root.SuperBlock);
                root.Inode!.Mkdir(holdDentry, 0x1FF, 0, 0);
                root.CacheChild(holdDentry, "test");
                hold = holdDentry;
            }

            var mnt = Lookup(task, hold, "mnt");
            if (mnt == null)
            {
                var mntDentry = new Dentry(FsName.FromString("mnt"), null, hold, hold.SuperBlock);
                hold.Inode!.Mkdir(mntDentry, 0x1FF, 0, 0);
                hold.CacheChild(mntDentry, "test");
            }

            sm.MountHostfs(mountSource, "/hold/mnt");

            var before = sm.PathWalkWithFlags("/hold/mnt/hello.txt", LookupFlags.FollowSymlink);
            Assert.True(before.IsValid);
            Assert.Equal("hello", ReadAll(before));

            var dropLoc = sm.PathWalk("/proc/sys/vm/drop_caches");
            Assert.True(dropLoc.IsValid);
            Assert.Equal(2, WriteAll(task, dropLoc, "2\n"));

            var after = sm.PathWalkWithFlags("/hold/mnt/hello.txt", LookupFlags.FollowSymlink);
            Assert.True(after.IsValid);
            Assert.Equal("hello", ReadAll(after));
        }
        finally
        {
            TestWorkspace.DeleteDirectory(rootDir);
            TestWorkspace.DeleteDirectory(mountSource);
        }
    }

    [Fact]
    public void ProcSysVmDropCaches_Mode2_ShouldPreserveNestedMountCrossing_OnOverlayRoot()
    {
        var rootDir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        var mountSource = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Directory.CreateDirectory(rootDir);
        Directory.CreateDirectory(mountSource);
        File.WriteAllText(Path.Combine(mountSource, "hello.txt"), "hello");

        try
        {
            var runtime = KernelRuntime.Bootstrap(rootDir, false, true);
            var sm = runtime.Syscalls;
            var task = AttachTaskContext(runtime, 0, true);

            var root = sm.Root.Dentry!;
            var hold = Lookup(task, root, "hold");
            if (hold == null)
            {
                var holdDentry = new Dentry(FsName.FromString("hold"), null, root, root.SuperBlock);
                root.Inode!.Mkdir(holdDentry, 0x1FF, 0, 0);
                root.CacheChild(holdDentry, "test");
                hold = holdDentry;
            }

            var mnt = Lookup(task, hold, "mnt");
            if (mnt == null)
            {
                var mntDentry = new Dentry(FsName.FromString("mnt"), null, hold, hold.SuperBlock);
                hold.Inode!.Mkdir(mntDentry, 0x1FF, 0, 0);
                hold.CacheChild(mntDentry, "test");
            }

            sm.MountHostfs(mountSource, "/hold/mnt");

            var before = sm.PathWalkWithFlags("/hold/mnt/hello.txt", LookupFlags.FollowSymlink);
            Assert.True(before.IsValid);
            Assert.Equal("hello", ReadAll(before));

            var dropLoc = sm.PathWalk("/proc/sys/vm/drop_caches");
            Assert.True(dropLoc.IsValid);
            Assert.Equal(2, WriteAll(task, dropLoc, "2\n"));

            var after = sm.PathWalkWithFlags("/hold/mnt/hello.txt", LookupFlags.FollowSymlink);
            Assert.True(after.IsValid);
            Assert.Equal("hello", ReadAll(after));
        }
        finally
        {
            TestWorkspace.DeleteDirectory(rootDir);
            TestWorkspace.DeleteDirectory(mountSource);
        }
    }

    [Fact]
    public void ProcSysVmDropCaches_WriteWithoutCapSysAdmin_ReturnsEperm()
    {
        var rootDir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Directory.CreateDirectory(rootDir);

        try
        {
            var runtime = KernelRuntime.Bootstrap(rootDir, false, false);
            var sm = runtime.Syscalls;
            var task = AttachTaskContext(runtime, 1000, false);

            var loc = sm.PathWalk("/proc/sys/vm/drop_caches");
            Assert.True(loc.IsValid);
            Assert.Equal(-(int)Errno.EPERM, WriteAll(task, loc, "1\n"));
        }
        finally
        {
            TestWorkspace.DeleteDirectory(rootDir);
        }
    }

    [Fact]
    public void ProcSysVmDropCaches_WriteWithCapSysAdmin_AllowsNonRootCaller()
    {
        var rootDir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Directory.CreateDirectory(rootDir);

        try
        {
            var runtime = KernelRuntime.Bootstrap(rootDir, false, false);
            var sm = runtime.Syscalls;
            var task = AttachTaskContext(runtime, 1000, true);

            var loc = sm.PathWalk("/proc/sys/vm/drop_caches");
            Assert.True(loc.IsValid);
            Assert.Equal(2, WriteAll(task, loc, "1\n"));
        }
        finally
        {
            TestWorkspace.DeleteDirectory(rootDir);
        }
    }

    [Fact]
    public async Task ProcSysVmDropCaches_OpenWithTrunc_ShouldSucceedAndKeepReadValueAtZero()
    {
        var rootDir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Directory.CreateDirectory(rootDir);
        AddressSpace? cache = null;

        try
        {
            var runtime = KernelRuntime.Bootstrap(rootDir, false, false);
            var sm = runtime.Syscalls;
            var task = AttachTaskContext(runtime, 0, true);

            const uint pathAddr = 0x10000;
            const uint writeAddr = 0x11000;
            MapUserPage(runtime, pathAddr);
            MapUserPage(runtime, writeAddr);
            WriteCString(runtime, pathAddr, "/proc/sys/vm/drop_caches");
            Assert.True(runtime.Engine.CopyToUser(writeAddr, Encoding.UTF8.GetBytes("1\n")));

            cache = new AddressSpace(runtime.MemoryContext, AddressSpaceKind.File);
            runtime.MemoryContext.AddressSpacePolicy.TrackAddressSpace(cache);
            _ = cache.GetOrCreatePage(0, _ => true, out _, true, AllocationClass.PageCache);
            Assert.True(cache.PageCount > 0);

            var fd = await CallSyscall(sm, "SysOpen", pathAddr, (uint)(FileFlags.O_WRONLY | FileFlags.O_TRUNC));
            Assert.True(fd >= 0);
            Assert.Equal(2, await CallSyscall(sm, "SysWrite", (uint)fd, writeAddr, 2u));
            Assert.Equal(0, await CallSyscall(sm, "SysClose", (uint)fd));
            Assert.Equal(0, cache.PageCount);

            var loc = sm.PathWalk("/proc/sys/vm/drop_caches");
            Assert.True(loc.IsValid);
            Assert.Equal("0\n", ReadAll(task, loc));
        }
        finally
        {
            cache?.Release();
            TestWorkspace.DeleteDirectory(rootDir);
        }
    }

    private static string ReadAll(FiberTask task, PathLocation loc)
    {
        Assert.True(loc.IsValid);
        return ReadAll(task, loc.Dentry!, loc.Mount!);
    }

    private static string ReadAll(PathLocation loc)
    {
        Assert.True(loc.IsValid);
        return ReadAll(loc.Dentry!, loc.Mount!);
    }

    private static string ReadAll(FiberTask task, Dentry dentry, Mount mount)
    {
        var file = new LinuxFile(dentry, FileFlags.O_RDONLY, mount);
        try
        {
            BindTaskContext(file, task);
            var sb = new StringBuilder();
            var buffer = new byte[256];
            long offset = 0;
            while (true)
            {
                var n = dentry.Inode!.ReadToHost(null, file, buffer, offset);
                Assert.True(n >= 0);
                if (n == 0) break;

                sb.Append(Encoding.UTF8.GetString(buffer, 0, n));
                offset += n;
            }

            return sb.ToString();
        }
        finally
        {
            file.Close();
        }
    }

    private static string ReadAll(Dentry dentry, Mount mount)
    {
        var file = new LinuxFile(dentry, FileFlags.O_RDONLY, mount);
        try
        {
            var sb = new StringBuilder();
            var buffer = new byte[256];
            long offset = 0;
            while (true)
            {
                var n = dentry.Inode!.ReadToHost(null, file, buffer, offset);
                Assert.True(n >= 0);
                if (n == 0) break;

                sb.Append(Encoding.UTF8.GetString(buffer, 0, n));
                offset += n;
            }

            return sb.ToString();
        }
        finally
        {
            file.Close();
        }
    }

    private static long ParseMemInfoKiB(string text, string field)
    {
        var line = text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault(l => l.StartsWith(field + ":", StringComparison.Ordinal));
        Assert.False(string.IsNullOrEmpty(line));
        var right = line!.Split(':', 2)[1].Trim();
        var number = right.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
        Assert.True(long.TryParse(number, out var value));
        return value;
    }

    private static int WriteAll(FiberTask task, PathLocation loc, string text, long offset = 0)
    {
        Assert.True(loc.IsValid);
        var file = new LinuxFile(loc.Dentry!, FileFlags.O_WRONLY, loc.Mount!);
        try
        {
            BindTaskContext(file, task);
            return loc.Dentry!.Inode!.WriteFromHost(null, file, Encoding.UTF8.GetBytes(text), offset);
        }
        finally
        {
            file.Close();
        }
    }

    private static void MapUserPage(KernelRuntime runtime, uint addr)
    {
        runtime.Memory.Mmap(addr, LinuxConstants.PageSize, Protection.Read | Protection.Write,
            MapFlags.Private | MapFlags.Fixed | MapFlags.Anonymous, null, 0, "[test]", runtime.Engine);
        Assert.True(runtime.Memory.HandleFault(addr, true, runtime.Engine));
    }

    private static void WriteCString(KernelRuntime runtime, uint addr, string value)
    {
        Assert.True(runtime.Engine.CopyToUser(addr, Encoding.UTF8.GetBytes(value + '\0')));
    }

    private static KernelRuntime CreateTmpfsProcRuntime()
    {
        return KernelRuntime.BootstrapWithRoot(false, sys =>
        {
            var tmpfsType = FileSystemRegistry.Get("tmpfs")!;
            var rootSb = tmpfsType.CreateAnonymousFileSystem(sys.MemoryContext)
                .ReadSuper(tmpfsType, 0, "proc-test-root", null);
            var rootMount = new Mount(rootSb, rootSb.Root)
            {
                Source = "tmpfs",
                FsType = "tmpfs",
                Options = "rw"
            };
            sys.InitializeRoot(rootSb.Root, rootMount);
            sys.MountStandardProc();
        });
    }

    private static void EnsureDirectory(SyscallManager sm, string guestPath)
    {
        var loc = sm.PathWalkWithFlags(guestPath, LookupFlags.FollowSymlink);
        if (loc.IsValid)
            return;

        var parentPath = Path.GetDirectoryName(guestPath.Replace('\\', '/'))?.Replace('\\', '/');
        if (string.IsNullOrEmpty(parentPath))
            parentPath = "/";
        var name = Path.GetFileName(guestPath);
        var parent = sm.PathWalkWithFlags(parentPath, LookupFlags.FollowSymlink);
        Assert.True(parent.IsValid);
        var dentry = new Dentry(FsName.FromString(name), null, parent.Dentry, parent.Dentry!.SuperBlock);
        parent.Dentry.Inode!.Mkdir(dentry, 0x1FF, 0, 0);
        parent.Dentry.CacheChild(dentry, "test");
    }

    private static void MountHostfsAt(SyscallManager sm, string hostPath, string guestPath)
    {
        sm.MountHostfs(hostPath, guestPath);
    }

    private static void MountSilkfsAt(SyscallManager sm, string silkRoot, string guestPath)
    {
        EnsureDirectory(sm, guestPath);
        var fsCtx = sm.BuildFsContextFromLegacyMount("silkfs", silkRoot, 0, null);
        Assert.Equal(0, sm.CreateDetachedMountFromFsContext(fsCtx, 0, out var mount));
        var target = sm.PathWalkWithFlags(guestPath, LookupFlags.FollowSymlink);
        Assert.True(target.IsValid);
        Assert.Equal(0, sm.AttachDetachedMount(mount!, target));
    }

    private static ValueTask<int> CallSyscall(SyscallManager syscallManager, string name, params object[] args)
    {
        var method = typeof(SyscallManager).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(method);
        var parameters = new object[7];
        parameters[0] = syscallManager.CurrentSyscallEngine;
        for (var i = 0; i < args.Length; i++) parameters[i + 1] = args[i];
        for (var i = args.Length + 1; i < parameters.Length; i++) parameters[i] = 0u;
        return (ValueTask<int>)method!.Invoke(syscallManager, parameters)!;
    }

    private static FiberTask AttachTaskContext(KernelRuntime runtime, int uid, bool grantCapSysAdmin)
    {
        var scheduler = new KernelScheduler();
        var pid = uid == 0 ? 1 : uid + 1000;
        var process = new Process(pid, runtime.Memory, runtime.Syscalls)
        {
            UID = uid,
            GID = uid,
            EUID = uid,
            EGID = uid,
            SUID = uid,
            SGID = uid,
            FSUID = uid,
            FSGID = uid,
            PGID = pid,
            SID = pid
        };
        process.SetCapability(Process.CapabilitySysAdmin, grantCapSysAdmin, grantCapSysAdmin, false);
        scheduler.RegisterProcess(process);
        var task = new FiberTask(process.TGID, process, runtime.Engine, scheduler);
        runtime.Engine.Owner = task;
        return task;
    }

    private static Dentry? Lookup(FiberTask task, Dentry parent, string name)
    {
        return parent.Inode is IContextualDirectoryInode contextual
            ? contextual.Lookup(task, Encoding.UTF8.GetBytes(name))
            : parent.Inode?.Lookup(name);
    }

    private static string Readlink(FiberTask task, Dentry dentry)
    {
        if (dentry.Inode is IContextualSymlinkInode contextual)
            return Encoding.UTF8.GetString(contextual.Readlink(task));

        string? target = null;
        var rc = dentry.Inode?.Readlink(out target) ?? -(int)Errno.ENOENT;
        Assert.True(rc >= 0, $"Readlink failed with rc={rc}");
        return target ?? string.Empty;
    }

    private static void BindTaskContext(LinuxFile file, FiberTask task)
    {
        if (file.OpenedInode is ITaskContextBoundInode taskBoundInode)
            taskBoundInode.BindTaskContext(file, task);
    }

    [Fact]
    public void ProcTaskPermission_RequiresSelfOrCapability()
    {
        using var context = new MemoryRuntimeContext();
        var caller = new Process(100, new VMAManager(context), null!);
        var target = new Process(200, new VMAManager(context), null!);
        caller.UID = caller.EUID = 1000;
        caller.SetCapability(Process.CapabilitySysResource, false, false, false);
        caller.SetCapability(Process.CapabilitySysAdmin, false, false, false);

        Assert.False(ProcTaskPermission.CanWriteTask(caller, target, Process.CapabilitySysResource));
        Assert.True(ProcTaskPermission.CanWriteTask(caller, caller, Process.CapabilitySysResource));
        Assert.False(ProcTaskPermission.CanWriteTask(null, target, Process.CapabilitySysNice));

        caller.SetCapability(Process.CapabilitySysResource, true, true, false);
        Assert.True(ProcTaskPermission.CanWriteTask(caller, target, Process.CapabilitySysResource));
        Assert.False(ProcTaskPermission.CanWriteTask(caller, target, Process.CapabilitySysNice));
    }

    private sealed class NoOpInode : Inode
    {
    }

    private sealed class ProcTestContext : IDisposable
    {
        private readonly TestRuntimeFactory _runtime = new();

        public ProcTestContext()
        {
            Engine = _runtime.CreateEngine();
            Memory = _runtime.CreateAddressSpace();
            SyscallManager = new SyscallManager(Engine, Memory, 0);
            Scheduler = new KernelScheduler();
            Process = new Process(1, Memory, SyscallManager);
            Scheduler.RegisterProcess(Process);
            Task = new FiberTask(1, Process, Engine, Scheduler);
            Engine.Owner = Task;
            Scheduler.CurrentTask = Task;
        }

        public Engine Engine { get; }
        public VMAManager Memory { get; }
        public SyscallManager SyscallManager { get; }
        public KernelScheduler Scheduler { get; }
        public Process Process { get; }
        public FiberTask Task { get; }

        public void Dispose()
        {
            GC.KeepAlive(Task);
        }
    }
}
