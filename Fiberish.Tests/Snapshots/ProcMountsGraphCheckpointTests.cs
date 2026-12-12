using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.Syscalls;
using Fiberish.VFS;
using Xunit;

namespace Fiberish.Tests.Snapshots;

public sealed class ProcMountsGraphCheckpointTests
{
    [Fact]
    public void RestoresSharedProcMountsBufferAndPollCursor()
    {
        using var image = new MemoryStream();
        byte[] expected;
        int expectedCount;
        using (var source = Runtime())
        using (var scheduler = new KernelScheduler())
        {
            source.Engine.SelectArchitecture(GuestArchitecture.I386);
            source.Memory.Layout = GuestAddressSpaceLayout.CreateCompat32(new ResourceLimit(8 * 1024 * 1024,
                8 * 1024 * 1024), new byte[24]);
            var pid = scheduler.AllocateTaskId(); scheduler.SetInitPid(pid);
            var process = new Process(pid, source.Memory, source.Syscalls); scheduler.RegisterProcess(process);
            var task = new FiberTask(pid, process, source.Engine, scheduler) { OwnsCPU = false };
            source.Syscalls.RegisterTaskFileDescriptors(task);
            var file = new LinuxFile(source.Syscalls.PathWalk("/proc/mounts"), FileFlags.O_RDONLY);
            ((ITaskContextBoundInode)file.OpenedInode!).BindTaskContext(file, task);
            var prefix = new byte[7];
            Assert.Equal(prefix.Length, file.OpenedInode!.ReadToHost(task, file, prefix, 0));
            file.Position = prefix.Length;
            source.Syscalls.MountNamespace.NotifyChanged();
            expected = new byte[512];
            expectedCount = file.OpenedInode.ReadToHost(task, file, expected, file.Position);
            Assert.Equal(7, source.Syscalls.AllocFD(file, 7));
            file.Get(); Assert.Equal(8, source.Syscalls.AllocFD(file, 8));
            GuestProcessGraphCheckpoint.Capture(source, scheduler,
                f => f.TryGetGuestPath(out var path) ? path : throw new InvalidOperationException()).Write(image);
        }
        using var target = Runtime(); using var resumed = new KernelScheduler();
        image.Position = 0;
        using var graph = GuestProcessGraphCheckpoint.RestoreInto(GuestProcessGraphSnapshot.Read(image), target,
            resumed, target.Syscalls.ResolveFileSnapshotPath);
        var taskRestored = Assert.Single(graph.Tasks);
        var fileRestored = target.Syscalls.GetFD(7, taskRestored)!;
        Assert.Same(fileRestored, target.Syscalls.GetFD(8, taskRestored));
        Assert.Equal(7, fileRestored.Position);
        var actual = new byte[512];
        Assert.Equal(expectedCount, fileRestored.OpenedInode!.ReadToHost(taskRestored, fileRestored, actual, fileRestored.Position));
        Assert.Equal(expected.AsSpan(0, expectedCount).ToArray(), actual.AsSpan(0, expectedCount).ToArray());
        const short priority = PollEvents.POLLPRI | PollEvents.POLLERR;
        Assert.Equal(priority, fileRestored.OpenedInode.Poll(fileRestored, 0) & priority);
        Assert.Equal(0, fileRestored.OpenedInode.Poll(fileRestored, 0) & priority);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DynamicProcOvermountRestoresOwnerOrderAndFlags(bool nullOwner)
    {
        using var source = Runtime();
        var baseline = source.Syscalls.CaptureCheckpointMountBaseline();
        var first = source.Syscalls.PathWalk("/proc");
        var type = FileSystemRegistry.Get("proc")!;
        var sb = new ProcSuperBlock(type, source.Syscalls.DeviceNumbers, source.Syscalls.MemoryContext,
            nullOwner ? null : source.Syscalls);
        var top = new Mount(sb, sb.Root) { Flags = LinuxConstants.MS_NOSUID, Source = "proc", FsType = "proc", Options = "rw" };
        source.Syscalls.RegisterMount(top, first.Mount, first.Dentry!);
        Assert.Same(top, source.Syscalls.PathWalk("/proc").Mount);
        var state = source.Syscalls.CaptureCheckpointDynamicMounts(baseline);
        Assert.Equal("proc.v1", Assert.Single(state.Mounts).Kind);
        var copy = System.Text.Json.JsonSerializer.Deserialize<CheckpointDynamicMounts>(System.Text.Json.JsonSerializer.Serialize(state))!;
        using var target = Runtime();
        var targetBaseline = target.Syscalls.CaptureCheckpointMountBaseline();
        using var restored = target.Syscalls.RestoreCheckpointDynamicMounts(targetBaseline, copy);
        var mounted = Assert.Single(restored.Mounts).Value;
        Assert.Same(mounted, target.Syscalls.PathWalk("/proc").Mount);
        Assert.Equal(LinuxConstants.MS_NOSUID, mounted.Flags);
        var targetProc = Assert.IsType<ProcSuperBlock>(mounted.SB);
        if (nullOwner) Assert.Null(targetProc.SyscallManager);
        else Assert.Same(target.Syscalls, targetProc.SyscallManager);
        Assert.Same(mounted.Parent!.Root, mounted.MountPoint);
    }

    [Fact]
    public void DynamicProcRestoresSiblingMountRegistrationOrder()
    {
        static void AddMountPoint(KernelRuntime runtime)
        {
            var root = runtime.Syscalls.RootMount!.Root;
            var dentry = new Dentry(FsName.FromString("extra"), null, root, root.SuperBlock);
            Assert.Equal(0, root.Inode!.Mkdir(dentry, 493, 0, 0));
        }
        using var source = Runtime();
        AddMountPoint(source);
        var baseline = source.Syscalls.CaptureCheckpointMountBaseline();
        var tmpType = FileSystemRegistry.Get("tmpfs")!;
        var tmp = tmpType.CreateFileSystem(source.Syscalls.DeviceNumbers, source.Syscalls.MemoryContext)
            .ReadSuper(tmpType, 0, "first", null);
        var point = source.Syscalls.PathWalk("/extra");
        var first = new Mount(tmp, tmp.Root) { Source = "first", FsType = "tmpfs", Options = "rw" };
        source.Syscalls.RegisterMount(first, point.Mount, point.Dentry!);
        var location = source.Syscalls.PathWalk("/proc");
        var procType = FileSystemRegistry.Get("proc")!;
        var proc = new ProcSuperBlock(procType, source.Syscalls.DeviceNumbers, source.Syscalls.MemoryContext, source.Syscalls);
        var second = new Mount(proc, proc.Root) { Source = "second", FsType = "proc", Options = "rw" };
        source.Syscalls.RegisterMount(second, location.Mount, location.Dentry!);
        var snapshot = source.Syscalls.CaptureCheckpointDynamicMounts(baseline);
        Assert.Equal(new[] { "first", "second" }, snapshot.Mounts.Select(m => m.Source));
        using var target = Runtime();
        AddMountPoint(target);
        var targetBaseline = target.Syscalls.CaptureCheckpointMountBaseline();
        using var result = target.Syscalls.RestoreCheckpointDynamicMounts(targetBaseline, snapshot);
        var sourceOrder = snapshot.Mounts.Select(m => result.Mounts[m.Id]).ToArray();
        var actualOrder = target.Syscalls.Mounts.Where(m => sourceOrder.Contains(m)).ToArray();
        Assert.Equal(sourceOrder, actualOrder);

        using var failed = Runtime();
        AddMountPoint(failed);
        var failedBaseline = failed.Syscalls.CaptureCheckpointMountBaseline();
        var before = failed.Syscalls.Mounts.Count;
        snapshot.Mounts[1].ProcOwner = "foreign";
        Assert.Throws<InvalidDataException>(() => failed.Syscalls.RestoreCheckpointDynamicMounts(failedBaseline, snapshot));
        Assert.Equal(before, failed.Syscalls.Mounts.Count);
        Assert.Same(failed.Syscalls.RootMount, failed.Syscalls.PathWalk("/extra").Mount);
    }

    [Fact]
    public void DynamicProcMountRejectsForeignOwnerAndNamespaceRootStack()
    {
        using var source = Runtime();
        using var foreign = Runtime();
        var baseline = source.Syscalls.CaptureCheckpointMountBaseline();
        var location = source.Syscalls.PathWalk("/proc");
        var type = FileSystemRegistry.Get("proc")!;
        var foreignProc = new ProcSuperBlock(type, source.Syscalls.DeviceNumbers, source.Syscalls.MemoryContext, foreign.Syscalls);
        var invalid = new Mount(foreignProc, foreignProc.Root) { Source = "proc", FsType = "proc", Options = "rw" };
        source.Syscalls.RegisterMount(invalid, location.Mount, location.Dentry!);
        Assert.Throws<NotSupportedException>(() => source.Syscalls.CaptureCheckpointDynamicMounts(baseline));
        source.Syscalls.UnregisterMount(invalid);
        var root = source.Syscalls.RootMount!;
        var proc = new ProcSuperBlock(type, source.Syscalls.DeviceNumbers, source.Syscalls.MemoryContext, source.Syscalls);
        var rootStack = new Mount(proc, proc.Root) { Source = "proc", FsType = "proc", Options = "rw" };
        source.Syscalls.RegisterMount(rootStack, root, root.Root);
        Assert.Throws<NotSupportedException>(() => source.Syscalls.CaptureCheckpointDynamicMounts(baseline));
    }

    [Fact]
    public void DynamicProcMountRejectsMissingKindAndRollsBack()
    {
        using var source = Runtime();
        var baseline = source.Syscalls.CaptureCheckpointMountBaseline();
        var location = source.Syscalls.PathWalk("/proc");
        var type = FileSystemRegistry.Get("proc")!;
        var proc = new ProcSuperBlock(type, source.Syscalls.DeviceNumbers, source.Syscalls.MemoryContext, source.Syscalls);
        source.Syscalls.RegisterMount(new Mount(proc, proc.Root) { Source = "proc", FsType = "proc", Options = "rw" },
            location.Mount, location.Dentry!);
        var state = source.Syscalls.CaptureCheckpointDynamicMounts(baseline);
        state.Mounts[0].Kind = null;
        using var target = Runtime();
        var targetBaseline = target.Syscalls.CaptureCheckpointMountBaseline();
        var before = target.Syscalls.Mounts.Count;
        Assert.Throws<InvalidDataException>(() => target.Syscalls.RestoreCheckpointDynamicMounts(targetBaseline, state));
        Assert.Equal(before, target.Syscalls.Mounts.Count);
    }

    [Fact]
    public void DynamicProcOvermountRestoresVisibleMountsDescriptorAndRejectsHiddenOne()
    {
        using var image = new MemoryStream();
        using (var source = Runtime())
        using (var scheduler = new KernelScheduler())
        {
            source.Engine.SelectArchitecture(GuestArchitecture.I386);
            source.Memory.Layout = GuestAddressSpaceLayout.CreateCompat32(new ResourceLimit(8 * 1024 * 1024,
                8 * 1024 * 1024), new byte[24]);
            var pid = scheduler.AllocateTaskId(); scheduler.SetInitPid(pid);
            var process = new Process(pid, source.Memory, source.Syscalls); scheduler.RegisterProcess(process);
            var task = new FiberTask(pid, process, source.Engine, scheduler) { OwnsCPU = false };
            source.Syscalls.RegisterTaskFileDescriptors(task);
            var baseline = source.Syscalls.CaptureCheckpointMountBaseline();
            var hidden = new LinuxFile(source.Syscalls.PathWalk("/proc/mounts"), FileFlags.O_RDONLY);
            var location = source.Syscalls.PathWalk("/proc");
            var type = FileSystemRegistry.Get("proc")!;
            var proc = new ProcSuperBlock(type, source.Syscalls.DeviceNumbers, source.Syscalls.MemoryContext, source.Syscalls);
            var top = new Mount(proc, proc.Root) { Source = "proc", FsType = "proc", Options = "rw" };
            source.Syscalls.RegisterMount(top, location.Mount, location.Dentry!);
            var dynamic = source.Syscalls.CaptureCheckpointDynamicMounts(baseline);
            var graph = new FileGraphCaptureContext(_ => "/proc/mounts", dynamic, source.Syscalls);
            Assert.Throws<NotSupportedException>(() => graph.Capture(hidden));
            hidden.Close();
            var visible = new LinuxFile(source.Syscalls.PathWalk("/proc/mounts"), FileFlags.O_RDONLY);
            ((ITaskContextBoundInode)visible.OpenedInode!).BindTaskContext(visible, task);
            Assert.Same(top, visible.Mount);
            var prefix = new byte[5];
            Assert.Equal(5, visible.OpenedInode!.ReadToHost(task, visible, prefix, 0));
            visible.Position = 5;
            Assert.Equal(7, source.Syscalls.AllocFD(visible, 7));
            GuestProcessGraphCheckpoint.Capture(source, scheduler,
                f => f.TryGetGuestPath(out var path) ? path : throw new InvalidOperationException(), baseline).Write(image);
        }
        using var target = Runtime();
        var targetBaseline = target.Syscalls.CaptureCheckpointMountBaseline();
        using var resumed = new KernelScheduler();
        image.Position = 0;
        using var restored = GuestProcessGraphCheckpoint.RestoreInto(GuestProcessGraphSnapshot.Read(image), target,
            resumed, target.Syscalls.ResolveFileSnapshotPath, targetBaseline);
        var file = target.Syscalls.GetFD(7, Assert.Single(restored.Tasks))!;
        Assert.Same(target.Syscalls.PathWalk("/proc").Mount, file.Mount);
        Assert.Equal(5, file.Position);
        Assert.IsType<ProcSuperBlock>(file.Mount!.SB);
    }

    private static KernelRuntime Runtime()
    {
        var runtime = KernelRuntime.BootstrapBare(false, null, null, initializeVdso: false);
        var sys = runtime.Syscalls;
        var type = FileSystemRegistry.Get("tmpfs")!;
        var sb = type.CreateAnonymousFileSystem(sys.MemoryContext).ReadSuper(type, 0, "root", null);
        sys.InitializeRoot(sb.Root, new Mount(sb, sb.Root) { Source = "tmpfs", FsType = "tmpfs", Options = "rw" });
        sys.MountStandardProc();
        return runtime;
    }
}
