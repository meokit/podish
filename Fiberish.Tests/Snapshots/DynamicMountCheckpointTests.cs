using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.Syscalls;
using Fiberish.VFS;
using Xunit;

namespace Fiberish.Tests.Snapshots;

public sealed class DynamicMountCheckpointTests
{
    private static Dentry Mkdir(Dentry parent, string name)
    {
        var d = new Dentry(FsName.FromString(name), null, parent, parent.SuperBlock);
        Assert.Equal(0, parent.Inode!.Mkdir(d, 493, 0, 0)); return d;
    }

    private static (KernelRuntime Runtime, CheckpointMountBaseline Baseline) CreateRuntime()
    {
        var runtime = KernelRuntime.BootstrapBare(false, null, null, initializeVdso: false);
        var type = FileSystemRegistry.Get("tmpfs")!;
        var root = type.CreateFileSystem(runtime.Syscalls.DeviceNumbers, runtime.Syscalls.MemoryContext).ReadSuper(type, 0, "", null);
        runtime.Syscalls.MountRoot(root, new SyscallManager.RootMountOptions { Source = "root", FsType = "tmpfs" });
        Mkdir(root.Root, "mnt");
        Mkdir(root.Root, "base");
        return (runtime, runtime.Syscalls.CaptureCheckpointMountBaseline());
    }

    private static Mount AttachTmpfs(SyscallManager sm, Mount parent, Dentry point, uint flags = 0)
    {
        var type = FileSystemRegistry.Get("tmpfs")!;
        var sb = type.CreateFileSystem(sm.DeviceNumbers, sm.MemoryContext).ReadSuper(type, 0, "", null);
        var mount = new Mount(sb, sb.Root) { Flags = flags, FsType = "tmpfs", Source = "tmpfs", Options = "rw" };
        sm.RegisterMount(mount, parent, point); return mount;
    }

    [Fact]
    public void RestoresNestedTmpfsContentsFlagsAndSocketInode()
    {
        var (runtime, baseline) = CreateRuntime();
        using var source = runtime;
        var root = source.Syscalls.RootMount!;
        var mount = AttachTmpfs(source.Syscalls, root, root.Root.Inode!.Lookup("mnt")!, LinuxConstants.MS_NOEXEC);
        var sub = Mkdir(mount.Root, "sub");
        var socket = new Dentry(FsName.FromString("socket"), null, mount.Root, mount.SB);
        Assert.Equal(0, mount.Root.Inode!.Mknod(socket, 0x1ed, 12, 13, InodeType.Socket, 0));
        ulong socketId = socket.Inode!.Ino;
        var nested = AttachTmpfs(source.Syscalls, mount, sub, LinuxConstants.MS_NOSUID);
        var file = new Dentry(FsName.FromString("data"), null, nested.Root, nested.SB);
        Assert.Equal(0, nested.Root.Inode!.Create(file, 420, 0, 0));
        Assert.Equal(3, file.Inode!.WriteFromHost(null, null!, "abc"u8, 0));
        var snapshot = source.Syscalls.CaptureCheckpointDynamicMounts(baseline);
        snapshot = System.Text.Json.JsonSerializer.Deserialize<CheckpointDynamicMounts>(System.Text.Json.JsonSerializer.Serialize(snapshot))!;
        var (targetRuntime, targetBaseline) = CreateRuntime();
        using var target = targetRuntime;
        using var restored = target.Syscalls.RestoreCheckpointDynamicMounts(targetBaseline, snapshot);
        var restoredMount = restored.Mounts[snapshot.Mounts.Single(m => m.ParentId == 0).Id];
        var restoredNested = restored.Mounts[snapshot.Mounts.Single(m => m.ParentId != 0).Id];
        Assert.Equal(LinuxConstants.MS_NOEXEC, restoredMount.Flags);
        Assert.Equal(LinuxConstants.MS_NOSUID, restoredNested.Flags);
        Assert.Same(restoredMount, restoredNested.Parent);
        Assert.Same(restoredMount.Root.Inode!.Lookup("socket")!.Inode, restored.FilesystemByMountId[snapshot.Mounts.Single(m => m.ParentId == 0).Id].Inodes[socketId]);
        var bytes = new byte[3];
        Assert.Equal(3, restoredNested.Root.Inode!.Lookup("data")!.Inode!.ReadToHost(null, null!, bytes, 0));
        Assert.Equal("abc"u8.ToArray(), bytes);
    }

