using System.Buffers.Binary;
using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.VFS;
using Xunit;

namespace Fiberish.Tests.Snapshots;

#if FIBER_GUEST_AARCH64
public sealed class BinderCheckpointIntegrationTests
{
    private const uint SetContextManager = 0x40046207;
    private const ulong Arena = 0x30000;

    [Fact]
    public void BinderPathOnlyDescriptionRestoresWithoutDriverConnection()
    {
        using var image = new MemoryStream();
        using (var source = FreshRuntime())
        using (var scheduler = new KernelScheduler())
        {
            source.Memory.Layout = GuestAddressSpaceLayout.CreateCompat32(new ResourceLimit(8 * 1024 * 1024,
                8 * 1024 * 1024), new byte[24]).WithAArch64AddressLimit();
            var pid = scheduler.AllocateTaskId(); scheduler.SetInitPid(pid);
            var process = new Process(pid, source.Memory, source.Syscalls); scheduler.RegisterProcess(process);
            var task = new FiberTask(pid, process, source.Engine, scheduler) { OwnsCPU = false };
            source.Syscalls.RegisterTaskFileDescriptors(task);
            var file = new LinuxFile(source.Syscalls.PathWalk("/dev/binder"), FileFlags.O_PATH | FileFlags.O_CLOEXEC);
            Assert.Equal(7, source.Syscalls.AllocFD(file, 7));
            GuestProcessGraphCheckpoint.Capture(source, scheduler,
                f => f.TryGetGuestPath(out var path) ? path : throw new InvalidOperationException()).Write(image);
        }
        using var target = FreshRuntime(); using var resumed = new KernelScheduler(); image.Position = 0;
        using var restored = GuestProcessGraphCheckpoint.RestoreInto(GuestProcessGraphSnapshot.Read(image), target,
            resumed, target.Syscalls.ResolveFileSnapshotPath);
        var taskRestored = Assert.Single(restored.Tasks);
        var fileRestored = target.Syscalls.GetFD(7, taskRestored)!;
        Assert.True(fileRestored.IsPathOnly); Assert.Null(fileRestored.PrivateData);
        var binder = Assert.IsType<BinderDeviceInode>(fileRestored.OpenedInode);
        Assert.Empty(binder.CaptureIdleCheckpoint(new Dictionary<int, LinuxFile>()).Connections);
    }

    [Fact]
    public async Task RestoresIdleBinderManagerAndArenaThroughGuestCheckpoint()
    {
        int fd;
        using var image = new MemoryStream();
        using (var source = FreshRuntime())
        using (var scheduler = new KernelScheduler())
        {
            source.Memory.Layout = GuestAddressSpaceLayout.CreateCompat32(new ResourceLimit(8 * 1024 * 1024,
                8 * 1024 * 1024), new byte[24]).WithAArch64AddressLimit();
            var pid = scheduler.AllocateTaskId();
            scheduler.SetInitPid(pid);
            var process = new Process(pid, source.Memory, source.Syscalls);
            scheduler.RegisterProcess(process);
            var task = new FiberTask(pid, process, source.Engine, scheduler) { OwnsCPU = false };
            source.Syscalls.RegisterTaskFileDescriptors(task);
            var file = new LinuxFile(source.Syscalls.PathWalk("/dev/binder"), FileFlags.O_RDWR);
            var binder = Assert.IsType<BinderDeviceInode>(file.OpenedInode);
            binder.BindTaskContext(file, task);
            fd = source.Syscalls.AllocFD(file);
            Assert.True(fd >= 0);
            Assert.Equal(0, await binder.IoctlAsync(file, task, SetContextManager, 0));
            var inventory = BinderCheckpointInventory.Inspect(file);
            Assert.Contains("context.manager=1", inventory);
            Assert.Contains("connections=1", inventory);
            Assert.Equal(inventory, BinderCheckpointInventory.Inspect(file));

            var backing = source.MemoryContext.CreateBinderArenaFile(LinuxConstants.PageSize, 0, 0, source.Syscalls.AnonMount);
            Assert.Equal(1, backing.OpenedInode!.WriteFromHost(null, backing, [0x71], 0));
            backing.Get(); // The mapping and the Binder connection each own a reference.
            Assert.Equal(Arena, source.Memory.Mmap(Arena, LinuxConstants.PageSize, Protection.Read,
                MapFlags.Fixed | MapFlags.Shared, backing, 0, "binder", source.Engine));
            source.Memory.FindVmArea(Arena)!.DontFork = true;
            binder.SetArena(file, Arena, LinuxConstants.PageSize, backing);

            var snapshot = GuestCheckpoint.Capture(source, scheduler, task, f =>
                f.TryGetGuestPath(out var path) ? path : throw new InvalidOperationException("Unexpected unnamed file."));
            snapshot.Write(image);
        }

        using var destination = FreshRuntime();
        using var targetScheduler = new KernelScheduler();
        image.Position = 0;
        var restored = GuestCheckpoint.RestoreInto(GuestCheckpointSnapshot.Read(image), destination, targetScheduler,
            destination.Syscalls.ResolveFileSnapshotPath);
        var restoredFile = Assert.IsType<LinuxFile>(destination.Syscalls.GetFD(fd, restored));
        var restoredBinder = Assert.IsType<BinderDeviceInode>(restoredFile.OpenedInode);
        Assert.Equal(-(int)Errno.EBUSY, await restoredBinder.IoctlAsync(restoredFile, restored, SetContextManager, 0));
        Assert.Equal(-(int)Errno.EBUSY, restoredBinder.ValidateMmap(restoredFile, restored, Protection.Read,
            LinuxConstants.PageSize, 0));
        var payload = new byte[1];
        Assert.True(restored.CPU.CopyFromUser(Arena, payload));
        Assert.Equal(0x71, payload[0]);
        Assert.True(destination.Memory.FindVmArea(Arena)!.DontFork);
    }

