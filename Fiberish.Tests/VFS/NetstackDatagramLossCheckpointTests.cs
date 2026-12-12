using System.Net;
using System.Net.Sockets;
using Fiberish.Core.Net;
using Fiberish.Native;
using Fiberish.Syscalls;
using Fiberish.Tests.Syscalls;
using Fiberish.VFS;
using Xunit;

namespace Fiberish.Tests.VFS;

public sealed class NetstackDatagramLossCheckpointTests
{
    [Fact]
    public async Task LostExternalDatagramsRestoreBindingErrorAndFreshSendWithoutReplay()
    {
        using var host = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        host.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        using var env = new SyscallTestEnv();
        using var source = LoopbackNetNamespace.Create(0x0A580002, 24);
        using var target = LoopbackNetNamespace.Create(0x0A580002, 24);
        source.EgressPolicy.EndpointResolver = (_, _) => (IPEndPoint)host.LocalEndPoint!;
        target.EgressPolicy.EndpointResolver = (_, _) => (IPEndPoint)host.LocalEndPoint!;
        source.EgressPolicy.AllowHostLoopbackEndpoints = target.EgressPolicy.AllowHostLoopbackEndpoints = true;
        var inode = new NetstackSocketInode(123, env.Sm.MemfdSuperBlock, source, SocketType.Dgram);
        using var file = new LinuxFile(new Dentry("source", inode, null, inode.SuperBlock), FileFlags.O_RDWR | FileFlags.O_NONBLOCK, null);
        var destination = new IPEndPoint(IPAddress.Parse("203.0.113.10"), 443);
        Assert.Equal(0, await inode.ConnectAsync(file, env.Task, destination));
        Assert.Equal(3, await inode.SendAsync(file, env.Task, "old"u8.ToArray(), 0));
        var bytes = new byte[16]; EndPoint sender = new IPEndPoint(IPAddress.Any, 0);
        var from = await host.ReceiveFromAsync(bytes, SocketFlags.None, sender);
        Assert.Equal("old"u8.ToArray(), bytes[..from.ReceivedBytes]);
        await host.SendToAsync("reply"u8.ToArray(), SocketFlags.None, from.RemoteEndPoint);
        Assert.Throws<NotSupportedException>(() => inode.CaptureLostExternalDatagramCheckpoint(file, false, true));
        Assert.Throws<NotSupportedException>(() => inode.CaptureLostExternalDatagramCheckpoint(file, true, false));
        var epoll = new EpollInode(0, env.Sm.MemfdSuperBlock, env.Scheduler);
        using var epollFile = new LinuxFile(new Dentry("epoll", epoll, null, env.Sm.MemfdSuperBlock), FileFlags.O_RDWR, env.Sm.AnonMount);
        Assert.Equal(0, epoll.Ctl(env.Task, LinuxConstants.EPOLL_CTL_ADD, 7, file, LinuxConstants.EPOLLIN | LinuxConstants.EPOLLET, 1234));
        var owners = new HashSet<EpollInode> { epoll };
        using (EpollCheckpointRegistrations.CaptureScope(owners))
        using (var unsupported = ((ITaskWaitSource)inode).RegisterWaitHandle(file, env.Task, () => { }, PollEvents.POLLIN)!)
            Assert.Throws<NotSupportedException>(() => inode.CaptureLostExternalDatagramCheckpoint(file, true, true, true));
        IDisposable poll;
        using (EpollCheckpointRegistrations.PollRegistrationScope(env.Task))
            poll = ((ITaskWaitSource)inode).RegisterWaitHandle(file, env.Task, () => { }, PollEvents.POLLIN)!;
        using (EpollCheckpointRegistrations.CaptureScope(owners))
            Assert.Throws<NotSupportedException>(() => inode.CaptureLostExternalDatagramCheckpoint(file, true, true, true));
        NetstackLostExternalDatagramCheckpoint state; EpollCheckpoint epollState;
        using (EpollCheckpointRegistrations.CaptureScope(owners, new HashSet<Fiberish.Core.FiberTask> { env.Task }))
        {
            state = inode.CaptureLostExternalDatagramCheckpoint(file, true, true, true);
            epollState = epoll.CaptureCheckpoint(_ => 0);
        }
        poll.Dispose();
        var restored = NetstackSocketInode.RestoreLostExternalDatagramCheckpoint(env.Sm.MemfdSuperBlock, target, state, true, true);
        using var restoredFile = new LinuxFile(new Dentry("restored", restored, null, restored.SuperBlock), FileFlags.O_RDWR | FileFlags.O_NONBLOCK, null);
        Assert.Equal(inode.LocalEndPoint, restored.LocalEndPoint);
        Assert.Equal(destination, restored.RemoteEndPoint);
        Assert.True((restored.Poll(restoredFile, PollEvents.POLLOUT) & PollEvents.POLLERR) != 0);
        var restoredEpoll = new EpollInode(0, env.Sm.MemfdSuperBlock, env.Scheduler);
        using var restoredEpollFile = new LinuxFile(new Dentry("epoll-restored", restoredEpoll, null, env.Sm.MemfdSuperBlock), FileFlags.O_RDWR, env.Sm.AnonMount);
        restoredEpoll.RestoreCheckpoint(epollState, _ => restoredFile);
        var eventBytes = new byte[12];
        Assert.Equal(1, restoredEpoll.TryHarvestNow(eventBytes, 1));
        Assert.True((System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(eventBytes) & LinuxConstants.EPOLLERR) != 0);
        Assert.Equal(1234UL, System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(eventBytes.AsSpan(4)));
        Assert.Equal(0, restoredEpoll.TryHarvestNow(eventBytes, 1));
        Assert.False(host.Poll(0, SelectMode.SelectRead)); // restore did not send anything
        var error = new byte[4];
        Assert.Equal(0, restored.GetSocketOption(restoredFile, env.Task, LinuxConstants.SOL_SOCKET, LinuxConstants.SO_ERROR, error, out _));
        Assert.Equal((int)Errno.ECONNRESET, BitConverter.ToInt32(error));
        Assert.Equal(0, restored.GetSocketOption(restoredFile, env.Task, LinuxConstants.SOL_SOCKET, LinuxConstants.SO_ERROR, error, out _));
        Assert.Equal(0, BitConverter.ToInt32(error));
        Assert.True((restored.Poll(restoredFile, PollEvents.POLLOUT) & PollEvents.POLLERR) == 0);
        Assert.Equal(-(int)Errno.EAGAIN, await restored.RecvAsync(restoredFile, env.Task, bytes, LinuxConstants.MSG_DONTWAIT));
        Assert.Equal(3, await restored.SendAsync(restoredFile, env.Task, "new"u8.ToArray(), 0));
        from = await host.ReceiveFromAsync(bytes, SocketFlags.None, sender);
        Assert.Equal("new"u8.ToArray(), bytes[..from.ReceivedBytes]);
        var received = -(int)Errno.EAGAIN;
        for (var i = 0; i < 1000 && received == -(int)Errno.EAGAIN; i++)
        { received = await inode.RecvAsync(file, env.Task, bytes, LinuxConstants.MSG_DONTWAIT); if (received == -(int)Errno.EAGAIN) await Task.Delay(1); }
        Assert.Equal(5, received); Assert.Equal("reply"u8.ToArray(), bytes[..received]);
    }

