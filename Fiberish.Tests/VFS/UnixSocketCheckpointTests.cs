using System.Net.Sockets;
using System.Text.Json;
using Fiberish.Core;
using Fiberish.Syscalls;
using Fiberish.Tests.Syscalls;
using Fiberish.VFS;
using Xunit;

namespace Fiberish.Tests.VFS;

public sealed class UnixSocketCheckpointTests
{
    [Fact]
    public void DaemonAdmissionIsPerSocketRatherThanPerPeerGraph()
    {
        using var env = new SyscallTestEnv();
        var first = new UnixSocketInode(0, env.Sm.MemfdSuperBlock, SocketType.Stream, env.Scheduler);
        var second = new UnixSocketInode(0, env.Sm.MemfdSuperBlock, SocketType.Stream, env.Scheduler);
        first.ConnectPair(second); second.ConnectPair(first);
        first.RejectCheckpointForExternalOwner("daemon");
        second.RejectCheckpointForExternalOwner("daemon");
        var approved = new Dictionary<UnixSocketInode, HashSet<FiberTask>> { [first] = [env.Task] };
        Assert.Throws<NotSupportedException>(() => UnixSocketInode.CaptureGraph([first], approvedDaemonSockets: approved));
        approved[second] = [env.Task];
        var captured = UnixSocketInode.CaptureGraph([first], approvedDaemonSockets: approved);
        Assert.Equal(2, captured.Snapshot.Sockets.Count);
        var restored = UnixSocketInode.RestoreGraph(captured.Snapshot, env.Sm.MemfdSuperBlock, env.Scheduler, env.Sm);
        Assert.Throws<NotSupportedException>(() => UnixSocketInode.CaptureGraph([restored[captured.Ids[first]]]));
        approved[second].Clear();
        Assert.Throws<NotSupportedException>(() => UnixSocketInode.CaptureGraph([first], approvedDaemonSockets: approved));
    }

    [Fact]
    public void DaemonWaiterAdmissionRequiresExactTask()
    {
        using var env = new SyscallTestEnv();
        var queue = new AsyncWaitQueue(env.Scheduler);
        using var registration = queue.RegisterCancelable(() => { }, env.Task);
        Assert.True(queue.HasCheckpointWaitersExcept(null));
        Assert.False(queue.HasCheckpointWaitersExcept(new HashSet<FiberTask> { env.Task }));
        Assert.True(queue.HasCheckpointWaitersExcept(new HashSet<FiberTask>()));
        using var unowned = queue.RegisterCancelable(() => { }, env.Scheduler);
        Assert.True(queue.HasCheckpointWaitersExcept(new HashSet<FiberTask> { env.Task }));
    }
    [Fact]
    public void ExternalListenerRejectsCheckpointFromPendingClient()
    {
        using var source = KernelRuntime.BootstrapBare(false, null, null, initializeVdso: false);
        using var scheduler = new KernelScheduler();
        var listener = new UnixSocketInode(0, source.Syscalls.MemfdSuperBlock, SocketType.Stream, scheduler);
        var client = new UnixSocketInode(0, source.Syscalls.MemfdSuperBlock, SocketType.Stream, scheduler);
        var accepted = new UnixSocketInode(0, source.Syscalls.MemfdSuperBlock, SocketType.Stream, scheduler);
        listener.RejectCheckpointForExternalOwner("test compositor");
        Assert.Equal(0, listener.Listen(4, new UnixCredentials(1, 2, 3)));
        client.ConnectPair(accepted); accepted.ConnectPair(client);
        Assert.Equal(0, listener.EnqueueConnection(accepted));
        var error = Assert.Throws<NotSupportedException>(() => UnixSocketInode.CaptureGraph([client]));
        Assert.Contains("test compositor", error.Message);
    }