    [Fact]
    public void InotifyRestoresMountedWatchAndQueuedEventsWithoutFabrication()
    {
        var (runtime, baseline) = CreateRuntime();
        using var source = runtime;
        using var sourceScheduler = new KernelScheduler();
        var root = source.Syscalls.RootMount!;
        var mount = AttachTmpfs(source.Syscalls, root, root.Root.Inode!.Lookup("mnt")!);
        var directory = Mkdir(mount.Root, "watched");
        var inode = new InotifyInode(0, source.Syscalls.MemfdSuperBlock);
        var file = new LinuxFile(new Dentry(FsName.FromString("inotify"), inode, null, source.Syscalls.MemfdSuperBlock),
            FileFlags.O_RDONLY | FileFlags.O_NONBLOCK, source.Syscalls.AnonMount);
        Assert.Equal(1, inode.AddWatch(LinuxConstants.IN_CREATE, true, directory.Inode!.SuperBlock,
            directory.Inode.Ino, directory.Inode));
        InotifyEvents.Raise(directory.Inode, LinuxConstants.IN_CREATE, "before");
        var mounts = source.Syscalls.CaptureCheckpointDynamicMounts(baseline);
        var graph = new FileGraphCaptureContext(_ => throw new InvalidOperationException(), mounts, source.Syscalls);
        var id = graph.Capture(file);
        var image = System.Text.Json.JsonSerializer.Serialize(graph.Snapshot);
        var graphImage = System.Text.Json.JsonSerializer.Deserialize<FileGraphSnapshot>(image)!;

        var (targetRuntime, targetBaseline) = CreateRuntime();
        using var target = targetRuntime;
        using var targetScheduler = new KernelScheduler();
        using var restoredMounts = target.Syscalls.RestoreCheckpointDynamicMounts(targetBaseline, mounts);
        using var restoredGraph = new FileGraphRestoreContext(graphImage, _ => throw new InvalidOperationException(),
            target.Syscalls, targetScheduler, restoredMounts);
        var restoredFile = restoredGraph.GetOwnedReference(id);
        restoredGraph.RestoreFileState();
        var restored = Assert.IsType<InotifyInode>(restoredFile.OpenedInode);
        var bytes = new byte[128];
        Assert.Equal(24, restored.ReadToHost(null, restoredFile, bytes, 0));
        Assert.Equal(1, System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(bytes));
        Assert.Equal(-(int)Errno.EAGAIN, restored.ReadToHost(null, restoredFile, bytes, 0));
        var restoredDirectory = target.Syscalls.PathWalk("/mnt/watched").Dentry!.Inode!;
        InotifyEvents.Raise(restoredDirectory, LinuxConstants.IN_CREATE, "after");
        Assert.Equal(24, restored.ReadToHost(null, restoredFile, bytes, 0));
        Assert.Equal(1, System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(bytes));
        file.Close();
        restoredFile.Close();
    }

    [Fact]
    public void RejectsChangedBaselineAndRollsBackInvalidMountGraph()
    {
        var (runtime, baseline) = CreateRuntime(); using var source = runtime;
        var root = source.Syscalls.RootMount!;
        var mount = AttachTmpfs(source.Syscalls, root, root.Root.Inode!.Lookup("mnt")!);
        AttachTmpfs(source.Syscalls, mount, Mkdir(mount.Root, "sub"));
        var snapshot = source.Syscalls.CaptureCheckpointDynamicMounts(baseline);
        Assert.True(snapshot.TryGetCheckpointMountId(mount, out var mountId));
        Assert.Contains(snapshot.Mounts, m => m.Id == mountId);
        root.Flags |= LinuxConstants.MS_NOEXEC;
        Assert.Throws<NotSupportedException>(() => source.Syscalls.CaptureCheckpointDynamicMounts(baseline));
        root.Flags &= ~LinuxConstants.MS_NOEXEC;
        Mkdir(root.Root, "changed");
        Assert.Throws<NotSupportedException>(() => source.Syscalls.CaptureCheckpointDynamicMounts(baseline));
        var (targetRuntime, targetBaseline) = CreateRuntime(); using var target = targetRuntime;
        snapshot.Mounts.Single(m => m.ParentId != 0).MountPoint = ["missing"u8.ToArray()];
        Assert.Throws<InvalidDataException>(() => target.Syscalls.RestoreCheckpointDynamicMounts(targetBaseline, snapshot));
        Assert.Single(target.Syscalls.Mounts);
    }
    [Fact]
    public void RestoresBaselineAndNestedTmpfsBindIdentities()
    {
        var (runtime, baseline) = CreateRuntime(); using var source = runtime;
        var root = source.Syscalls.RootMount!;
        var mount = AttachTmpfs(source.Syscalls, root, root.Root.Inode!.Lookup("mnt")!);
        var subtree = Mkdir(mount.Root, "subtree");
        var child = new Dentry(FsName.FromString("file"), null, subtree, mount.SB);
        Assert.Equal(0, subtree.Inode!.Create(child, 420, 0, 0));
        var alias = mount.Clone(subtree);
        alias.Flags = LinuxConstants.MS_NOEXEC;
        alias.FsType = "none";
        source.Syscalls.RegisterMount(alias, mount, Mkdir(mount.Root, "alias"));
        var baselineAlias = root.Clone(root.Root.Inode!.Lookup("base")!);
        baselineAlias.FsType = "none";
        source.Syscalls.RegisterMount(baselineAlias, mount, Mkdir(mount.Root, "baseline"));
        var nested = AttachTmpfs(source.Syscalls, alias, Mkdir(subtree, "nested"));
        var snapshot = source.Syscalls.CaptureCheckpointDynamicMounts(baseline);
        snapshot = System.Text.Json.JsonSerializer.Deserialize<CheckpointDynamicMounts>(System.Text.Json.JsonSerializer.Serialize(snapshot))!;
        var (targetRuntime, targetBaseline) = CreateRuntime(); using var target = targetRuntime;
        using var restored = target.Syscalls.RestoreCheckpointDynamicMounts(targetBaseline, snapshot);
        var restoredAnchor = restored.Mounts[snapshot.Mounts.Single(m => m.BindRoot == null && m.ParentId == 0).Id];
        var restoredAlias = restored.Mounts[snapshot.Mounts.Single(m => m.BindSourceId != null).Id];
        var restoredBaseline = restored.Mounts[snapshot.Mounts.Single(m => m.BindSourceBaselinePath != null).Id];
        var restoredNested = restored.Mounts[snapshot.Mounts.Single(m => m.BindRoot == null && m.ParentId != 0).Id];
        Assert.Same(restoredAnchor.SB, restoredAlias.SB);
        Assert.Same(restoredAnchor.Root.Inode!.Lookup("subtree")!.Inode, restoredAlias.Root.Inode);
        Assert.Equal(LinuxConstants.MS_NOEXEC, restoredAlias.Flags);
        Assert.Same(target.Syscalls.RootMount!.SB, restoredBaseline.SB);
        Assert.Same(target.Syscalls.RootMount.Root.Inode!.Lookup("base")!.Inode, restoredBaseline.Root.Inode);
        Assert.Same(restoredAlias, restoredNested.Parent);
        Assert.Same(restored.FilesystemByMountId[snapshot.Mounts.Single(m => m.BindRoot == null && m.ParentId == 0).Id],
            restored.FilesystemByMountId[snapshot.Mounts.Single(m => m.BindSourceId != null).Id]);
        Assert.True(snapshot.TryGetCheckpointMountId(alias, out _) == false); // serialized lookup is rebuilt only on capture

        var (badRuntime, badBaseline) = CreateRuntime(); using var bad = badRuntime;
        var badBind = snapshot.Mounts.Single(m => m.BindSourceId != null);
        badBind.BindSourceId = badBind.Id; // self-referential source cannot be restored
        Assert.Throws<InvalidDataException>(() => bad.Syscalls.RestoreCheckpointDynamicMounts(badBaseline, snapshot));
        Assert.Single(bad.Syscalls.Mounts);
    }

