using System.Net;
using System.Net.Sockets;
using Fiberish.Core.Net;
using Fiberish.Native;
using Fiberish.Syscalls;
using Fiberish.Tests.Syscalls;
using Fiberish.VFS;
using Xunit;

namespace Fiberish.Tests.VFS;

public sealed class NetstackExternalLossCheckpointTests
{
    [Fact]
    public async Task PendingNonblockingConnectRestoresAsUnconnectedLossWithoutReconnecting()
    {
        using var source = new SyscallTestEnv();
        var ns = source.Sm.GetOrCreatePrivateNetNamespace();
        var inode = new NetstackSocketInode(123, source.Sm.MemfdSuperBlock, ns, SocketType.Stream);
        using var file = new LinuxFile(new Dentry("pending", inode, null, inode.SuperBlock),
            FileFlags.O_RDWR | FileFlags.O_NONBLOCK, source.Sm.AnonMount);
        const ushort port = 45678;
        Assert.True(ns.TryReserveTcpPort(port));
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var bridgeType = typeof(NetstackSocketInode).Assembly.GetType("Fiberish.Core.Net.PrivateEgressStream")!;
        var hostSocket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var remote = new IPEndPoint(IPAddress.Parse("203.0.113.10"), 443);
        var bridge = Activator.CreateInstance(bridgeType, flags, null, [hostSocket, remote, remote], null)!;
        typeof(NetstackSocketInode).GetField("_egressStream", flags)!.SetValue(inode, bridge);
        typeof(NetstackSocketInode).GetField("_boundEndPoint", flags)!.SetValue(inode, new IPEndPoint(IPAddress.Any, port));
        typeof(NetstackSocketInode).GetField("_reservedTcpPort", flags)!.SetValue(inode, port);
        file.Flags &= ~FileFlags.O_NONBLOCK;
        Assert.Throws<NotSupportedException>(() => inode.CaptureLostExternalStreamCheckpoint(file, true));
        file.Flags |= FileFlags.O_NONBLOCK;
        // A host callback publishes its settled marker before its terminal state;
        // neither that intermediate state nor a settled failure is a pending connect.
        var settled = bridgeType.GetField("_connectSettled", flags)!;
        var connectState = bridgeType.GetField("_connectState", flags)!;
        settled.SetValue(bridge, 1);
        Assert.False((bool)bridgeType.GetProperty("IsConnectPending")!.GetValue(bridge)!);
        Assert.False((bool)bridgeType.GetProperty("IsConnectSettled")!.GetValue(bridge)!);
        Assert.Throws<NotSupportedException>(() => inode.CaptureLostExternalStreamCheckpoint(file, true));
        settled.SetValue(bridge, 2);
        connectState.SetValue(bridge, 2);
        Assert.Throws<NotSupportedException>(() => inode.CaptureLostExternalStreamCheckpoint(file, true));
        connectState.SetValue(bridge, 0); settled.SetValue(bridge, 0);
        var capture = new FileGraphCaptureContext(_ => throw new InvalidOperationException(), syscalls: source.Sm, allowExternalTcpLoss: true);
        var id = capture.Capture(file); var image = capture.Snapshot;
        Assert.True(image.LostExternalStreams[id].PendingConnect);
        Assert.Equal("fiberish.private-socket.pending-tcp-loss.v1", image.Descriptions.Single(d => d.Id == id).Kind);
        using var target = new SyscallTestEnv(); _ = target.Sm.GetOrCreatePrivateNetNamespace();
        using var graph = new FileGraphRestoreContext(image, _ => throw new InvalidOperationException(), target.Sm,
            target.Scheduler, allowExternalTcpLoss: true);
        using var restoredFile = graph.GetOwnedReference(id); graph.RestoreFileState();
        var restored = Assert.IsType<NetstackSocketInode>(restoredFile.OpenedInode);
        Assert.Equal(-(int)Errno.ENOTCONN, restored.GetPeerName(restoredFile, target.Task).Rc);
        Assert.Equal(-(int)Errno.ECONNRESET, await restored.ConnectAsync(restoredFile, target.Task, remote));
        var poll = restored.Poll(restoredFile, PollEvents.POLLIN | PollEvents.POLLOUT);
        Assert.True((poll & (PollEvents.POLLERR | PollEvents.POLLHUP)) == (PollEvents.POLLERR | PollEvents.POLLHUP));
        var error = new byte[4];
        Assert.Equal(0, restored.GetSocketOption(restoredFile, target.Task, LinuxConstants.SOL_SOCKET, LinuxConstants.SO_ERROR, error, out _));
        Assert.Equal((int)Errno.ECONNRESET, BitConverter.ToInt32(error));
        Assert.Equal(0, restored.GetSocketOption(restoredFile, target.Task, LinuxConstants.SOL_SOCKET, LinuxConstants.SO_ERROR, error, out _));
        Assert.Equal(0, BitConverter.ToInt32(error));
        Assert.Equal(0, await restored.RecvAsync(restoredFile, target.Task, new byte[1], 0));
        Assert.Equal(-(int)Errno.EPIPE, await restored.SendAsync(restoredFile, target.Task, new byte[1], LinuxConstants.MSG_NOSIGNAL));
    }

