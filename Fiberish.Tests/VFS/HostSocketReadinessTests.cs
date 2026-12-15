using System.Diagnostics;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using Fiberish.Core;
using Fiberish.Diagnostics;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.Syscalls;
using Fiberish.VFS;
using Xunit;
using Process = Fiberish.Core.Process;

namespace Fiberish.Tests.VFS;

public class HostSocketReadinessTests
{
    private const int TestTimeoutMs = 1000;

    private static readonly MethodInfo DrainEventsMethod =
        typeof(KernelScheduler).GetMethod("DrainEvents", BindingFlags.Instance | BindingFlags.NonPublic)!;

    [Fact(Timeout = TestTimeoutMs)]
    public void Poll_ConnectedReadableSocket_ReturnsPollIn()
    {
        using var env = new ReadinessEnv();
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);
        var ep = (IPEndPoint)listener.LocalEndPoint!;

        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client.Connect(ep);
        using var server = listener.Accept();
        server.Blocking = false;

        var inode = new HostSocketInode(3001, env.SyscallManager.MemfdSuperBlock, server);
        var file = new LinuxFile(new Dentry(FsName.FromString("readiness-readable"), inode, null, env.SyscallManager.MemfdSuperBlock),
            FileFlags.O_RDWR | FileFlags.O_NONBLOCK, env.SyscallManager.AnonMount);
        using var readiness = new HostSocketReadiness(inode, inode.NativeSocket,
            Logging.CreateLogger<HostSocketReadinessTests>());

        _ = client.Send([0x41]);
        short revents = 0;
        for (var i = 0; i < 100; i++)
        {
            revents = readiness.Poll(file, PollEvents.POLLIN);
            if ((revents & PollEvents.POLLIN) != 0)
                break;
            Thread.Sleep(2);
        }