    [Fact]
    public void RestoresBindFromImmutableLayerSubtree()
    {
        static (KernelRuntime, CheckpointMountBaseline) LayerRuntime()
        {
            var runtime = KernelRuntime.BootstrapBare(false, null, null, initializeVdso: false);
            var sys = runtime.Syscalls;
            var type = FileSystemRegistry.Get("layerfs")!;
            var index = new LayerIndex();
            index.AddEntry(new LayerIndexEntry("/source", InodeType.Directory, 493));
            index.AddEntry(new LayerIndexEntry("/source/file", InodeType.File, 420, Size: 3, InlineData: "abc"u8.ToArray()));
            index.AddEntry(new LayerIndexEntry("/target", InodeType.Directory, 493));
            var lower = type.CreateFileSystem(sys.DeviceNumbers, sys.MemoryContext)
                .ReadSuper(type, 0, "", new LayerMountOptions { Index = index });
            sys.MountRoot(lower, new SyscallManager.RootMountOptions { Source = "layer", FsType = "layerfs" });
            return (runtime, sys.CaptureCheckpointMountBaseline());
        }
        var (sourceRuntime, baseline) = LayerRuntime(); using var source = sourceRuntime;
        var root = source.Syscalls.RootMount!;
        var bind = root.Clone(source.Syscalls.PathWalk("/source").Dentry!);
        bind.FsType = "none"; bind.Source = "/source";
        source.Syscalls.RegisterMount(bind, root, source.Syscalls.PathWalk("/target").Dentry!);
        var snapshot = source.Syscalls.CaptureCheckpointDynamicMounts(baseline);
        var (targetRuntime, targetBaseline) = LayerRuntime(); using var target = targetRuntime;
        using var restored = target.Syscalls.RestoreCheckpointDynamicMounts(targetBaseline, snapshot);
        var restoredBind = restored.Mounts[Assert.Single(snapshot.Mounts).Id];
        Assert.Same(target.Syscalls.RootMount!.SB, restoredBind.SB);
        Assert.Same(restoredBind, target.Syscalls.PathWalk("/target").Mount);
        var bytes = new byte[3];
        Assert.Equal(3, restoredBind.Root.Inode!.Lookup("file")!.Inode!.ReadToHost(null, null!, bytes, 0));
        Assert.Equal("abc"u8.ToArray(), bytes);
    }

