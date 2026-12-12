using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Fiberish.Core.Net;
using Fiberish.Native;
using Fiberish.Syscalls;
using Fiberish.Tests.Syscalls;
using Fiberish.VFS;
using Xunit;

namespace Fiberish.Tests.VFS;

public sealed class NetstackSocketCheckpointTests
{
    [Theory]
    [InlineData(SocketType.Stream, AddressFamily.InterNetwork)]
    [InlineData(SocketType.Dgram, AddressFamily.InterNetworkV6)]
    public void IdleSocketRetainsProtocolOptionsAndNamespace(SocketType type, AddressFamily family)
    {
        using var env = new SyscallTestEnv();
        using var sourceNamespace = LoopbackNetNamespace.Create(0x7f000001, 8);
        using var targetNamespace = LoopbackNetNamespace.Create(0x7f000001, 8);
        var original = new NetstackSocketInode(123, env.Sm.MemfdSuperBlock, sourceNamespace, type, family)
            { Mode = 0x180, Uid = 42, Gid = 43 };
        using var sourceFile = new LinuxFile(new Dentry("socket", original, null, original.SuperBlock), FileFlags.O_RDWR, null);
        Set(original, sourceFile, env, LinuxConstants.SOL_SOCKET, LinuxConstants.SO_REUSEADDR, 1);
        Set(original, sourceFile, env, LinuxConstants.SOL_SOCKET, LinuxConstants.SO_BROADCAST, 1);
        Set(original, sourceFile, env, LinuxConstants.SOL_SOCKET, LinuxConstants.SO_SNDBUF, 50000);
        Set(original, sourceFile, env, LinuxConstants.SOL_SOCKET, LinuxConstants.SO_RCVBUF, 30000);
        Set(original, sourceFile, env, LinuxConstants.SOL_SOCKET, LinuxConstants.SO_KEEPALIVE, 1);
        if (type == SocketType.Stream)
        {
            Set(original, sourceFile, env, LinuxConstants.IPPROTO_TCP, LinuxConstants.TCP_NODELAY, 1);
            Set(original, sourceFile, env, LinuxConstants.IPPROTO_TCP, LinuxConstants.TCP_KEEPIDLE, 27);
        }
        if (family == AddressFamily.InterNetworkV6)
            Set(original, sourceFile, env, LinuxConstants.IPPROTO_IPV6, LinuxConstants.IPV6_V6ONLY, 1);
        var timeout = new byte[8]; BitConverter.TryWriteBytes(timeout, 2); BitConverter.TryWriteBytes(timeout.AsSpan(4), 500000);
        Assert.Equal(0, original.SetSocketOption(sourceFile, env.Task, LinuxConstants.SOL_SOCKET, LinuxConstants.SO_RCVTIMEO, timeout));
        var linger = new byte[8]; BitConverter.TryWriteBytes(linger, 1); BitConverter.TryWriteBytes(linger.AsSpan(4), 9);
        Assert.Equal(0, original.SetSocketOption(sourceFile, env.Task, LinuxConstants.SOL_SOCKET, LinuxConstants.SO_LINGER, linger));
        var snapshot = JsonSerializer.Deserialize<NetstackIdleSocketCheckpoint>(JsonSerializer.Serialize(original.CaptureIdleCheckpoint(sourceFile)))!;
        var restored = NetstackSocketInode.RestoreIdleCheckpoint(env.Sm.MemfdSuperBlock, targetNamespace, snapshot);
        using var restoredFile = new LinuxFile(new Dentry("socket", restored, null, restored.SuperBlock), FileFlags.O_RDWR, null);
        foreach (var option in new[] { LinuxConstants.SO_TYPE, LinuxConstants.SO_DOMAIN, LinuxConstants.SO_PROTOCOL,
                     LinuxConstants.SO_REUSEADDR, LinuxConstants.SO_BROADCAST, LinuxConstants.SO_SNDBUF,
                     LinuxConstants.SO_RCVBUF, LinuxConstants.SO_KEEPALIVE, LinuxConstants.SO_ERROR })
            Assert.Equal(Get(original, sourceFile, env, LinuxConstants.SOL_SOCKET, option), Get(restored, restoredFile, env, LinuxConstants.SOL_SOCKET, option));
        foreach (var option in new[] { LinuxConstants.SO_LINGER, LinuxConstants.SO_RCVTIMEO })
        {
            var before = new byte[8]; var after = new byte[8];
            Assert.Equal(0, original.GetSocketOption(sourceFile, env.Task, LinuxConstants.SOL_SOCKET, option, before, out var firstWritten));
            Assert.Equal(0, restored.GetSocketOption(restoredFile, env.Task, LinuxConstants.SOL_SOCKET, option, after, out var secondWritten));
            Assert.Equal(firstWritten, secondWritten); Assert.Equal(before, after);
        }
        if (type == SocketType.Stream)
        {
            Assert.Equal(Get(original, sourceFile, env, LinuxConstants.IPPROTO_TCP, LinuxConstants.TCP_NODELAY),
                Get(restored, restoredFile, env, LinuxConstants.IPPROTO_TCP, LinuxConstants.TCP_NODELAY));
            Assert.Equal(Get(original, sourceFile, env, LinuxConstants.IPPROTO_TCP, LinuxConstants.TCP_KEEPIDLE),
                Get(restored, restoredFile, env, LinuxConstants.IPPROTO_TCP, LinuxConstants.TCP_KEEPIDLE));
        }
        if (family == AddressFamily.InterNetworkV6)
            Assert.Equal(Get(original, sourceFile, env, LinuxConstants.IPPROTO_IPV6, LinuxConstants.IPV6_V6ONLY),
                Get(restored, restoredFile, env, LinuxConstants.IPPROTO_IPV6, LinuxConstants.IPV6_V6ONLY));
        Assert.Equal(original.Poll(sourceFile, PollEvents.POLLIN | PollEvents.POLLOUT), restored.Poll(restoredFile, PollEvents.POLLIN | PollEvents.POLLOUT));
        Assert.Equal(original.Ino, restored.Ino); Assert.Equal(original.Mode, restored.Mode);
        Assert.Equal(original.Uid, restored.Uid); Assert.Equal(original.Gid, restored.Gid);
        Assert.Null(restored.LocalEndPoint); Assert.Null(restored.RemoteEndPoint);
        Assert.Equal(snapshot.SendBufferBytes, restored.CaptureIdleCheckpoint(restoredFile).SendBufferBytes);
        snapshot.NamespaceIpv4 ^= 1;
        Assert.Throws<InvalidDataException>(() => NetstackSocketInode.RestoreIdleCheckpoint(env.Sm.MemfdSuperBlock, targetNamespace, snapshot));
        snapshot.NamespaceIpv4 ^= 1;
        snapshot.SendBufferBytes = 0;
        Assert.Throws<InvalidDataException>(() => NetstackSocketInode.RestoreIdleCheckpoint(env.Sm.MemfdSuperBlock, targetNamespace, snapshot));
    }