    [Fact]
    public async Task HostlessPortZeroProbeRestoresWithoutFalseError()
    {
        using var env = new SyscallTestEnv(); using var source = LoopbackNetNamespace.Create(0x0A580002, 24);
        using var target = LoopbackNetNamespace.Create(0x0A580002, 24);
        var inode = new NetstackSocketInode(125, env.Sm.MemfdSuperBlock, source, SocketType.Dgram);
        using var file = new LinuxFile(new Dentry("source", inode, null, inode.SuperBlock), FileFlags.O_RDWR | FileFlags.O_NONBLOCK, null);
        var peer = new IPEndPoint(IPAddress.Parse("203.0.113.10"), 0);
        Assert.Equal(0, await inode.ConnectAsync(file, env.Task, peer));
        var state = inode.CaptureHostlessDatagramCheckpoint(file, true);
        Assert.False(state.HostTrafficLost);
        var restored = NetstackSocketInode.RestoreLostExternalDatagramCheckpoint(env.Sm.MemfdSuperBlock, target, state, false, true);
        using var restoredFile = new LinuxFile(new Dentry("target", restored, null, restored.SuperBlock), FileFlags.O_RDWR | FileFlags.O_NONBLOCK, null);
        Assert.Equal(peer, restored.RemoteEndPoint); Assert.Equal(inode.LocalEndPoint, restored.LocalEndPoint);
        Assert.Equal(0, restored.Poll(restoredFile, PollEvents.POLLOUT) & PollEvents.POLLERR);
        var error = new byte[4];
        Assert.Equal(0, restored.GetSocketOption(restoredFile, env.Task, LinuxConstants.SOL_SOCKET, LinuxConstants.SO_ERROR, error, out _));
        Assert.Equal(0, BitConverter.ToInt32(error));
    }