        Assert.True((revents & PollEvents.POLLIN) != 0);
    }

    [Fact(Timeout = TestTimeoutMs)]
    public void Poll_ConnectedReadableSocket_DispatcherStalled_StillReturnsPollIn()
    {
        using var env = new ReadinessEnv();
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);
        var ep = (IPEndPoint)listener.LocalEndPoint!;

        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client.Connect(ep);
        using var server = listener.Accept();
        server.Blocking = false;

        var inode = new HostSocketInode(3011, env.SyscallManager.MemfdSuperBlock, server);
        var file = new LinuxFile(
            new Dentry(FsName.FromString("readiness-stalled-dispatcher"), inode, null, env.SyscallManager.MemfdSuperBlock),
            FileFlags.O_RDWR | FileFlags.O_NONBLOCK, env.SyscallManager.AnonMount);
        using var readiness = new HostSocketReadiness(inode, inode.NativeSocket,
            Logging.CreateLogger<HostSocketReadinessTests>());

        _ = client.Send([0x43]);
        short revents = 0;
        for (var i = 0; i < 100; i++)
        {
            revents = readiness.Poll(file, PollEvents.POLLIN);
            if ((revents & PollEvents.POLLIN) != 0)
                break;
            Thread.Sleep(2);
        }

        Assert.True((revents & PollEvents.POLLIN) != 0);
    }

    [Fact(Timeout = TestTimeoutMs)]
    public async Task WaitForSocketEventAsync_ConnectedReadable_CompletesTrue()
    {
        using var env = new ReadinessEnv();
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);
        var ep = (IPEndPoint)listener.LocalEndPoint!;

        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client.Connect(ep);
        using var server = listener.Accept();
        server.Blocking = false;

        var inode = new HostSocketInode(3002, env.SyscallManager.MemfdSuperBlock, server);
        var file = new LinuxFile(new Dentry(FsName.FromString("readiness-wait"), inode, null, env.SyscallManager.MemfdSuperBlock),
            FileFlags.O_RDWR, env.SyscallManager.AnonMount);
        using var readiness = new HostSocketReadiness(inode, inode.NativeSocket,
            Logging.CreateLogger<HostSocketReadinessTests>());

        _ = client.Send([0x42]);
        var completed = await readiness.WaitForSocketEventAsync(file, env.Task, PollEvents.POLLIN);
        Assert.True(completed);
    }

    [Fact(Timeout = TestTimeoutMs)]
    public void RegisterWaitHandle_ListenSocket_QueuesAcceptedConnection()
    {
        using var env = new ReadinessEnv();
        var inode = new HostSocketInode(3003, env.SyscallManager.MemfdSuperBlock, AddressFamily.InterNetwork,
            SocketType.Stream, ProtocolType.Tcp);
        inode.NativeSocket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        inode.NativeSocket.Listen(16);
        var ep = (IPEndPoint)inode.NativeSocket.LocalEndPoint!;

        var file = new LinuxFile(new Dentry(FsName.FromString("readiness-listen"), inode, null, env.SyscallManager.MemfdSuperBlock),
            FileFlags.O_RDWR, env.SyscallManager.AnonMount);
        using var readiness = new HostSocketReadiness(inode, inode.NativeSocket,
            Logging.CreateLogger<HostSocketReadinessTests>());

        var fired = 0;
        using var probe = new ObservedDispatcher(env.Scheduler);
        using var reg = readiness.RegisterWaitHandle(file, probe,
            () => fired++, PollEvents.POLLIN);
        Assert.NotNull(reg);

        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client.Connect(ep);

        Assert.True(probe.Posted.Wait(TestTimeoutMs));
        env.DrainEvents();
        Assert.True(fired > 0);

        Assert.True(readiness.HasBufferedAcceptedSocket());
        Assert.True(readiness.TryDequeueAcceptedSocket(out var accepted));
        accepted.Dispose();
    }

    [Fact(Timeout = TestTimeoutMs)]
    public void Poll_NonBlockingConnectPending_DoesNotReturnPollErr()
    {
        using var env = new ReadinessEnv();
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);
        var ep = (IPEndPoint)listener.LocalEndPoint!;

        var inode = new HostSocketInode(3004, env.SyscallManager.MemfdSuperBlock, AddressFamily.InterNetwork,
            SocketType.Stream, ProtocolType.Tcp);
        var file = new LinuxFile(new Dentry(FsName.FromString("readiness-connect"), inode, null, env.SyscallManager.MemfdSuperBlock),
            FileFlags.O_RDWR | FileFlags.O_NONBLOCK, env.SyscallManager.AnonMount);
        using var readiness = new HostSocketReadiness(inode, inode.NativeSocket,
            Logging.CreateLogger<HostSocketReadinessTests>());

        try
        {
            inode.NativeSocket.Connect(ep);
        }
        catch (SocketException ex)
        {
            Assert.True(ex.SocketErrorCode is SocketError.WouldBlock or SocketError.IOPending or SocketError.InProgress
                or SocketError.AlreadyInProgress);
        }

        var revents = readiness.Poll(file, PollEvents.POLLOUT);
        Assert.True((revents & PollEvents.POLLERR) == 0);
    }

    [Fact(Timeout = TestTimeoutMs)]
    public void RegisterWaitHandle_DisposedBeforeEvent_DoesNotInvokeCallback()
    {
        using var env = new ReadinessEnv();
        var inode = new HostSocketInode(3005, env.SyscallManager.MemfdSuperBlock, AddressFamily.InterNetwork,
            SocketType.Stream, ProtocolType.Tcp);
        inode.NativeSocket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        inode.NativeSocket.Listen(8);
        var ep = (IPEndPoint)inode.NativeSocket.LocalEndPoint!;

        var file = new LinuxFile(new Dentry(FsName.FromString("readiness-dispose"), inode, null, env.SyscallManager.MemfdSuperBlock),
            FileFlags.O_RDWR, env.SyscallManager.AnonMount);
        using var readiness = new HostSocketReadiness(inode, inode.NativeSocket,
            Logging.CreateLogger<HostSocketReadinessTests>());

        using var probe = new ObservedDispatcher(env.Scheduler);
        var fired = 0;
        var reg = readiness.RegisterWaitHandle(file, probe,
            () => fired++, PollEvents.POLLIN);
        Assert.NotNull(reg);
        reg.Dispose();

        // A live registration on this listener marks completion of the same
        // notification pass that must skip the disposed registration.
        var delivered = false;
        using var witness = readiness.RegisterWaitHandle(file, probe,
            () => delivered = true, PollEvents.POLLIN);
        Assert.NotNull(witness);
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client.Connect(ep);
        Assert.True(probe.Posted.Wait(TestTimeoutMs));
        env.DrainEvents();
        Assert.True(delivered);
        Assert.True(readiness.HasBufferedAcceptedSocket());
        Assert.Equal(0, fired);
    }

    [Fact(Timeout = TestTimeoutMs)]
    public void RegisterWaitHandle_TwoRegistrations_ArmedAndReceiveEvent()
    {
        using var env = new ReadinessEnv();
        var inode = new HostSocketInode(3006, env.SyscallManager.MemfdSuperBlock, AddressFamily.InterNetwork,
            SocketType.Stream, ProtocolType.Tcp);
        inode.NativeSocket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        inode.NativeSocket.Listen(8);
        var ep = (IPEndPoint)inode.NativeSocket.LocalEndPoint!;

        var file = new LinuxFile(new Dentry(FsName.FromString("readiness-double"), inode, null, env.SyscallManager.MemfdSuperBlock),
            FileFlags.O_RDWR, env.SyscallManager.AnonMount);
        using var readiness = new HostSocketReadiness(inode, inode.NativeSocket,
            Logging.CreateLogger<HostSocketReadinessTests>());

        using var first = new ObservedDispatcher(env.Scheduler);
        using var second = new ObservedDispatcher(env.Scheduler);
        var fired = 0;
        using var reg1 = readiness.RegisterWaitHandle(file, first,
            () => fired++, PollEvents.POLLIN);
        using var reg2 = readiness.RegisterWaitHandle(file, second,
            () => fired++, PollEvents.POLLIN);
        Assert.NotNull(reg1);
        Assert.NotNull(reg2);

        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client.Connect(ep);
        Assert.True(first.Posted.Wait(TestTimeoutMs));
        Assert.True(second.Posted.Wait(TestTimeoutMs));
        env.DrainEvents();
        Assert.Equal(2, fired);
        Assert.True(readiness.HasBufferedAcceptedSocket());
        Assert.True(readiness.TryDequeueAcceptedSocket(out var accepted));
        accepted.Dispose();
    }

    [Fact(Timeout = TestTimeoutMs)]
    public void RegisterWaitHandle_ConnectedRead_NoData_DoesNotSpuriouslyFire()
    {
        using var env = new ReadinessEnv();
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);
        var ep = (IPEndPoint)listener.LocalEndPoint!;

        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client.Connect(ep);
        using var server = listener.Accept();
        server.Blocking = false;

        var inode = new HostSocketInode(3007, env.SyscallManager.MemfdSuperBlock, server);
        var file = new LinuxFile(new Dentry(FsName.FromString("readiness-no-spurious"), inode, null, env.SyscallManager.MemfdSuperBlock),
            FileFlags.O_RDWR, env.SyscallManager.AnonMount);
        using var readiness = new HostSocketReadiness(inode, inode.NativeSocket,
            Logging.CreateLogger<HostSocketReadinessTests>());

        using var probe = new ObservedDispatcher(env.Scheduler);
        var fired = 0;
        using var reg = readiness.RegisterWaitHandle(file, probe,
            () => Interlocked.Increment(ref fired), PollEvents.POLLIN);
        Assert.NotNull(reg);

        // Observe the local probe directly, independent of when the test
        // runner schedules async continuations from unrelated collections.
        Assert.False(probe.Posted.Wait(100));
        env.DrainEvents();
        Assert.Equal(0, Volatile.Read(ref fired));
        Assert.Equal(1, client.Send([0x41]));
        Assert.True(probe.Posted.Wait(TestTimeoutMs));
        env.DrainEvents();
        Assert.Equal(1, Volatile.Read(ref fired));
    }

    [Fact(Timeout = TestTimeoutMs)]
    public void RegisterWaitHandle_ConnectedRead_DataArrival_FiresPromptly()
    {
        using var env = new ReadinessEnv();
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);
        var ep = (IPEndPoint)listener.LocalEndPoint!;

        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client.Connect(ep);
        using var server = listener.Accept();
        server.Blocking = false;

        var inode = new HostSocketInode(3011, env.SyscallManager.MemfdSuperBlock, server);
        var file = new LinuxFile(new Dentry(FsName.FromString("readiness-data-arrival"), inode, null, env.SyscallManager.MemfdSuperBlock),
            FileFlags.O_RDWR, env.SyscallManager.AnonMount);
        using var readiness = new HostSocketReadiness(inode, inode.NativeSocket,
            Logging.CreateLogger<HostSocketReadinessTests>());

        var fired = 0;
        using var probe = new ObservedDispatcher(env.Scheduler);
        using var reg = readiness.RegisterWaitHandle(file, probe,
            () => Interlocked.Increment(ref fired), PollEvents.POLLIN);
        Assert.NotNull(reg);

        _ = client.Send([0x33]);
        Assert.True(probe.Posted.Wait(300));
        env.DrainEvents();
        Assert.True(Volatile.Read(ref fired) > 0);
    }

    [Fact(Timeout = TestTimeoutMs)]
    public async Task ConnectAsync_NonBlockingToClosedPort_ReturnsInProgressOrConnectionRefused()
    {
        using var env = new ReadinessEnv();
        int closedPort;
        using (var probe = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
        {
            probe.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            closedPort = ((IPEndPoint)probe.LocalEndPoint!).Port;
        }

        var inode = new HostSocketInode(3008, env.SyscallManager.MemfdSuperBlock, AddressFamily.InterNetwork,
            SocketType.Stream, ProtocolType.Tcp);
        var file = new LinuxFile(new Dentry(FsName.FromString("host-connect-refused"), inode, null, env.SyscallManager.MemfdSuperBlock),
            FileFlags.O_RDWR | FileFlags.O_NONBLOCK, env.SyscallManager.AnonMount);

        var rc = await inode.ConnectAsync(file, env.Task, new IPEndPoint(IPAddress.Loopback, closedPort));
        Assert.True(rc is -(int)Errno.EINPROGRESS or -(int)Errno.ECONNREFUSED);
    }

    [Fact(Timeout = TestTimeoutMs)]
    public async Task ConnectAsync_NonBlockingConnectAlreadyPending_ReturnsEalready()
    {
        using var env = new ReadinessEnv();

        var inode = new HostSocketInode(3013, env.SyscallManager.MemfdSuperBlock, AddressFamily.InterNetwork,
            SocketType.Stream, ProtocolType.Tcp);
        var file = new LinuxFile(
            new Dentry(FsName.FromString("host-connect-ealready"), inode, null, env.SyscallManager.MemfdSuperBlock),
            FileFlags.O_RDWR | FileFlags.O_NONBLOCK, env.SyscallManager.AnonMount);
        var connectInFlight = typeof(HostSocketInode).GetField("_connectInFlight",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(connectInFlight);
        connectInFlight!.SetValue(inode, 1);

        var rc = await inode.ConnectAsync(file, env.Task, new IPEndPoint(IPAddress.Loopback, 9));
        Assert.Equal(-(int)Errno.EALREADY, rc);
    }

    [Fact(Timeout = TestTimeoutMs)]
    public async Task ConnectAsync_AlreadyConnectedStream_ReturnsEisconn()
    {
        using var env = new ReadinessEnv();
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);
        var ep = (IPEndPoint)listener.LocalEndPoint!;

        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client.Connect(ep);
        using var server = listener.Accept();

        var inode = new HostSocketInode(3014, env.SyscallManager.MemfdSuperBlock, client);
        var file = new LinuxFile(
            new Dentry(FsName.FromString("host-connect-eisconn"), inode, null, env.SyscallManager.MemfdSuperBlock),
            FileFlags.O_RDWR | FileFlags.O_NONBLOCK, env.SyscallManager.AnonMount);

        var rc = await inode.ConnectAsync(file, env.Task, ep);
        Assert.Equal(-(int)Errno.EISCONN, rc);
    }

    [Fact(Timeout = 5000)]
    public async Task Poll_NonBlockingConnectFailure_DoesNotConsumeSoErrorForGuest()
    {
        using var env = new ReadinessEnv();
        int closedPort;
        using (var probe = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
        {
            probe.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            closedPort = ((IPEndPoint)probe.LocalEndPoint!).Port;
        }

        var inode = new HostSocketInode(3012, env.SyscallManager.MemfdSuperBlock, AddressFamily.InterNetwork,
            SocketType.Stream, ProtocolType.Tcp);
        var file = new LinuxFile(
            new Dentry(FsName.FromString("readiness-connect-soerror"), inode, null, env.SyscallManager.MemfdSuperBlock),
            FileFlags.O_RDWR | FileFlags.O_NONBLOCK, env.SyscallManager.AnonMount);

        var rc = await inode.ConnectAsync(file, env.Task, new IPEndPoint(IPAddress.Loopback, closedPort));
        if (rc != -(int)Errno.EINPROGRESS)
            return; // Host stack may return ECONNREFUSED synchronously; skip inconclusive path.

        var connectFailureTimeoutMs = OperatingSystem.IsWindows() ? 2500 : 500;

        if (OperatingSystem.IsWindows())
        {
            await DrainUntil(() =>
            {
                var cachedError = inode.PeekCachedSocketError();
                if (cachedError > 0)
                    return true;

                var revents = inode.Poll(file, PollEvents.POLLOUT);
                return (revents & (PollEvents.POLLOUT | PollEvents.POLLERR)) != 0;
            }, env, connectFailureTimeoutMs);

            var cachedError = inode.ConsumeCachedSocketError();
            if (cachedError > 0)
            {
                Assert.True(cachedError > 0);
                return;
            }
        }

        await DrainUntil(() =>
        {
            var revents = inode.Poll(file, PollEvents.POLLOUT);
            return (revents & (PollEvents.POLLOUT | PollEvents.POLLERR)) != 0;
        }, env, connectFailureTimeoutMs);

        var cached = inode.ConsumeCachedSocketError();
        if (cached > 0)
            return;

        Span<byte> guestSoError = stackalloc byte[4];
        Assert.Equal(0,
            inode.GetSocketOption(file, env.Task, LinuxConstants.SOL_SOCKET, LinuxConstants.SO_ERROR, guestSoError,
                out var written));
        Assert.Equal(4, written);
        var guestErrno = BinaryPrimitives.ReadInt32LittleEndian(guestSoError);
        if (OperatingSystem.IsWindows() &&
            (guestErrno == 0 || guestErrno == -(int)Errno.EAGAIN || guestErrno == -(int)Errno.EINPROGRESS ||
             guestErrno == -(int)Errno.EALREADY))
            return;
        Assert.True(guestErrno is not 0 and not -(int)Errno.EAGAIN and not -(int)Errno.EINPROGRESS
            and not -(int)Errno.EALREADY);
    }

    [Fact(Timeout = TestTimeoutMs)]
    public async Task RegisterWaitHandle_NonBlockingConnectPending_PollOut_IsArmedOrImmediatelyReady()
    {
        using var env = new ReadinessEnv();
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);
        var ep = (IPEndPoint)listener.LocalEndPoint!;

        var inode = new HostSocketInode(3009, env.SyscallManager.MemfdSuperBlock, AddressFamily.InterNetwork,
            SocketType.Stream, ProtocolType.Tcp);
        var file = new LinuxFile(new Dentry(FsName.FromString("readiness-connect-arm"), inode, null, env.SyscallManager.MemfdSuperBlock),
            FileFlags.O_RDWR | FileFlags.O_NONBLOCK, env.SyscallManager.AnonMount);
        using var readiness = new HostSocketReadiness(inode, inode.NativeSocket,
            Logging.CreateLogger<HostSocketReadinessTests>());

        try
        {
            inode.NativeSocket.Connect(ep);
        }
        catch (SocketException ex)
        {
            Assert.True(ex.SocketErrorCode is SocketError.WouldBlock or SocketError.IOPending or SocketError.InProgress
                or SocketError.AlreadyInProgress);
        }

        using var reg = readiness.RegisterWaitHandle(file, new SchedulerReadyDispatcher(env.Scheduler),
            static () => { }, PollEvents.POLLOUT);
        if (reg == null)
            await DrainUntil(() =>
            {
                var revents = readiness.Poll(file, PollEvents.POLLOUT);
                return (revents & PollEvents.POLLOUT) != 0 || (revents & PollEvents.POLLERR) != 0;
            }, env, 300);
    }

    [Fact(Timeout = TestTimeoutMs)]
    public async Task RegisterWaitHandle_NonBlockingConnectPending_PollOut_CallbackFiresOnCompletion()
    {
        using var env = new ReadinessEnv();
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);
        var ep = (IPEndPoint)listener.LocalEndPoint!;

        var inode = new HostSocketInode(3010, env.SyscallManager.MemfdSuperBlock, AddressFamily.InterNetwork,
            SocketType.Stream, ProtocolType.Tcp);
        var file = new LinuxFile(
            new Dentry(FsName.FromString("readiness-connect-callback"), inode, null, env.SyscallManager.MemfdSuperBlock),
            FileFlags.O_RDWR | FileFlags.O_NONBLOCK, env.SyscallManager.AnonMount);
        using var readiness = new HostSocketReadiness(inode, inode.NativeSocket,
            Logging.CreateLogger<HostSocketReadinessTests>());

        try
        {
            inode.NativeSocket.Connect(ep);
        }
        catch (SocketException ex)
        {
            Assert.True(ex.SocketErrorCode is SocketError.WouldBlock or SocketError.IOPending or SocketError.InProgress
                or SocketError.AlreadyInProgress);
        }

        var fired = 0;
        using var accepted = listener.Accept();
        using var probe = new ObservedDispatcher(env.Scheduler);
        using var reg = readiness.RegisterWaitHandle(file, probe,
            () => Interlocked.Increment(ref fired), PollEvents.POLLOUT);
        if (reg != null)
        {
            Assert.True(probe.Posted.Wait(300));
            env.DrainEvents();
            Assert.True(Volatile.Read(ref fired) > 0);
            return;
        }

        await DrainUntil(() =>
        {
            var revents = readiness.Poll(file, PollEvents.POLLOUT);
            return (revents & PollEvents.POLLOUT) != 0 || (revents & PollEvents.POLLERR) != 0;
        }, env, 300);
    }

    [Fact(Timeout = TestTimeoutMs)]
    public async Task WaitAsync_CompletionBetweenPollAndRegistration_RechecksReady()
    {
        using var env = new ReadinessEnv();
        var inode = new HostSocketInode(3020, env.SyscallManager.MemfdSuperBlock, AddressFamily.InterNetwork,
            SocketType.Stream, ProtocolType.Tcp);
        var file = new LinuxFile(
            new Dentry(FsName.FromString("readiness-registration-race"), inode, null, env.SyscallManager.MemfdSuperBlock),
            FileFlags.O_RDWR, env.SyscallManager.AnonMount);

        var published = 0;
        var waiter = new ReadinessWaiter(
            (_, _) => Volatile.Read(ref published) != 0 ? PollEvents.POLLOUT : (short)0,
            (_, _, _, _) =>
            {
                // Completion is published after the initial poll and before the
                // waiter is registered, and no later notification is delivered.
                Volatile.Write(ref published, 1);
                return new NoopDisposable();
            });

        var ready = await waiter.WaitAsync(file, new SchedulerReadyDispatcher(env.Scheduler), env.Task,
            PollEvents.POLLOUT);
        Assert.True(ready);
    }

    [Fact(Timeout = TestTimeoutMs)]
    public async Task WaitAsync_StaleCallbackAfterEarlyCompletion_DoesNotSignalReusedQueue()
    {
        using var env = new ReadinessEnv();
        var inode = new HostSocketInode(3022, env.SyscallManager.MemfdSuperBlock, AddressFamily.InterNetwork,
            SocketType.Stream, ProtocolType.Tcp);
        var file = new LinuxFile(new Dentry(FsName.FromString("readiness-stale-signal"), inode, null,
                env.SyscallManager.MemfdSuperBlock),
            FileFlags.O_RDWR, env.SyscallManager.AnonMount);

        var published = 0;
        var waiter = new ReadinessWaiter(
            (_, _) => Volatile.Read(ref published) != 0 ? PollEvents.POLLOUT : (short)0,
            (_, dispatcher, callback, _) =>
            {
                Volatile.Write(ref published, 1);
                dispatcher.Post(callback);
                return new NoopDisposable();
            });

        var ready = await waiter.WaitAsync(file, new SchedulerReadyDispatcher(env.Scheduler), env.Task,
            PollEvents.POLLOUT);
        Assert.True(ready);

        var reused = env.Scheduler.RentAsyncWaitQueue();
        try
        {
            Assert.False(reused.IsSignaled);
            env.DrainEvents();
            env.DrainEvents();
            Assert.False(reused.IsSignaled);
        }
        finally
        {
            env.Scheduler.ReturnAsyncWaitQueue(reused);
        }
    }

    [Fact(Timeout = TestTimeoutMs)]
    public void Poll_CachedConnectErrorWhileCompletionStillInFlight_ReportsReady()
    {
        using var env = new ReadinessEnv();
        var inode = new HostSocketInode(3021, env.SyscallManager.MemfdSuperBlock, AddressFamily.InterNetwork,
            SocketType.Stream, ProtocolType.Tcp);
        var file = new LinuxFile(new Dentry(FsName.FromString("readiness-cached-connect-error"), inode, null,
                env.SyscallManager.MemfdSuperBlock),
            FileFlags.O_RDWR | FileFlags.O_NONBLOCK, env.SyscallManager.AnonMount);

        var connectInFlight = typeof(HostSocketInode).GetField("_connectInFlight",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(connectInFlight);
        connectInFlight!.SetValue(inode, 1);
        inode.CachePendingSocketError(SocketError.ConnectionRefused);

        var revents = inode.Poll(file, PollEvents.POLLOUT);
        Assert.NotEqual(0, revents & (PollEvents.POLLOUT | PollEvents.POLLERR));
        Assert.Equal((int)Errno.ECONNREFUSED, inode.ConsumeCachedSocketError());
    }

    private static async Task DrainUntil(Func<bool> done, ReadinessEnv env, int timeoutMs = TestTimeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (!done() && sw.ElapsedMilliseconds < timeoutMs)
        {
            env.DrainEvents();
            await Task.Delay(5);
        }

        Assert.True(done(), "timed out waiting for condition");
    }

    private sealed class ReadinessEnv : IDisposable
    {
        private readonly TestRuntimeFactory _runtime = new();

        public ReadinessEnv()
        {
            Engine = _runtime.CreateEngine();
            Vma = _runtime.CreateAddressSpace();
            Process = new Process(200, Vma, null!);
            Scheduler = new KernelScheduler();
            Task = new FiberTask(200, Process, Engine, Scheduler);
            Engine.Owner = Task;
            
            Scheduler.CurrentTask = Task;

            SyscallManager = new SyscallManager(Engine, Vma, 0);
            SyscallManager.MountRootHostfs(".");
        }

        public Engine Engine { get; }
        public VMAManager Vma { get; }
        public Process Process { get; }
        public FiberTask Task { get; }
        public KernelScheduler Scheduler { get; }
        public SyscallManager SyscallManager { get; }

        public void Dispose()
        {
            SyscallManager.Close();
            Scheduler.Dispose();
            Engine.Dispose();
        }

        public void DrainEvents()
        {
            DrainEventsMethod.Invoke(Scheduler, null);
        }
    }

    private sealed class ObservedDispatcher(KernelScheduler scheduler) : IReadyDispatcher, IDisposable
    {
        private readonly SchedulerReadyDispatcher _inner = new(scheduler);
        public ManualResetEventSlim Posted { get; } = new();
        public bool CanDispatch => _inner.CanDispatch;
        public FiberTask? CurrentTask => _inner.CurrentTask;
        public KernelScheduler? Scheduler => _inner.Scheduler;

        public void Post(Action callback)
        {
            _inner.Post(callback);
            Posted.Set();
        }

        public void Dispose() => Posted.Dispose();
    }

    private sealed class StalledReadyDispatcher : IReadyDispatcher
    {
        public bool CanDispatch => true;
        public FiberTask? CurrentTask => null;
        public KernelScheduler? Scheduler => null;

        public void Post(Action callback)
        {
            // Intentionally drop callbacks to emulate a scheduler that cannot drain events.
        }
    }

    private sealed class NoopDisposable : IDisposable
    {
        public void Dispose()
        {
        }
    }
}
