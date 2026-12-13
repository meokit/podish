using System.Buffers.Binary;
#if PODISH_BOOT_PROFILE
using Stopwatch = System.Diagnostics.Stopwatch;
#endif
using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.Syscalls;

namespace Fiberish.VFS;

// Linux Binder protocol v8 (64-bit). Each registered device is a separate Binder context.
internal sealed partial class BinderDeviceInode : Inode, ITaskContextBoundInode, ITaskWaitSource,
    ITaskPollSource, IPollNotificationSource
{
    private const uint WriteRead = 0xc0306201, SetMaxThreads = 0x40046205, SetContextManager = 0x40046207;
    private const uint ThreadExit = 0x40046208, Version = 0xc0046209, SetContextManagerExt = 0x4018620d;
    private const uint BcTransaction = 0x40406300, BcReply = 0x40406301, BcFreeBuffer = 0x40086303;
    private const uint BcTransactionSg = 0x40486311, BcReplySg = 0x40486312;
    private const uint BcIncRefs = 0x40046304, BcAcquire = 0x40046305, BcRelease = 0x40046306,
        BcDecRefs = 0x40046307;
    private const uint BcRegisterLooper = 0x630b, BcEnterLooper = 0x630c, BcExitLooper = 0x630d;
    private const uint BrTransaction = 0x80407202, BrReply = 0x80407203, BrDeadReply = 0x7205,
        BrTransactionComplete = 0x7206, BrSpawnLooper = 0x720d, BrFailedReply = 0x7211;
    // Java Binder uses this bit end to end to request AppOps accounting in the callee.
    private const uint FlagCollectNotedAppOps = 0x02;
    private const uint TfRootObject = 0x04, TfStatusCode = 0x08, TfAcceptFds = 0x10, TfClearBuffer = 0x20;
    private const int WriteReadSize = 48, TransactionSize = 64, ScatterGatherSize = 72;
    private const int MaxCommandBytes = 1024 * 1024, MaxMessages = 256;
    private const int MaxArenaSize = 4 * 1024 * 1024;
    private const short PollIn = 0x0001;

    private int? _managerUid;
    private readonly HashSet<Connection> _connections = new();

    internal BinderDeviceInode(SuperBlock superBlock, uint minor)
    {
        SuperBlock = superBlock;
        Type = InodeType.CharDev;
        Ino = 0x0a00 + minor;
        Mode = 0x1b6; // 0666, as on Android's Binder device nodes.
        Rdev = 0x0a00 + minor;
        SetInitialLinkCount(1, "Virtual Binder registration");
    }

    public override bool SupportsMmap => true;

    public void BindTaskContext(LinuxFile file, FiberTask task)
    {
        if (file.PrivateData == null)
        {
            var connection = new Connection(task, file);
            file.PrivateData = connection;
            _connections.Add(connection);
        }
    }

    private static bool TryGetConnection(LinuxFile file, FiberTask task, out Connection connection)
    {
        connection = (file.PrivateData as Connection)!;
        return connection != null && ReferenceEquals(connection.Owner, task.Process);
    }

    internal int ValidateMmap(LinuxFile file, FiberTask task, Protection protection, ulong length, ulong offset)
    {
        if (!task.CPU.IsAArch64) return -(int)Errno.EOPNOTSUPP;
        if (!TryGetConnection(file, task, out var connection)) return -(int)Errno.EPERM;
        if ((protection & (Protection.Write | Protection.Exec)) != 0) return -(int)Errno.EPERM;
        if (length == 0 || length > MaxArenaSize || offset != 0) return -(int)Errno.EINVAL;
        return connection.Arena == null ? 0 : -(int)Errno.EBUSY;
    }

    internal void SetArena(LinuxFile file, ulong start, ulong length, LinuxFile backing)
    {
        var connection = (Connection)file.PrivateData!;
        connection.Arena = backing;
        connection.ArenaStart = start;
        connection.ArenaLength = checked((int)length);
    }

    internal async ValueTask<int> IoctlAsync(LinuxFile file, FiberTask task, uint request, ulong arg)
    {
        var cpu = task.CPU;
        if (!cpu.IsAArch64) return -(int)Errno.EOPNOTSUPP;
        if (!TryGetConnection(file, task, out var connection)) return -(int)Errno.EPERM;
        switch (request)
        {
            case Version:
                return WriteVersion(cpu, arg);
            case SetMaxThreads:
                return SetThreadLimit(cpu, arg, connection);
            case SetContextManager:
                return RegisterManager(connection);
            case SetContextManagerExt:
                return RegisterManagerExt(cpu, arg, connection);
            case ThreadExit:
                DropThread(connection, task.TID);
                return 0;
            case WriteRead:
                return await ExchangeAsync(file, task, connection, arg);
            default:
                return -(int)Errno.ENOTTY;
        }
    }

    private static int WriteVersion(Engine cpu, ulong address)
    {
        Span<byte> version = stackalloc byte[4];
        Put32(version, 0, 8);
        return cpu.CopyToUser(address, version) ? 0 : -(int)Errno.EFAULT;
    }

    private static int SetThreadLimit(Engine cpu, ulong address, Connection connection)
    {
        Span<byte> limit = stackalloc byte[4];
        if (!cpu.CopyFromUser(address, limit)) return -(int)Errno.EFAULT;
        connection.MaxRegisteredLoopers = U32(limit, 0);
        return 0;
    }

    private int RegisterManager(Connection connection, bool acceptsFds = false)
    {
        if (_contextNode != null) return -(int)Errno.EBUSY;
        var uid = connection.Owner.EUID;
        if (_managerUid is int previous && previous != uid) return -(int)Errno.EPERM;
        _managerUid = uid;
        _contextNode = new BinderNode(connection, 0, 0, acceptsFds);
        return 0;
    }

    private int RegisterManagerExt(Engine cpu, ulong address, Connection connection)
    {
        Span<byte> node = stackalloc byte[24];
        if (!cpu.CopyFromUser(address, node)) return -(int)Errno.EFAULT;
        var flags = U32(node, 4);
        if ((flags & ~FlatFlagAcceptsFds) != 0 || U64(node, 8) != 0 || U64(node, 16) != 0)
            return -(int)Errno.EOPNOTSUPP;
        return RegisterManager(connection, (flags & FlatFlagAcceptsFds) != 0);
    }

    private async ValueTask<int> ExchangeAsync(LinuxFile file, FiberTask task, Connection connection, ulong address)
    {
        var cpu = task.CPU;
        var exchange = new byte[WriteReadSize];
        if (!cpu.CopyFromUser(address, exchange)) return -(int)Errno.EFAULT;
        var writeSize = U64(exchange, 0);
        var writeConsumed = U64(exchange, 8);
        var writeAddress = U64(exchange, 16);
        var readSize = U64(exchange, 24);
        var readConsumed = U64(exchange, 32);
        var readAddress = U64(exchange, 40);
        if (writeConsumed > writeSize || readConsumed > readSize || writeSize > MaxCommandBytes
            || readSize > MaxCommandBytes)
            return -(int)Errno.EINVAL;
        if ((writeConsumed < writeSize && !cpu.IsUserRange(writeAddress, writeSize))
            || (readConsumed < readSize && !cpu.IsUserRange(readAddress, readSize)))
            return -(int)Errno.EFAULT;

        var thread = connection.GetThread(task);
        var result = ConsumeCommands(task, connection, thread, writeAddress, writeSize, ref writeConsumed);
        if (result == 0 && readConsumed < readSize)
        {
            while (!CanRead(connection, thread))
            {
                if ((file.Flags & FileFlags.O_NONBLOCK) != 0)
                {
                    result = -(int)Errno.EAGAIN;
                    break;
                }
                thread.Readable.Reset();
                AwaitResult readiness;
                thread.WaitingForProcessWork = CanTakeIncoming(thread);
                try
                {
#if PODISH_BOOT_PROFILE
                    task.BootProfileBinderWait = () => DescribeBinderWait(connection, thread);
#endif
                    readiness = await thread.Readable.WaitInterruptiblyAsync(task);
                }
                finally
                {
#if PODISH_BOOT_PROFILE
                    task.BootProfileBinderWait = null;
#endif
                    thread.WaitingForProcessWork = false;
                }
                if (readiness == AwaitResult.Interrupted)
                {
                    result = -(int)Errno.EINTR;
                    break;
                }
            }

            if (result == 0)
                result = connection.Closed || thread.Closed ? -(int)Errno.ECONNREFUSED :
                    ReadMessages(task, connection, thread, readAddress, readSize, ref readConsumed);
        }

        Put64(exchange, 8, writeConsumed);
        Put64(exchange, 32, readConsumed);
        return cpu.CopyToUser(address, exchange) ? result : -(int)Errno.EFAULT;
    }

    private int ConsumeCommands(FiberTask task, Connection connection, BinderThread thread, ulong address, ulong size,
        ref ulong consumed)
    {
        var cpu = task.CPU;
        Span<byte> command = stackalloc byte[4];
        Span<byte> transaction = stackalloc byte[ScatterGatherSize];
        while (consumed < size)
        {
            if (size - consumed < 4) return -(int)Errno.EINVAL;
            if (!cpu.CopyFromUser(address + consumed, command)) return -(int)Errno.EFAULT;
            var code = U32(command, 0);
            var bodySize = code switch
            {
                BcTransaction or BcReply => TransactionSize,
                BcTransactionSg or BcReplySg => ScatterGatherSize,
                BcFreeBuffer or BcDeadBinderDone => 8,
                BcIncRefs or BcAcquire or BcRelease or BcDecRefs => 4,
                BcIncRefsDone or BcAcquireDone => 16,
                BcRequestDeath or BcClearDeath => 12,
                BcEnterLooper or BcRegisterLooper or BcExitLooper => 0,
                _ => -1
            };
            if (bodySize < 0) return -(int)Errno.EOPNOTSUPP;
            if (size - consumed - 4 < (ulong)bodySize) return -(int)Errno.EINVAL;
            var body = transaction[..bodySize];
            if (!body.IsEmpty && !cpu.CopyFromUser(address + consumed + 4, body)) return -(int)Errno.EFAULT;
            var result = HandleCommand(task, connection, thread, code, body);
            if (result < 0) return result;
            consumed += (ulong)(4 + bodySize);
        }
        return 0;
    }

    private int HandleCommand(FiberTask task, Connection connection, BinderThread thread, uint command,
        ReadOnlySpan<byte> body)
    {
        switch (command)
        {
            case BcTransaction:
            case BcReply:
            case BcTransactionSg:
            case BcReplySg:
                if (thread.Messages.Count >= MaxMessages) return -(int)Errno.EAGAIN;
                SendTransaction(task, connection, thread, command is BcReply or BcReplySg, body);
                return 0;
            case BcFreeBuffer:
                return connection.Free(U64(body, 0), requireDelivered: true) ? 0 : -(int)Errno.EINVAL;
            case BcIncRefs:
            case BcAcquire:
            case BcRelease:
            case BcDecRefs:
                // The driver pins the global context-manager node until its connection closes.
                return UpdateHandleReference(connection, U32(body, 0), command);
            case BcIncRefsDone:
            case BcAcquireDone:
                return AcknowledgeNode(connection, thread, command, body);
            case BcRequestDeath:
            case BcClearDeath:
                return SetDeathNotification(connection, thread, command, body);
            case BcDeadBinderDone:
                return AcknowledgeDeath(connection, thread, U64(body, 0));
            case BcEnterLooper:
            case BcRegisterLooper:
                if (thread.Looper) return -(int)Errno.EINVAL;
                if (command == BcRegisterLooper)
                {
                    if (connection.RegisteredLoopers >= connection.MaxRegisteredLoopers)
                        return -(int)Errno.EINVAL;
                    connection.LooperRequested = false;
                    connection.RegisteredLoopers++;
                    thread.Registered = true;
                }
                thread.Looper = true;
                if (connection.Incoming.Count != 0) connection.Notify(thread);
                return 0;
            case BcExitLooper:
                ExitLooper(connection, thread);
                return 0;
            default:
                throw new InvalidOperationException("Unexpected validated Binder command");
        }
    }

    private void SendTransaction(FiberTask task, Connection connection, BinderThread thread, bool reply,
        ReadOnlySpan<byte> body)
    {
        var cpu = task.CPU;
        var pending = thread.Active;
        var handle = U32(body, 0);
        var node = reply ? null : handle == 0 ? _contextNode : ResolveStrongHandle(connection, handle);
        var target = reply ? pending?.Sender : node?.Owner;
        var flags = U32(body, 20);
        var oneWay = (flags & TfOneWay) != 0;
        if ((reply && pending == null) ||
            (!reply && ((!oneWay && thread.WaitingForReply) || ReferenceEquals(target, connection)
                || (handle != 0 && node == null))))
        {
            connection.Enqueue(thread, new Message(BrFailedReply));
            return;
        }

        if (target == null || target.Closed || (reply && pending!.SenderThread.Closed))
        {
            if (reply) thread.PopActive();
            connection.Enqueue(thread, new Message(BrDeadReply));
            return;
        }

        var dataSize = U64(body, 32);
        var offsetsSize = U64(body, 40);
        var buffersSize = body.Length == ScatterGatherSize ? U64(body, TransactionSize) : 0;
        var dataAddress = U64(body, 48);
        var offsetsAddress = U64(body, 56);
        var targetThread = reply ? pending!.SenderThread : oneWay ? null : FindCallingThread(target, pending);
        var targetQueue = targetThread?.Messages ?? target.Incoming;
        if (dataSize > MaxArenaSize || offsetsSize > MaxParcelObjects * 8 || (offsetsSize & 7) != 0 ||
            buffersSize > MaxArenaSize || (buffersSize & 7) != 0 ||
            (ulong)Align8((int)dataSize) + offsetsSize + buffersSize > MaxArenaSize ||
            (dataSize > 0 && !cpu.IsUserRange(dataAddress, dataSize)) ||
            (offsetsSize > 0 && !cpu.IsUserRange(offsetsAddress, offsetsSize)) ||
            (flags & ~(TfOneWay | FlagCollectNotedAppOps | TfRootObject | TfStatusCode | TfAcceptFds | TfClearBuffer)) != 0 ||
            (reply && oneWay) || targetQueue.Count >= MaxMessages ||
            (!reply && oneWay && node!.Deferred.Count >= MaxMessages))
        {
            FailTransaction(connection, thread, reply ? pending : null);
            return;
        }

        var offsetsStart = Align8((int)dataSize);
        var buffersStart = offsetsStart + (int)offsetsSize;
        // Parcel staging lives only until it is copied into the recipient arena.
        // Small IPC messages need no managed heap allocation. Preserve the zero
        // padding of the original zero-initialized array.
        var parcelSize = buffersStart + (int)buffersSize;
        const int stackParcelLimit = 1024;
        Span<byte> parcel = parcelSize <= stackParcelLimit
            ? stackalloc byte[parcelSize] : new byte[parcelSize];
        if (parcelSize <= stackParcelLimit) parcel.Clear();
        var data = parcel[..(int)dataSize];
        var offsets = parcel.Slice(offsetsStart, (int)offsetsSize);
        var acceptsFds = reply ? pending!.AcceptsFds : node!.AcceptsFds;
        if ((!data.IsEmpty && !cpu.CopyFromUser(dataAddress, data)) ||
            (!offsets.IsEmpty && !cpu.CopyFromUser(offsetsAddress, offsets)) ||
            !TryResolveObjectTransfers(cpu, connection, parcel, data.Length, offsets.Length, acceptsFds,
                body.Length == ScatterGatherSize, out var objects, out var fdObjects, out var pointerFixups,
                out var newNodes) ||
            (objects != null && target.HandlesByNode.Count + objects.Count > MaxReferences) ||
            !TryPinFileTransfers(task, fdObjects, out var fileTransfer))
        {
            FailTransaction(connection, thread, reply ? pending : null);
            return;
        }

        var heldReferences = RewriteObjectTransfers(target, parcel, objects);
        if (!target.TryAllocate(parcel, (flags & TfClearBuffer) != 0, node, oneWay, heldReferences,
                fileTransfer, pointerFixups, out var buffer))
        {
            fileTransfer?.Release();
            if (heldReferences != null)
                foreach (var held in heldReferences) RemoveUnusedHandle(held.Reference);
            FailTransaction(connection, thread, reply ? pending : null);
            return;
        }

        if (newNodes != null)
            foreach (var (pointer, newNode) in newNodes) connection.Nodes.Add(pointer, newNode);
        if (heldReferences != null)
            foreach (var held in heldReferences)
                ChangeBufferReference(held, 1, ReferenceEquals(held.Reference.Node.Owner, connection) ? thread : null);

        var transaction = reply || oneWay
            ? null : new PendingTransaction(connection, thread, (flags & TfAcceptFds) != 0, pending);
#if PODISH_BOOT_PROFILE
        if (transaction != null)
        {
            transaction.ProfileTarget = target;
            transaction.ProfileCode = U32(body, 16);
            transaction.ProfileHandle = handle;
            transaction.ProfileId = Interlocked.Increment(ref _profileTransactionId);
            transaction.ProfileSentAt = Stopwatch.GetTimestamp();
        }
#endif
        var message = new Message(reply ? BrReply : BrTransaction, U32(body, 16), flags,
            reply || oneWay ? 0 : connection.Owner.TGID, connection.Owner.EUID, buffer, data.Length,
            transaction, node?.Pointer ?? 0,
            node?.Cookie ?? 0, offsets.Length);
        if (reply)
        {
            thread.PopActive();
            target.Enqueue(targetThread!, message with { Completes = pending });
#if PODISH_BOOT_PROFILE
            pending!.ProfileReplyEnqueued = true;
#endif
        }
        else if (oneWay && node!.OneWayInFlight)
        {
            node.Deferred.Enqueue(message);
        }
        else
        {
            if (oneWay) node!.OneWayInFlight = true;
            else thread.PushFrame(transaction!, outgoing: true);
            if (targetThread != null) target.Enqueue(targetThread, message);
            else target.EnqueueIncoming(message);
        }
        connection.Enqueue(thread, new Message(BrTransactionComplete));
    }

    private static BinderNode? ResolveStrongHandle(Connection connection, uint handle) =>
        connection.Handles.TryGetValue(handle, out var reference) && reference.HasStrong ? reference.Node : null;

    // A synchronous callback follows the original wait chain to the calling thread, even if
    // that thread has no looper registered for ordinary process work.
    private static BinderThread? FindCallingThread(Connection target, PendingTransaction? pending)
    {
        for (var caller = pending; caller != null; caller = caller.Parent)
            if (ReferenceEquals(target, caller.Sender) && !caller.SenderThread.Closed)
                return caller.SenderThread;
        return null;
    }

    private static void ChangeBufferReference(BufferReference held, int delta, BinderThread? originatingThread = null) =>
        ChangeBufferReference(held.Reference, held.Strong, delta, originatingThread);

    private static void FailTransaction(Connection connection, BinderThread thread, PendingTransaction? pending)
    {
        connection.Enqueue(thread, new Message(BrFailedReply));
        if (pending != null)
        {
            thread.PopActive();
            ReplyWithError(pending, BrFailedReply);
        }
    }

    private static void ReplyWithError(PendingTransaction pending, uint command)
    {
        if (pending.Sender.Closed || pending.SenderThread.Closed) return;
        pending.Sender.Enqueue(pending.SenderThread, new Message(command, Completes: pending));
    }

    private static bool CanTakeIncoming(BinderThread thread) => thread.Looper && thread.Frames.Count == 0;

    private static bool CanRead(Connection connection, BinderThread thread) => connection.Closed || thread.Closed
        || thread.Messages.Count != 0 || (CanTakeIncoming(thread) && connection.Incoming.Count != 0);

    private static int ReadMessages(FiberTask task, Connection connection, BinderThread thread, ulong address, ulong size,
        ref ulong consumed)
    {
        const int transactionMessageSize = 4 + TransactionSize;
        Span<byte> result = stackalloc byte[4 + transactionMessageSize];
        var initial = consumed;
        while (true)
        {
            var queue = thread.Messages;
            if (queue.Count == 0 && CanTakeIncoming(thread))
                queue = connection.Incoming;
            if (!queue.TryPeek(out var message)) return 0;
            if (message.Pending is { SenderThread.Closed: true })
            {
                queue.Dequeue();
                connection.Free(message.Buffer);
                continue;
            }

            var length = message.Command switch
            {
                BrTransaction or BrReply => transactionMessageSize,
                BrIncRefs or BrAcquire or BrRelease or BrDecRefs => 20,
                BrDeadBinder or BrClearDeathDone => 12,
                _ => 4
            };
            if (size - consumed < (ulong)length)
                return consumed == initial ? -(int)Errno.ENOSPC : 0;

            // Request a worker before dispatching the transaction, which could block this looper.
            var requestLooper = consumed == initial && size - consumed >= (ulong)(length + 4) && thread.Looper &&
                !connection.LooperRequested && connection.RegisteredLoopers < connection.MaxRegisteredLoopers &&
                !connection.Threads.Values.Any(static waiter => waiter.WaitingForProcessWork);
            var prefix = requestLooper ? 4 : 0;
            result.Clear();
            if (requestLooper) Put32(result, 0, BrSpawnLooper);
            var payload = result.Slice(prefix, length);
            Put32(payload, 0, message.Command);
            if (length == transactionMessageSize)
            {
                var transaction = payload[4..];
                Put64(transaction, 0, message.Pointer);
                Put64(transaction, 8, message.Cookie);
                Put32(transaction, 16, message.Code);
                Put32(transaction, 20, message.Flags);
                Put32(transaction, 24, (uint)message.Pid);
                Put32(transaction, 28, (uint)message.Uid);
                Put64(transaction, 32, (ulong)message.DataSize);
                Put64(transaction, 40, (ulong)message.OffsetsSize);
                Put64(transaction, 48, message.Buffer);
                Put64(transaction, 56, message.Buffer + (ulong)Align8(message.DataSize));
            }
            else if (length == 20)
            {
                Put64(payload, 4, message.Pointer);
                Put64(payload, 12, message.Cookie);
            }
            else if (length == 12)
                Put64(payload, 4, message.Cookie);
            var delivery = connection.Deliver(task, message.Buffer, address + consumed, result[..(prefix + length)]);
            if (delivery == -(int)Errno.EFAULT) return delivery;

            queue.Dequeue();
            if (delivery < 0)
            {
                connection.Free(message.Buffer);
                if (message.Pending != null) ReplyWithError(message.Pending, BrFailedReply);
                if (message.Command == BrReply)
                    connection.Enqueue(thread, new Message(BrFailedReply, Completes: message.Completes));
                continue;
            }
            if (message.ReleasedNode is { } released && released.References.Count == 0 && !released.WeakNotified)
                connection.Nodes.Remove(released.Pointer);
            if (message.Buffer != 0) connection.MarkDelivered(message.Buffer);
            if (requestLooper) connection.LooperRequested = true;
            consumed += (ulong)(prefix + length);
            if (message.Pending != null)
            {
                thread.PushFrame(message.Pending, outgoing: false);
#if PODISH_BOOT_PROFILE
                message.Pending.ProfileReceiver = thread;
#endif
            }
            if (message.Completes != null) thread.CompleteOutgoing(message.Completes);
            if (message.Command is BrTransaction or BrReply or BrDeadBinder) return 0;
        }
    }

    private static void ExitLooper(Connection connection, BinderThread thread)
    {
        if (thread.Registered) connection.RegisteredLoopers--;
        thread.Registered = false;
        thread.Looper = false;
    }

    private static void DropThread(Connection connection, int tid)
    {
        if (!connection.Threads.Remove(tid, out var thread)) return;
        ExitLooper(connection, thread);
        thread.Task.Retiring -= connection.OnTaskRetiring;
        thread.Closed = true;
        thread.Readable.Signal();
        foreach (var frame in thread.Frames)
        {
            thread.Task.CommonKernel.WithdrawPriority(frame.Transaction);
            if (!frame.Outgoing) ReplyWithError(frame.Transaction, BrDeadReply);
        }
        foreach (var message in thread.Messages)
        {
            if (message.Buffer != 0) connection.Free(message.Buffer);
            if (message.Pending != null) ReplyWithError(message.Pending, BrDeadReply);
            if (!connection.Closed && message.Command is (BrIncRefs or BrAcquire or BrRelease or BrDecRefs
                or BrDeadBinder or BrClearDeathDone))
                connection.EnqueueIncoming(message);
        }
    }

    public override void Release(LinuxFile file)
    {
        if (file.PrivateData is Connection connection)
        {
            connection.Closed = true;
            _connections.Remove(connection);
            if (_contextNode is { } context && ReferenceEquals(context.Owner, connection))
            {
                foreach (var reference in context.References) NotifyDeath(reference);
                context.Deferred.Clear();
                _contextNode = null;
            }
            foreach (var node in connection.Nodes.Values)
            {
                foreach (var reference in node.References) NotifyDeath(reference);
                node.Deferred.Clear();
            }
            foreach (var tid in connection.Threads.Keys.ToArray()) DropThread(connection, tid);
            foreach (var message in connection.Incoming)
                if (message.Pending != null) ReplyWithError(message.Pending, BrDeadReply);
            connection.Incoming.Clear();
            connection.ReleaseBuffers();
            // No work can be accepted by a closed owner. Deferred messages and all
            // their allocations have been retired, so no one-way remains in flight.
            foreach (var node in connection.Nodes.Values) node.OneWayInFlight = false;
            foreach (var reference in connection.HandlesByNode.Values.ToArray())
            {
                // Any temporary buffer references were released above.
                reference.DeathCookie = null;
                reference.Node.StrongCount -= reference.StrongCount;
                reference.Node.WeakCount -= reference.WeakCount;
                reference.StrongCount = 0;
                reference.WeakCount = 0;
                RemoveUnusedHandle(reference);
                RefreshNodeNotifications(reference.Node);
            }
            connection.Arena?.Close();
            connection.Readable.Signal();
        }
        base.Release(file);
    }

    public override short Poll(LinuxFile file, short events) =>
        file.PrivateData is Connection connection && connection.Threads.Values.Any(thread => CanRead(connection, thread))
            ? (short)(events & PollIn) : (short)0;

    public short Poll(LinuxFile file, FiberTask task, short events) =>
        TryGetConnection(file, task, out var connection) && CanRead(connection, connection.GetThread(task))
            ? (short)(events & PollIn) : (short)0;

    public bool RegisterWait(LinuxFile file, FiberTask task, Action callback, short events) =>
        RegisterWaitHandle(file, task, callback, events) != null;

    public IDisposable? RegisterWaitHandle(LinuxFile file, FiberTask task, Action callback, short events)
    {
        if (!TryGetConnection(file, task, out var connection)) return null;
        var thread = connection.GetThread(task);
        return QueueReadinessRegistration.RegisterHandle(callback, task, events,
            new QueueReadinessWatch(PollIn, () => CanRead(connection, thread), thread.Readable, thread.Readable.Reset));
    }

    IDisposable IPollNotificationSource.SubscribePoll(LinuxFile file, IReadyDispatcher dispatcher,
        Func<short, bool> notify, short interests, bool exclusive) =>
        (file.PrivateData as Connection)?.Readable.SubscribePoll(dispatcher, notify, interests, exclusive)
        ?? NoopWaitRegistration.Instance;

    private static uint U32(ReadOnlySpan<byte> data, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);

    private static ulong U64(ReadOnlySpan<byte> data, int offset) =>
        BinaryPrimitives.ReadUInt64LittleEndian(data[offset..]);

    private static void Put32(Span<byte> data, int offset, uint value) =>
        BinaryPrimitives.WriteUInt32LittleEndian(data[offset..], value);

    private static void Put64(Span<byte> data, int offset, ulong value) =>
        BinaryPrimitives.WriteUInt64LittleEndian(data[offset..], value);

    private sealed class Connection
    {
        private readonly Process? _owner;
        internal Process Owner => _owner ?? throw new InvalidOperationException("A closed Binder owner has no live process.");
        internal readonly int OwnerPid;
        internal readonly WeakReference<LinuxFile>? Description;
        internal readonly AsyncWaitQueue Readable;
        internal Connection(FiberTask opener, LinuxFile file)
        {
            _owner = opener.Process; OwnerPid = opener.PID;
            Description = new WeakReference<LinuxFile>(file); Readable = new AsyncWaitQueue(opener.CommonKernel);
        }
        internal Connection(int ownerPid, KernelScheduler scheduler)
        {
            if (ownerPid <= 0) throw new ArgumentOutOfRangeException(nameof(ownerPid));
            OwnerPid = ownerPid; Readable = new AsyncWaitQueue(scheduler); Closed = true;
        }
        internal readonly Dictionary<int, BinderThread> Threads = new();
        internal readonly Queue<Message> Incoming = new();
        internal readonly Dictionary<uint, HandleReference> Handles = new();
        internal readonly Dictionary<BinderNode, HandleReference> HandlesByNode = new();
        internal readonly Dictionary<ulong, BinderNode> Nodes = new();
        internal uint NextHandle = 1;
        internal bool Closed;
        internal LinuxFile? Arena;
        internal ulong ArenaStart;
        internal int ArenaLength;
        internal uint MaxRegisteredLoopers;
        internal uint RegisteredLoopers;
        internal bool LooperRequested;
        private readonly SortedDictionary<int, Allocation> _allocations = new();
        internal int CheckpointAllocationCount => _allocations.Count;

        internal void AccumulateAllocationInventory(Dictionary<string, int> counts)
        {
            void Add(string key, int n = 1) => counts[key] = counts.GetValueOrDefault(key) + n;
            foreach (var allocation in _allocations.Values)
            {
                Add(allocation.Delivered ? "alloc.delivered" : "alloc.undelivered");
                if (allocation.OneWay) Add("alloc.oneway");
                if (allocation.References != null)
                {
                    Add("alloc.references", allocation.References.Count);
                    foreach (var reference in allocation.References)
                        Add(reference.Strong ? "alloc.strong_refs" : "alloc.weak_refs");
                }
                if (allocation.FileTransfer != null) Add("alloc.fd_transfer");
                if (allocation.ReleaseParcelFds != null) Add("alloc.fd_release_callback");
            }
        }

        internal BinderThread GetThread(FiberTask task)
        {
            if (!Threads.TryGetValue(task.TID, out var thread))
            {
                thread = new BinderThread(task);
                Threads.Add(task.TID, thread);
                task.Retiring += OnTaskRetiring;
            }
            return thread;
        }

        internal void OnTaskRetiring(FiberTask task) => DropThread(this, task.TID);

        internal void Enqueue(BinderThread thread, Message message)
        {
            thread.Messages.Enqueue(message);
            Notify(thread);
        }

        internal void Notify(BinderThread thread)
        {
            thread.Readable.Signal();
            Readable.Signal();
        }

        internal void EnqueueIncoming(Message message)
        {
            Incoming.Enqueue(message);
            foreach (var thread in Threads.Values)
                if (CanTakeIncoming(thread)) thread.Readable.Signal();
            Readable.Signal();
        }

        internal HandleReference GetOrAddHandle(BinderNode node) =>
            HandlesByNode.TryGetValue(node, out var found) ? found : AddHandle(node, node.Pointer == 0 ? 0 : NextHandle++);

        internal HandleReference AddHandle(BinderNode node, uint handle)
        {
            var reference = new HandleReference(this, handle, node);
            if (handle == 0)
                Handles[handle] = reference; // An older context generation can still have a death watch.
            else
                Handles.Add(handle, reference);
            HandlesByNode.Add(node, reference);
            node.References.Add(reference);
            return reference;
        }

        internal List<BinderIdleAllocationCheckpoint> CaptureIdleAllocations(Func<LinuxFile, int>? captureFile)
        {
            var result = new List<BinderIdleAllocationCheckpoint>();
            foreach (var (offset, allocation) in _allocations)
            {
                if (allocation.FileTransfer != null)
                    throw new NotSupportedException($"Binder arena allocation pid={Owner.TGID} offset=0x{offset:x} size={allocation.Size} " +
                        $"delivered={allocation.Delivered} fdTransfer={allocation.FileTransfer != null} fdReleaseCallback={allocation.ReleaseParcelFds != null}.");
                if (allocation.Target is { } target && !ReferenceEquals(target.Owner, this))
                    throw new NotSupportedException("Binder transaction allocation has the wrong owner.");
                if (allocation.References?.Any(r => !ReferenceEquals(r.Reference.Holder, this) ||
                    !ReferenceEquals(Handles.GetValueOrDefault(r.Reference.Handle), r.Reference)) == true)
                    throw new NotSupportedException("Binder allocation contains an unowned reference.");
                result.Add(new BinderIdleAllocationCheckpoint { Offset = offset, Size = allocation.Size,
                    Clear = allocation.Clear, Delivered = allocation.Delivered,
                    OneWayNodePointer = allocation.OneWay ? allocation.Target?.Pointer : null,
                    SyncTargetPointer = allocation.OneWay ? null : allocation.Target?.Pointer,
                    ParcelFdObligations = allocation.ReleaseParcelFds == null ? null :
                        allocation.ReleaseParcelFds.Capture(Owner).Select(entry => new BinderParcelFdCheckpoint
                        { Fd = entry.Fd, File = captureFile?.Invoke(entry.File) ?? throw new NotSupportedException("Binder parcel FD needs a file graph.") }).ToList(),
                    References = allocation.References?.Select(r => new BinderAllocationReferenceCheckpoint
                        { Handle = r.Reference.Handle, Strong = r.Strong }).ToList() });
            }
            return result;
        }

        internal void RestoreIdleAllocations(List<BinderIdleAllocationCheckpoint> allocations)
        {
            foreach (var item in allocations)
                _allocations.Add(item.Offset, new Allocation(item.Size, item.Clear, null, item.OneWayNodePointer.HasValue, null) { Delivered = item.Delivered });
        }

        internal void RestoreAllocationReferences(List<BinderIdleAllocationCheckpoint> allocations)
        {
            foreach (var item in allocations)
            {
                if (item.References == null) continue;
                var references = new List<BufferReference>(item.References.Count);
                foreach (var itemReference in item.References)
                {
                    var reference = Handles[itemReference.Handle];
                    if (itemReference.Strong) reference.TransferStrong++;
                    else reference.TransferWeak++;
                    references.Add(new BufferReference(reference, itemReference.Strong));
                }
                _allocations[item.Offset] = _allocations[item.Offset] with { References = references };
            }
        }

        internal void RestoreTransactionTargets(List<BinderIdleAllocationCheckpoint> allocations, Func<ulong, BinderNode> resolveNode)
        {
            foreach (var item in allocations)
            {
                if ((item.OneWayNodePointer ?? item.SyncTargetPointer) is not ulong pointer) continue;
                var target = resolveNode(pointer);
                if (pointer != 0) target.TargetBuffers++;
                _allocations[item.Offset] = _allocations[item.Offset] with { Target = target };
            }
        }

        internal void RestoreParcelFdObligations(List<BinderIdleAllocationCheckpoint> allocations, FiberTask task,
            Func<int, LinuxFile>? resolveFile)
        {
            foreach (var item in allocations)
                if (item.ParcelFdObligations != null)
                    _allocations[item.Offset].ReleaseParcelFds = SyscallManager.BinderParcelFdObligation.Restore(task,
                        item.ParcelFdObligations.Select(fd => (fd.Fd, resolveFile!(fd.File))));
        }

        internal bool IsArenaMapped() =>
            Arena?.OpenedInode != null && Owner.Mem.FindVmArea(ArenaStart) is { } area
            && ReferenceEquals(area.LogicalInode, Arena.OpenedInode) && area.Start == ArenaStart
            && area.Length == (ulong)ArenaLength && (area.Perms & Protection.Read) != 0;

        internal bool TryAllocate(Span<byte> data, bool clear, BinderNode? target, bool oneWay, List<BufferReference>? references,
            FdTransfer? fileTransfer, List<PointerFixup>? pointerFixups, out ulong address)
        {
            address = 0;
            if (_allocations.Count >= MaxReferences || !IsArenaMapped()) return false;

            var allocationSize = Math.Max((data.Length + 7) & ~7, 8);
            var offset = 0;
            foreach (var (start, allocation) in _allocations)
            {
                if (start - offset >= allocationSize) break;
                offset = start + allocation.Size;
            }
            if (ArenaLength - offset < allocationSize) return false;
            var recipientAddress = ArenaStart + (ulong)offset;
            if (pointerFixups != null)
                foreach (var (destination, bufferOffset) in pointerFixups)
                    Put64(data, destination, recipientAddress + (ulong)bufferOffset);
            if (data.Length != 0 && Arena!.OpenedInode!.WriteFromHost(null, Arena, data, offset) != data.Length)
                return false;
            // The context manager is already pinned by registration.
            if (!oneWay && target?.Pointer == 0) target = null;
            _allocations.Add(offset, new Allocation(allocationSize, clear, target, oneWay, references)
                { FileTransfer = fileTransfer });
            // A caller can release its last handle as soon as it queues a request.
            // Keep the already acquired target alive until BC_FREE_BUFFER, including
            // while a one-way call is deferred behind another transaction.
            if (target is { Pointer: not 0 }) target.TargetBuffers++;
            address = recipientAddress;
            return true;
        }

        internal int Deliver(FiberTask task, ulong buffer, ulong output, ReadOnlySpan<byte> command)
        {
            var cpu = task.CPU;
            if (buffer == 0)
                return cpu.CopyToUser(output, command) ? 0 : -(int)Errno.EFAULT;

            if (!IsArenaMapped()) return -(int)Errno.EINVAL;
            var offset = (int)(buffer - ArenaStart);
            var allocation = _allocations[offset];
            if (allocation.FileTransfer is not { } transfer)
                return cpu.CopyToUser(output, command) ? 0 : -(int)Errno.EFAULT;

            var userCommand = command.ToArray();
            var result = task.Process.Syscalls.InstallBinderTransferFiles(task, transfer.Files, transfer.ParcelOwned,
                descriptors =>
            {
                Span<byte> descriptor = stackalloc byte[4];
                for (var i = 0; i < descriptors.Length; i++)
                {
                    Put32(descriptor, 0, (uint)descriptors[i]);
                    if (Arena!.OpenedInode!.WriteFromHost(null, Arena, descriptor, offset + transfer.Offsets[i]) != 4)
                        return false;
                }
                return cpu.CopyToUser(output, userCommand);
            }, out var releaseParcelFds);
            if (result == 0)
            {
                transfer.Release();
                allocation.FileTransfer = null;
                allocation.ReleaseParcelFds = releaseParcelFds;
            }
            return result;
        }

        internal void MarkDelivered(ulong address)
        {
            _allocations[(int)(address - ArenaStart)].Delivered = true;
        }

        internal bool Free(ulong address, bool requireDelivered = false)
        {
            if (address < ArenaStart || address - ArenaStart >= (ulong)ArenaLength) return false;
            var offset = (int)(address - ArenaStart);
            if (!_allocations.TryGetValue(offset, out var allocation) || (requireDelivered && !allocation.Delivered))
                return false;
            _allocations.Remove(offset);
            allocation.FileTransfer?.Release();
            allocation.ReleaseParcelFds?.Release();
            if (allocation.Clear)
                Arena!.OpenedInode!.WriteFromHost(null, Arena, new byte[allocation.Size], offset);
            if (allocation.References != null)
                foreach (var held in allocation.References) ChangeBufferReference(held, -1);
            if (allocation.Target is { Pointer: not 0 } target)
            {
                target.TargetBuffers--;
                if (target.TargetBuffers == 0) RefreshNodeNotifications(target);
            }
            if (allocation.OneWay && allocation.Target is { } node && !Closed)
            {
                if (node.Deferred.TryDequeue(out var next)) EnqueueIncoming(next);
                else node.OneWayInFlight = false;
            }
            return true;
        }

        internal void ReleaseBuffers()
        {
            foreach (var offset in _allocations.Keys.ToArray()) Free(ArenaStart + (ulong)offset);
        }
    }

    private sealed class BinderThread(FiberTask task)
    {
        internal readonly FiberTask Task = task;
        internal readonly AsyncWaitQueue Readable = new(task.CommonKernel);
        internal readonly Queue<Message> Messages = new();
        internal bool Looper;
        internal bool Registered;
        internal bool Closed;
        internal bool WaitingForProcessWork;
        internal readonly List<TransactionFrame> Frames = new();

        internal bool WaitingForReply => Frames.Count != 0 && Frames[^1].Outgoing;
        internal PendingTransaction? Active => Frames.Count != 0 && !Frames[^1].Outgoing
            ? Frames[^1].Transaction : null;

        internal void PushFrame(PendingTransaction transaction, bool outgoing)
        {
            Frames.Add(new TransactionFrame(transaction, outgoing));
            if (!outgoing) Task.CommonKernel.DonatePriority(transaction, transaction.SenderThread.Task, Task);
        }

        internal void PopActive()
        {
            Task.CommonKernel.WithdrawPriority(Frames[^1].Transaction);
            Frames.RemoveAt(Frames.Count - 1);
        }

        internal void CompleteOutgoing(PendingTransaction transaction)
        {
            var index = Frames.FindLastIndex(frame => frame.Outgoing && ReferenceEquals(frame.Transaction, transaction));
            if (index >= 0) Frames.RemoveAt(index);
        }
    }

    private readonly record struct TransactionFrame(PendingTransaction Transaction, bool Outgoing);
    private sealed record PendingTransaction(Connection Sender, BinderThread SenderThread, bool AcceptsFds,
        PendingTransaction? Parent)
    {
#if PODISH_BOOT_PROFILE
        internal Connection? ProfileTarget { get; set; }
        internal uint ProfileCode { get; set; }
        internal uint ProfileHandle { get; set; }
        internal long ProfileId { get; set; }
        internal long ProfileSentAt { get; set; }
        internal BinderThread? ProfileReceiver { get; set; }
        internal bool ProfileReplyEnqueued { get; set; }
#endif
    }

#if PODISH_BOOT_PROFILE
    private static long _profileTransactionId;

    private static string DescribeBinderWait(Connection connection, BinderThread thread)
    {
        if (thread.WaitingForReply && thread.Frames[^1].Transaction is { ProfileTarget: { } target } transaction)
        {
            var ageMs = Stopwatch.GetElapsedTime(transaction.ProfileSentAt).TotalMilliseconds;
            var receiver = transaction.ProfileReceiver;
            var stage = transaction.ProfileReplyEnqueued ? "reply-queued" : receiver == null ? "queued" : "delivered";
            var receiverInfo = receiver == null ? "-" :
                $"{receiver.Task.TID}:{receiver.Task.Status}/{receiver.Task.ExecutionMode}/{receiver.Task.SyscallNr}";
            var nested = receiver is { WaitingForReply: true } &&
                         receiver.Frames[^1].Transaction is { ProfileTarget: { } nestedTarget } next
                ? $"{next.ProfileId}:{nestedTarget.Owner.TGID}:{next.ProfileCode}"
                : "-";
            return $"reply target={target.Owner.TGID}:{target.Owner.Comm} code={transaction.ProfileCode} handle={transaction.ProfileHandle} " +
                   $"tx={transaction.ProfileId} age_ms={ageMs:F0} stage={stage} receiver={receiverInfo} nested={nested} " +
                   $"incoming={target.Incoming.Count} threads={target.Threads.Count} loopers={target.Threads.Values.Count(t => t.Looper)}";
        }
        return $"incoming queue={connection.Incoming.Count} private={thread.Messages.Count} looper={thread.Looper}";
    }
#endif
    private sealed record Message(uint Command, uint Code = 0, uint Flags = 0, int Pid = 0, int Uid = 0,
        ulong Buffer = 0, int DataSize = 0, PendingTransaction? Pending = null, ulong Pointer = 0,
        ulong Cookie = 0, int OffsetsSize = 0, BinderNode? ReleasedNode = null, PendingTransaction? Completes = null);

    private sealed record Allocation(int Size, bool Clear, BinderNode? Target, bool OneWay,
        List<BufferReference>? References)
    {
        internal bool Delivered;
        internal FdTransfer? FileTransfer;
        internal SyscallManager.BinderParcelFdObligation? ReleaseParcelFds;
    }
}