    [Fact]
    public void ParkedBinderReadRestoresAndWakesWhenThreadExits()
    {
        const ulong code = 0x10000, exchange = 0x20000, output = 0x20100;
        int fd, clientFd;
        using var image = new MemoryStream();
        using (var source = FreshRuntime())
        using (var scheduler = new KernelScheduler())
        {
            source.Memory.Layout = GuestAddressSpaceLayout.CreateCompat32(new ResourceLimit(8 * 1024 * 1024,
                8 * 1024 * 1024), new byte[24]).WithAArch64AddressLimit();
            Assert.Equal(code, source.Memory.Mmap(code, 4096, Protection.Read | Protection.Write | Protection.Exec,
                MapFlags.Fixed | MapFlags.Private | MapFlags.Anonymous, null, 0, "code", source.Engine));
            Assert.Equal(exchange, source.Memory.Mmap(exchange, 4096, Protection.Read | Protection.Write,
                MapFlags.Fixed | MapFlags.Private | MapFlags.Anonymous, null, 0, "data", source.Engine));
            Assert.True(source.Engine.CopyToUser(code, [1, 0, 0, 0xd4, 0, 0, 0, 0x14]));
            var pid = scheduler.AllocateTaskId();
            scheduler.SetInitPid(pid);
            var process = new Process(pid, source.Memory, source.Syscalls);
            scheduler.RegisterProcess(process);
            var task = new FiberTask(pid, process, source.Engine, scheduler) { OwnsCPU = false };
            process.SignalActions[(int)Signal.SIGUSR1] = new SigAction { Handler = code + 4 };
            source.Syscalls.RegisterEngine(task.CPU);
            source.Syscalls.RegisterTaskFileDescriptors(task);
            var file = new LinuxFile(source.Syscalls.PathWalk("/dev/binder"), FileFlags.O_RDWR);
            Assert.IsType<BinderDeviceInode>(file.OpenedInode).BindTaskContext(file, task);
            fd = source.Syscalls.AllocFD(file);
            var binder = (BinderDeviceInode)file.OpenedInode!;
            Assert.Equal(0, binder.IoctlAsync(file, task, SetContextManager, 0).Result);
            var backing = source.MemoryContext.CreateBinderArenaFile(4096, 0, 0, source.Syscalls.AnonMount);
            backing.Get();
            Assert.Equal(Arena, source.Memory.Mmap(Arena, 4096, Protection.Read,
                MapFlags.Fixed | MapFlags.Shared, backing, 0, "binder", source.Engine));
            source.Memory.FindVmArea(Arena)!.DontFork = true;
            binder.SetArena(file, Arena, 4096, backing);
            var command = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(command, 0x630c);
            Assert.True(task.CPU.CopyToUser(exchange + 0x200, command));
            var clientFile = new LinuxFile(source.Syscalls.PathWalk("/dev/binder"), FileFlags.O_RDWR);
            binder.BindTaskContext(clientFile, task);
            clientFd = source.Syscalls.AllocFD(clientFile);
            var data = new byte[48];
            BinaryPrimitives.WriteUInt64LittleEndian(data, 4);
            BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(16), exchange + 0x200);
            BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(24), 128);
            BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(40), output);
            Assert.True(task.CPU.CopyToUser(exchange, data));
            task.CPU.InstructionPointer = code;
            task.CPU.WriteArmRegister(8, 29);
            task.CPU.WriteArmRegister(0, (ulong)fd);
            task.CPU.WriteArmRegister(1, 0xc0306201);
            task.CPU.WriteArmRegister(2, exchange);
            RunUntil(scheduler, () => task.Status == FiberTaskStatus.Waiting && task.PendingSyscall.HasValue);
            var snapshot = GuestProcessGraphCheckpoint.Capture(source, scheduler,
                f => f.TryGetGuestPath(out var path) ? path : throw new InvalidOperationException());
            Assert.Equal("binder-read", Assert.Single(snapshot.Parked).Wait.Kind);
            snapshot.Write(image);
        }
        using var target = FreshRuntime();
        using var resumed = new KernelScheduler();
        image.Position = 0;
        using var restored = GuestProcessGraphCheckpoint.RestoreInto(GuestProcessGraphSnapshot.Read(image), target,
            resumed, target.Syscalls.ResolveFileSnapshotPath);
        var reader = Assert.Single(restored.Tasks);
        Assert.NotNull(reader.PendingSyscall);
        var restoredFile = target.Syscalls.GetFD(fd, reader)!;
        Assert.Equal(0, Assert.IsType<BinderDeviceInode>(restoredFile.OpenedInode)
            .IoctlAsync(restoredFile, reader, 0x40046208, 0).Result);
        RunUntil(resumed, () => reader.PendingSyscall == null);
        Assert.Equal(unchecked((ulong)-(long)Errno.ECONNREFUSED), reader.CPU.ReturnValue);

        using var messageTarget = FreshRuntime();
        using var messageScheduler = new KernelScheduler();
        image.Position = 0;
        using var messageRestored = GuestProcessGraphCheckpoint.RestoreInto(GuestProcessGraphSnapshot.Read(image),
            messageTarget, messageScheduler, messageTarget.Syscalls.ResolveFileSnapshotPath);
        var messageReader = Assert.Single(messageRestored.Tasks);
        var clientFileRestored = messageTarget.Syscalls.GetFD(clientFd, messageReader)!;
        var transaction = new byte[68];
        BinaryPrimitives.WriteUInt32LittleEndian(transaction, 0x40406300);
        BinaryPrimitives.WriteUInt32LittleEndian(transaction.AsSpan(20), 77);
        BinaryPrimitives.WriteUInt32LittleEndian(transaction.AsSpan(24), 1);
        Assert.True(messageReader.CPU.CopyToUser(exchange + 0x200, transaction));
        var send = new byte[48];
        BinaryPrimitives.WriteUInt64LittleEndian(send, 68);
        BinaryPrimitives.WriteUInt64LittleEndian(send.AsSpan(16), exchange + 0x200);
        Assert.True(messageReader.CPU.CopyToUser(exchange + 0x300, send));
        Assert.Equal(0, Assert.IsType<BinderDeviceInode>(clientFileRestored.OpenedInode)
            .IoctlAsync(clientFileRestored, messageReader, 0xc0306201, exchange + 0x300).Result);
        RunUntil(messageScheduler, () => messageReader.PendingSyscall == null);
        Assert.Equal(0UL, messageReader.CPU.ReturnValue);
        var outputBytes = new byte[128];
        Assert.True(messageReader.CPU.CopyFromUser(output, outputBytes));
        Assert.Equal(0x80407202u, BinaryPrimitives.ReadUInt32LittleEndian(outputBytes));
        Assert.Equal(77u, BinaryPrimitives.ReadUInt32LittleEndian(outputBytes.AsSpan(20)));
        var completedExchange = new byte[48];
        Assert.True(messageReader.CPU.CopyFromUser(exchange, completedExchange));
        Assert.Equal(4UL, BinaryPrimitives.ReadUInt64LittleEndian(completedExchange.AsSpan(8)));

        using var signalTarget = FreshRuntime();
        using var signalScheduler = new KernelScheduler();
        image.Position = 0;
        using var signalRestored = GuestProcessGraphCheckpoint.RestoreInto(GuestProcessGraphSnapshot.Read(image),
            signalTarget, signalScheduler, signalTarget.Syscalls.ResolveFileSnapshotPath);
        var interrupted = Assert.Single(signalRestored.Tasks);
        interrupted.PostSignal((int)Signal.SIGUSR1);
        RunUntil(signalScheduler, () => interrupted.PendingSyscall == null);
        Assert.Equal(unchecked((ulong)-(long)Errno.EINTR), interrupted.CPU.ReturnValue);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ParkedCallerResumesDeliveredSynchronousTransaction(bool queued)
    {
        const ulong code = 0x10000, data = 0x20000, commandAddress = data + 0x200, output = data + 0x400;
        int serverFd, clientFd, callerTid, serverTid;
        using var image = new MemoryStream();
        using (var source = FreshRuntime())
        using (var scheduler = new KernelScheduler())
        {
            source.Memory.Layout = GuestAddressSpaceLayout.CreateCompat32(new ResourceLimit(8 * 1024 * 1024,
                8 * 1024 * 1024), new byte[24]).WithAArch64AddressLimit();
            Assert.Equal(code, source.Memory.Mmap(code, 4096, Protection.Read | Protection.Write | Protection.Exec,
                MapFlags.Fixed | MapFlags.Private | MapFlags.Anonymous, null, 0, "code", source.Engine));
            Assert.Equal(data, source.Memory.Mmap(data, 4096, Protection.Read | Protection.Write,
                MapFlags.Fixed | MapFlags.Private | MapFlags.Anonymous, null, 0, "data", source.Engine));
            Assert.True(source.Engine.CopyToUser(code, [1, 0, 0, 0xd4, 0, 0, 0, 0x14]));
            var pid = scheduler.AllocateTaskId();
            scheduler.SetInitPid(pid);
            var process = new Process(pid, source.Memory, source.Syscalls);
            scheduler.RegisterProcess(process);
            var caller = new FiberTask(pid, process, source.Engine, scheduler) { OwnsCPU = false };
            source.Syscalls.RegisterEngine(caller.CPU);
            source.Syscalls.RegisterTaskFileDescriptors(caller);
            var server = new FiberTask(scheduler.AllocateTaskId(), process, caller.CPU.Clone(true), scheduler);
            source.Syscalls.InheritTaskFileDescriptors(caller, server, true);
            source.Syscalls.RegisterEngine(server.CPU);
            callerTid = caller.TID; serverTid = server.TID;
            server.CPU.InstructionPointer = code + 4;
            var serverFile = new LinuxFile(source.Syscalls.PathWalk("/dev/binder"), FileFlags.O_RDWR);
            var binder = Assert.IsType<BinderDeviceInode>(serverFile.OpenedInode);
            binder.BindTaskContext(serverFile, server);
            serverFd = source.Syscalls.AllocFD(serverFile);
            var clientFile = new LinuxFile(source.Syscalls.PathWalk("/dev/binder"), FileFlags.O_RDWR);
            binder.BindTaskContext(clientFile, caller);
            clientFd = source.Syscalls.AllocFD(clientFile);
            Assert.Equal(0, binder.IoctlAsync(serverFile, server, SetContextManager, 0).Result);
            foreach (var (file, address) in new[] { (serverFile, 0x30000UL), (clientFile, 0x40000UL) })
            {
                var backing = source.MemoryContext.CreateBinderArenaFile(4096, 0, 0, source.Syscalls.AnonMount);
                backing.Get();
                Assert.Equal(address, source.Memory.Mmap(address, 4096, Protection.Read,
                    MapFlags.Fixed | MapFlags.Shared, backing, 0, "binder", source.Engine));
                source.Memory.FindVmArea(address)!.DontFork = true;
                binder.SetArena(file, address, 4096, backing);
            }
            var enter = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(enter, 0x630c);
            Assert.Equal(0, Exchange(binder, serverFile, server, enter, false));
            var transaction = new byte[68];
            BinaryPrimitives.WriteUInt32LittleEndian(transaction, 0x40406300);
            BinaryPrimitives.WriteUInt32LittleEndian(transaction.AsSpan(20), 88);
            Assert.Equal(0, Exchange(binder, clientFile, caller, transaction, true));
            Assert.Equal(0x7206u, ReadCommand(caller));
            if (!queued)
            {
                Assert.Equal(0, Exchange(binder, serverFile, server, [], true));
                Assert.Equal(0x80407202u, ReadCommand(server));
            }
            var read = new byte[48];
            BinaryPrimitives.WriteUInt64LittleEndian(read.AsSpan(24), 128);
            BinaryPrimitives.WriteUInt64LittleEndian(read.AsSpan(40), output);
            Assert.True(caller.CPU.CopyToUser(data, read));
            caller.CPU.InstructionPointer = code;
            caller.CPU.WriteArmRegister(8, 29);
            caller.CPU.WriteArmRegister(0, (ulong)clientFd);
            caller.CPU.WriteArmRegister(1, 0xc0306201);
            caller.CPU.WriteArmRegister(2, data);
            RunUntil(scheduler, () => caller.Status == FiberTaskStatus.Waiting && caller.PendingSyscall.HasValue);
            var snapshot = GuestProcessGraphCheckpoint.Capture(source, scheduler,
                f => f.TryGetGuestPath(out var path) ? path : throw new InvalidOperationException());
            Assert.Equal("binder-read", Assert.Single(snapshot.Parked).Wait.Kind);
            if (queued)
            {
                var device = snapshot.Files.BinderDevices.Single(item => item.Path == "/dev/binder").State;
                var receiver = Assert.Single(device.Connections.Where(connection => connection.IncomingRequests != null));
                device.Nodes.Add(new BinderNodeCheckpoint { Owner = receiver.Description, Pointer = 0x1234, Cookie = 0x5678,
                    WeakNotified = true, WeakAwaitingAck = true });
                receiver.IncomingRequests!.Insert(0, new BinderQueuedRequestCheckpoint
                    { Transaction = -1, Code = 0x80107207, Pointer = 0x1234, Cookie = 0x5678 });
                receiver.IncomingRequests.Insert(1, new BinderQueuedRequestCheckpoint
                    { Transaction = -1, Code = 0x80087210, Cookie = 0xabcdef });
            }
            snapshot.Write(image);
        }
        using var target = FreshRuntime();
        using var resumed = new KernelScheduler();
        image.Position = 0;
        if (queued)
        {
            var invalid = GuestProcessGraphSnapshot.Read(image);
            var request = Assert.Single(invalid.Files.BinderDevices.Single(device => device.Path == "/dev/binder").State.Connections
                .Where(connection => connection.IncomingRequests != null)).IncomingRequests!.Single(item => item.Transaction >= 0);
            request.Buffer++;
            using var invalidTarget = FreshRuntime(); using var invalidScheduler = new KernelScheduler();
            Assert.Throws<InvalidDataException>(() => GuestProcessGraphCheckpoint.RestoreInto(invalid, invalidTarget,
                invalidScheduler, invalidTarget.Syscalls.ResolveFileSnapshotPath));
            image.Position = 0;
        }
        using var restored = GuestProcessGraphCheckpoint.RestoreInto(GuestProcessGraphSnapshot.Read(image), target,
            resumed, target.Syscalls.ResolveFileSnapshotPath);
        var restoredCaller = restored.Tasks.Single(t => t.TID == callerTid);
        var restoredServer = restored.Tasks.Single(t => t.TID == serverTid);
        var restoredFile = target.Syscalls.GetFD(serverFd, restoredServer)!;
        var restoredBinder = Assert.IsType<BinderDeviceInode>(restoredFile.OpenedInode);
        if (queued)
        {
            var again = GuestProcessGraphCheckpoint.Capture(target, resumed,
                f => f.TryGetGuestPath(out var path) ? path : throw new InvalidOperationException());
            var work = Assert.Single(again.Files.BinderDevices.Single(item => item.Path == "/dev/binder").State.Connections
                .Where(connection => connection.IncomingRequests != null)).IncomingRequests!;
            Assert.Equal(new[] { -1, -1, 0 }, work.Select(item => item.Transaction));
            var read = new byte[48];
            BinaryPrimitives.WriteUInt64LittleEndian(read.AsSpan(24), 128);
            BinaryPrimitives.WriteUInt64LittleEndian(read.AsSpan(40), output);
            Assert.True(restoredServer.CPU.CopyToUser(data, read));
            restoredServer.CPU.InstructionPointer = code;
            restoredServer.CPU.WriteArmRegister(8, 29);
            restoredServer.CPU.WriteArmRegister(0, (ulong)serverFd);
            restoredServer.CPU.WriteArmRegister(1, 0xc0306201);
            restoredServer.CPU.WriteArmRegister(2, data);
            RunUntil(resumed, () => restoredServer.CPU.InstructionPointer == code + 4);
            Assert.Equal(0UL, restoredServer.CPU.ReturnValue);
            Assert.Equal(0x80107207u, ReadCommand(restoredServer));
            var ordered = new byte[36];
            Assert.True(restoredServer.CPU.CopyFromUser(output, ordered));
            Assert.Equal(0x80087210u, BinaryPrimitives.ReadUInt32LittleEndian(ordered.AsSpan(20)));
            Assert.Equal(0xabcdefUL, BinaryPrimitives.ReadUInt64LittleEndian(ordered.AsSpan(24)));
            Assert.Equal(0x80407202u, BinaryPrimitives.ReadUInt32LittleEndian(ordered.AsSpan(32)));
            var acknowledge = new byte[20];
            BinaryPrimitives.WriteUInt32LittleEndian(acknowledge, 0x40106308);
            BinaryPrimitives.WriteUInt64LittleEndian(acknowledge.AsSpan(4), 0x1234);
            BinaryPrimitives.WriteUInt64LittleEndian(acknowledge.AsSpan(12), 0x5678);
            Assert.Equal(0, Exchange(restoredBinder, restoredFile, restoredServer, acknowledge, false));
            Assert.Equal(0, Exchange(restoredBinder, restoredFile, restoredServer, [], true));
            Assert.Equal(0x8010720au, ReadCommand(restoredServer));
            restoredFile.Flags |= FileFlags.O_NONBLOCK;
            Assert.Equal(-(int)Errno.EAGAIN, Exchange(restoredBinder, restoredFile, restoredServer, [], true));
            restoredFile.Flags &= ~FileFlags.O_NONBLOCK;
        }
        var reply = new byte[68];
        BinaryPrimitives.WriteUInt32LittleEndian(reply, 0x40406301);
        Assert.Equal(0, Exchange(restoredBinder, restoredFile, restoredServer, reply, true));
        Assert.Equal(0x7206u, ReadCommand(restoredServer));
        RunUntil(resumed, () => restoredCaller.PendingSyscall == null);
        Assert.Equal(0UL, restoredCaller.CPU.ReturnValue);
        Assert.Equal(0x80407203u, ReadCommand(restoredCaller));

        static int Exchange(BinderDeviceInode binder, LinuxFile file, FiberTask task, byte[] command, bool read)
        {
            Assert.True(task.CPU.CopyToUser(commandAddress, command));
            var exchange = new byte[48];
            BinaryPrimitives.WriteUInt64LittleEndian(exchange, (ulong)command.Length);
            BinaryPrimitives.WriteUInt64LittleEndian(exchange.AsSpan(16), commandAddress);
            BinaryPrimitives.WriteUInt64LittleEndian(exchange.AsSpan(24), read ? 128UL : 0);
            BinaryPrimitives.WriteUInt64LittleEndian(exchange.AsSpan(40), output);
            Assert.True(task.CPU.CopyToUser(data, exchange));
            return binder.IoctlAsync(file, task, 0xc0306201, data).Result;
        }
        static uint ReadCommand(FiberTask task)
        {
            var bytes = new byte[4];
            Assert.True(task.CPU.CopyFromUser(output, bytes));
            return BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        }
    }

    [Fact]
    public void QueuedBinderControlMessagesDeliverOnceInFreshScheduler()
    {
        const ulong code = 0x10000, data = 0x20000, output = 0x20400;
        int fd;
        using var image = new MemoryStream();
        using (var source = FreshRuntime())
        using (var scheduler = new KernelScheduler())
        {
            source.Memory.Layout = GuestAddressSpaceLayout.CreateCompat32(new ResourceLimit(8 * 1024 * 1024,
                8 * 1024 * 1024), new byte[24]).WithAArch64AddressLimit();
            Assert.Equal(code, source.Memory.Mmap(code, 4096, Protection.Read | Protection.Write | Protection.Exec,
                MapFlags.Fixed | MapFlags.Private | MapFlags.Anonymous, null, 0, "code", source.Engine));
            Assert.Equal(data, source.Memory.Mmap(data, 4096, Protection.Read | Protection.Write,
                MapFlags.Fixed | MapFlags.Private | MapFlags.Anonymous, null, 0, "data", source.Engine));
            Assert.True(source.Engine.CopyToUser(code, [1, 0, 0, 0xd4, 0, 0, 0, 0x14]));
            var pid = scheduler.AllocateTaskId(); scheduler.SetInitPid(pid);
            var process = new Process(pid, source.Memory, source.Syscalls); scheduler.RegisterProcess(process);
            var task = new FiberTask(pid, process, source.Engine, scheduler) { OwnsCPU = false };
            source.Syscalls.RegisterEngine(task.CPU); source.Syscalls.RegisterTaskFileDescriptors(task);
            var file = new LinuxFile(source.Syscalls.PathWalk("/dev/binder"), FileFlags.O_RDWR);
            var binder = Assert.IsType<BinderDeviceInode>(file.OpenedInode);
            binder.BindTaskContext(file, task); fd = source.Syscalls.AllocFD(file);
            var commands = new byte[136];
            BinaryPrimitives.WriteUInt32LittleEndian(commands, 0x40406300);
            BinaryPrimitives.WriteUInt32LittleEndian(commands.AsSpan(4), 9); // unknown handle -> failed reply
            BinaryPrimitives.WriteUInt32LittleEndian(commands.AsSpan(68), 0x40406300); // absent manager -> dead reply
            Assert.True(task.CPU.CopyToUser(data + 0x200, commands));
            var write = new byte[48];
            BinaryPrimitives.WriteUInt64LittleEndian(write, (ulong)commands.Length);
            BinaryPrimitives.WriteUInt64LittleEndian(write.AsSpan(16), data + 0x200);
            Assert.True(task.CPU.CopyToUser(data, write));
            Assert.Equal(0, binder.IoctlAsync(file, task, 0xc0306201, data).Result);
            var managerFile = new LinuxFile(source.Syscalls.PathWalk("/dev/binder"), FileFlags.O_RDWR);
            binder.BindTaskContext(managerFile, task);
            source.Syscalls.AllocFD(managerFile);
            Assert.Equal(0, binder.IoctlAsync(managerFile, task, SetContextManager, 0).Result);
            var backing = source.MemoryContext.CreateBinderArenaFile(4096, 0, 0, source.Syscalls.AnonMount);
            backing.Get();
            Assert.Equal(Arena, source.Memory.Mmap(Arena, 4096, Protection.Read,
                MapFlags.Fixed | MapFlags.Shared, backing, 0, "binder", source.Engine));
            source.Memory.FindVmArea(Arena)!.DontFork = true;
            binder.SetArena(managerFile, Arena, 4096, backing);
            var enter = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(enter, 0x630c);
            Assert.True(task.CPU.CopyToUser(data + 0x200, enter));
            BinaryPrimitives.WriteUInt64LittleEndian(write, 4);
            Assert.True(task.CPU.CopyToUser(data, write));
            Assert.Equal(0, binder.IoctlAsync(managerFile, task, 0xc0306201, data).Result);
            var oneWay = new byte[68];
            BinaryPrimitives.WriteUInt32LittleEndian(oneWay, 0x40406300);
            BinaryPrimitives.WriteUInt32LittleEndian(oneWay.AsSpan(24), 1);
            Assert.True(task.CPU.CopyToUser(data + 0x200, oneWay));
            BinaryPrimitives.WriteUInt64LittleEndian(write, 68);
            Assert.True(task.CPU.CopyToUser(data, write));
            Assert.Equal(0, binder.IoctlAsync(file, task, 0xc0306201, data).Result);
            var receive = new byte[48];
            BinaryPrimitives.WriteUInt64LittleEndian(receive.AsSpan(24), 128);
            BinaryPrimitives.WriteUInt64LittleEndian(receive.AsSpan(40), output);
            Assert.True(task.CPU.CopyToUser(data, receive));
            Assert.Equal(0, binder.IoctlAsync(managerFile, task, 0xc0306201, data).Result);
            var delivered = new byte[68];
            Assert.True(task.CPU.CopyFromUser(output, delivered));
            Assert.Equal(0x80407202u, BinaryPrimitives.ReadUInt32LittleEndian(delivered));
            var free = new byte[12];
            BinaryPrimitives.WriteUInt32LittleEndian(free, 0x40086303);
            BinaryPrimitives.WriteUInt64LittleEndian(free.AsSpan(4), BinaryPrimitives.ReadUInt64LittleEndian(delivered.AsSpan(52)));
            Assert.True(task.CPU.CopyToUser(data + 0x200, free));
            BinaryPrimitives.WriteUInt64LittleEndian(write, 12);
            Assert.True(task.CPU.CopyToUser(data, write));
            Assert.Equal(0, binder.IoctlAsync(managerFile, task, 0xc0306201, data).Result);
            var read = new byte[48];
            BinaryPrimitives.WriteUInt64LittleEndian(read.AsSpan(24), 128);
            BinaryPrimitives.WriteUInt64LittleEndian(read.AsSpan(40), output);
            Assert.True(task.CPU.CopyToUser(data, read));
            task.CPU.InstructionPointer = code;
            task.CPU.WriteArmRegister(8, 29);
            task.CPU.WriteArmRegister(0, (ulong)fd);
            task.CPU.WriteArmRegister(1, 0xc0306201);
            task.CPU.WriteArmRegister(2, data);
            GuestProcessGraphCheckpoint.Capture(source, scheduler,
                f => f.TryGetGuestPath(out var path) ? path : throw new InvalidOperationException()).Write(image);
        }
        using var target = FreshRuntime(); using var resumed = new KernelScheduler();
        image.Position = 0;
        using var restored = GuestProcessGraphCheckpoint.RestoreInto(GuestProcessGraphSnapshot.Read(image), target,
            resumed, target.Syscalls.ResolveFileSnapshotPath);
        var reader = Assert.Single(restored.Tasks);
        var exchange = new byte[48];
        RunUntil(resumed, () => reader.CPU.CopyFromUser(data, exchange) && BinaryPrimitives.ReadUInt64LittleEndian(exchange.AsSpan(32)) == 12);
        var commandsRead = new byte[12];
        Assert.True(reader.CPU.CopyFromUser(output, commandsRead));
        Assert.Equal(0x7211u, BinaryPrimitives.ReadUInt32LittleEndian(commandsRead));
        Assert.Equal(0x7205u, BinaryPrimitives.ReadUInt32LittleEndian(commandsRead.AsSpan(4)));
        Assert.Equal(0x7206u, BinaryPrimitives.ReadUInt32LittleEndian(commandsRead.AsSpan(8)));
        var readAgain = new byte[48];
        BinaryPrimitives.WriteUInt64LittleEndian(readAgain.AsSpan(24), 128);
        BinaryPrimitives.WriteUInt64LittleEndian(readAgain.AsSpan(40), output);
        Assert.True(reader.CPU.CopyToUser(data, readAgain));
        reader.CPU.InstructionPointer = code;
        reader.CPU.WriteArmRegister(8, 29);
        reader.CPU.WriteArmRegister(0, (ulong)fd);
        reader.CPU.WriteArmRegister(1, 0xc0306201);
        reader.CPU.WriteArmRegister(2, data);
        RunUntil(resumed, () => reader.Status == FiberTaskStatus.Waiting && reader.PendingSyscall.HasValue);
    }

    private static void RunUntil(KernelScheduler scheduler, Func<bool> condition)
    {
        for (var i = 0; i < 20 && !condition(); i++)
            scheduler.Run(scheduler.CurrentTick + scheduler.CurrentRealTick + 25);
        Assert.True(condition());
    }

    private static KernelRuntime FreshRuntime()
    {
        var runtime = KernelRuntime.BootstrapBare(false, null, null, initializeVdso: false);
        runtime.Engine.SelectArchitecture(GuestArchitecture.AArch64);
        runtime.Syscalls.MountRootHostfs(".");
        runtime.Syscalls.MountStandardDev();
        runtime.Syscalls.RegisterAndroidBinderDevices();
        return runtime;
    }
}
#endif