    [Fact]
    public async Task EpollEdgeWatchReattachesToLostStreamAndReportsReset()
    {
        using var host = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        host.Bind(new IPEndPoint(IPAddress.Loopback, 0)); host.Listen(1);
        using var source = new SyscallTestEnv();
        var ns = source.Sm.GetOrCreatePrivateNetNamespace();
        ns.EgressPolicy.EndpointResolver = (_, _) => (IPEndPoint)host.LocalEndPoint!;
        ns.EgressPolicy.AllowHostLoopbackEndpoints = true;
        var socket = new NetstackSocketInode(123, source.Sm.MemfdSuperBlock, ns, SocketType.Stream);
        using var socketFile = new LinuxFile(new Dentry("socket", socket, null, socket.SuperBlock),
            FileFlags.O_RDWR | FileFlags.O_NONBLOCK, source.Sm.AnonMount);
        var rc = await socket.ConnectAsync(socketFile, source.Task, new IPEndPoint(IPAddress.Parse("203.0.113.10"), 443));
        Assert.True(rc is 0 or -(int)Errno.EINPROGRESS);
        using var peer = await host.AcceptAsync();
        for (var i = 0; i < 1000 && (socket.Poll(socketFile, PollEvents.POLLOUT) & PollEvents.POLLOUT) == 0; i++) await Task.Delay(1);
        var epoll = new EpollInode(0, source.Sm.MemfdSuperBlock, source.Scheduler);
        using var epollFile = new LinuxFile(new Dentry("epoll", epoll, null, source.Sm.MemfdSuperBlock),
            FileFlags.O_RDWR, source.Sm.AnonMount);
        Assert.Equal(0, epoll.Ctl(source.Task, LinuxConstants.EPOLL_CTL_ADD, 7, socketFile,
            LinuxConstants.EPOLLIN | LinuxConstants.EPOLLET, 1234));
        var capture = new FileGraphCaptureContext(_ => throw new InvalidOperationException(), syscalls: source.Sm,
            allowExternalTcpLoss: true);
        var epollId = capture.Capture(epollFile);
        var socketId = capture.Capture(socketFile);
        using (var unsupported = ((ITaskWaitSource)socket).RegisterWaitHandle(socketFile, source.Task, () => { }, PollEvents.POLLIN)!)
            Assert.Throws<NotSupportedException>(() => capture.Snapshot);
        IDisposable pollRegistration;
        using (EpollCheckpointRegistrations.PollRegistrationScope(source.Task))
            pollRegistration = ((ITaskWaitSource)socket).RegisterWaitHandle(socketFile, source.Task, () => { }, PollEvents.POLLIN)!;
        Assert.Throws<NotSupportedException>(() => capture.Snapshot);
        capture.AllowPollWait(source.Task);
        var image = capture.Snapshot;
        pollRegistration.Dispose();
        using var target = new SyscallTestEnv();
        _ = target.Sm.GetOrCreatePrivateNetNamespace();
        using var restored = new FileGraphRestoreContext(image, _ => throw new InvalidOperationException(), target.Sm,
            target.Scheduler, allowExternalTcpLoss: true);
        using var targetEpollFile = restored.GetOwnedReference(epollId);
        using var targetSocketFile = restored.GetOwnedReference(socketId);
        restored.RestoreFileState();
        var targetEpoll = Assert.IsType<EpollInode>(targetEpollFile.OpenedInode);
        var targetSocket = Assert.IsType<NetstackSocketInode>(targetSocketFile.OpenedInode);
        Assert.True((targetSocket.Poll(targetSocketFile, PollEvents.POLLIN) & PollEvents.POLLHUP) != 0);
        var events = new byte[12];
        Assert.Equal(1, targetEpoll.TryHarvestNow(events, 1));
        var flags = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(events);
        Assert.True((flags & LinuxConstants.EPOLLHUP) != 0);
        Assert.True((flags & LinuxConstants.EPOLLERR) != 0);
        Assert.Equal(1234UL, System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(events.AsSpan(4)));
        Assert.Equal(0, targetEpoll.TryHarvestNow(events, 1));
        var error = new byte[4];
        Assert.Equal(0, targetSocket.GetSocketOption(targetSocketFile, target.Task, LinuxConstants.SOL_SOCKET,
            LinuxConstants.SO_ERROR, error, out _));
        Assert.Equal((int)Errno.ECONNRESET, BitConverter.ToInt32(error));
        Assert.Equal(-(int)Errno.EPIPE, await targetSocket.SendAsync(targetSocketFile, target.Task, new byte[1], LinuxConstants.MSG_NOSIGNAL));
        Assert.True(peer.Connected); // Capture does not disconnect the source.
    }