    [Fact]
    public async Task StagedGraphSeparatesHostLossFromHostlessAndRejectsChangedMarker()
    {
        using var host = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        host.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        using var source = new SyscallTestEnv(); var ns = source.Sm.GetOrCreatePrivateNetNamespace();
        ns.EgressPolicy.EndpointResolver = (_, port) => port == 0 ? new IPEndPoint(IPAddress.Loopback, 0) : (IPEndPoint)host.LocalEndPoint!;
        ns.EgressPolicy.AllowHostLoopbackEndpoints = true;
        var external = new NetstackSocketInode(126, source.Sm.MemfdSuperBlock, ns, SocketType.Dgram);
        var hostless = new NetstackSocketInode(127, source.Sm.MemfdSuperBlock, ns, SocketType.Dgram);
        using var externalFile = new LinuxFile(new Dentry("external", external, null, external.SuperBlock), FileFlags.O_RDWR, source.Sm.AnonMount);
        using var hostlessFile = new LinuxFile(new Dentry("probe", hostless, null, hostless.SuperBlock), FileFlags.O_RDWR, source.Sm.AnonMount);
        Assert.Equal(0, await external.ConnectAsync(externalFile, source.Task, new IPEndPoint(IPAddress.Parse("203.0.113.10"), 443)));
        Assert.Equal(0, await hostless.ConnectAsync(hostlessFile, source.Task, new IPEndPoint(IPAddress.Parse("203.0.113.10"), 0)));
        var denied = new FileGraphCaptureContext(_ => throw new InvalidOperationException(), syscalls: source.Sm, allowPrivateDatagrams: true);
        Assert.Throws<NotSupportedException>(() => denied.Capture(externalFile));
        var capture = new FileGraphCaptureContext(_ => throw new InvalidOperationException(), syscalls: source.Sm,
            allowPrivateDatagrams: true, allowExternalUdpLoss: true);
        int externalId = capture.Capture(externalFile), hostlessId = capture.Capture(hostlessFile);
        Assert.Equal(2, capture.CapturedNetstackDatagrams.Count);
        var json = System.Text.Json.JsonSerializer.Serialize(capture.Snapshot);
        var image = System.Text.Json.JsonSerializer.Deserialize<FileGraphSnapshot>(json)!;
        using var target = new SyscallTestEnv(); _ = target.Sm.GetOrCreatePrivateNetNamespace();
        Assert.Throws<InvalidDataException>(() => new FileGraphRestoreContext(image, _ => default, target.Sm, target.Scheduler,
            allowPrivateDatagrams: true));
        using var graph = new FileGraphRestoreContext(image, _ => default, target.Sm, target.Scheduler,
            allowPrivateDatagrams: true, allowExternalUdpLoss: true);
        using var first = graph.GetOwnedReference(externalId); using var second = graph.GetOwnedReference(hostlessId);
        Assert.Equal(2, graph.RestoredNetstackDatagrams.Count);
        var error = new byte[4];
        Assert.Equal(0, ((NetstackSocketInode)first.OpenedInode!).GetSocketOption(first, target.Task, LinuxConstants.SOL_SOCKET, LinuxConstants.SO_ERROR, error, out _));
        Assert.Equal((int)Errno.ECONNRESET, BitConverter.ToInt32(error));
        Assert.Equal(0, ((NetstackSocketInode)second.OpenedInode!).GetSocketOption(second, target.Task, LinuxConstants.SOL_SOCKET, LinuxConstants.SO_ERROR, error, out _));
        Assert.Equal(0, BitConverter.ToInt32(error));
        image.PrivateDatagrams[externalId].HostTrafficLost = false;
        Assert.Throws<InvalidDataException>(() => new FileGraphRestoreContext(image, _ => default, target.Sm, target.Scheduler,
            allowPrivateDatagrams: true, allowExternalUdpLoss: true));
    }

    [Fact]
    public async Task RejectsNativePacketHistoryWithoutDraining()
    {
        using var host = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        host.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        using var env = new SyscallTestEnv(); using var source = LoopbackNetNamespace.Create(0x0A580002, 24);
        source.EgressPolicy.EndpointResolver = (_, _) => (IPEndPoint)host.LocalEndPoint!; source.EgressPolicy.AllowHostLoopbackEndpoints = true;
        var inode = new NetstackSocketInode(124, env.Sm.MemfdSuperBlock, source, SocketType.Dgram);
        using var file = new LinuxFile(new Dentry("source", inode, null, inode.SuperBlock), FileFlags.O_RDWR | FileFlags.O_NONBLOCK, null);
        Assert.Equal(0, await inode.ConnectAsync(file, env.Task, new IPEndPoint(IPAddress.Parse("203.0.113.10"), 443)));
        Assert.Equal(1, await inode.SendToAsync(file, env.Task, "x"u8.ToArray(), 0, new IPEndPoint(IPAddress.Loopback, 12345)));
        Assert.Throws<NotSupportedException>(() => inode.CaptureLostExternalDatagramCheckpoint(file, true, true));
    }
}