    [Theory]
    [InlineData(SocketType.Stream)]
    [InlineData(SocketType.Dgram)]
    [InlineData(SocketType.Seqpacket)]
    public void GraphRestoresPeersQueueOrderCredentialsAndReadiness(SocketType type)
    {
        using var source = KernelRuntime.BootstrapBare(false, null, null, initializeVdso: false);
        using var scheduler = new KernelScheduler();
        var a = new UnixSocketInode(0, source.Syscalls.MemfdSuperBlock, type, scheduler);
        var b = new UnixSocketInode(0, source.Syscalls.MemfdSuperBlock, type, scheduler);
        a.ConnectPair(b); b.ConnectPair(a);
        b.EnqueueMessage(new UnixMessage { Data = [1, 2, 3], SourceSunPathRaw = [0, 9], Credentials = new UnixCredentials(4, 5, 6) });
        b.EnqueueMessage(new UnixMessage { Data = [4, 5], Credentials = new UnixCredentials(7, 8, 9) });
        if (type == SocketType.Stream) Assert.Equal(new byte[] { 1 }, b.DebugTryDequeue(1)!.Data);
        var captured = UnixSocketInode.CaptureGraph([a, b]);
        var snapshot = JsonSerializer.Deserialize<UnixSocketCheckpoint>(JsonSerializer.Serialize(captured.Snapshot))!;
        using var target = KernelRuntime.BootstrapBare(false, null, null, initializeVdso: false);
        using var targetScheduler = new KernelScheduler();
        var restored = UnixSocketInode.RestoreGraph(snapshot, target.Syscalls.MemfdSuperBlock, targetScheduler, target.Syscalls);
        var restoredA = restored[captured.Ids[a]]; var restoredB = restored[captured.Ids[b]];
        Assert.True(restoredA.IsConnected); Assert.True(restoredB.IsConnected);
        Assert.True(restoredB.GetDebugState().ReadWaitSignaled);
        Assert.Equal(type == SocketType.Stream ? new byte[] { 2, 3 } : new byte[] { 1, 2, 3 }, restoredB.DebugTryDequeue(10)!.Data);
        Assert.Equal(new byte[] { 4, 5 }, restoredB.DebugTryDequeue(10)!.Data);
        Assert.Equal(new UnixCredentials(7, 8, 9), snapshot.Sockets.Single(r => r.Id == captured.Ids[b]).Messages.Last().Credentials);
        snapshot.Sockets[0].PeerId = 123456;
        Assert.Throws<InvalidDataException>(() => UnixSocketInode.RestoreGraph(snapshot, target.Syscalls.MemfdSuperBlock, targetScheduler, target.Syscalls));
    }

    [Fact]
    public void ListenerRestoresPendingConnectionsAndAbstractBinding()
    {
        using var source = KernelRuntime.BootstrapBare(false, null, null, initializeVdso: false);
        using var scheduler = new KernelScheduler();
        var listener = new UnixSocketInode(0, source.Syscalls.MemfdSuperBlock, SocketType.Stream, scheduler);
        var client = new UnixSocketInode(0, source.Syscalls.MemfdSuperBlock, SocketType.Stream, scheduler);
        var accepted = new UnixSocketInode(0, source.Syscalls.MemfdSuperBlock, SocketType.Stream, scheduler);
        client.ConnectPair(accepted); accepted.ConnectPair(client);
        Assert.Equal(0, listener.Listen(4, new UnixCredentials(1, 2, 3)));
        Assert.Equal(0, listener.EnqueueConnection(accepted));
        var captured = UnixSocketInode.CaptureGraph([listener, client]);
        var listenerRecord = captured.Snapshot.Sockets.Single(x => x.Id == captured.Ids[listener]);
        listenerRecord.HasBinding = true; listenerRecord.Local = [0, 12, 13];
        using var target = KernelRuntime.BootstrapBare(false, null, null, initializeVdso: false);
        using var targetScheduler = new KernelScheduler();
        var restored = UnixSocketInode.RestoreGraph(captured.Snapshot, target.Syscalls.MemfdSuperBlock, targetScheduler, target.Syscalls);
        var restoredListener = restored[captured.Ids[listener]];
        Assert.Same(restoredListener, target.Syscalls.LookupUnixAbstractSocket("0C0D"));
        Assert.True(restoredListener.GetDebugState().ReadWaitSignaled);
        var roundTrip = UnixSocketInode.CaptureGraph([restoredListener, restored[captured.Ids[client]]]);
        Assert.Single(roundTrip.Snapshot.Sockets.Single(x => x.Id == roundTrip.Ids[restoredListener]).Pending);
        Assert.Equal(new UnixCredentials(1, 2, 3), restoredListener.GetPeerCredentials());
    }

