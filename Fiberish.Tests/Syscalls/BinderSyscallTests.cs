#if FIBER_GUEST_AARCH64
using System.Buffers.Binary;
using System.Text;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.VFS;
using System.Text.Json;
using Xunit;

namespace Fiberish.Tests.Syscalls;

public sealed class BinderSyscallTests
{
    private const ulong Path = 0x10000, Exchange = 0x11000, Commands = 0x11100, Messages = 0x11400;
    private const ulong Data = 0x12000, Events = 0x13000;
    private const uint BinderVersion = 0xc0046209, SetContextManager = 0x40046207;
    private const uint EnterLooper = 0x630c, FreeBuffer = 0x40086303;
    private const uint Transaction = 0x40406300, Reply = 0x40406301;
    private const uint BrTransaction = 0x80407202, BrReply = 0x80407203;
    private const uint DeadReply = 0x7205, Complete = 0x7206;

    [Fact]
    public void BinderPathOnlyOpenDoesNotCreateOrLeakConnection()
    {
        using var env = new SyscallTestEnv(architecture: GuestArchitecture.AArch64);
        env.Scheduler.RegisterProcess(env.Process);
        env.Sm.MountStandardDev(); env.Sm.RegisterAndroidBinderDevices();
        var binder = Assert.IsType<BinderDeviceInode>(env.Sm.PathWalk("/dev/binder").Dentry!.Inode);
        Assert.True(env.Task.CPU.CopyToUser(Path, Encoding.ASCII.GetBytes("/dev/binder\0")));
        var fd = Invoke(env.Task, 56, unchecked((ulong)-100L), Path, (ulong)FileFlags.O_PATH);
        Assert.True(fd >= 0);
        var file = env.Sm.GetFD((int)fd, env.Task)!;
        Assert.True(file.IsPathOnly); Assert.Null(file.PrivateData);
        Assert.Empty(binder.CaptureIdleCheckpoint(new Dictionary<int, LinuxFile>()).Connections);
        Assert.Equal(0, Invoke(env.Task, 57, (ulong)fd));
        Assert.Empty(binder.CaptureIdleCheckpoint(new Dictionary<int, LinuxFile>()).Connections);
    }

    [Fact]
    public async Task IdleBinderCheckpointRestoresManagerAndClientProtocol()
    {
        using var source = new SyscallTestEnv(architecture: GuestArchitecture.AArch64);
        source.Scheduler.RegisterProcess(source.Process);
        source.Sm.MountStandardDev();
        source.Sm.RegisterAndroidBinderDevices();
        var sourceClient = await source.Task.Clone((int)Signal.SIGCHLD, 0, 0, 0, 0);
        var sourceServerFd = (uint)Open(source.Task, "/dev/binder");
        var sourceClientFd = (uint)Open(sourceClient, "/dev/binder");
        Assert.Equal(0, Invoke(source.Task, 29, sourceServerFd, SetContextManager, 0));
        Assert.Empty(WriteRead(source.Task, sourceServerFd, Command(EnterLooper)));
        var serverFile = source.Task.Process.Syscalls.GetFD((int)sourceServerFd, source.Task)!;
        var clientFile = sourceClient.Process.Syscalls.GetFD((int)sourceClientFd, sourceClient)!;
        var binder = Assert.IsType<BinderDeviceInode>(serverFile.OpenedInode);
        Assert.Throws<NotSupportedException>(() => binder.CaptureIdleCheckpoint(
            new Dictionary<int, LinuxFile> { [10] = serverFile }));
        var state = binder.CaptureIdleCheckpoint(new Dictionary<int, LinuxFile> { [10] = serverFile, [11] = clientFile });
        state = JsonSerializer.Deserialize<BinderIdleCheckpoint>(JsonSerializer.Serialize(state))!;

        using var target = new SyscallTestEnv(architecture: GuestArchitecture.AArch64);
        target.Scheduler.RegisterProcess(target.Process);
        target.Sm.MountStandardDev();
        target.Sm.RegisterAndroidBinderDevices();
        var client = await target.Task.Clone((int)Signal.SIGCHLD, 0, 0, 0, 0);
        var serverFd = (uint)Open(target.Task, "/dev/binder");
        var clientFd = (uint)Open(client, "/dev/binder");
        var restoredServer = target.Task.Process.Syscalls.GetFD((int)serverFd, target.Task)!;
        var restoredClient = client.Process.Syscalls.GetFD((int)clientFd, client)!;
        var restoredBinder = Assert.IsType<BinderDeviceInode>(restoredServer.OpenedInode);
        restoredBinder.RestoreIdleCheckpoint(state, new Dictionary<int, LinuxFile> { [10] = restoredServer, [11] = restoredClient },
            new Dictionary<int, FiberTask> { [target.Task.TID] = target.Task, [client.TID] = client });
        Assert.Equal(-(long)Errno.EBUSY, Invoke(client, 29, clientFd, SetContextManager, 0));
        var serverArena = MapArena(target.Task, serverFd, 0x30000);
        MapArena(client, clientFd, 0x40000);
        Assert.Equal(Complete, U32(WriteRead(client, clientFd, MakeTransaction(client, Transaction, 42, "hello"), read: true)));
        var request = WriteRead(target.Task, serverFd, [], read: true);
        Assert.Equal(BrTransaction, U32(request));
        Assert.Equal("hello", Encoding.ASCII.GetString(Read(target.Task, serverArena, 5)));
        Assert.Equal(Complete, U32(WriteRead(target.Task, serverFd, MakeTransaction(target.Task, Reply, 0, "ok"), read: true)));
        Assert.Equal(BrReply, U32(WriteRead(client, clientFd, [], read: true)));
        Assert.Throws<NotSupportedException>(() => restoredBinder.CaptureIdleCheckpoint(
            new Dictionary<int, LinuxFile> { [10] = restoredServer, [11] = restoredClient }));
    }

    [Fact]
    public async Task BinderCheckpointRestoresDeliveredSynchronousTransaction()
    {
        using var source = new SyscallTestEnv(architecture: GuestArchitecture.AArch64);
        source.Scheduler.RegisterProcess(source.Process);
        source.Sm.MountStandardDev();
        source.Sm.RegisterAndroidBinderDevices();
        var sourceClient = await source.Task.Clone((int)Signal.SIGCHLD, 0, 0, 0, 0);
        var serverFd = (uint)Open(source.Task, "/dev/binder");
        var clientFd = (uint)Open(sourceClient, "/dev/binder");
        MapArena(source.Task, serverFd, 0x30000);
        MapArena(sourceClient, clientFd, 0x40000);
        Assert.Equal(0, Invoke(source.Task, 29, serverFd, SetContextManager, 0));
        Assert.Empty(WriteRead(source.Task, serverFd, Command(EnterLooper)));
        Assert.Empty(WriteRead(sourceClient, clientFd,
            MakeTransaction(sourceClient, Transaction, 42, "request")));
        var request = WriteRead(source.Task, serverFd, [], read: true);
        Assert.Equal(BrTransaction, U32(request));
        var requestBuffer = U64(request, 52);
        var sourceFiles = new Dictionary<int, LinuxFile>
        {
            [1] = source.Task.Process.Syscalls.GetFD((int)serverFd, source.Task)!,
            [2] = sourceClient.Process.Syscalls.GetFD((int)clientFd, sourceClient)!
        };
        var bytes = new Dictionary<int, byte[]>();
        var next = 0;
        var snapshot = ((BinderDeviceInode)sourceFiles[1].OpenedInode!).CaptureIdleCheckpoint(sourceFiles, file =>
        {
            var image = new byte[4096];
            Assert.Equal(4096, file.OpenedInode!.ReadToHost(null, file, image, 0));
            bytes.Add(next, image);
            return next++;
        });
        snapshot = JsonSerializer.Deserialize<BinderIdleCheckpoint>(JsonSerializer.Serialize(snapshot))!;
        Assert.Single(snapshot.Transactions);

        using var target = new SyscallTestEnv(architecture: GuestArchitecture.AArch64);
        target.Scheduler.RegisterProcess(target.Process);
        target.Sm.MountStandardDev();
        target.Sm.RegisterAndroidBinderDevices();
        var client = await target.Task.Clone((int)Signal.SIGCHLD, 0, 0, 0, 0);
        var owners = new[] { target.Task, client };
        var backings = new Dictionary<int, LinuxFile>();
        var restoredFiles = new Dictionary<int, LinuxFile>();
        var fds = new uint[2];
        for (var i = 0; i < owners.Length; i++)
        {
            var temporary = (uint)Open(owners[i], "/dev/binder");
            var address = (ulong)(0x30000 + i * 0x10000);
            MapArena(owners[i], temporary, address);
            var backing = owners[i].Process.Mem.FindVmArea(address)!.File!;
            var arenaId = snapshot.Connections.Single(c => c.Description == i + 1).ArenaFile!.Value;
            Assert.Equal(4096, backing.OpenedInode!.WriteFromHost(null, backing, bytes[arenaId], 0));
            backings.Add(arenaId, backing);
            Assert.Equal(0, Invoke(owners[i], 57, temporary));
            fds[i] = (uint)Open(owners[i], "/dev/binder");
            restoredFiles.Add(i + 1, owners[i].Process.Syscalls.GetFD((int)fds[i], owners[i])!);
        }
        var restored = (BinderDeviceInode)restoredFiles[1].OpenedInode!;
        var tasks = owners.ToDictionary(t => t.TID);
        var transaction = snapshot.Transactions[0];
        transaction.Parent = transaction.Id;
        Assert.Throws<InvalidDataException>(() => restored.RestoreIdleCheckpoint(snapshot, restoredFiles, tasks, id => backings[id]));
        transaction.Parent = null;
        var savedMessages = snapshot.Connections.Single(connection => connection.Description == 2)
            .Threads.Single().Messages;
        Assert.Equal(Complete, Assert.Single(savedMessages));
        savedMessages.Add(BrTransaction); // parcel work requires its own graph codec
        Assert.Throws<InvalidDataException>(() => restored.RestoreIdleCheckpoint(snapshot, restoredFiles, tasks, id => backings[id]));
        savedMessages.RemoveAt(savedMessages.Count - 1);
        restored.RestoreIdleCheckpoint(snapshot, restoredFiles, tasks, id => backings[id]);
        Assert.Equal(Complete, U32(WriteRead(client, fds[1], [], read: true)));
        Assert.Equal(-(long)Errno.EAGAIN, ExchangeResult(client, fds[1], [], read: true));
        Assert.Equal("request", Encoding.ASCII.GetString(Read(target.Task, requestBuffer, 7)));
        Assert.Equal(Complete, U32(WriteRead(target.Task, fds[0],
            [.. Command(FreeBuffer, requestBuffer), .. MakeTransaction(target.Task, Reply, 0, "reply")], read: true)));
        var reply = WriteRead(client, fds[1], [], read: true);
        Assert.Equal(BrReply, U32(reply));
        Assert.Equal("reply", Encoding.ASCII.GetString(Read(client, U64(reply, 52), 5)));
        Assert.Equal(-(long)Errno.EAGAIN, ExchangeResult(client, fds[1], [], read: true));
    }