    [Fact]
    public void RestoresBindFromOverlayLowerSubtree()
    {
        static (KernelRuntime, CheckpointMountBaseline) OverlayRuntime()
        {
            var runtime = KernelRuntime.BootstrapBare(false, null, null, initializeVdso: false);
            var sys = runtime.Syscalls;
            var layerType = FileSystemRegistry.Get("layerfs")!;
            var tmpType = FileSystemRegistry.Get("tmpfs")!;
            var overlayType = FileSystemRegistry.Get("overlay")!;
            var index = new LayerIndex();
            index.AddEntry(new LayerIndexEntry("/source", InodeType.Directory, 493));
            index.AddEntry(new LayerIndexEntry("/source/file", InodeType.File, 420, Size: 3, InlineData: "abc"u8.ToArray()));
            index.AddEntry(new LayerIndexEntry("/target", InodeType.Directory, 493));
            var lower = (LayerSuperBlock)layerType.CreateFileSystem(sys.DeviceNumbers, sys.MemoryContext)
                .ReadSuper(layerType, 0, "", new LayerMountOptions { Index = index });
            var upper = (TmpfsSuperBlock)tmpType.CreateFileSystem(sys.DeviceNumbers, sys.MemoryContext)
                .ReadSuper(tmpType, 0, "", null);
            var overlay = (OverlaySuperBlock)overlayType.CreateFileSystem(sys.DeviceNumbers, sys.MemoryContext)
                .ReadSuper(overlayType, 0, "", new OverlayMountOptions { Lower = lower, Upper = upper });
            sys.MountRoot(overlay, new SyscallManager.RootMountOptions { Source = "overlay", FsType = "overlay" });
            return (runtime, sys.CaptureCheckpointMountBaseline());
        }
        var (sourceRuntime, baseline) = OverlayRuntime(); using var source = sourceRuntime;
        var sourceRoot = source.Syscalls.RootMount!;
        var bind = sourceRoot.Clone(source.Syscalls.PathWalk("/source").Dentry!);
        bind.FsType = "none"; bind.Source = "/source"; bind.Flags = LinuxConstants.MS_RDONLY;
        source.Syscalls.RegisterMount(bind, sourceRoot, source.Syscalls.PathWalk("/target").Dentry!);
        var snapshot = source.Syscalls.CaptureCheckpointDynamicMounts(baseline);
        snapshot = System.Text.Json.JsonSerializer.Deserialize<CheckpointDynamicMounts>(System.Text.Json.JsonSerializer.Serialize(snapshot))!;
        var (targetRuntime, targetBaseline) = OverlayRuntime(); using var target = targetRuntime;
        using var restored = target.Syscalls.RestoreCheckpointDynamicMounts(targetBaseline, snapshot);
        var restoredBind = restored.Mounts[Assert.Single(snapshot.Mounts).Id];
        Assert.Same(target.Syscalls.RootMount!.SB, restoredBind.SB);
        Assert.Same(restoredBind, target.Syscalls.PathWalk("/target").Mount);
        Assert.Equal(LinuxConstants.MS_RDONLY, restoredBind.Flags);
        var bytes = new byte[3];
        Assert.Equal(3, restoredBind.Root.Inode!.Lookup("file")!.Inode!.ReadToHost(null, null!, bytes, 0));
        Assert.Equal("abc"u8.ToArray(), bytes);
    }

