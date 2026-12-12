using Fiberish.Syscalls;
using System.Buffers.Binary;
using Fiberish.Core.Net;
using Fiberish.Native;
using Fiberish.Tests.Syscalls;
using Fiberish.VFS;
using Xunit;

namespace Fiberish.Tests.VFS;

public sealed class NetlinkCheckpointTests
{
    [Fact]
    public void RouteSocketsRestoreQueuesMembershipsAndSharedNetworkEvents()
    {
        using var env = new SyscallTestEnv();
        var network = new GuestNetworkState(NetworkMode.Host, null);
        var first = new NetlinkSocketInode(0, env.Sb, env.Scheduler, network);
        var second = new NetlinkSocketInode(0, env.Sb, env.Scheduler, network);
        using var file = new LinuxFile(new Dentry("netlink", first, null, env.Sb), FileFlags.O_RDWR | FileFlags.O_NONBLOCK, env.Sm.AnonMount);
        using var file2 = new LinuxFile(new Dentry("netlink2", second, null, env.Sb), FileFlags.O_RDWR | FileFlags.O_NONBLOCK, env.Sm.AnonMount);
        Assert.Equal(0, first.Bind(env.Task, new NetlinkSocketAddress(444, LinuxConstants.RTMGRP_LINK)));
        Assert.Equal(0, second.Bind(env.Task, new NetlinkSocketAddress(555, LinuxConstants.RTMGRP_LINK)));
        Assert.Equal(0, first.Connect(env.Task, new NetlinkSocketAddress(0, 0)));
        var group = new byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(group, LinuxConstants.RTMGRP_IPV4_IFADDR);
        Assert.Equal(0, first.SetSocketOption(file, env.Task, LinuxConstants.SOL_NETLINK, LinuxConstants.NETLINK_ADD_MEMBERSHIP, group));
        var request = new byte[16]; BinaryPrimitives.WriteUInt32LittleEndian(request, 16);
        BinaryPrimitives.WriteUInt16LittleEndian(request.AsSpan(4), LinuxConstants.RTM_GETLINK);
        BinaryPrimitives.WriteUInt16LittleEndian(request.AsSpan(6), LinuxConstants.NLM_F_REQUEST | LinuxConstants.NLM_F_DUMP);
        BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(8), 77);
        Assert.Equal(16, first.WriteFromHost(env.Task, file, request, 0));
        Assert.Equal(0, network.SetInterfaceMtu("lo", 1500));
        var snapshot = first.CaptureCheckpoint(network);
        var siblingState = second.CaptureCheckpoint(network);
        Assert.True(snapshot.Packets.Count >= 2); Assert.Single(siblingState.Packets);
        snapshot = System.Text.Json.JsonSerializer.Deserialize<NetlinkSocketCheckpoint>(System.Text.Json.JsonSerializer.Serialize(snapshot))!;
        var targetNetwork = new GuestNetworkState(NetworkMode.Host, null);
        Assert.Throws<InvalidDataException>(() => NetlinkSocketInode.RestoreCheckpoint(snapshot, env.Sb, env.Scheduler, targetNetwork));
        Assert.Equal(0, targetNetwork.SetInterfaceMtu("lo", 1500));
        var restored = NetlinkSocketInode.RestoreCheckpoint(snapshot, env.Sb, env.Scheduler, targetNetwork);
        var restoredSibling = NetlinkSocketInode.RestoreCheckpoint(siblingState, env.Sb, env.Scheduler, targetNetwork);
        using var restoredFile = new LinuxFile(new Dentry("netlink", restored, null, env.Sb), FileFlags.O_RDWR | FileFlags.O_NONBLOCK, env.Sm.AnonMount);
        using var restoredFile2 = new LinuxFile(new Dentry("netlink2", restoredSibling, null, env.Sb), FileFlags.O_RDWR | FileFlags.O_NONBLOCK, env.Sm.AnonMount);
        Assert.Equal((uint)444, restored.Address.PortId); Assert.NotNull(restored.Peer);
        Assert.Equal(snapshot.Memberships, restored.CaptureCheckpoint(targetNetwork).Memberships);
        var buffer = new byte[4096];
        foreach (var packet in snapshot.Packets)
        {
            var received = restored.RecvPacketAsync(restoredFile, env.Task, buffer, LinuxConstants.MSG_DONTWAIT).GetAwaiter().GetResult();
            Assert.Equal(packet.Data.Length, received.CopiedBytes);
            Assert.Equal(packet.MulticastGroup, received.MulticastGroup);
            Assert.Equal(packet.Data, buffer.AsSpan(0, packet.Data.Length).ToArray());
        }
        Assert.Equal(0, targetNetwork.SetInterfaceMtu("lo", 1600));
        Assert.True((restored.Poll(restoredFile, PollEvents.POLLIN) & PollEvents.POLLIN) != 0);
        Assert.True(restoredSibling.CaptureCheckpoint(targetNetwork).Packets.Count >= 2);
    }

    [Fact]
    public void ManagedNatRestoresQueueGenerationAndFutureNotifications()
    {
        using var source = new SyscallTestEnv();
        source.Sm.NetworkMode = NetworkMode.Private;
        _ = source.Sm.GetOrCreatePrivateNetNamespace();
        var network = source.Sm.GuestNetworkState;
        var socket = new NetlinkSocketInode(0, source.Sb, source.Scheduler, network);
        using var original = new LinuxFile(new Dentry("netlink", socket, null, source.Sb), FileFlags.O_RDWR | FileFlags.O_NONBLOCK, source.Sm.AnonMount);
        Assert.Equal(0, socket.Bind(source.Task, new NetlinkSocketAddress(333, LinuxConstants.RTMGRP_LINK)));
        Assert.Equal(0, network.SetInterfaceMtu("lo", 1500));
        var networkState = network.CaptureCheckpoint();
        Assert.Throws<NotSupportedException>(() => socket.CaptureCheckpoint(network));
        var state = socket.CaptureCheckpoint(network, capturedManagedNat: true);
        Assert.Equal(networkState.Generation, state.ManagedNatGeneration);
        Assert.Single(state.Packets);
        state = System.Text.Json.JsonSerializer.Deserialize<NetlinkSocketCheckpoint>(System.Text.Json.JsonSerializer.Serialize(state))!;

        using var target = new SyscallTestEnv();
        target.Sm.NetworkMode = NetworkMode.Private;
        var ns = target.Sm.GetOrCreatePrivateNetNamespace();
        var restoredNetwork = GuestNetworkState.RestoreCheckpoint(ns, networkState);
        Assert.Throws<InvalidDataException>(() => NetlinkSocketInode.RestoreCheckpoint(state, target.Sb, target.Scheduler, restoredNetwork));
        var restored = NetlinkSocketInode.RestoreCheckpoint(state, target.Sb, target.Scheduler, restoredNetwork, capturedManagedNat: true);
        using var file = new LinuxFile(new Dentry("netlink", restored, null, target.Sb), FileFlags.O_RDWR | FileFlags.O_NONBLOCK, target.Sm.AnonMount);
        var bytes = new byte[4096];
        var packet = restored.RecvPacketAsync(file, target.Task, bytes, LinuxConstants.MSG_DONTWAIT).GetAwaiter().GetResult();
        Assert.Equal(state.Packets[0].Data, bytes.AsSpan(0, packet.CopiedBytes).ToArray());
        Assert.Equal(0, restoredNetwork.SetInterfaceMtu("lo", 1600));
        Assert.True((restored.Poll(file, PollEvents.POLLIN) & PollEvents.POLLIN) != 0);
        Assert.Throws<InvalidDataException>(() => NetlinkSocketInode.RestoreCheckpoint(state, target.Sb, target.Scheduler, restoredNetwork, capturedManagedNat: true));
    }

    [Fact]
    public void NativePrivateNetworkIsExplicitlyRejected()
    {
        using var env = new SyscallTestEnv();
        env.Sm.NetworkMode = NetworkMode.Private;
        _ = env.Sm.GetOrCreatePrivateNetNamespace();
        var network = env.Sm.GuestNetworkState;
        var socket = new NetlinkSocketInode(0, env.Sb, env.Scheduler, network);
        Assert.Throws<NotSupportedException>(() => socket.CaptureCheckpoint(network));
    }

    [Fact]
    public void UeventRejectsWrongNetworkMalformedPacketAndActiveWait()
    {
        using var env = new SyscallTestEnv();
        var socket = new NetlinkSocketInode(0, env.Sb, env.Scheduler, null);
        using var file = new LinuxFile(new Dentry("netlink", socket, null, env.Sb), FileFlags.O_RDWR, env.Sm.AnonMount);
        var state = socket.CaptureCheckpoint(null);
        Assert.Throws<InvalidDataException>(() => NetlinkSocketInode.RestoreCheckpoint(state, env.Sb, env.Scheduler, new GuestNetworkState(NetworkMode.Host, null)));
        state.Packets.Add(new NetlinkCheckpointPacket { Data = null! });
        Assert.Throws<InvalidDataException>(() => NetlinkSocketInode.RestoreCheckpoint(state, env.Sb, env.Scheduler, null));
        using var wait = socket.RegisterWaitHandle(file, env.Task, () => { }, PollEvents.POLLIN);
        Assert.NotNull(wait);
        Assert.Throws<NotSupportedException>(() => socket.CaptureCheckpoint(null));
    }
}
