#if FIBER_GUEST_AARCH64
using System.Buffers.Binary;
using System.Text;
using Fiberish.Core;
using Fiberish.Native;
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
    public async Task BinderRoundTripUsesSeparateArenasAndEpollReadiness()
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

        var request = MakeTransaction(client, Transaction, code: 42, "request");
        Assert.Equal(Complete, U32(WriteRead(client, clientFd, request, read: true)));
        Assert.Equal(1, Invoke(server, 22, epoll, Events, 1, 0));
        Assert.Equal(0x1234UL, U64(Read(server, Events, 16), 8));
        var incoming = WriteRead(server, serverFd, [], read: true);
        Assert.Equal(BrTransaction, U32(incoming));
        Assert.Equal(42u, U32(incoming, 20));
        Assert.Equal((uint)client.Process.TGID, U32(incoming, 28));
        Assert.Equal(serverArena, U64(incoming, 52));
        Assert.Equal("request", Encoding.ASCII.GetString(Read(server, serverArena, 7)));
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
    public async Task BinderObjectsCanBePublishedForwardedCalledAndWatched()
    {
        const uint typeBinder = 0x73622a85, typeHandle = 0x73682a85;
        const uint incRefs = 0x40046304, acquire = 0x40046305;
        const uint incRefsDone = 0x40106308, acquireDone = 0x40106309;
        const uint brIncRefs = 0x80107207, brAcquire = 0x80107208;
        const uint requestDeath = 0x400c630e, deadBinderDone = 0x40086310, brDeadBinder = 0x8008720f;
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
        var notification = WriteRead(publisher, publisherFd, export, read: true);
        Assert.Equal(brIncRefs, U32(notification));
        Assert.Equal(binderPointer, U64(notification, 4));
        Assert.Equal(binderCookie, U64(notification, 12));
        Assert.Equal(brAcquire, U32(notification, 20));
        Assert.Equal(Complete, U32(notification, 40));
        Assert.Empty(WriteRead(publisher, publisherFd,
            [.. PairCommand(incRefsDone, binderPointer, binderCookie), .. PairCommand(acquireDone, binderPointer, binderCookie)]));
        var register = WriteRead(manager, managerFd, [], read: true);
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
        Assert.Empty(WriteRead(consumer, consumerFd,
            [.. HandleCommand(incRefs, consumerHandle), .. HandleCommand(acquire, consumerHandle),
                .. Command(FreeBuffer, resolvedBuffer), .. watch]));

        var call = MakeTransaction(consumer, Transaction, 77, "hello");
        Put32(call, 4, consumerHandle);
        Assert.Equal(Complete, U32(WriteRead(consumer, consumerFd, call, read: true)));
        var invoked = WriteRead(publisher, publisherFd, [], read: true);
        Assert.Equal(BrTransaction, U32(invoked));
        Assert.Equal(binderPointer, U64(invoked, 4));
        Assert.Equal(binderCookie, U64(invoked, 12));
        Assert.Equal(77u, U32(invoked, 20));
        Assert.Equal("hello", Encoding.ASCII.GetString(Read(publisher, U64(invoked, 52), 5)));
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
        var second = WriteRead(publisher, publisherFd, Command(FreeBuffer, U64(first, 52)), read: true);
        Assert.Equal(78u, U32(second, 20));
        Assert.Empty(WriteRead(publisher, publisherFd, Command(FreeBuffer, U64(second, 52))));

        Assert.Equal(0, Invoke(publisher, 57, publisherFd));
        var dead = WriteRead(consumer, consumerFd, [], read: true);
        Assert.Equal(brDeadBinder, U32(dead));
        Assert.Equal(deathCookie, U64(dead, 4));
        Assert.Empty(WriteRead(consumer, consumerFd, Command(deadBinderDone, deathCookie)));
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