    [Fact]
    public void PathBindingRequiresReachableExactInode()
    {
        using var source = KernelRuntime.BootstrapBare(false, null, null, initializeVdso: false);
        using var scheduler = new KernelScheduler();
        var type = FileSystemRegistry.Get("tmpfs")!;
        var sb = type.CreateFileSystem(source.Syscalls.DeviceNumbers, source.Syscalls.MemoryContext).ReadSuper(type, 0, "", null);
        source.Syscalls.MountRoot(sb, new Fiberish.Syscalls.SyscallManager.RootMountOptions { Source = "tmpfs", FsType = "tmpfs" });
        var dentry = new Dentry(FsName.FromString("socket"), null, sb.Root, sb);
        Assert.Equal(0, sb.Root.Inode!.Mknod(dentry, 0x1ed, 0, 0, InodeType.Socket, 0));
        var socket = new UnixSocketInode(0, source.Syscalls.MemfdSuperBlock, SocketType.Stream, scheduler);
        Assert.True(source.Syscalls.TryBindUnixPathSocket(dentry.Inode!, socket));
        socket.SetReleaseUnbindCallback(source.Syscalls.UnbindUnixSocket);
        socket.SetLocalSunPathRaw("/socket"u8.ToArray());
        Assert.True(socket.TryGetCheckpointPathBinding(source.Syscalls, "/socket"u8, out var inode));
        Assert.Same(dentry.Inode, inode);
        Assert.False(socket.TryGetCheckpointPathBinding(source.Syscalls, "socket"u8, out _));
        var captured = UnixSocketInode.CaptureGraph([socket], s =>
            s.TryGetCheckpointPathBinding(source.Syscalls, "/socket"u8, out _) ? 11 : 0);
        Assert.Equal(11, captured.Snapshot.Sockets.Single().PathInodeId);
        using var target = KernelRuntime.BootstrapBare(false, null, null, initializeVdso: false);
        using var targetScheduler = new KernelScheduler();
        var targetSb = type.CreateFileSystem(target.Syscalls.DeviceNumbers, target.Syscalls.MemoryContext).ReadSuper(type, 0, "", null);
        target.Syscalls.MountRoot(targetSb, new Fiberish.Syscalls.SyscallManager.RootMountOptions { Source = "tmpfs", FsType = "tmpfs" });
        var targetPath = new Dentry(FsName.FromString("socket"), null, targetSb.Root, targetSb);
        Assert.Equal(0, targetSb.Root.Inode!.Mknod(targetPath, 0x1ed, 0, 0, InodeType.Socket, 0));
        var restored = UnixSocketInode.RestoreGraph(captured.Snapshot, target.Syscalls.MemfdSuperBlock, targetScheduler, target.Syscalls,
            id => id == 11 ? targetPath.Inode : null);
        Assert.Same(restored[captured.Ids[socket]], target.Syscalls.LookupUnixPathSocket(targetPath.Inode!));
        Assert.Equal(0, sb.Root.Inode.Unlink("socket"u8));
        Assert.False(socket.TryGetCheckpointPathBinding(source.Syscalls, "/socket"u8, out _));
        Assert.Throws<NotSupportedException>(() => UnixSocketInode.CaptureGraph([socket], _ => 0));
    }

