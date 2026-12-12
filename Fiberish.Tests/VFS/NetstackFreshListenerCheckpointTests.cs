using System.Net;
using System.Net.Sockets;
using Fiberish.Core.Net;
using Fiberish.Native;
using Fiberish.Syscalls;
using Fiberish.Tests.Syscalls;
using Fiberish.VFS;
using Xunit;

namespace Fiberish.Tests.VFS;

public sealed class NetstackFreshListenerCheckpointTests
{
    [Fact]
    public void RestoredFreshListenerAcceptsNewInternalConnectionAndTransfersData()
    {
        using var env = new SyscallTestEnv();
        using var source = LoopbackNetNamespace.Create(0x0A580002, 24);
        using var target = LoopbackNetNamespace.Create(0x0A580002, 24);
        var listener = new NetstackSocketInode(0, env.Sm.MemfdSuperBlock, source, SocketType.Stream, AddressFamily.InterNetworkV6);
        using var file = new LinuxFile(new Dentry("listener", listener, null, listener.SuperBlock), FileFlags.O_RDWR | FileFlags.O_NONBLOCK, null);
        Assert.Equal(0, listener.Bind(file, env.Task, new IPEndPoint(IPAddress.IPv6Any, 5555)));
        Assert.Equal(0, listener.Listen(file, env.Task, 4));
        Assert.Throws<NotSupportedException>(() => listener.CaptureFreshListenerCheckpoint(file, false));
        var state = listener.CaptureFreshListenerCheckpoint(file, true);
        _ = listener.CaptureFreshListenerCheckpoint(file, true); // Capture did not consume or poll anything.
        state = System.Text.Json.JsonSerializer.Deserialize<NetstackFreshListenerCheckpoint>(System.Text.Json.JsonSerializer.Serialize(state))!;
        Assert.Throws<InvalidDataException>(() => NetstackSocketInode.RestoreFreshListenerCheckpoint(env.Sm.MemfdSuperBlock, target, state, false));
        var restored = NetstackSocketInode.RestoreFreshListenerCheckpoint(env.Sm.MemfdSuperBlock, target, state, true);
        using var restoredFile = new LinuxFile(new Dentry("listener", restored, null, restored.SuperBlock), FileFlags.O_RDWR | FileFlags.O_NONBLOCK, null);
        Assert.True(restored.IsListener); Assert.Equal(5555, restored.LocalEndPoint!.Port);
        Assert.Equal(AddressFamily.InterNetworkV6, restored.SocketAddressFamily);
        Assert.Equal((short)0, (short)(restored.Poll(restoredFile, PollEvents.POLLIN) & PollEvents.POLLIN));
        using var client = target.CreateTcpStream();
        Assert.Equal(0, client.TryConnect(0x0A580002, 5555));
        long tick = 1;
        while ((restored.Poll(restoredFile, PollEvents.POLLIN) & PollEvents.POLLIN) == 0 && tick < 200)
            target.Poll(tick++);
        Assert.True((restored.Poll(restoredFile, PollEvents.POLLIN) & PollEvents.POLLIN) != 0);
        var accepted = restored.AcceptAsync(restoredFile, env.Task, 0).GetAwaiter().GetResult();
        Assert.Equal(0, accepted.Rc);
        var acceptedInode = Assert.IsType<NetstackSocketInode>(accepted.Inode);
        using var acceptedFile = new LinuxFile(new Dentry("accepted", acceptedInode, null, acceptedInode.SuperBlock), FileFlags.O_RDWR | FileFlags.O_NONBLOCK, null);
        Assert.Equal(4, client.Send("ping"u8));
        var buffer = new byte[4]; int read = -(int)Errno.EAGAIN;
        while (read == -(int)Errno.EAGAIN && tick < 400)
        {
            target.Poll(tick++);
            read = acceptedInode.RecvAsync(acceptedFile, env.Task, buffer, LinuxConstants.MSG_DONTWAIT).GetAwaiter().GetResult();
        }
        Assert.Equal(4, read); Assert.Equal("ping"u8.ToArray(), buffer);
    }

    [Fact]
    public void RejectsNonfreshNamespaceAndTrafficWithoutConsumingConnections()
    {
        using var env = new SyscallTestEnv();
        using var source = LoopbackNetNamespace.Create(0x0A580002, 24);
        var listener = new NetstackSocketInode(0, env.Sm.MemfdSuperBlock, source, SocketType.Stream);
        using var file = new LinuxFile(new Dentry("listener", listener, null, listener.SuperBlock), FileFlags.O_RDWR | FileFlags.O_NONBLOCK, null);
        Assert.Equal(0, listener.Bind(file, env.Task, new IPEndPoint(IPAddress.Any, 5555)));
        Assert.Equal(0, listener.Listen(file, env.Task, 4));
        var state = listener.CaptureFreshListenerCheckpoint(file, true);
        using var target = LoopbackNetNamespace.Create(0x0A580002, 24);
        using var extra = target.CreateUdpSocket();
        Assert.Throws<InvalidDataException>(() => NetstackSocketInode.RestoreFreshListenerCheckpoint(env.Sm.MemfdSuperBlock, target, state, true));
        using var client = source.CreateTcpStream(); Assert.Equal(0, client.TryConnect(0x0A580002, 5555));
        for (int i = 0; i < 10; i++) source.Poll(i + 1);
        Assert.Throws<NotSupportedException>(() => listener.CaptureFreshListenerCheckpoint(file, true));
        Assert.True((listener.Poll(file, PollEvents.POLLIN) & PollEvents.POLLIN) != 0);
    }
}