    [Fact]
    public void ProcessGraphRestoresMountedTmpfsSharedMappingAliases()
    {
        const ulong firstAddress = 0x10000, secondAddress = 0x20000;
        using var image = new MemoryStream();
        var (sourceRuntime, baseline) = CreateRuntime();
        using (var source = sourceRuntime)
        using (var scheduler = new KernelScheduler())
        {
            var sys = source.Syscalls;
            var mount = AttachTmpfs(sys, sys.RootMount!, sys.PathWalk("/mnt").Dentry!);
            var node = new Dentry(FsName.FromString("shared"), null, mount.Root, mount.SB);
            Assert.Equal(0, mount.Root.Inode!.Create(node, 420, 0, 0));
            Assert.Equal(0, node.Inode!.Truncate(4096));
            source.Engine.SelectArchitecture(GuestArchitecture.I386);
            source.Memory.Layout = GuestAddressSpaceLayout.CreateCompat32(new ResourceLimit(8 * 1024 * 1024,
                8 * 1024 * 1024), new byte[24]);
            int pid = scheduler.AllocateTaskId(); scheduler.SetInitPid(pid);
            var process = new Process(pid, source.Memory, sys); scheduler.RegisterProcess(process);
            var task = new FiberTask(pid, process, source.Engine, scheduler) { OwnsCPU = false };
            sys.RegisterTaskFileDescriptors(task);
            var first = new LinuxFile(new PathLocation(node, mount), FileFlags.O_RDWR);
            var second = new LinuxFile(new PathLocation(node, mount), FileFlags.O_RDWR);
            Assert.Equal(7, sys.AllocFD(first, 7)); Assert.Equal(8, sys.AllocFD(second, 8));
            first.Get(); second.Get();
            Assert.Equal(firstAddress, source.Memory.Mmap(firstAddress, 4096, Protection.Read | Protection.Write,
                MapFlags.Shared | MapFlags.Fixed, first, 0, "first", source.Engine));
            Assert.Equal(secondAddress, source.Memory.Mmap(secondAddress, 4096, Protection.Read | Protection.Write,
                MapFlags.Shared | MapFlags.Fixed, second, 0, "second", source.Engine));
            Assert.True(source.Engine.CopyToUser(firstAddress + 100, [0x31]));
            var byteValue = new byte[1];
            Assert.True(source.Engine.CopyFromUser(secondAddress + 100, byteValue)); Assert.Equal(0x31, byteValue[0]);
            GuestProcessGraphCheckpoint.Capture(source, scheduler,
                file => file.TryGetGuestPath(out var path) ? path : throw new InvalidOperationException(), baseline).Write(image);
        }
        var (targetRuntime, targetBaseline) = CreateRuntime();
        using var target = targetRuntime; using var resumed = new KernelScheduler();
        image.Position = 0;
        using var restored = GuestProcessGraphCheckpoint.RestoreInto(GuestProcessGraphSnapshot.Read(image), target,
            resumed, target.Syscalls.ResolveFileSnapshotPath, targetBaseline);
        var taskRestored = Assert.Single(restored.Tasks);
        var a = target.Syscalls.GetFD(7, taskRestored)!; var b = target.Syscalls.GetFD(8, taskRestored)!;
        Assert.Same(a.OpenedInode, b.OpenedInode);
        var actual = new byte[1];
        Assert.True(taskRestored.CPU.CopyFromUser(secondAddress + 100, actual)); Assert.Equal(0x31, actual[0]);
        Assert.True(taskRestored.CPU.CopyToUser(secondAddress + 200, [0x72]));
        Assert.True(taskRestored.CPU.CopyFromUser(firstAddress + 200, actual)); Assert.Equal(0x72, actual[0]);
        Assert.Equal(1, a.OpenedInode!.ReadToHost(taskRestored, a, actual, 200)); Assert.Equal(0x72, actual[0]);
    }