    [Fact]
    public void BoundSocketAndReadinessRegistrationsAreRejected()
    {
        using var env = new SyscallTestEnv();
        using var netNamespace = LoopbackNetNamespace.Create(0x7f000001, 8);
        var inode = new NetstackSocketInode(0, env.Sm.MemfdSuperBlock, netNamespace, SocketType.Dgram);
        using var file = new LinuxFile(new Dentry("socket", inode, null, inode.SuperBlock), FileFlags.O_RDWR, null);
        using (var registration = ((ITaskWaitSource)inode).RegisterWaitHandle(file, env.Task, () => { }, PollEvents.POLLIN))
        {
            Assert.NotNull(registration);
            Assert.Throws<NotSupportedException>(() => inode.CaptureIdleCheckpoint(file));
        }
        inode.CaptureIdleCheckpoint(file);
        file.PrivateData = new object();
        Assert.Throws<NotSupportedException>(() => inode.CaptureIdleCheckpoint(file));
        file.PrivateData = null;
        file.Flags |= FileFlags.O_PATH;
        Assert.Throws<NotSupportedException>(() => inode.CaptureIdleCheckpoint(file));
        file.Flags &= ~FileFlags.O_PATH;
        Assert.Equal(0, inode.Bind(file, env.Task, new IPEndPoint(IPAddress.Loopback, 0)));
        Assert.Throws<NotSupportedException>(() => inode.CaptureIdleCheckpoint(file));
    }

    private static void Set(NetstackSocketInode inode, LinuxFile file, SyscallTestEnv env, int level, int option, int value) =>
        Assert.Equal(0, inode.SetSocketOption(file, env.Task, level, option, BitConverter.GetBytes(value)));

    private static int Get(NetstackSocketInode inode, LinuxFile file, SyscallTestEnv env, int level, int option)
    {
        var value = new byte[4];
        Assert.Equal(0, inode.GetSocketOption(file, env.Task, level, option, value, out var written));
        Assert.Equal(4, written);
        return BitConverter.ToInt32(value);
    }
}