    [Fact]
    public async Task MappedBinderCheckpointRestoresDeliveredBuffersAndAllocator()
    {
        using var source = new SyscallTestEnv(architecture: GuestArchitecture.AArch64);
        source.Scheduler.RegisterProcess(source.Process);
        source.Sm.MountStandardDev();
        source.Sm.RegisterAndroidBinderDevices();
        var sourceClient = await source.Task.Clone((int)Signal.SIGCHLD, 0, 0, 0, 0);
        var serverFd = (uint)Open(source.Task, "/dev/binder");
        var clientFd = (uint)Open(sourceClient, "/dev/binder");
        var serverAddress = MapArena(source.Task, serverFd, 0x30000);
        var clientAddress = MapArena(sourceClient, clientFd, 0x40000);
        Assert.Equal(0, Invoke(source.Task, 29, serverFd, SetContextManager, 0));
        Assert.Empty(WriteRead(source.Task, serverFd, Command(EnterLooper)));
        Assert.Equal(Complete, U32(WriteRead(sourceClient, clientFd, MakeTransaction(sourceClient, Transaction, 7, "old"), read: true)));
        Assert.Equal(BrTransaction, U32(WriteRead(source.Task, serverFd, [], read: true)));
        Assert.Equal(Complete, U32(WriteRead(source.Task, serverFd, MakeTransaction(source.Task, Reply, 0, "reply"), read: true)));
        Assert.Equal(BrReply, U32(WriteRead(sourceClient, clientFd, [], read: true)));
        var sourceServer = source.Task.Process.Syscalls.GetFD((int)serverFd, source.Task)!;
        var sourceClientFile = sourceClient.Process.Syscalls.GetFD((int)clientFd, sourceClient)!;
        var binder = Assert.IsType<BinderDeviceInode>(sourceServer.OpenedInode);
        var data = new Dictionary<int, byte[]>();
        var next = 0;
        var state = binder.CaptureIdleCheckpoint(new Dictionary<int, LinuxFile> { [10] = sourceServer, [11] = sourceClientFile }, file =>
        {
            var bytes = new byte[4096];
            Assert.Equal(bytes.Length, file.OpenedInode!.ReadToHost(null, file, bytes, 0));
            var id = next++;
            data.Add(id, bytes);
            return id;
        });
        state = JsonSerializer.Deserialize<BinderIdleCheckpoint>(JsonSerializer.Serialize(state))!;

        using var target = new SyscallTestEnv(architecture: GuestArchitecture.AArch64);
        target.Scheduler.RegisterProcess(target.Process);
        target.Sm.MountStandardDev();
        target.Sm.RegisterAndroidBinderDevices();
        var client = await target.Task.Clone((int)Signal.SIGCHLD, 0, 0, 0, 0);
        var temporaryServerFd = (uint)Open(target.Task, "/dev/binder");
        var temporaryClientFd = (uint)Open(client, "/dev/binder");
        Assert.Equal(serverAddress, MapArena(target.Task, temporaryServerFd, serverAddress));
        Assert.Equal(clientAddress, MapArena(client, temporaryClientFd, clientAddress));
        var serverBacking = target.Task.Process.Mem.FindVmArea(serverAddress)!.File!;
        var clientBacking = client.Process.Mem.FindVmArea(clientAddress)!.File!;
        Assert.Equal(0, Invoke(target.Task, 57, temporaryServerFd));
        Assert.Equal(0, Invoke(client, 57, temporaryClientFd));
        var restoredServerFd = (uint)Open(target.Task, "/dev/binder");
        var restoredClientFd = (uint)Open(client, "/dev/binder");
        var restoredServer = target.Task.Process.Syscalls.GetFD((int)restoredServerFd, target.Task)!;
        var restoredClient = client.Process.Syscalls.GetFD((int)restoredClientFd, client)!;
        var backings = new Dictionary<int, LinuxFile>();
        foreach (var connection in state.Connections)
        {
            var backing = connection.Description == 10 ? serverBacking : clientBacking;
            var bytes = data[connection.ArenaFile!.Value];
            Assert.Equal(bytes.Length, backing.OpenedInode!.WriteFromHost(null, backing, bytes, 0));
            backings.Add(connection.ArenaFile.Value, backing);
        }
        var restored = Assert.IsType<BinderDeviceInode>(restoredServer.OpenedInode);
        restored.RestoreIdleCheckpoint(state, new Dictionary<int, LinuxFile> { [10] = restoredServer, [11] = restoredClient },
            new Dictionary<int, FiberTask> { [target.Task.TID] = target.Task, [client.TID] = client }, id => backings[id]);
        Assert.Equal("old", Encoding.ASCII.GetString(Read(target.Task, serverAddress, 3)));
        Assert.Equal("reply", Encoding.ASCII.GetString(Read(client, clientAddress, 5)));
        Assert.Empty(WriteRead(target.Task, restoredServerFd, Command(FreeBuffer, serverAddress)));
        Assert.Empty(WriteRead(client, restoredClientFd, Command(FreeBuffer, clientAddress)));
        Assert.Equal(Complete, U32(WriteRead(client, restoredClientFd, MakeTransaction(client, Transaction, 8, "new"), read: true)));
        var request = WriteRead(target.Task, restoredServerFd, [], read: true);
        Assert.Equal(serverAddress, U64(request, 52));
        Assert.Equal("new", Encoding.ASCII.GetString(Read(target.Task, serverAddress, 3)));
    }

    [Fact]
    public async Task BinderDeviceGraphRestoresStickyUidAndRollsBackFailedRestore()
    {
        using var source = new SyscallTestEnv(architecture: GuestArchitecture.AArch64);
        source.Scheduler.RegisterProcess(source.Process);
        source.Sm.MountStandardDev();
        source.Sm.RegisterAndroidBinderDevices();
        var binderFd = (uint)Open(source.Task, "/dev/binder");
        var hardwareFd = (uint)Open(source.Task, "/dev/hwbinder");
        Assert.Equal(0, Invoke(source.Task, 29, binderFd, SetContextManager, 0));
        Assert.Equal(0, Invoke(source.Task, 29, hardwareFd, SetContextManager, 0));
        Assert.Equal(0, Invoke(source.Task, 57, hardwareFd));
        hardwareFd = (uint)Open(source.Task, "/dev/hwbinder");
        var state = source.Sm.CaptureBinderCheckpoint(new Dictionary<int, LinuxFile>
        {
            [1] = source.Sm.GetFD((int)binderFd, source.Task)!,
            [2] = source.Sm.GetFD((int)hardwareFd, source.Task)!
        });
        Assert.Equal(3, state.Count);
        using var serialized = new MemoryStream();
        new GuestCheckpointSnapshot { FileGraph = new Fiberish.Syscalls.FileGraphSnapshot { BinderDevices = state } }.Write(serialized);
        serialized.Position = 0;
        state = GuestCheckpointSnapshot.Read(serialized).FileGraph.BinderDevices;
        var hardware = state.Single(x => x.Path == "/dev/hwbinder");
        Assert.Equal(0, hardware.State.ManagerUid);
        Assert.Null(hardware.State.ManagerDescription);

        using var target = new SyscallTestEnv(architecture: GuestArchitecture.AArch64);
        target.Scheduler.RegisterProcess(target.Process);
        target.Sm.MountStandardDev();
        target.Sm.RegisterAndroidBinderDevices();
        using var binder = new LinuxFile(target.Sm.PathWalk("/dev/binder"), FileFlags.O_RDWR);
        using var hw = new LinuxFile(target.Sm.PathWalk("/dev/hwbinder"), FileFlags.O_RDWR);
        var files = new Dictionary<int, LinuxFile> { [1] = binder, [2] = hw };
        var tasks = new Dictionary<int, FiberTask> { [target.Task.TID] = target.Task };
        hardware.State.Connections[0].Threads.Add(new BinderIdleThreadCheckpoint { Tid = -1 });
        Assert.Throws<InvalidDataException>(() => target.Sm.RestoreBinderCheckpoint(state, files, tasks));
        Assert.Null(binder.PrivateData);
        Assert.Null(hw.PrivateData);
        hardware.State.Connections[0].Threads.Clear();
        target.Sm.RestoreBinderCheckpoint(state, files, tasks);
        Assert.Equal(-(int)Errno.EBUSY, await ((BinderDeviceInode)binder.OpenedInode!).IoctlAsync(binder, target.Task, SetContextManager, 0));
        target.Process.EUID = 1;
        Assert.Equal(-(int)Errno.EPERM, await ((BinderDeviceInode)hw.OpenedInode!).IoctlAsync(hw, target.Task, SetContextManager, 0));
    }