    [Theory]
    [InlineData(GuestArchitecture.I386, false, false, false)]
    [InlineData(GuestArchitecture.I386, true, false, false)]
    [InlineData(GuestArchitecture.I386, true, true, false)]
    [InlineData(GuestArchitecture.I386, true, true, true)]
#if FIBER_GUEST_AARCH64
    [InlineData(GuestArchitecture.AArch64, false, false, false)]
    [InlineData(GuestArchitecture.AArch64, true, false, false)]
    [InlineData(GuestArchitecture.AArch64, true, true, false)]
    [InlineData(GuestArchitecture.AArch64, true, true, true)]
#endif
    public void ProcessGraphRestoresReadOnlySharedOverlayLower(GuestArchitecture architecture, bool upper, bool pinned, bool historical)
    {
        const ulong address = 0x10000;
        static (KernelRuntime Runtime, CheckpointMountBaseline Baseline, OverlayCheckpointRestore? Restored) Runtime(OverlayCheckpoint? checkpoint = null)
        {
            var runtime = KernelRuntime.BootstrapBare(false, null, null, initializeVdso: false);
            var sys = runtime.Syscalls;
            var layerType = FileSystemRegistry.Get("layerfs")!;
            var tmpType = FileSystemRegistry.Get("tmpfs")!;
            var overlayType = FileSystemRegistry.Get("overlay")!;
            var index = new LayerIndex();
            index.AddEntry(new LayerIndexEntry("/shared", InodeType.File, 420, Size: 3, InlineData: "abc"u8.ToArray()));
            var lower = (LayerSuperBlock)layerType.CreateFileSystem(sys.DeviceNumbers, sys.MemoryContext)
                .ReadSuper(layerType, 0, "", new LayerMountOptions { Index = index });
            var upper = (TmpfsSuperBlock)tmpType.CreateFileSystem(sys.DeviceNumbers, sys.MemoryContext)
                .ReadSuper(tmpType, 0, "", null);
            var restored = checkpoint?.Restore([lower], overlayType, tmpType, sys.DeviceNumbers, sys.MemoryContext);
            var overlay = restored?.SuperBlock ?? (OverlaySuperBlock)overlayType.CreateFileSystem(sys.DeviceNumbers, sys.MemoryContext)
                .ReadSuper(overlayType, 0, "", new OverlayMountOptions { Lower = lower, Upper = upper });
            sys.MountRoot(overlay, new SyscallManager.RootMountOptions { Source = "overlay", FsType = "overlay" });
            return (runtime, sys.CaptureCheckpointMountBaseline(), restored);
        }
        using var image = new MemoryStream();
        var (sourceRuntime, baseline, _) = Runtime();
        using (var source = sourceRuntime)
        using (var scheduler = new KernelScheduler())
        {
            source.Engine.SelectArchitecture(architecture);
            var layout = GuestAddressSpaceLayout.CreateCompat32(new ResourceLimit(8 * 1024 * 1024,
                8 * 1024 * 1024), new byte[24]);
            source.Memory.Layout = architecture == GuestArchitecture.AArch64 ? layout.WithAArch64AddressLimit() : layout;
            int pid = scheduler.AllocateTaskId(); scheduler.SetInitPid(pid);
            var process = new Process(pid, source.Memory, source.Syscalls); scheduler.RegisterProcess(process);
            var task = new FiberTask(pid, process, source.Engine, scheduler) { OwnsCPU = false };
            source.Syscalls.RegisterTaskFileDescriptors(task);
            LinuxFile file;
            if (historical)
            {
                var root = source.Syscalls.RootMount!.Root;
                var directory = new Dentry("folder", null, root, root.SuperBlock);
                Assert.Equal(0, root.Inode!.Mkdir(directory, 493, 0, 0));
                var entry = new Dentry("shared", null, directory, root.SuperBlock);
                Assert.Equal(0, directory.Inode!.Create(entry, 420, 0, 0));
                var historicalParent = new Dentry("folder", directory.Inode, root, root.SuperBlock);
                var historicalFile = new Dentry("shared", entry.Inode, historicalParent, root.SuperBlock);
                file = new LinuxFile(historicalFile, FileFlags.O_RDWR, source.Syscalls.RootMount);
                Assert.Equal(3, file.OpenedInode!.WriteFromHost(task, file, "abc"u8, 0));
            }
            else file = new LinuxFile(source.Syscalls.PathWalk("/shared"), upper ? FileFlags.O_RDWR : FileFlags.O_RDONLY);
            if (upper) Assert.Equal(1, file.OpenedInode!.WriteFromHost(task, file, "a"u8, 0));
            Assert.Equal(7, source.Syscalls.AllocFD(file, 7)); file.Get();
            Assert.Equal(address, source.Memory.Mmap(address, 4096, upper ? Protection.Read | Protection.Write : Protection.Read, MapFlags.Shared | MapFlags.Fixed,
                file, 0, "lower", source.Engine));
            if (upper)
            {
                var alias = historical ? new LinuxFile(file.Dentry, FileFlags.O_RDWR, source.Syscalls.RootMount) :
                    new LinuxFile(source.Syscalls.PathWalk("/shared"), FileFlags.O_RDWR);
                Assert.Equal(8, source.Syscalls.AllocFD(alias, 8)); alias.Get();
                Assert.Equal(0x20000UL, source.Memory.Mmap(0x20000, 4096, Protection.Read | Protection.Write,
                    MapFlags.Shared | MapFlags.Fixed, alias, 0, "upper alias", source.Engine));
                Assert.True(source.Engine.CopyToUser(address + 1, "b"u8.ToArray()));
            }
            var bytes = new byte[3]; Assert.True(source.Engine.CopyFromUser(address, bytes)); Assert.Equal("abc"u8.ToArray(), bytes);
            if (pinned)
            {
                var root = source.Syscalls.RootMount!.Root;
                Dentry replacementParent = root;
                if (historical)
                {
                    Assert.Equal(0, root.Inode!.Rename("folder", root.Inode, "moved"));
                    replacementParent = new Dentry("folder", null, root, root.SuperBlock);
                    Assert.Equal(0, root.Inode.Mkdir(replacementParent, 493, 0, 0));
                }
                else Assert.Equal(0, root.Inode!.Unlink("shared"));
                var replacement = new Dentry("shared", null, replacementParent, root.SuperBlock);
                Assert.Equal(0, replacementParent.Inode!.Create(replacement, 420, 0, 0));
                using var replacementFile = new LinuxFile(replacement, FileFlags.O_RDWR, source.Syscalls.RootMount);
                Assert.Equal(3, replacementFile.OpenedInode!.WriteFromHost(task, replacementFile, "new"u8, 0));
            }
            GuestProcessGraphCheckpoint.Capture(source, scheduler,
                f => f.TryGetGuestPath(out var path) ? path : throw new InvalidOperationException(), baseline).Write(image);
            if (!upper)
            {
                Assert.Equal(0, source.Memory.Mprotect(address, 4096, Protection.Read | Protection.Write, source.Engine, out _));
                Assert.Throws<NotSupportedException>(() => GuestProcessGraphCheckpoint.Capture(source, scheduler,
                    f => f.TryGetGuestPath(out var path) ? path : throw new InvalidOperationException(), baseline));
            }
        }
        image.Position = 0; var snapshot = GuestProcessGraphSnapshot.Read(image);
        var (targetRuntime, targetBaseline, overlayRestore) = Runtime(snapshot.RootOverlay);
        using var target = targetRuntime; using var stagedOverlay = overlayRestore; using var resumed = new KernelScheduler();
        using var restored = GuestProcessGraphCheckpoint.RestoreInto(snapshot, target,
            resumed, target.Syscalls.ResolveFileSnapshotPath, targetBaseline, stagedOverlay);
        var restoredTask = Assert.Single(restored.Tasks);
        var area = restoredTask.Process.Mem.FindVmArea(address)!;
        Assert.IsType<OverlayInode>(area.LogicalInode);
        if (upper) Assert.IsType<TmpfsInode>(area.BackingInode);
        else { Assert.IsType<LayerInode>(area.BackingInode); Assert.Null(((OverlayInode)area.LogicalInode!).UpperInode); }
        var result = new byte[3]; Assert.True(restoredTask.CPU.CopyFromUser(address, result)); Assert.Equal("abc"u8.ToArray(), result);
        Assert.Equal(0, restoredTask.Process.Mem.Mprotect(address, 4096, Protection.Read | Protection.Exec, restoredTask.CPU, out _));
        Assert.True(restoredTask.CPU.CopyFromUser(address, result)); Assert.Equal("abc"u8.ToArray(), result);
        if (upper)
        {
            Assert.Equal(0, restoredTask.Process.Mem.Mprotect(address, 4096, Protection.Read | Protection.Write, restoredTask.CPU, out _));
            Assert.True(restoredTask.CPU.CopyToUser(address + 1, "z"u8.ToArray()));
            var opened = target.Syscalls.GetFD(7, restoredTask)!;
            var alias = target.Syscalls.GetFD(8, restoredTask)!;
            Assert.Same(opened.OpenedInode, alias.OpenedInode);
            Assert.True(restoredTask.CPU.CopyFromUser(0x20000, result));
            Assert.Equal("azc"u8.ToArray(), result);
            Assert.Equal(3, opened.OpenedInode!.ReadToHost(restoredTask, opened, result, 0));
            Assert.Equal("azc"u8.ToArray(), result);
            if (pinned)
            {
                using var replacement = new LinuxFile(target.Syscalls.PathWalk(historical ? "/folder/shared" : "/shared"), FileFlags.O_RDONLY);
                Assert.Equal(3, replacement.OpenedInode!.ReadToHost(restoredTask, replacement, result, 0));
                Assert.Equal("new"u8.ToArray(), result);
            }
        }
    }