    [Fact]
    public async Task CaptureDoesNotConsumeHostDataOrDisconnectSource()
    {
        using var host = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        host.Bind(new IPEndPoint(IPAddress.Loopback, 0)); host.Listen(1);
        using var env = new SyscallTestEnv();
        using var source = LoopbackNetNamespace.Create(0x0A580002, 24);
        source.EgressPolicy.EndpointResolver = (_, _) => (IPEndPoint)host.LocalEndPoint!;
        source.EgressPolicy.AllowHostLoopbackEndpoints = true;
        var inode = new NetstackSocketInode(123, env.Sm.MemfdSuperBlock, source, SocketType.Stream);
        using var file = new LinuxFile(new Dentry("source", inode, null, inode.SuperBlock), FileFlags.O_RDWR | FileFlags.O_NONBLOCK, null);
        var rc = await inode.ConnectAsync(file, env.Task, new IPEndPoint(IPAddress.Parse("203.0.113.10"), 443));
        Assert.True(rc is 0 or -(int)Errno.EINPROGRESS);
        using var accepted = await host.AcceptAsync();
        for (var i = 0; i < 1000 && (inode.Poll(file, PollEvents.POLLOUT) & PollEvents.POLLOUT) == 0; i++) await Task.Delay(1);
        accepted.Send("kept"u8);
        var rejected = Assert.Throws<NotSupportedException>(() => inode.CaptureLostExternalStreamCheckpoint(file, false));
        Assert.Contains("admitted=False", rejected.Message);
        Assert.Contains("egressPresent=True", rejected.Message);
        Assert.DoesNotContain("203.0.113.10", rejected.Message);
        var state = inode.CaptureLostExternalStreamCheckpoint(file, true);
        Assert.Equal("203.0.113.10", state.RemoteAddress);
        var buffer = new byte[4]; var read = -(int)Errno.EAGAIN;
        for (var i = 0; i < 1000 && read == -(int)Errno.EAGAIN; i++)
        {
            read = await inode.RecvAsync(file, env.Task, buffer, LinuxConstants.MSG_DONTWAIT);
            if (read == -(int)Errno.EAGAIN) await Task.Delay(1);
        }
        Assert.Equal(4, read); Assert.Equal("kept"u8.ToArray(), buffer);
    }

    [Fact]
    public void LossRequiresAdmissionAndRestoresResetWithoutHostConnection()
    {
        using var env = new SyscallTestEnv();
        using var source = LoopbackNetNamespace.Create(0x0A580002, 24);
        using var target = LoopbackNetNamespace.Create(0x0A580002, 24);
        var idle = new NetstackSocketInode(123, env.Sm.MemfdSuperBlock, source, SocketType.Stream);
        using var idleFile = new LinuxFile(new Dentry("idle", idle, null, idle.SuperBlock), FileFlags.O_RDWR, null);
        var state = new NetstackLostExternalStreamCheckpoint { Options = idle.CaptureIdleCheckpoint(idleFile),
            LocalAddress = "10.88.0.2", LocalPort = 49153, RemoteAddress = "8.8.8.8", RemotePort = 853 };
        Assert.Throws<InvalidDataException>(() => NetstackSocketInode.RestoreLostExternalStreamCheckpoint(env.Sm.MemfdSuperBlock, target, state, false));
        var inode = NetstackSocketInode.RestoreLostExternalStreamCheckpoint(env.Sm.MemfdSuperBlock, target, state, true);
        using var file = new LinuxFile(new Dentry("lost", inode, null, inode.SuperBlock), FileFlags.O_RDWR, null);
        Assert.Equal(new IPEndPoint(IPAddress.Parse("10.88.0.2"), 49153), inode.LocalEndPoint);
        Assert.Equal(new IPEndPoint(IPAddress.Parse("8.8.8.8"), 853), inode.RemoteEndPoint);
        var requested = (short)(PollEvents.POLLIN | PollEvents.POLLOUT | PollEvents.POLLRDHUP);
        var poll = inode.Poll(file, requested);
        Assert.Equal((short)(requested | PollEvents.POLLHUP | PollEvents.POLLERR), poll);
        Assert.Equal(0, inode.RecvAsync(file, env.Task, new byte[4], 0).GetAwaiter().GetResult());
        Assert.Equal(-(int)Errno.EPIPE, inode.SendAsync(file, env.Task, new byte[1], LinuxConstants.MSG_NOSIGNAL).GetAwaiter().GetResult());
        var error = new byte[4];
        Assert.Equal(0, inode.GetSocketOption(file, env.Task, LinuxConstants.SOL_SOCKET, LinuxConstants.SO_ERROR, error, out _));
        Assert.Equal((int)Errno.ECONNRESET, BitConverter.ToInt32(error));
        Assert.Equal(0, inode.GetSocketOption(file, env.Task, LinuxConstants.SOL_SOCKET, LinuxConstants.SO_ERROR, error, out _));
        Assert.Equal(0, BitConverter.ToInt32(error));
        Assert.Equal((short)(requested | PollEvents.POLLHUP), inode.Poll(file, requested));
        Assert.Equal(-(int)Errno.EISCONN, inode.ConnectAsync(file, env.Task, new IPEndPoint(IPAddress.Parse("8.8.8.8"), 853)).GetAwaiter().GetResult());
        Assert.Throws<InvalidDataException>(() => NetstackSocketInode.RestoreLostExternalStreamCheckpoint(env.Sm.MemfdSuperBlock, target, state, true));
    }
}