    [Theory]
    [InlineData(7)]
    [InlineData(1024)]
    [InlineData(1025)]
    public async Task BinderRoundTripUsesSeparateArenasAndEpollReadiness(int payloadSize)
    {
        using var env = new SyscallTestEnv(architecture: GuestArchitecture.AArch64);
        env.Scheduler.RegisterProcess(env.Process);
        env.Sm.MountStandardDev();
        Assert.Equal(-(long)Errno.ENOENT, Open(env.Task, "/dev/binder"));
        env.Sm.RegisterAndroidBinderDevices();

        var server = env.Task;
        var client = await server.Clone((int)Signal.SIGCHLD, 0, 0, 0, 0);
        var serverFd = (uint)Open(server, "/dev/binder");
        var clientFd = (uint)Open(client, "/dev/binder");
        Assert.Equal(0, Invoke(server, 29, serverFd, BinderVersion, Data));
        Assert.Equal(8u, U32(Read(server, Data, 4)));
        var serverArena = MapArena(server, serverFd, 0x30000);
        var clientArena = MapArena(client, clientFd, 0x40000);
        Assert.Equal(-(long)Errno.EACCES, Invoke(server, 226, serverArena, 4096, 3)); // mprotect(PROT_WRITE)
        Assert.Equal(0, Invoke(server, 29, serverFd, SetContextManager, 0));
        Assert.Equal(-(long)Errno.EBUSY, Invoke(client, 29, clientFd, SetContextManager, 0));
        var vendorFd = (uint)Open(client, "/dev/vndbinder");
        Assert.Equal(0, Invoke(client, 29, vendorFd, SetContextManager, 0));

        Assert.Empty(WriteRead(server, serverFd, Command(EnterLooper)));
        var epoll = (uint)Invoke(server, 20, 0); // epoll_create1
        var evt = new byte[16];
        Put32(evt, 0, 1); // EPOLLIN
        Put64(evt, 8, 0x1234);
        Assert.True(server.CPU.CopyToUser(Events, evt));
        Assert.Equal(0, Invoke(server, 21, epoll, 1, serverFd, Events)); // epoll_ctl(EPOLL_CTL_ADD)
        Assert.Equal(0, Invoke(server, 22, epoll, Events, 1, 0)); // epoll_pwait
        Assert.Equal(-(long)Errno.EAGAIN, ExchangeResult(server, serverFd, [], read: true));

        var requestText = new string('r', payloadSize);
        var request = MakeTransaction(client, Transaction, code: 42, requestText);
        Put32(request, 24, 0x12); // FLAG_COLLECT_NOTED_APP_OPS | TF_ACCEPT_FDS
        Assert.Equal(Complete, U32(WriteRead(client, clientFd, request, read: true)));
        Assert.Equal(1, Invoke(server, 22, epoll, Events, 1, 0));
        Assert.Equal(0x1234UL, U64(Read(server, Events, 16), 8));
        var incoming = WriteRead(server, serverFd, [], read: true);
        Assert.Equal(BrTransaction, U32(incoming));
        Assert.Equal(42u, U32(incoming, 20));
        Assert.Equal(0x12u, U32(incoming, 24));
        Assert.Equal((uint)client.Process.TGID, U32(incoming, 28));
        Assert.Equal(serverArena, U64(incoming, 52));
        Assert.Equal(requestText, Encoding.ASCII.GetString(Read(server, serverArena, payloadSize)));
        var padding = ((payloadSize + 7) & ~7) - payloadSize;
        if (padding != 0)
            Assert.Equal(new byte[padding], Read(server, serverArena + (ulong)payloadSize, padding));
        Assert.Equal(0, Invoke(server, 22, epoll, Events, 1, 0));
        Assert.False(server.CPU.CopyToUser(serverArena, [1]));

        var reply = MakeTransaction(server, Reply, code: 0, "response");
        Assert.Equal(Complete, U32(WriteRead(server, serverFd, reply, read: true)));
        var response = WriteRead(client, clientFd, [], read: true);
        Assert.Equal(BrReply, U32(response));
        Assert.Equal(clientArena, U64(response, 52));
        Assert.Equal("response", Encoding.ASCII.GetString(Read(client, clientArena, 8)));
        Assert.Empty(WriteRead(server, serverFd, Command(FreeBuffer, serverArena)));
        Assert.Empty(WriteRead(client, clientFd, Command(FreeBuffer, clientArena)));
        Assert.Equal(-(long)Errno.EINVAL, ExchangeResult(client, clientFd, Command(FreeBuffer, clientArena)));

        Assert.Equal(Complete, U32(WriteRead(client, clientFd, request, read: true)));
        Assert.Equal(0, Invoke(server, 57, serverFd)); // close before reading the next request
        Assert.Equal(DeadReply, U32(WriteRead(client, clientFd, [], read: true)));
        Assert.Equal(0, Invoke(client, 57, vendorFd));
        Assert.Equal(0, Invoke(client, 57, clientFd));
    }