    [Fact]
    public async Task OverlayUpperPathBindingRestoresAndAcceptsFreshConnection()
    {
        using var source = KernelRuntime.BootstrapBare(false, null, null, initializeVdso: false);
        using var scheduler = new KernelScheduler();
        var layerType = FileSystemRegistry.Get("layerfs")!; var tmpType = FileSystemRegistry.Get("tmpfs")!;
        var overlayType = FileSystemRegistry.Get("overlay")!; var index = new LayerIndex();
        var lower = (LayerSuperBlock)layerType.CreateFileSystem(source.Syscalls.DeviceNumbers, source.Syscalls.MemoryContext)
            .ReadSuper(layerType, 0, "", new LayerMountOptions { Index = index });
        var upper = tmpType.CreateFileSystem(source.Syscalls.DeviceNumbers, source.Syscalls.MemoryContext).ReadSuper(tmpType, 0, "", null);
        var overlay = (OverlaySuperBlock)overlayType.CreateFileSystem(source.Syscalls.DeviceNumbers, source.Syscalls.MemoryContext)
            .ReadSuper(overlayType, 0, "", new OverlayMountOptions { Lower = lower, Upper = upper });
        source.Syscalls.MountRoot(overlay, new SyscallManager.RootMountOptions { Source = "overlay", FsType = "overlay" });
        var path = new Dentry("socket", null, overlay.Root, overlay);
        Assert.Equal(0, overlay.Root.Inode!.Mknod(path, 0x1ff, 0, 0, InodeType.Socket, 0));
        var listener = new UnixSocketInode(0, source.Syscalls.MemfdSuperBlock, SocketType.Stream, scheduler);
        listener.SetLocalSunPathRaw("/socket"u8.ToArray());
        Assert.True(source.Syscalls.TryBindUnixPathSocket(path.Inode!, listener)); listener.SetReleaseUnbindCallback(source.Syscalls.UnbindUnixSocket);
        Assert.Equal(0, listener.Listen(4, new UnixCredentials(1, 2, 3)));
        using var listenerFile = new LinuxFile(new Dentry("listener", listener, null, source.Syscalls.MemfdSuperBlock), FileFlags.O_RDWR, source.Syscalls.AnonMount);
        var checkpoint = OverlayCheckpoint.Capture(overlay);
        var capture = new FileGraphCaptureContext(_ => throw new InvalidOperationException(), syscalls: source.Syscalls, rootOverlay: checkpoint);
        int id = capture.Capture(listenerFile);
        var image = JsonSerializer.Deserialize<FileGraphSnapshot>(JsonSerializer.Serialize(capture.Snapshot))!;
        Assert.Single(image.UnixOverlaySocketPaths); Assert.Empty(image.UnixSocketPaths);
        Assert.True(image.FeatureVersionOffset >= 524288);
        using var target = KernelRuntime.BootstrapBare(false, null, null, initializeVdso: false);
        using var targetScheduler = new KernelScheduler();
        var targetLower = (LayerSuperBlock)layerType.CreateFileSystem(target.Syscalls.DeviceNumbers, target.Syscalls.MemoryContext)
            .ReadSuper(layerType, 0, "", new LayerMountOptions { Index = index });
        using var staged = checkpoint.Restore([targetLower], overlayType, tmpType, target.Syscalls.DeviceNumbers, target.Syscalls.MemoryContext);
        target.Syscalls.MountRoot(staged.SuperBlock, new SyscallManager.RootMountOptions { Source = "overlay", FsType = "overlay" });
        int pid = targetScheduler.AllocateTaskId(); targetScheduler.SetInitPid(pid);
        var process = new Process(pid, target.Memory, target.Syscalls); targetScheduler.RegisterProcess(process);
        var task = new FiberTask(pid, process, target.Engine, targetScheduler) { OwnsCPU = false };
        target.Syscalls.RegisterEngine(task.CPU);
        target.Engine.CurrentSyscallManager = target.Syscalls;
        var savedSocket = image.UnixOverlaySocketPaths.Values.Single();
        var savedId = savedSocket.UpperInodeId;
        savedSocket.UpperInodeId = ulong.MaxValue;
        Assert.Throws<InvalidDataException>(() => new FileGraphRestoreContext(image, _ => default, target.Syscalls, targetScheduler, rootOverlay: staged));
        savedSocket.UpperInodeId = savedId;
        savedSocket.GuestPath = "/renamed"u8.ToArray();
        Assert.Throws<InvalidDataException>(() => new FileGraphRestoreContext(image, _ => default, target.Syscalls, targetScheduler, rootOverlay: staged));
        savedSocket.GuestPath = "/socket"u8.ToArray();
        using (var graph = new FileGraphRestoreContext(image, _ => default, target.Syscalls, targetScheduler, rootOverlay: staged))
        using (var restoredFile = graph.GetOwnedReference(id))
        {
            var restoredListener = Assert.IsType<UnixSocketInode>(restoredFile.OpenedInode);
            Assert.Same(restoredListener, target.Syscalls.LookupUnixPathSocket(target.Syscalls.PathWalk("/socket").Dentry!.Inode!));
            var client = new UnixSocketInode(0, target.Syscalls.MemfdSuperBlock, SocketType.Stream, targetScheduler);
            using var clientFile = new LinuxFile(new Dentry("client", client, null, target.Syscalls.MemfdSuperBlock), FileFlags.O_RDWR, target.Syscalls.AnonMount);
            var address = new UnixSockaddrInfo { SunPathRaw = "/socket"u8.ToArray(), PathBytes = "/socket"u8.ToArray(), IsAbstract = false };
            Assert.Equal(0, await client.ConnectAsync(clientFile, task, address));
            var accepted = await restoredListener.AcceptAsync(restoredFile, task, 0);
            Assert.Equal(0, accepted.Rc); Assert.NotNull(accepted.Inode);
            using var acceptedFile = new LinuxFile(new Dentry("accepted", accepted.Inode, null, target.Syscalls.MemfdSuperBlock), FileFlags.O_RDWR, target.Syscalls.AnonMount);
            Assert.Equal(4, await client.SendAsync(clientFile, task, "ping"u8.ToArray(), 0));
            var buffer = new byte[4]; Assert.Equal(4, await accepted.Inode!.RecvAsync(acceptedFile, task, buffer, 0)); Assert.Equal("ping"u8.ToArray(), buffer);
        }
        Assert.Equal(0, staged.SuperBlock.Root.Inode!.Unlink("socket"));
        var replacement = new Dentry("socket", null, staged.SuperBlock.Root, staged.SuperBlock);
        Assert.Equal(0, staged.SuperBlock.Root.Inode.Mknod(replacement, 0x1ff, 0, 0, InodeType.Socket, 0));
        Assert.Throws<InvalidDataException>(() => new FileGraphRestoreContext(image, _ => default, target.Syscalls, targetScheduler, rootOverlay: staged));
        Assert.Equal(0, overlay.Root.Inode.Unlink("socket"));
        var changed = new FileGraphCaptureContext(_ => throw new InvalidOperationException(), syscalls: source.Syscalls, rootOverlay: checkpoint);
        changed.Capture(listenerFile);
        Assert.Throws<NotSupportedException>(() => changed.Snapshot);
    }

    [Fact]
    public void GraphRejectsQueuedRights()
    {
        using var source = KernelRuntime.BootstrapBare(false, null, null, initializeVdso: false);
        using var scheduler = new KernelScheduler();
        var socket = new UnixSocketInode(0, source.Syscalls.MemfdSuperBlock, SocketType.Dgram, scheduler);
        var file = new LinuxFile(source.Syscalls.MemfdSuperBlock.Root, FileFlags.O_RDONLY, source.Syscalls.AnonMount);
        socket.EnqueueMessage(new UnixMessage { Data = [1], Fds = [file] });
        Assert.Throws<NotSupportedException>(() => UnixSocketInode.CaptureGraph([socket]));
        file.Close();
    }
}