    [Fact]
    public void ProcessGraphRestoresMountedFileAndUnixPathBinding()
    {
        using var image = new MemoryStream();
        var (sourceRuntime, sourceBaseline) = CreateRuntime();
        using (var source = sourceRuntime)
        using (var scheduler = new KernelScheduler())
        {
            var sys = source.Syscalls;
            var root = sys.RootMount!;
            var mount = AttachTmpfs(sys, root, root.Root.Inode!.Lookup("mnt")!);
            var alias = mount.Clone();
            alias.FsType = "none";
            sys.RegisterMount(alias, mount, Mkdir(mount.Root, "alias"));
            var node = new Dentry(FsName.FromString("data"), null, mount.Root, mount.SB);
            Assert.Equal(0, mount.Root.Inode!.Create(node, 420, 0, 0));
            Assert.Equal(4, node.Inode!.WriteFromHost(null, null!, "abcd"u8, 0));
            var pathname = new Dentry(FsName.FromString("socket"), null, mount.Root, mount.SB);
            Assert.Equal(0, mount.Root.Inode.Mknod(pathname, 0x1ed, 0, 0, InodeType.Socket, 0));
            var listener = new UnixSocketInode(0, sys.MemfdSuperBlock, System.Net.Sockets.SocketType.Stream, scheduler);
            listener.SetLocalSunPathRaw("/mnt/socket"u8.ToArray());
            Assert.True(sys.TryBindUnixPathSocket(pathname.Inode!, listener));
            listener.SetReleaseUnbindCallback(sys.UnbindUnixSocket);
            Assert.Equal(0, listener.Listen(4, new UnixCredentials(1, 2, 3)));

            source.Engine.SelectArchitecture(GuestArchitecture.I386);
            source.Memory.Layout = GuestAddressSpaceLayout.CreateCompat32(
                new ResourceLimit(8 * 1024 * 1024, 8 * 1024 * 1024), new byte[24]);
            int pid = scheduler.AllocateTaskId();
            scheduler.SetInitPid(pid);
            var process = new Process(pid, source.Memory, sys);
            scheduler.RegisterProcess(process);
            var main = new FiberTask(pid, process, source.Engine, scheduler) { OwnsCPU = false };
            process.AccumulateChildrenCpuTime(new CpuTimeSnapshot(13000, 17000));
            process.AccumulateExitedThreadCpuTime(new CpuTimeSnapshot(19000, 23000));
            sys.RegisterTaskFileDescriptors(main);
            sys.UpdateCurrentWorkingDirectory(new PathLocation(mount.Root, mount), "checkpoint test");
            Assert.Equal(7, sys.AllocFD(new LinuxFile(new PathLocation(node, alias), FileFlags.O_RDWR) { Position = 2 }, 7));
            var locks = node.Inode!.GetOrCreateFileLockState();
            Assert.Equal(0, locks.SetLockAsync(process, pid, FileLockState.F_WRLCK, 0, 3, blocking: false, main).Result);
            var socketFile = new LinuxFile(new Dentry("socket", listener, null, sys.MemfdSuperBlock), FileFlags.O_RDWR, sys.AnonMount);
            Assert.Equal(8, sys.AllocFD(socketFile, 8));
            var state = GuestProcessGraphCheckpoint.Capture(source, scheduler,
                file => file.TryGetGuestPath(out var name) ? name : throw new InvalidOperationException("Descriptor has no path."), sourceBaseline);
            state.Write(image);
        }

        var (targetRuntime, targetBaseline) = CreateRuntime();
        using var target = targetRuntime;
        using var resumed = new KernelScheduler();
        image.Position = 0;
        using var restored = GuestProcessGraphCheckpoint.RestoreInto(GuestProcessGraphSnapshot.Read(image),
            target, resumed, target.Syscalls.ResolveFileSnapshotPath, targetBaseline);
        var restoredProcess = Assert.Single(restored.Tasks).Process;
        Assert.Equal(13000, restoredProcess.ChildrenUserCpuTimeNs);
        Assert.Equal(17000, restoredProcess.ChildrenSystemCpuTimeNs);
        Assert.Equal(19000, restoredProcess.ExitedThreadsUserCpuTimeNs);
        Assert.Equal(23000, restoredProcess.ExitedThreadsSystemCpuTimeNs);
        var file = target.Syscalls.FDs[7];
        Assert.Equal(2, file.Position);
        Assert.Same(target.Syscalls.PathWalk("/mnt/alias/data").Mount, file.Mount);
        var bytes = new byte[2];
        Assert.Equal(2, file.OpenedInode!.ReadToHost(null, file, bytes, file.Position));
        Assert.Equal("cd"u8.ToArray(), bytes);
        Assert.True(file.OpenedInode.GetOrCreateFileLockState().GetLock(new object(), FileLockState.F_RDLCK, 0, 3).HasConflict);
        var bound = target.Syscalls.PathWalk("/mnt/socket").Dentry!.Inode!;
        Assert.Same(target.Syscalls.FDs[8].OpenedInode, target.Syscalls.LookupUnixPathSocket(bound));
        Assert.Same(target.Syscalls.PathWalk("/mnt").Mount, target.Syscalls.CurrentWorkingDirectory.Mount);
    }