    [Fact]
    public async Task BinderRequestsOneWorkerBeforeDispatchingWhenNoLooperIsWaiting()
    {
        const uint setMaxThreads = 0x40046205, registerLooper = 0x630b, spawnLooper = 0x720d;
        using var env = new SyscallTestEnv(architecture: GuestArchitecture.AArch64);
        env.Scheduler.RegisterProcess(env.Process);
        env.Sm.MountStandardDev();
        env.Sm.RegisterAndroidBinderDevices();

        var manager = env.Task;
        var first = await manager.Clone((int)Signal.SIGCHLD, 0, 0, 0, 0);
        var second = await manager.Clone((int)Signal.SIGCHLD, 0, 0, 0, 0);
        var managerFd = (uint)Open(manager, "/dev/binder");
        var firstFd = (uint)Open(first, "/dev/binder");
        var secondFd = (uint)Open(second, "/dev/binder");
        MapArena(manager, managerFd, 0x30000);
        MapArena(first, firstFd, 0x40000);
        MapArena(second, secondFd, 0x50000);
        Assert.Equal(0, Invoke(manager, 29, managerFd, SetContextManager, 0));
        Assert.True(manager.CPU.CopyToUser(Data, [1, 0, 0, 0]));
        Assert.Equal(0, Invoke(manager, 29, managerFd, setMaxThreads, Data));
        Assert.Empty(WriteRead(manager, managerFd, Command(EnterLooper)));

        Assert.Equal(Complete, U32(WriteRead(first, firstFd, MakeTransaction(first, Transaction, 1, ""), read: true)));
        var incoming = WriteRead(manager, managerFd, [], read: true);
        Assert.Equal(spawnLooper, U32(incoming));
        Assert.Equal(BrTransaction, U32(incoming, 4));

        var worker = await manager.Clone(0x10d00, 0, 0, 0, 0); // CLONE_THREAD | CLONE_SIGHAND | CLONE_FILES | CLONE_VM
        Assert.Empty(WriteRead(worker, managerFd, Command(registerLooper)));
        Assert.Equal(Complete, U32(WriteRead(second, secondFd, MakeTransaction(second, Transaction, 2, ""), read: true)));
        Assert.Equal(BrTransaction, U32(WriteRead(worker, managerFd, [], read: true)));
        Assert.Equal(Complete, U32(WriteRead(worker, managerFd, MakeTransaction(worker, Reply, 0, ""), read: true)));
        Assert.Equal(BrReply, U32(WriteRead(second, secondFd, [], read: true)));
        Assert.Equal(Complete, U32(WriteRead(manager, managerFd, MakeTransaction(manager, Reply, 0, ""), read: true)));
        Assert.Equal(BrReply, U32(WriteRead(first, firstFd, [], read: true)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TargetIsPinnedUntilLastRequestBufferIsFreed(bool oneWay)
    {
        const ulong pointer = 0x1122, cookie = 0x3344;
        using var env = new SyscallTestEnv(architecture: GuestArchitecture.AArch64);
        env.Scheduler.RegisterProcess(env.Process);
        env.Sm.MountStandardDev();
        env.Sm.RegisterAndroidBinderDevices();
        var caller = env.Task;
        var owner = await caller.Clone((int)Signal.SIGCHLD, 0, 0, 0, 0);
        var client = (uint)Open(caller, "/dev/binder");
        var server = (uint)Open(owner, "/dev/binder");
        MapArena(caller, client, 0x30000);
        MapArena(owner, server, 0x40000);
        Assert.Equal(0, Invoke(caller, 29, client, SetContextManager, 0));
        Assert.Empty(WriteRead(caller, client, Command(EnterLooper)));
        Assert.Empty(WriteRead(owner, server, Command(EnterLooper)));
        var export = MakeObjectTransaction(owner, Transaction, 1, 0x73622a85, pointer, cookie);
        var notifications = WriteRead(owner, server, export, read: true);
        Assert.Equal(0x80107208u, U32(notifications, 20));
        Assert.Empty(WriteRead(owner, server,
            [.. PairCommand(0x40106308, pointer, cookie), .. PairCommand(0x40106309, pointer, cookie)]));
        var registration = U64(WriteRead(caller, client, [], read: true), 52);
        var handle = U32(Read(caller, registration, 24), 8);
        Assert.Equal(Complete, U32(WriteRead(caller, client, MakeTransaction(caller, Reply, 0, ""), read: true)));
        Assert.Equal(BrReply, U32(WriteRead(owner, server, [], read: true)));

        var call = MakeTransaction(caller, Transaction, 7, "");
        Put32(call, 4, handle);
        Put32(call, 24, oneWay ? 1u : 0u);
        Assert.Equal(Complete, U32(WriteRead(caller, client, call, read: true)));
        if (oneWay) Assert.Equal(Complete, U32(WriteRead(caller, client, call, read: true)));
        // Drop the only external strong reference before the owner processes the request.
        Assert.Empty(WriteRead(caller, client, Command(FreeBuffer, registration)));
        var request = WriteRead(owner, server, [], read: true);
        Assert.Equal(BrTransaction, U32(request));
        var files = new Dictionary<int, LinuxFile>
        {
            [1] = caller.Process.Syscalls.GetFD((int)client, caller)!,
            [2] = owner.Process.Syscalls.GetFD((int)server, owner)!
        };
        var arena = 0;
        var graph = ((BinderDeviceInode)files[1].OpenedInode!).CaptureIdleCheckpoint(files, _ => arena++);
        var allocations = graph.Connections.Single(c => c.Description == 2).Allocations;
        Assert.Equal(oneWay ? 2 : 1, allocations.Count(a =>
            (oneWay ? a.OneWayNodePointer : a.SyncTargetPointer) == pointer));
        if (oneWay)
        {
            request = WriteRead(owner, server, Command(FreeBuffer, U64(request, 52)), read: true);
            Assert.Equal(BrTransaction, U32(request));
        }
        else
        {
            var reply = WriteRead(owner, server, MakeTransaction(owner, Reply, 0, ""), read: true);
            Assert.Equal(4, reply.Length);
            Assert.Equal(Complete, U32(reply));
        }
        Assert.Equal(-(long)Errno.EAGAIN, ExchangeResult(owner, server, [], read: true));
        var released = WriteRead(owner, server, Command(FreeBuffer, U64(request, 52)), read: true);
        Assert.Equal(0x80107209u, U32(released));
        Assert.Equal(pointer, U64(released, 4));
        Assert.Equal(0x8010720au, U32(released, 20));
        Assert.Equal(40, released.Length);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task BinderObjectsCanBePublishedForwardedCalledAndWatched(int deathStage)
    {
        const uint typeBinder = 0x73622a85, typeHandle = 0x73682a85;
        const uint incRefs = 0x40046304, acquire = 0x40046305;
        const uint incRefsDone = 0x40106308, acquireDone = 0x40106309;
        const uint brIncRefs = 0x80107207, brAcquire = 0x80107208;
        const uint requestDeath = 0x400c630e, clearDeath = 0x400c630f, deadBinderDone = 0x40086310, brDeadBinder = 0x8008720f;
        const ulong binderPointer = 0x1122, binderCookie = 0x3344, deathCookie = 0x12345678;

        using var env = new SyscallTestEnv(architecture: GuestArchitecture.AArch64);
        env.Scheduler.RegisterProcess(env.Process);
        env.Sm.MountStandardDev();
        env.Sm.RegisterAndroidBinderDevices();
        var manager = env.Task;
        var publisher = await manager.Clone((int)Signal.SIGCHLD, 0, 0, 0, 0);
        var consumer = await manager.Clone((int)Signal.SIGCHLD, 0, 0, 0, 0);
        var managerFd = (uint)Open(manager, "/dev/binder");
        var publisherFd = (uint)Open(publisher, "/dev/binder");
        var consumerFd = (uint)Open(consumer, "/dev/binder");
        MapArena(manager, managerFd, 0x30000);
        MapArena(publisher, publisherFd, 0x40000);
        MapArena(consumer, consumerFd, 0x50000);
        Assert.Equal(0, Invoke(manager, 29, managerFd, SetContextManager, 0));
        Assert.Empty(WriteRead(manager, managerFd, Command(EnterLooper)));
        Assert.Empty(WriteRead(publisher, publisherFd, Command(EnterLooper)));
        Assert.Empty(WriteRead(consumer, consumerFd, Command(EnterLooper)));

        // Export a local object to a registry. Kernel reference notifications pin the local object.
        var export = MakeObjectTransaction(publisher, Transaction, 1, typeBinder, binderPointer, binderCookie);
        Assert.Empty(WriteRead(publisher, publisherFd, export));
        var register = WriteRead(manager, managerFd, [], read: true);
        var earlyFiles = new Dictionary<int, LinuxFile>
        {
            [1] = manager.Process.Syscalls.GetFD((int)managerFd, manager)!,
            [2] = publisher.Process.Syscalls.GetFD((int)publisherFd, publisher)!,
            [3] = consumer.Process.Syscalls.GetFD((int)consumerFd, consumer)!
        };
        int earlyArena = 0;
        var earlyGraph = ((BinderDeviceInode)earlyFiles[1].OpenedInode!).CaptureIdleCheckpoint(earlyFiles, _ => earlyArena++);
        var pendingCommands = earlyGraph.Connections.Single(c => c.Description == 2).Threads.Single().NodeMessages!;
        Assert.Equal(new[] { brIncRefs, brAcquire, Complete }, pendingCommands.Select(message => message.Command));
        var notification = WriteRead(publisher, publisherFd, [], read: true);
        Assert.Equal(brIncRefs, U32(notification));
        Assert.Equal(binderPointer, U64(notification, 4));
        Assert.Equal(binderCookie, U64(notification, 12));
        Assert.Equal(brAcquire, U32(notification, 20));
        Assert.Equal(Complete, U32(notification, 40));
        Assert.Empty(WriteRead(publisher, publisherFd,
            [.. PairCommand(incRefsDone, binderPointer, binderCookie), .. PairCommand(acquireDone, binderPointer, binderCookie)]));
        Assert.Equal(BrTransaction, U32(register));
        var registrationData = U64(register, 52);
        var objectData = Read(manager, registrationData, 24);
        Assert.Equal(typeHandle, U32(objectData));
        Assert.Equal(0UL, U64(objectData, 16));
        var managerHandle = U32(objectData, 8);
        Assert.NotEqual(0u, managerHandle);
        Assert.Equal(8UL, U64(register, 44));
        Assert.Equal(0UL, U64(Read(manager, U64(register, 60), 8), 0));
        Assert.Equal(Complete, U32(WriteRead(manager, managerFd,
            [.. HandleCommand(incRefs, managerHandle), .. HandleCommand(acquire, managerHandle),
                .. Command(FreeBuffer, registrationData), .. MakeTransaction(manager, Reply, 0, "")], read: true)));
        Assert.Equal(BrReply, U32(WriteRead(publisher, publisherFd, [], read: true)));

        // Resolve through a second process and retain the returned handle after freeing its parcel.
        Assert.Equal(Complete, U32(WriteRead(consumer, consumerFd,
            MakeTransaction(consumer, Transaction, 2, ""), read: true)));
        Assert.Equal(BrTransaction, U32(WriteRead(manager, managerFd, [], read: true)));
        var resolve = MakeObjectTransaction(manager, Reply, 0, typeHandle, managerHandle, 0);
        Assert.Equal(Complete, U32(WriteRead(manager, managerFd, resolve, read: true)));
        var resolved = WriteRead(consumer, consumerFd, [], read: true);
        Assert.Equal(BrReply, U32(resolved));
        var resolvedBuffer = U64(resolved, 52);
        var handleData = Read(consumer, resolvedBuffer, 24);
        Assert.Equal(typeHandle, U32(handleData));
        var consumerHandle = U32(handleData, 8);
        Assert.NotEqual(0u, consumerHandle);
        var watch = new byte[16];
        Put32(watch, 0, requestDeath);
        Put32(watch, 4, consumerHandle);
        Put64(watch, 8, deathCookie);
        var clearWatch = watch.ToArray(); Put32(clearWatch, 0, clearDeath);
        Assert.Empty(WriteRead(consumer, consumerFd,
            [.. HandleCommand(incRefs, consumerHandle), .. HandleCommand(acquire, consumerHandle),
                .. watch, .. clearWatch, .. watch]));

        // Preserve the live object graph and death watch across a checkpoint.
        var originalFiles = new Dictionary<int, LinuxFile>
        {
            [1] = manager.Process.Syscalls.GetFD((int)managerFd, manager)!,
            [2] = publisher.Process.Syscalls.GetFD((int)publisherFd, publisher)!,
            [3] = consumer.Process.Syscalls.GetFD((int)consumerFd, consumer)!
        };
        var arenaBytes = new Dictionary<int, byte[]>();
        var arenaId = 0;
        var graph = ((BinderDeviceInode)originalFiles[1].OpenedInode!).CaptureIdleCheckpoint(originalFiles, file =>
        {
            var bytes = new byte[4096];
            Assert.Equal(bytes.Length, file.OpenedInode!.ReadToHost(null, file, bytes, 0));
            arenaBytes.Add(arenaId, bytes);
            return arenaId++;
        });
        graph = JsonSerializer.Deserialize<BinderIdleCheckpoint>(JsonSerializer.Serialize(graph))!;
        Assert.Contains(graph.Connections.SelectMany(c => c.Allocations), allocation => allocation.References?.Count > 0);
        Assert.Contains(graph.Connections.Single(c => c.Description == 3).Threads.SelectMany(t => t.NodeMessages ?? []),
            message => message.Command == 0x80087210 && message.Cookie == deathCookie);
        var pendingNode = graph.Nodes.Single(node => node.Pointer == binderPointer);
        pendingNode.WeakAwaitingAck = true;
        pendingNode.StrongAwaitingAck = true;
        graph.Connections.Single(c => c.Description == 2).IncomingNodeMessages =
        [
            new BinderNodeMessageCheckpoint { Command = brIncRefs, Pointer = binderPointer, Cookie = binderCookie },
            new BinderNodeMessageCheckpoint { Command = brAcquire, Pointer = binderPointer, Cookie = binderCookie }
        ];
        using var restoredEnv = new SyscallTestEnv(architecture: GuestArchitecture.AArch64);
        restoredEnv.Scheduler.RegisterProcess(restoredEnv.Process);
        restoredEnv.Sm.MountStandardDev();
        restoredEnv.Sm.RegisterAndroidBinderDevices();
        manager = restoredEnv.Task;
        publisher = await manager.Clone((int)Signal.SIGCHLD, 0, 0, 0, 0);
        consumer = await manager.Clone((int)Signal.SIGCHLD, 0, 0, 0, 0);
        var owners = new[] { manager, publisher, consumer };
        var addresses = new ulong[] { 0x30000, 0x40000, 0x50000 };
        var backings = new Dictionary<int, LinuxFile>();
        var restoredFiles = new Dictionary<int, LinuxFile>();
        var restoredFds = new uint[3];
        for (var i = 0; i < owners.Length; i++)
        {
            var temporary = (uint)Open(owners[i], "/dev/binder");
            MapArena(owners[i], temporary, addresses[i]);
            var backing = owners[i].Process.Mem.FindVmArea(addresses[i])!.File!;
            var saved = graph.Connections.Single(c => c.Description == i + 1);
            Assert.Equal(4096, backing.OpenedInode!.WriteFromHost(null, backing, arenaBytes[saved.ArenaFile!.Value], 0));
            backings.Add(saved.ArenaFile.Value, backing);
            Assert.Equal(0, Invoke(owners[i], 57, temporary));
            restoredFds[i] = (uint)Open(owners[i], "/dev/binder");
            restoredFiles.Add(i + 1, owners[i].Process.Syscalls.GetFD((int)restoredFds[i], owners[i])!);
        }
        managerFd = restoredFds[0]; publisherFd = restoredFds[1]; consumerFd = restoredFds[2];
        var restoredBinder = (BinderDeviceInode)restoredFiles[1].OpenedInode!;
        var restoredTasks = owners.ToDictionary(t => t.TID);
        graph.References[0].StrongCount++;
        Assert.Throws<InvalidDataException>(() => restoredBinder.RestoreIdleCheckpoint(graph, restoredFiles, restoredTasks, id => backings[id]));
        graph.References[0].StrongCount--;
        var escrow = graph.Connections.SelectMany(c => c.Allocations).SelectMany(a => a.References ?? []).First();
        var savedHandle = escrow.Handle;
        escrow.Handle = uint.MaxValue;
        Assert.Throws<InvalidDataException>(() => restoredBinder.RestoreIdleCheckpoint(graph, restoredFiles, restoredTasks, id => backings[id]));
        escrow.Handle = savedHandle;
        restoredBinder.RestoreIdleCheckpoint(graph, restoredFiles, restoredTasks, id => backings[id]);
        var clearDone = WriteRead(consumer, consumerFd, [], read: true);
        Assert.Equal(0x80087210u, U32(clearDone)); Assert.Equal(deathCookie, U64(clearDone, 4));
        Assert.Equal(-(long)Errno.EAGAIN, ExchangeResult(consumer, consumerFd, [], read: true));
        var recaptured = restoredBinder.CaptureIdleCheckpoint(restoredFiles,
            file => backings.Single(pair => ReferenceEquals(pair.Value, file)).Key);
        Assert.Equal(new[] { brIncRefs, brAcquire }, recaptured.Connections.Single(c => c.Description == 2)
            .IncomingNodeMessages!.Select(message => message.Command));
        var restoredNotifications = WriteRead(publisher, publisherFd, [], read: true);
        Assert.Equal(brIncRefs, U32(restoredNotifications));
        Assert.Equal(brAcquire, U32(restoredNotifications, 20));
        Assert.Empty(WriteRead(publisher, publisherFd,
            [.. PairCommand(incRefsDone, binderPointer, binderCookie), .. PairCommand(acquireDone, binderPointer, binderCookie)]));
        Assert.Equal(-(long)Errno.EAGAIN, ExchangeResult(publisher, publisherFd, [], read: true));
        Assert.Empty(WriteRead(consumer, consumerFd, Command(FreeBuffer, resolvedBuffer)));

        var call = MakeTransaction(consumer, Transaction, 77, "hello");
        Put32(call, 4, consumerHandle);
        Assert.Equal(Complete, U32(WriteRead(consumer, consumerFd, call, read: true)));
        var invoked = WriteRead(publisher, publisherFd, [], read: true);
        Assert.Equal(BrTransaction, U32(invoked));
        Assert.Equal(binderPointer, U64(invoked, 4));
        Assert.Equal(binderCookie, U64(invoked, 12));
        Assert.Equal(77u, U32(invoked, 20));
        Assert.Equal("hello", Encoding.ASCII.GetString(Read(publisher, U64(invoked, 52), 5)));

        // While serving the consumer, the publisher can call an independent third process.
        Assert.Equal(Complete, U32(WriteRead(publisher, publisherFd,
            MakeTransaction(publisher, Transaction, 3, ""), read: true)));
        var nested = WriteRead(manager, managerFd, [], read: true);
        Assert.Equal(BrTransaction, U32(nested));
        Assert.Equal(3u, U32(nested, 20));
        Assert.Equal(Complete, U32(WriteRead(manager, managerFd,
            [.. Command(FreeBuffer, U64(nested, 52)), .. MakeTransaction(manager, Reply, 0, "")], read: true)));
        var nestedReply = WriteRead(publisher, publisherFd, [], read: true);
        Assert.Equal(BrReply, U32(nestedReply));
        Assert.Empty(WriteRead(publisher, publisherFd, Command(FreeBuffer, U64(nestedReply, 52))));

        Assert.Equal(Complete, U32(WriteRead(publisher, publisherFd,
            [.. Command(FreeBuffer, U64(invoked, 52)), .. MakeTransaction(publisher, Reply, 0, "ok")], read: true)));
        Assert.Equal(BrReply, U32(WriteRead(consumer, consumerFd, [], read: true)));

        // One-way calls run in submission order on a node, advancing when its previous buffer is freed.
        Put32(call, 24, 1);
        Assert.Equal(Complete, U32(WriteRead(consumer, consumerFd, call, read: true)));
        Put32(call, 20, 78);
        Assert.Equal(Complete, U32(WriteRead(consumer, consumerFd, call, read: true)));
        var first = WriteRead(publisher, publisherFd, [], read: true);
        Assert.Equal(77u, U32(first, 20));
        Assert.Equal(0u, U32(first, 28)); // a one-way transaction has no calling PID
        Assert.Equal(-(long)Errno.EAGAIN, ExchangeResult(publisher, publisherFd, [], read: true));
        if (deathStage == 3)
        {
            // Closing the target drops its queued one-way and frees its delivered buffer.
            // The node's in-flight bit remains set on this closed owner, but cannot run again.
            Assert.Equal(0, Invoke(publisher, 57, publisherFd));
            restoredFiles.Remove(2);
            var retiredOwner = restoredBinder.CaptureIdleCheckpoint(restoredFiles,
                file => backings.Single(pair => ReferenceEquals(pair.Value, file)).Key);
            Assert.Single(retiredOwner.ClosedOwners!);
            Assert.False(Assert.Single(retiredOwner.Nodes.Where(node => node.Pointer == binderPointer)).OneWayInFlight);
            var deathNotice = WriteRead(consumer, consumerFd, [], read: true);
            Assert.Equal(brDeadBinder, U32(deathNotice)); Assert.Equal(deathCookie, U64(deathNotice, 4));
            Assert.Empty(WriteRead(consumer, consumerFd, Command(deadBinderDone, deathCookie)));
            Assert.Equal(0, Invoke(consumer, 57, consumerFd)); Assert.Equal(0, Invoke(manager, 57, managerFd));
            return;
        }
        var oneWayBytes = new Dictionary<int, byte[]>();
        int oneWayArena = 0;
        var oneWayGraph = restoredBinder.CaptureIdleCheckpoint(restoredFiles, file =>
        {
            var bytes = new byte[4096];
            Assert.Equal(bytes.Length, file.OpenedInode!.ReadToHost(null, file, bytes, 0));
            oneWayBytes.Add(oneWayArena, bytes);
            return oneWayArena++;
        });
        oneWayGraph = JsonSerializer.Deserialize<BinderIdleCheckpoint>(JsonSerializer.Serialize(oneWayGraph))!;
        Assert.Single(oneWayGraph.Nodes.Where(node => node.OneWayInFlight));
        using var oneWayEnv = new SyscallTestEnv(architecture: GuestArchitecture.AArch64);
        oneWayEnv.Scheduler.RegisterProcess(oneWayEnv.Process);
        oneWayEnv.Sm.MountStandardDev(); oneWayEnv.Sm.RegisterAndroidBinderDevices();
        manager = oneWayEnv.Task;
        publisher = await manager.Clone((int)Signal.SIGCHLD, 0, 0, 0, 0);
        consumer = await manager.Clone((int)Signal.SIGCHLD, 0, 0, 0, 0);
        owners = [manager, publisher, consumer];
        backings = new Dictionary<int, LinuxFile>(); restoredFiles = new Dictionary<int, LinuxFile>();
        for (var i = 0; i < owners.Length; i++)
        {
            var temporary = (uint)Open(owners[i], "/dev/binder");
            MapArena(owners[i], temporary, addresses[i]);
            var backing = owners[i].Process.Mem.FindVmArea(addresses[i])!.File!;
            var saved = oneWayGraph.Connections.Single(c => c.Description == i + 1);
            Assert.Equal(4096, backing.OpenedInode!.WriteFromHost(null, backing, oneWayBytes[saved.ArenaFile!.Value], 0));
            backings.Add(saved.ArenaFile.Value, backing);
            Assert.Equal(0, Invoke(owners[i], 57, temporary));
            restoredFds[i] = (uint)Open(owners[i], "/dev/binder");
            restoredFiles.Add(i + 1, owners[i].Process.Syscalls.GetFD((int)restoredFds[i], owners[i])!);
        }
        managerFd = restoredFds[0]; publisherFd = restoredFds[1]; consumerFd = restoredFds[2];
        restoredBinder = (BinderDeviceInode)restoredFiles[1].OpenedInode!;
        var queuedOneWay = Assert.Single(Assert.Single(oneWayGraph.Nodes.Where(node => node.OneWayInFlight)).DeferredOneWay!);
        var savedBuffer = queuedOneWay.Buffer;
        queuedOneWay.Buffer++;
        Assert.Throws<InvalidDataException>(() => restoredBinder.RestoreIdleCheckpoint(oneWayGraph, restoredFiles,
            owners.ToDictionary(t => t.TID), id => backings[id]));
        queuedOneWay.Buffer = savedBuffer;
        restoredBinder.RestoreIdleCheckpoint(oneWayGraph, restoredFiles, owners.ToDictionary(t => t.TID), id => backings[id]);
        var second = WriteRead(publisher, publisherFd, Command(FreeBuffer, U64(first, 52)), read: true);
        Assert.Equal(78u, U32(second, 20));
        Assert.Empty(WriteRead(publisher, publisherFd, Command(FreeBuffer, U64(second, 52))));

        Assert.Equal(0, Invoke(publisher, 57, publisherFd));
        if (deathStage != 1)
        {
            var dead = WriteRead(consumer, consumerFd, [], read: true);
            Assert.Equal(brDeadBinder, U32(dead)); Assert.Equal(deathCookie, U64(dead, 4));
        }
        if (deathStage == 0)
        {
            Assert.Empty(WriteRead(consumer, consumerFd, Command(deadBinderDone, deathCookie)));
            var deadClear = WriteRead(consumer, consumerFd, clearWatch, read: true);
            Assert.Equal(0x80087210u, U32(deadClear)); Assert.Equal(deathCookie, U64(deadClear, 4));
        }
        else Assert.Empty(WriteRead(consumer, consumerFd, clearWatch));
        restoredFiles.Remove(2);
        var deadBytes = new Dictionary<int, byte[]>(); int deadArena = 0;
        var deadGraph = restoredBinder.CaptureIdleCheckpoint(restoredFiles, file =>
        {
            var bytes = new byte[4096];
            Assert.Equal(bytes.Length, file.OpenedInode!.ReadToHost(null, file, bytes, 0));
            deadBytes.Add(deadArena, bytes); return deadArena++;
        });
        deadGraph = JsonSerializer.Deserialize<BinderIdleCheckpoint>(JsonSerializer.Serialize(deadGraph))!;
        Assert.Single(deadGraph.ClosedOwners!);
        using var deadEnv = new SyscallTestEnv(architecture: GuestArchitecture.AArch64);
        deadEnv.Scheduler.RegisterProcess(deadEnv.Process); deadEnv.Sm.MountStandardDev(); deadEnv.Sm.RegisterAndroidBinderDevices();
        manager = deadEnv.Task;
        _ = await manager.Clone((int)Signal.SIGCHLD, 0, 0, 0, 0); // Preserve the consumer PID gap.
        consumer = await manager.Clone((int)Signal.SIGCHLD, 0, 0, 0, 0);
        var deadFiles = new Dictionary<int, LinuxFile>(); var deadBackings = new Dictionary<int, LinuxFile>();
        foreach (var (id, owner, address) in new[] { (1, manager, 0x30000UL), (3, consumer, 0x50000UL) })
        {
            var temporary = (uint)Open(owner, "/dev/binder"); MapArena(owner, temporary, address);
            var backing = owner.Process.Mem.FindVmArea(address)!.File!;
            var saved = deadGraph.Connections.Single(c => c.Description == id);
            Assert.Equal(4096, backing.OpenedInode!.WriteFromHost(null, backing, deadBytes[saved.ArenaFile!.Value], 0));
            deadBackings.Add(saved.ArenaFile.Value, backing);
            Assert.Equal(0, Invoke(owner, 57, temporary));
            var fd = (uint)Open(owner, "/dev/binder");
            if (id == 1) managerFd = fd; else consumerFd = fd;
            deadFiles.Add(id, owner.Process.Syscalls.GetFD((int)fd, owner)!);
        }
        var deadBinder = (BinderDeviceInode)deadFiles[1].OpenedInode!;
        var deadOwner = Assert.Single(deadGraph.ClosedOwners!); var savedOwnerPid = deadOwner.Pid;
        deadOwner.Pid = 0;
        Assert.Throws<InvalidDataException>(() => deadBinder.RestoreIdleCheckpoint(deadGraph, deadFiles,
            new[] { manager, consumer }.ToDictionary(t => t.TID), id => deadBackings[id]));
        deadOwner.Pid = savedOwnerPid;
        if (deathStage == 1)
        {
            var queuedDeath = Assert.Single(deadGraph.Connections.Single(connection => connection.Description == 3).IncomingNodeMessages!);
            var queuedList = deadGraph.Connections.Single(connection => connection.Description == 3).IncomingNodeMessages!;
            queuedList.Add(new BinderNodeMessageCheckpoint { Command = queuedDeath.Command, Cookie = queuedDeath.Cookie });
            Assert.Throws<InvalidDataException>(() => deadBinder.RestoreIdleCheckpoint(deadGraph, deadFiles,
                new[] { manager, consumer }.ToDictionary(t => t.TID), id => deadBackings[id]));
            queuedList.RemoveAt(queuedList.Count - 1);
        }
        deadBinder.RestoreIdleCheckpoint(deadGraph, deadFiles, new[] { manager, consumer }.ToDictionary(t => t.TID), id => deadBackings[id]);
        if (deathStage != 0)
        {
            if (deathStage == 1)
            {
                var deadNotification = WriteRead(consumer, consumerFd, [], read: true);
                Assert.Equal(brDeadBinder, U32(deadNotification)); Assert.Equal(deathCookie, U64(deadNotification, 4));
            }
            var completion = WriteRead(consumer, consumerFd, Command(deadBinderDone, deathCookie), read: true);
            Assert.Equal(0x80087210u, U32(completion)); Assert.Equal(deathCookie, U64(completion, 4));
            Assert.Equal(-(long)Errno.EAGAIN, ExchangeResult(consumer, consumerFd, [], read: true));
        }
        var deadCall = MakeTransaction(consumer, Transaction, 99, ""); Put32(deadCall, 4, consumerHandle);
        Assert.Equal(DeadReply, U32(WriteRead(consumer, consumerFd, deadCall, read: true)));
        Assert.Empty(WriteRead(consumer, consumerFd,
            [.. HandleCommand(0x40046306, consumerHandle), .. HandleCommand(0x40046307, consumerHandle)]));
        Assert.Equal(0, Invoke(consumer, 57, consumerFd));
        Assert.Equal(0, Invoke(manager, 57, managerFd));
    }

    [Fact]
    public async Task BinderReplyPassesOwnedFileReferencesOnlyWhenAccepted()
    {
        const uint typeFd = 0x66642a85, failedReply = 0x7211;
        using var env = new SyscallTestEnv(architecture: GuestArchitecture.AArch64);
        env.Scheduler.RegisterProcess(env.Process);
        env.Sm.MountStandardDev();
        env.Sm.RegisterAndroidBinderDevices();
        var server = env.Task;
        var client = await server.Clone((int)Signal.SIGCHLD, 0, 0, 0, 0);
        var serverFd = (uint)Open(server, "/dev/binder");
        var clientFd = (uint)Open(client, "/dev/binder");
        MapArena(server, serverFd, 0x30000);
        MapArena(client, clientFd, 0x40000);
        Assert.Equal(0, Invoke(server, 29, serverFd, SetContextManager, 0));
        Assert.Empty(WriteRead(server, serverFd, Command(EnterLooper)));

        var zeroFd = (uint)Open(server, "/dev/zero");
        var file = server.Process.Syscalls.GetFD((int)zeroFd, server);
        var request = MakeTransaction(client, Transaction, 1, "");
        Assert.Equal(Complete, U32(WriteRead(client, clientFd, request, read: true)));
        var incoming = WriteRead(server, serverFd, [], read: true);
        Assert.Equal(BrTransaction, U32(incoming));
        var reply = MakeObjectTransaction(server, Reply, 0, typeFd, zeroFd, 0);
        Assert.Equal(failedReply, U32(WriteRead(server, serverFd,
            [.. Command(FreeBuffer, U64(incoming, 52)), .. reply], read: true)));
        Assert.Equal(failedReply, U32(WriteRead(client, clientFd, [], read: true)));

        Put32(request, 24, 16); // TF_ACCEPT_FDS
        Assert.Equal(Complete, U32(WriteRead(client, clientFd, request, read: true)));
        incoming = WriteRead(server, serverFd, [], read: true);
        Assert.Equal(Complete, U32(WriteRead(server, serverFd,
            [.. Command(FreeBuffer, U64(incoming, 52)), .. reply], read: true)));
        Assert.Equal(0, Invoke(server, 57, zeroFd));
        Assert.Null(server.Process.Syscalls.GetFD((int)zeroFd, server));

        var response = WriteRead(client, clientFd, [], read: true);
        Assert.Equal(BrReply, U32(response));
        var buffer = U64(response, 52);
        var transferred = U32(Read(client, buffer, 24), 8);
        Assert.Equal(1, Invoke(client, 25, transferred, 1)); // F_GETFD returns FD_CLOEXEC.
        Assert.Same(file, client.Process.Syscalls.GetFD((int)transferred, client));
        Assert.Empty(WriteRead(client, clientFd, Command(FreeBuffer, buffer)));
        Assert.Equal(4, Invoke(client, 63, transferred, Data, 4));
        Assert.Equal(new byte[4], Read(client, Data, 4));
        Assert.Equal(0, Invoke(client, 57, transferred));

        // A receiver with no free descriptors gets a failed reply and no partial installs.
        zeroFd = (uint)Open(server, "/dev/zero");
        Assert.Equal(Complete, U32(WriteRead(client, clientFd, request, read: true)));
        incoming = WriteRead(server, serverFd, [], read: true);
        reply = MakeObjectTransaction(server, Reply, 0, typeFd, zeroFd, 0);
        Assert.Equal(Complete, U32(WriteRead(server, serverFd,
            [.. Command(FreeBuffer, U64(incoming, 52)), .. reply], read: true)));
        Assert.True(client.Process.TrySetResourceLimit(LinuxConstants.RLIMIT_NOFILE, new ResourceLimit(0, 1024)));
        Assert.Equal(failedReply, U32(WriteRead(client, clientFd, [], read: true)));

        Assert.Equal(0, Invoke(server, 57, zeroFd));
        Assert.Equal(0, Invoke(server, 57, serverFd));
        Assert.Equal(0, Invoke(client, 57, clientFd));
    }

    [Fact]
    public async Task BinderCopiesScatterGatherPayloadAndRebasesEmbeddedPointers()
    {
        const uint transactionSg = 0x40486311, replySg = 0x40486312;
        const uint typePtr = 0x70742a85, failedReply = 0x7211;
        using var env = new SyscallTestEnv(architecture: GuestArchitecture.AArch64);
        env.Scheduler.RegisterProcess(env.Process);
        env.Sm.MountStandardDev();
        env.Sm.RegisterAndroidBinderDevices();
        var server = env.Task;
        var client = await server.Clone((int)Signal.SIGCHLD, 0, 0, 0, 0);
        var serverFd = (uint)Open(server, "/dev/hwbinder");
        var clientFd = (uint)Open(client, "/dev/hwbinder");
        MapArena(server, serverFd, 0x30000);
        MapArena(client, clientFd, 0x40000);
        Assert.Equal(0, Invoke(server, 29, serverFd, SetContextManager, 0));
        Assert.Empty(WriteRead(server, serverFd, Command(EnterLooper)));

        byte[] payload = [1, 4, 7, 10, 13];
        var request = MakeScatterGather(client, transactionSg, payload);
        Assert.Equal(Complete, U32(WriteRead(client, clientFd, request, read: true)));
        Assert.True(client.CPU.CopyToUser(Data + 112, new byte[payload.Length]));
        var incoming = WriteRead(server, serverFd, [], read: true);
        Assert.Equal(BrTransaction, U32(incoming));
        var data = U64(incoming, 52);
        var objects = Read(server, data, 80);
        var parent = U64(objects, 8);
        var child = U64(objects, 48);
        Assert.Equal(typePtr, U32(objects));
        Assert.Equal(data + 96, parent);
        Assert.Equal(parent + 16, child);
        Assert.Equal(child, U64(Read(server, parent, 16), 8));
        Assert.Equal(payload, Read(server, child, payload.Length));

        payload = [12, 9, 6];
        var reply = MakeScatterGather(server, replySg, payload);
        Assert.Equal(Complete, U32(WriteRead(server, serverFd,
            [.. Command(FreeBuffer, data), .. reply], read: true)));
        var response = WriteRead(client, clientFd, [], read: true);
        Assert.Equal(BrReply, U32(response));
        data = U64(response, 52);
        objects = Read(client, data, 80);
        parent = U64(objects, 8);
        child = U64(objects, 48);
        Assert.Equal(child, U64(Read(client, parent, 16), 8));
        Assert.Equal(payload, Read(client, child, payload.Length));
        Assert.Empty(WriteRead(client, clientFd, Command(FreeBuffer, data)));

        request = MakeScatterGather(client, transactionSg, payload);
        Put64(request, 68, 16); // The specified SG storage cannot hold both buffers.
        Assert.Equal(failedReply, U32(WriteRead(client, clientFd, request, read: true)));
        request = MakeScatterGather(client, transactionSg, payload, parentOffset: 16);
        Assert.Equal(failedReply, U32(WriteRead(client, clientFd, request, read: true)));
        Assert.Equal(-(long)Errno.EAGAIN, ExchangeResult(server, serverFd, [], read: true));
        Assert.Equal(0, Invoke(server, 57, serverFd));
        Assert.Equal(0, Invoke(client, 57, clientFd));
    }

    private static byte[] MakeScatterGather(FiberTask task, uint command, byte[] payload, ulong parentOffset = 8)
    {
        const uint typePtr = 0x70742a85;
        var parcel = new byte[112 + payload.Length];
        Put32(parcel, 0, typePtr);
        Put64(parcel, 8, Data + 96);
        Put64(parcel, 16, 16);
        Put32(parcel, 40, typePtr);
        Put32(parcel, 44, 1); // BINDER_BUFFER_FLAG_HAS_PARENT
        Put64(parcel, 48, Data + 112);
        Put64(parcel, 56, (ulong)payload.Length);
        Put64(parcel, 72, parentOffset);
        Put64(parcel, 88, 40); // The first offset is zero and the second is 40.
        Put64(parcel, 104, Data + 112);
        payload.CopyTo(parcel, 112);
        Assert.True(task.CPU.CopyToUser(Data, parcel));

        var transaction = new byte[76];
        Put32(transaction, 0, command);
        Put64(transaction, 36, 80);
        Put64(transaction, 44, 16);
        Put64(transaction, 52, Data);
        Put64(transaction, 60, Data + 80);
        Put64(transaction, 68, 16UL + (ulong)((payload.Length + 7) & ~7));
        return transaction;
    }

    [Fact]
    public async Task BinderFdArraysRebaseNativeHandleDescriptorsAndReleaseThemWithParcel()
    {
        const uint failedReply = 0x7211;
        using var env = new SyscallTestEnv(architecture: GuestArchitecture.AArch64);
        env.Scheduler.RegisterProcess(env.Process);
        env.Sm.MountStandardDev();
        env.Sm.RegisterAndroidBinderDevices();
        var server = env.Task;
        var client = await server.Clone((int)Signal.SIGCHLD, 0, 0, 0, 0);
        var serverFd = (uint)Open(server, "/dev/hwbinder");
        var clientFd = (uint)Open(client, "/dev/hwbinder");
        MapArena(server, serverFd, 0x30000);
        MapArena(client, clientFd, 0x40000);
        Assert.Equal(0, Invoke(server, 29, serverFd, SetContextManager, 0));
        Assert.Empty(WriteRead(server, serverFd, Command(EnterLooper)));

        var sourceZero = (uint)Open(server, "/dev/zero");
        var sourceNull = (uint)Open(server, "/dev/null");
        var request = MakeTransaction(client, Transaction, 1, "");
        Put32(request, 24, 16); // TF_ACCEPT_FDS
        Assert.Equal(Complete, U32(WriteRead(client, clientFd, request, read: true)));
        var incoming = WriteRead(server, serverFd, [], read: true);
        var reply = MakeNativeHandleReply(server, sourceZero, sourceNull);
        Assert.Equal(Complete, U32(WriteRead(server, serverFd,
            [.. Command(FreeBuffer, U64(incoming, 52)), .. reply], read: true)));

        var response = WriteRead(client, clientFd, [], read: true);
        Assert.Equal(BrReply, U32(response));
        var buffer = U64(response, 52);
        var handle = U64(Read(client, buffer, 40), 8);
        var handleData = Read(client, handle, 24);
        Assert.Equal(2u, U32(handleData, 4));
        Assert.Equal(0x01234567u, U32(handleData, 20));
        var receiverZero = U32(handleData, 12);
        var receiverNull = U32(handleData, 16);
        Assert.Equal(1, Invoke(client, 25, receiverZero, 1));
        Assert.Equal(1, Invoke(client, 25, receiverNull, 1));
        Assert.Equal(4, Invoke(client, 63, receiverZero, Data, 4));
        Assert.Equal(0, Invoke(client, 63, receiverNull, Data, 4));
        var duplicate = (uint)Invoke(client, 25, receiverZero, 1030, 0);
        var sourceBinderFiles = new Dictionary<int, LinuxFile>
        {
            [1] = server.Process.Syscalls.GetFD((int)serverFd, server)!,
            [2] = client.Process.Syscalls.GetFD((int)clientFd, client)!
        };
        var arenas = new Dictionary<int, byte[]>(); int arenaId = 0;
        var parcelFiles = new Dictionary<int, LinuxFile>();
        var sourceBinder = (BinderDeviceInode)sourceBinderFiles[1].OpenedInode!;
        var graph = sourceBinder.CaptureIdleCheckpoint(sourceBinderFiles, backing =>
        {
            var bytes = new byte[4096]; Assert.Equal(4096, backing.OpenedInode!.ReadToHost(null, backing, bytes, 0));
            arenas.Add(arenaId, bytes); return arenaId++;
        }, parcel =>
        {
            var existing = parcelFiles.FirstOrDefault(pair => ReferenceEquals(pair.Value, parcel));
            if (existing.Value != null) return existing.Key;
            int id = parcelFiles.Count + 100; parcelFiles.Add(id, parcel); return id;
        });
        graph = JsonSerializer.Deserialize<BinderIdleCheckpoint>(JsonSerializer.Serialize(graph))!;
        Assert.Equal(2, Assert.Single(graph.Connections.Single(c => c.Description == 2).Allocations
            .Where(a => a.ParcelFdObligations != null)).ParcelFdObligations!.Count);
        using (var destination = new SyscallTestEnv(architecture: GuestArchitecture.AArch64))
        {
            destination.Scheduler.RegisterProcess(destination.Process);
            destination.Sm.MountStandardDev(); destination.Sm.RegisterAndroidBinderDevices();
            var targetServer = destination.Task;
            var targetClient = await targetServer.Clone((int)Signal.SIGCHLD, 0, 0, 0, 0);
            var targets = new[] { targetServer, targetClient };
            var restoredFiles = new Dictionary<int, LinuxFile>(); var restoredArenas = new Dictionary<int, LinuxFile>();
            uint targetClientFd = 0;
            for (int i = 0; i < targets.Length; i++)
            {
                var temporary = (uint)Open(targets[i], "/dev/hwbinder"); MapArena(targets[i], temporary, i == 0 ? 0x30000UL : 0x40000UL);
                var backing = targets[i].Process.Mem.FindVmArea(i == 0 ? 0x30000UL : 0x40000UL)!.File!;
                var saved = graph.Connections.Single(c => c.Description == i + 1);
                Assert.Equal(4096, backing.OpenedInode!.WriteFromHost(null, backing, arenas[saved.ArenaFile!.Value], 0));
                restoredArenas.Add(saved.ArenaFile.Value, backing);
                Assert.Equal(0, Invoke(targets[i], 57, temporary));
                var binderFd = (uint)Open(targets[i], "/dev/hwbinder"); if (i == 1) targetClientFd = binderFd;
                restoredFiles.Add(i + 1, targets[i].Process.Syscalls.GetFD((int)binderFd, targets[i])!);
            }
            var targetParcelFiles = new Dictionary<int, LinuxFile>();
            foreach (var item in graph.Connections.Single(c => c.Description == 2).Allocations
                         .SelectMany(a => a.ParcelFdObligations ?? []))
            {
                var path = parcelFiles[item.File].Dentry.Name.ToString();
                var targetFd = (uint)Open(targetClient, path == "zero" ? "/dev/zero" : "/dev/null");
                Assert.Equal(item.Fd, (int)targetFd);
                targetParcelFiles.Add(item.File, targetClient.Process.Syscalls.GetFD(item.Fd, targetClient)!);
            }
            var targetDuplicate = (uint)Invoke(targetClient, 25, receiverZero, 1030, 0);
            var targetBinder = (BinderDeviceInode)restoredFiles[1].OpenedInode!;
            targetBinder.RestoreIdleCheckpoint(graph, restoredFiles, targets.ToDictionary(task => task.TID),
                id => restoredArenas[id], id => targetParcelFiles[id]);
            Assert.Equal(0, Invoke(targetClient, 57, receiverZero));
            Assert.Equal(receiverZero, (uint)Invoke(targetClient, 24, targetDuplicate, receiverZero, 0));
            Assert.Empty(WriteRead(targetClient, targetClientFd, Command(FreeBuffer, buffer)));
            Assert.Equal(4, Invoke(targetClient, 63, receiverZero, Data, 4));
            Assert.Equal(-(long)Errno.EBADF, Invoke(targetClient, 25, receiverNull, 1));
        }
        // Reinstall the same open file description in the original numeric slot.
        // The parcel owns the old slot incarnation, not this replacement.
        Assert.Equal(0, Invoke(client, 57, receiverZero));
        Assert.Equal(receiverZero, (uint)Invoke(client, 24, duplicate, receiverZero, 0));
        int recaptureArena = 0;
        var afterReuse = sourceBinder.CaptureIdleCheckpoint(sourceBinderFiles, _ => recaptureArena++,
            parcel => parcelFiles.Single(pair => ReferenceEquals(pair.Value, parcel)).Key);
        Assert.Single(Assert.Single(afterReuse.Connections.Single(c => c.Description == 2).Allocations
            .Where(a => a.ParcelFdObligations != null)).ParcelFdObligations!);

        Assert.Empty(WriteRead(client, clientFd, Command(FreeBuffer, buffer)));
        Assert.Equal(4, Invoke(client, 63, receiverZero, Data, 4));
        Assert.Equal(-(long)Errno.EBADF, Invoke(client, 25, receiverNull, 1));
        Assert.Equal(4, Invoke(client, 63, duplicate, Data, 4));
        Assert.Equal(0, Invoke(client, 57, duplicate));
        Assert.Equal(0, Invoke(client, 57, receiverZero));

        // With one free slot, the two-FD delivery fails and leaves the slot available.
        Assert.Equal(Complete, U32(WriteRead(client, clientFd, request, read: true)));
        incoming = WriteRead(server, serverFd, [], read: true);
        Assert.Equal(Complete, U32(WriteRead(server, serverFd,
            [.. Command(FreeBuffer, U64(incoming, 52)), .. reply], read: true)));
        Assert.True(client.Process.TrySetResourceLimit(LinuxConstants.RLIMIT_NOFILE,
            new ResourceLimit(receiverZero + 1UL, 1024)));
        Assert.Equal(failedReply, U32(WriteRead(client, clientFd, [], read: true)));
        Assert.Equal(receiverZero, (uint)Open(client, "/dev/null"));
        Assert.Equal(0, Invoke(client, 57, receiverZero));
        Assert.Equal(0, Invoke(server, 57, sourceZero));
        Assert.Equal(0, Invoke(server, 57, sourceNull));
        Assert.Equal(0, Invoke(server, 57, serverFd));
        Assert.Equal(0, Invoke(client, 57, clientFd));
    }

    private static byte[] MakeNativeHandleReply(FiberTask task, uint firstFd, uint secondFd)
    {
        const uint typePtr = 0x70742a85, typeFdArray = 0x66646185;
        var parcel = new byte[112];
        Put32(parcel, 0, typePtr);
        Put64(parcel, 8, Data + 88);
        Put64(parcel, 16, 24);
        Put32(parcel, 40, typeFdArray);
        Put64(parcel, 48, 2);
        Put64(parcel, 64, 12); // native_handle_t::data
        Put64(parcel, 80, 40);
        Put32(parcel, 88, 12); // native_handle_t header size
        Put32(parcel, 92, 2);
        Put32(parcel, 96, 1);
        Put32(parcel, 100, firstFd);
        Put32(parcel, 104, secondFd);
        Put32(parcel, 108, 0x01234567);
        Assert.True(task.CPU.CopyToUser(Data, parcel));

        var transaction = new byte[76];
        Put32(transaction, 0, 0x40486312); // BC_REPLY_SG
        Put64(transaction, 36, 72);
        Put64(transaction, 44, 16);
        Put64(transaction, 52, Data);
        Put64(transaction, 60, Data + 72);
        Put64(transaction, 68, 24);
        return transaction;
    }

    [Fact]
    public async Task BinderNestedCallbackReachesCallingThreadWithoutRegisteredLooper()
    {
        const uint typeBinder = 0x73622a85;
        using var env = new SyscallTestEnv(architecture: GuestArchitecture.AArch64);
        env.Scheduler.RegisterProcess(env.Process);
        env.Sm.MountStandardDev();
        env.Sm.RegisterAndroidBinderDevices();
        var server = env.Task;
        var client = await server.Clone((int)Signal.SIGCHLD, 0, 0, 0, 0);
        var serverFd = (uint)Open(server, "/dev/hwbinder");
        var clientFd = (uint)Open(client, "/dev/hwbinder");
        MapArena(server, serverFd, 0x30000);
        MapArena(client, clientFd, 0x40000);
        Assert.Equal(0, Invoke(server, 29, serverFd, SetContextManager, 0));
        Assert.Empty(WriteRead(server, serverFd, Command(EnterLooper)));

        // Like HWC registerCallback, the first call carries an interface implemented by the caller.
        var request = MakeObjectTransaction(client, Transaction, 10, typeBinder, 0x1234, 0x5678);
        var sent = WriteRead(client, clientFd, request, read: true);
        Assert.Equal(Complete, U32(sent, 40));
        var incoming = WriteRead(server, serverFd, [], read: true);
        var incomingBuffer = U64(incoming, 52);
        var callbackHandle = U32(Read(server, incomingBuffer, 24), 8);

        var nested = MakeTransaction(server, Transaction, 11, "hotplug");
        Put32(nested, 4, callbackHandle);
        Assert.Equal(Complete, U32(WriteRead(server, serverFd, nested, read: true)));
        var callback = WriteRead(client, clientFd, [], read: true);
        Assert.Equal(BrTransaction, U32(callback));
        Assert.Equal(0x1234UL, U64(callback, 4));
        Assert.Equal(11u, U32(callback, 20));
        Assert.Equal("hotplug", Encoding.ASCII.GetString(Read(client, U64(callback, 52), 7)));
        Assert.Equal(Complete, U32(WriteRead(client, clientFd,
            [.. Command(FreeBuffer, U64(callback, 52)), .. MakeTransaction(client, Reply, 0, "ack")], read: true)));
        var callbackReply = WriteRead(server, serverFd, [], read: true);
        Assert.Equal(BrReply, U32(callbackReply));
        Assert.Equal("ack", Encoding.ASCII.GetString(Read(server, U64(callbackReply, 52), 3)));

        Assert.Equal(Complete, U32(WriteRead(server, serverFd,
            [.. Command(FreeBuffer, U64(callbackReply, 52)), .. Command(FreeBuffer, incomingBuffer),
                .. MakeTransaction(server, Reply, 0, "registered")], read: true)));
        var response = WriteRead(client, clientFd, [], read: true);
        Assert.Equal(BrReply, U32(response));
        Assert.Equal("registered", Encoding.ASCII.GetString(Read(client, U64(response, 52), 10)));
        Assert.Equal(0, Invoke(server, 57, serverFd));
        Assert.Equal(0, Invoke(client, 57, clientFd));
    }

    [Fact]
    public async Task BinderRequestFailsWhenServingThreadExitsWhileItsProcessLives()
    {
        using var env = new SyscallTestEnv(architecture: GuestArchitecture.AArch64);
        env.Scheduler.RegisterProcess(env.Process);
        env.Sm.MountStandardDev();
        env.Sm.RegisterAndroidBinderDevices();
        var manager = env.Task;
        var client = await manager.Clone((int)Signal.SIGCHLD, 0, 0, 0, 0);
        var managerFd = (uint)Open(manager, "/dev/binder");
        var clientFd = (uint)Open(client, "/dev/binder");
        MapArena(manager, managerFd, 0x30000);
        MapArena(client, clientFd, 0x40000);
        Assert.Equal(0, Invoke(manager, 29, managerFd, SetContextManager, 0));
        var worker = await manager.Clone(0x10d00, 0, 0, 0, 0); // CLONE_THREAD | CLONE_SIGHAND | CLONE_FILES | CLONE_VM
        Assert.Empty(WriteRead(worker, managerFd, Command(EnterLooper)));

        var request = MakeTransaction(client, Transaction, 1, "");
        Assert.Equal(Complete, U32(WriteRead(client, clientFd, request, read: true)));
        Assert.Equal(BrTransaction, U32(WriteRead(worker, managerFd, [], read: true)));
        env.Scheduler.DetachTask(worker);
        Assert.Equal(DeadReply, U32(WriteRead(client, clientFd, [], read: true)));

        Assert.Empty(WriteRead(manager, managerFd, Command(EnterLooper)));
        Assert.Equal(Complete, U32(WriteRead(client, clientFd, request, read: true)));
        Assert.Equal(BrTransaction, U32(WriteRead(manager, managerFd, [], read: true)));
        Assert.Equal(0, Invoke(manager, 57, managerFd));
        Assert.Equal(0, Invoke(client, 57, clientFd));
    }

    [Fact]
    public async Task BinderContextRestartPreservesOldDeathCookie()
    {
        const uint requestDeath = 0x400c630e, clearDeath = 0x400c630f, deadBinderDone = 0x40086310;
        const uint brDeadBinder = 0x8008720f, brClearDeath = 0x80087210;
        using var env = new SyscallTestEnv(architecture: GuestArchitecture.AArch64);
        env.Scheduler.RegisterProcess(env.Process);
        env.Sm.MountStandardDev();
        env.Sm.RegisterAndroidBinderDevices();
        var manager = env.Task;
        var client = await manager.Clone((int)Signal.SIGCHLD, 0, 0, 0, 0);
        var managerFd = (uint)Open(manager, "/dev/binder");
        var clientFd = (uint)Open(client, "/dev/binder");
        Assert.Equal(0, Invoke(manager, 29, managerFd, SetContextManager, 0));
        Assert.Empty(WriteRead(client, clientFd, Command(EnterLooper)));
        var watch = new byte[16];
        Put32(watch, 0, requestDeath);
        Put64(watch, 8, 42);
        Assert.Empty(WriteRead(client, clientFd, watch));
        Assert.Equal(0, Invoke(manager, 57, managerFd));

        managerFd = (uint)Open(manager, "/dev/binder");
        Assert.Equal(0, Invoke(manager, 29, managerFd, SetContextManager, 0));
        Put64(watch, 8, 43);
        var death = WriteRead(client, clientFd, watch, read: true);
        Assert.Equal(brDeadBinder, U32(death));
        Assert.Equal(42UL, U64(death, 4));
        Put32(watch, 0, clearDeath);
        Put64(watch, 8, 42);
        var clear = WriteRead(client, clientFd, [.. watch, .. Command(deadBinderDone, 42)], read: true);
        Assert.Equal(brClearDeath, U32(clear));
        Assert.Equal(42UL, U64(clear, 4));
        Assert.Equal(0, Invoke(manager, 57, managerFd));

        death = WriteRead(client, clientFd, [], read: true);
        Assert.Equal(brDeadBinder, U32(death));
        Assert.Equal(43UL, U64(death, 4));
        Assert.Equal(0, Invoke(client, 57, clientFd));
    }

    private static byte[] MakeObjectTransaction(FiberTask task, uint command, uint code, uint type, ulong value,
        ulong cookie)
    {
        var data = new byte[32];
        Put32(data, 0, type);
        Put64(data, 8, value);
        Put64(data, 16, cookie);
        Assert.True(task.CPU.CopyToUser(Data, data));
        var request = new byte[68];
        Put32(request, 0, command);
        Put32(request, 20, code);
        Put64(request, 36, 24);
        Put64(request, 44, 8);
        Put64(request, 52, Data);
        Put64(request, 60, Data + 24);
        return request;
    }

    private static byte[] HandleCommand(uint command, uint handle)
    {
        var data = new byte[8];
        Put32(data, 0, command);
        Put32(data, 4, handle);
        return data;
    }

    private static byte[] PairCommand(uint command, ulong pointer, ulong cookie)
    {
        var data = new byte[20];
        Put32(data, 0, command);
        Put64(data, 4, pointer);
        Put64(data, 12, cookie);
        return data;
    }

    private static long Open(FiberTask task, string path)
    {
        Assert.True(task.CPU.CopyToUser(Path, Encoding.ASCII.GetBytes(path + "\0")));
        return Invoke(task, 56, unchecked((ulong)-100L), Path, 0x802); // O_RDWR | O_NONBLOCK
    }

    private static ulong MapArena(FiberTask task, uint fd, ulong address)
    {
        var result = Invoke(task, 222, address, 4096, 1, 0x4012, fd, 0); // PROT_READ, MAP_FIXED | MAP_PRIVATE | MAP_NORESERVE
        Assert.Equal(address, (ulong)result);
        var area = task.Process.Mem.FindVmArea(address);
        Assert.True(area!.DontFork);
        return address;
    }

    private static byte[] MakeTransaction(FiberTask task, uint command, uint code, string value)
    {
        var data = Encoding.ASCII.GetBytes(value);
        Assert.True(task.CPU.CopyToUser(Data, data));
        var request = new byte[68];
        Put32(request, 0, command);
        Put32(request, 20, code);
        Put64(request, 36, (ulong)data.Length);
        Put64(request, 52, Data);
        return request;
    }

    private static byte[] Command(uint command, ulong? value = null)
    {
        var data = new byte[value.HasValue ? 12 : 4];
        Put32(data, 0, command);
        if (value.HasValue) Put64(data, 4, value.Value);
        return data;
    }

    private static long ExchangeResult(FiberTask task, uint fd, byte[] commands, bool read = false)
    {
        var exchange = new byte[48];
        Put64(exchange, 0, (ulong)commands.Length);
        Put64(exchange, 16, Commands);
        Put64(exchange, 24, read ? 256UL : 0);
        Put64(exchange, 40, Messages);
        Assert.True(task.CPU.CopyToUser(Exchange, exchange));
        Assert.True(task.CPU.CopyToUser(Commands, commands));
        return Invoke(task, 29, fd, 0xc0306201, Exchange);
    }

    private static byte[] WriteRead(FiberTask task, uint fd, byte[] commands, bool read = false)
    {
        Assert.Equal(0, ExchangeResult(task, fd, commands, read));
        var exchange = Read(task, Exchange, 48);
        Assert.Equal((ulong)commands.Length, U64(exchange, 8));
        return Read(task, Messages, (int)U64(exchange, 32));
    }

    private static byte[] Read(FiberTask task, ulong address, int size)
    {
        var result = new byte[size];
        Assert.True(task.CPU.CopyFromUser(address, result));
        return result;
    }

    private static long Invoke(FiberTask task, uint number, params ulong[] args)
    {
        task.CPU.WriteArmRegister(8, number);
        for (var i = 0; i < 6; i++) task.CPU.WriteArmRegister(i, i < args.Length ? args[i] : 0);
        Assert.True(task.Process.Syscalls.Handle(task.CPU, 0x80));
        return (long)task.CPU.ReturnValue;
    }

    private static uint U32(ReadOnlySpan<byte> data, int offset = 0) =>
        BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);

    private static ulong U64(ReadOnlySpan<byte> data, int offset) =>
        BinaryPrimitives.ReadUInt64LittleEndian(data[offset..]);

    private static void Put32(Span<byte> data, int offset, uint value) =>
        BinaryPrimitives.WriteUInt32LittleEndian(data[offset..], value);

    private static void Put64(Span<byte> data, int offset, ulong value) =>
        BinaryPrimitives.WriteUInt64LittleEndian(data[offset..], value);
}
#endif