    [Fact]
    public void RestoresDeviceTreeAdditionsAndRollsThemBackIfAMountFails()
    {
        var (sourceRuntime, _) = CreateRuntime();
        using var source = sourceRuntime;
        using var scheduler = new KernelScheduler();
        source.Syscalls.MountStandardDev();
        var baseline = source.Syscalls.CaptureCheckpointMountBaseline();
        source.Syscalls.PtyManager.BindScheduler(scheduler);
        var releasedPty = source.Syscalls.PtyManager.AllocatePty()!;
        source.Syscalls.PtyManager.ReleasePty(releasedPty.Index);
        var dev = source.Syscalls.PathWalk("/dev");
        var sockets = Mkdir(dev.Dentry!, "socket");
        var path = new Dentry("checkpoint", null, sockets, dev.Mount!.SB);
        Assert.Equal(0, sockets.Inode!.Mknod(path, 0x1c0, 0, 0, InodeType.Socket, 0));
        var snapshot = source.Syscalls.CaptureCheckpointDynamicMounts(baseline);
        Assert.Equal(1, snapshot.PtyAllocator!.NextIndex);
        var devRecord = Assert.Single(snapshot.BootstrapMounts);
        Assert.True(snapshot.TryGetCheckpointMountId(dev.Mount, out int id));
        Assert.Equal(devRecord.Id, id);

        var (targetRuntime, _) = CreateRuntime();
        using var target = targetRuntime;
        target.Syscalls.MountStandardDev();
        var targetBaseline = target.Syscalls.CaptureCheckpointMountBaseline();
        var originalDevice = target.Syscalls.PathWalk("/dev/null").Dentry!.Inode;
        snapshot.Mounts.Add(new CheckpointDynamicMount { Id = id + 1, ParentBaselinePath = "/dev"u8.ToArray(),
            MountPoint = ["nonexistent"u8.ToArray()] });
        Assert.Throws<InvalidDataException>(() => target.Syscalls.RestoreCheckpointDynamicMounts(targetBaseline, snapshot));
        Assert.False(target.Syscalls.PathWalk("/dev/socket").IsValid);
        Assert.Same(originalDevice, target.Syscalls.PathWalk("/dev/null").Dentry!.Inode);
        Assert.Equal(0, target.Syscalls.PtyManager.CaptureEmptyCheckpoint().NextIndex);

        snapshot.Mounts.Clear();
        using var restored = target.Syscalls.RestoreCheckpointDynamicMounts(targetBaseline, snapshot);
        Assert.Same(restored.BootstrapInodes[id][path.Inode!.Ino],
            target.Syscalls.PathWalk("/dev/socket/checkpoint").Dentry!.Inode);
        Assert.Same(originalDevice, target.Syscalls.PathWalk("/dev/null").Dentry!.Inode);
        Assert.Equal(1, target.Syscalls.PtyManager.CaptureEmptyCheckpoint().NextIndex);
    }
}
