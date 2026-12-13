using Fiberish.Core;
using Fiberish.Memory;

using Fiberish.Native;


namespace Fiberish.VFS;

// This format covers quiescent Binder graphs and simple arena allocations. The caller
// supplies every open description for one device and restores only after tasks exist.
internal sealed class BinderIdleCheckpoint
{
    public ulong Device { get; set; }
    public int? ManagerUid { get; set; }
    public int? ManagerDescription { get; set; }
    public bool ManagerAcceptsFds { get; set; }
    public List<BinderIdleConnectionCheckpoint> Connections { get; set; } = [];
    public List<BinderNodeCheckpoint> Nodes { get; set; } = [];
    public List<BinderReferenceCheckpoint> References { get; set; } = [];
    public List<BinderTransactionCheckpoint> Transactions { get; set; } = [];
    public List<BinderClosedOwnerCheckpoint>? ClosedOwners { get; set; }
}

internal sealed class BinderClosedOwnerCheckpoint
{
    public int Id { get; set; }
    public int Pid { get; set; }
}

internal sealed class BinderNodeCheckpoint
{
    public int Owner { get; set; }
    public ulong Pointer { get; set; }
    public ulong Cookie { get; set; }
    public bool AcceptsFds { get; set; }
    public long StrongCount { get; set; }
    public long WeakCount { get; set; }
    public bool StrongNotified { get; set; }
    public bool WeakNotified { get; set; }
    public bool StrongAwaitingAck { get; set; }
    public bool WeakAwaitingAck { get; set; }
    public bool OneWayInFlight { get; set; }
    public List<BinderOneWayMessageCheckpoint>? DeferredOneWay { get; set; }
}

internal sealed class BinderOneWayMessageCheckpoint
{
    public uint Code { get; set; }
    public uint Flags { get; set; }
    public int Uid { get; set; }
    public ulong Buffer { get; set; }
    public int DataSize { get; set; }
    public int OffsetsSize { get; set; }
}

internal sealed class BinderReferenceCheckpoint
{
    public int Holder { get; set; }
    public int Owner { get; set; }
    public ulong Pointer { get; set; }
    public uint Handle { get; set; }
    public int StrongCount { get; set; }
    public int WeakCount { get; set; }
    public ulong? DeathCookie { get; set; }
    public bool DeathPending { get; set; }
    public bool ClearPending { get; set; }
}

internal sealed class BinderTransactionCheckpoint
{
    public int Id { get; set; }
    public int Sender { get; set; }
    public int SenderTid { get; set; }
    public bool AcceptsFds { get; set; }
    public int? Parent { get; set; }
}

internal sealed class BinderFrameCheckpoint
{
    public int Transaction { get; set; }
    public bool Outgoing { get; set; }
}

internal sealed class BinderIdleConnectionCheckpoint
{
    public int Description { get; set; }
    public int Owner { get; set; }
    public uint NextHandle { get; set; }
    public uint MaxRegisteredLoopers { get; set; }
    public bool LooperRequested { get; set; }
    public int? ArenaFile { get; set; }
    public ulong ArenaStart { get; set; }
    public int ArenaLength { get; set; }
    public List<BinderIdleAllocationCheckpoint> Allocations { get; set; } = [];
    public List<BinderIdleThreadCheckpoint> Threads { get; set; } = [];
    public List<BinderNodeMessageCheckpoint>? IncomingNodeMessages { get; set; }
    public List<BinderQueuedRequestCheckpoint>? IncomingRequests { get; set; }
}

internal sealed class BinderQueuedRequestCheckpoint
{
    public int Transaction { get; set; }
    public uint Code { get; set; }
    public uint Flags { get; set; }
    public int Pid { get; set; }
    public int Uid { get; set; }
    public ulong Buffer { get; set; }
    public int DataSize { get; set; }
    public int OffsetsSize { get; set; }
    public ulong Pointer { get; set; }
    public ulong Cookie { get; set; }
}

internal sealed class BinderNodeMessageCheckpoint
{
    public uint Command { get; set; }
    public ulong Pointer { get; set; }
    public ulong Cookie { get; set; }
}

internal sealed class BinderIdleAllocationCheckpoint
{
    public int Offset { get; set; }
    public int Size { get; set; }
    public bool Clear { get; set; }
    public bool Delivered { get; set; }
    public List<BinderAllocationReferenceCheckpoint>? References { get; set; }
    public ulong? OneWayNodePointer { get; set; }
    public ulong? SyncTargetPointer { get; set; }
    public List<BinderParcelFdCheckpoint>? ParcelFdObligations { get; set; }
}

internal sealed class BinderParcelFdCheckpoint
{
    public int Fd { get; set; }
    public int File { get; set; }
}

internal sealed class BinderAllocationReferenceCheckpoint
{
    public uint Handle { get; set; }
    public bool Strong { get; set; }
}

internal sealed class BinderIdleThreadCheckpoint
{
    public int Tid { get; set; }
    public bool Looper { get; set; }
    public bool Registered { get; set; }
    public List<BinderFrameCheckpoint> Frames { get; set; } = [];
    public List<uint> Messages { get; set; } = [];
    public List<BinderNodeMessageCheckpoint>? NodeMessages { get; set; }
}

internal sealed partial class BinderDeviceInode
{
    internal bool TryCheckpointableRead(LinuxFile file, FiberTask task, uint fd, uint request, ulong address,
        out ValueTask<int> pending)
    {
        pending = default;
        if (!task.CPU.IsAArch64 || request != WriteRead || (file.Flags & FileFlags.O_NONBLOCK) != 0 ||
            !TryGetConnection(file, task, out var connection)) return false;
        var exchange = new byte[WriteReadSize];
        if (!task.CPU.CopyFromUser(address, exchange)) return false;
        var writeSize = U64(exchange, 0);
        var writeConsumed = U64(exchange, 8);
        var writeAddress = U64(exchange, 16);
        var readSize = U64(exchange, 24);
        if (writeConsumed > writeSize || writeSize > MaxCommandBytes || U64(exchange, 32) != 0 ||
            readSize == 0 || readSize > MaxCommandBytes ||
            (writeConsumed < writeSize && !task.CPU.IsUserRange(writeAddress, writeSize)) ||
            !task.CPU.IsUserRange(U64(exchange, 40), readSize)) return false;
        var thread = connection.GetThread(task);
        // No side effects have occurred yet, so the ordinary path can handle readiness.
        if (CanRead(connection, thread) && writeConsumed == writeSize) return false;
        var result = ConsumeCommands(task, connection, thread, writeAddress, writeSize, ref writeConsumed);
        Put64(exchange, 8, writeConsumed);
        if (result == 0 && writeConsumed == writeSize && !CanRead(connection, thread))
        {
            if (task.TryWaitFile(new BinderCheckpointRead(file, task, connection, thread, (int)fd, address, exchange), out pending))
                return true;
            result = -(int)Errno.EINTR;
        }
        else if (result == 0)
        {
            var readConsumed = 0UL;
            result = connection.Closed || thread.Closed ? -(int)Errno.ECONNREFUSED :
                ReadMessages(task, connection, thread, U64(exchange, 40), readSize, ref readConsumed);
            Put64(exchange, 32, readConsumed);
        }
        pending = ValueTask.FromResult(task.CPU.CopyToUser(address, exchange) ? result : -(int)Errno.EFAULT);
        return true;
    }

    internal ICheckpointFileWait RestoreCheckpointRead(LinuxFile file, FiberTask task, CheckpointWait state)
    {
        if (!TryGetConnection(file, task, out var connection) || state.FileData is not { Length: WriteReadSize } data ||
            U64(data, 0) > MaxCommandBytes || U64(data, 8) != U64(data, 0) || U64(data, 32) != 0 || U64(data, 24) == 0 ||
            U64(data, 24) > MaxCommandBytes || !task.CPU.IsUserRange(U64(data, 40), U64(data, 24)))
            throw new InvalidDataException("Invalid Binder read wait.");
        if (!connection.Threads.TryGetValue(task.TID, out var thread))
            throw new InvalidDataException("Missing Binder read thread.");
        if (CanRead(connection, thread)) throw new InvalidDataException("Binder read is already ready.");
        return new BinderCheckpointRead(file, task, connection, thread, state.FileDescriptor, state.FileArgument, data.ToArray());
    }

    private sealed class BinderCheckpointRead(LinuxFile file, FiberTask task,
        Connection connection, BinderThread thread, int fd, ulong address, byte[] exchange) : ICheckpointFileWait
    {
        public CheckpointWait Capture()
        {
            if (!ReferenceEquals(task.Process.Syscalls.GetFD(fd, task), file) || connection.Closed || thread.Closed ||
                CanRead(connection, thread))
                throw new CheckpointNotQuiescentException("Binder read wait changed during capture.");
            return new CheckpointWait { Kind = "binder-read", FileDescriptor = fd, FileArgument = address, FileData = exchange.ToArray() };
        }

        public IDisposable Register(Action ready)
        {
            thread.Readable.Reset();
            thread.WaitingForProcessWork = CanTakeIncoming(thread);
            var registration = thread.Readable.RegisterCancelable(ready, task.CommonKernel);
            return new BinderReadRegistration(thread, registration);
        }

        public int? Complete(WakeReason reason)
        {
            if (reason != WakeReason.Signal && !CanRead(connection, thread)) return null;
            var consumed = 0UL;
            var result = reason == WakeReason.Signal ? -(int)Errno.EINTR :
                connection.Closed || thread.Closed ? -(int)Errno.ECONNREFUSED :
                ReadMessages(task, connection, thread, U64(exchange, 40), U64(exchange, 24), ref consumed);
            Put64(exchange, 32, consumed);
            return task.CPU.CopyToUser(address, exchange) ? result : -(int)Errno.EFAULT;
        }
    }

    private sealed class BinderReadRegistration(BinderThread thread, IDisposable? registration) : IDisposable
    {
        public void Dispose()
        {
            registration?.Dispose();
            thread.WaitingForProcessWork = false;
        }
    }

    // These are standalone results; every other message may own a parcel,
    // transaction frame, node, or death-notification progress.
    private static bool IsCheckpointControlCommand(uint command) =>
        command is BrTransactionComplete or BrFailedReply or BrDeadReply;

    private static bool IsCheckpointControlMessage(Message message) =>
        IsCheckpointControlCommand(message.Command) && message.Code == 0 && message.Flags == 0 &&
        message.Pid == 0 && message.Uid == 0 && message.Buffer == 0 && message.DataSize == 0 &&
        message.Pending == null && message.Pointer == 0 && message.Cookie == 0 && message.OffsetsSize == 0 &&
        message.ReleasedNode == null && message.Completes == null;

    private static bool IsCheckpointNodeMessage(Connection owner, Message message) =>
        message.Command is BrIncRefs or BrAcquire or BrClearDeathDone or BrDeadBinder && message.Code == 0 && message.Flags == 0 &&
        message.Pid == 0 && message.Uid == 0 && message.Buffer == 0 && message.DataSize == 0 &&
        message.Pending == null && message.OffsetsSize == 0 && message.ReleasedNode == null && message.Completes == null &&
        (message.Command == BrClearDeathDone ? message.Pointer == 0 :
            message.Command == BrDeadBinder ? message.Pointer == 0 && owner.HandlesByNode.Values.Count(reference =>
                reference.Handle != 0 && reference.Node.Owner.Closed && reference.DeathPending && reference.DeathCookie == message.Cookie) == 1 :
            owner.Nodes.TryGetValue(message.Pointer, out var node) && node.Cookie == message.Cookie &&
            (message.Command == BrIncRefs ? node.WeakAwaitingAck : node.StrongAwaitingAck));

    private static BinderNodeMessageCheckpoint CaptureNodeMessage(Message message) =>
        new() { Command = message.Command, Pointer = message.Pointer, Cookie = message.Cookie };

    private static bool IsCheckpointRequest(Message message) =>
        message.Command == BrTransaction && (message.Flags & TfOneWay) == 0 && message.Pending != null &&
        message.Completes == null && message.ReleasedNode == null;

    // Arena IDs identify backing open descriptions in the surrounding snapshot graph.
    // The caller captures their inode contents and must include every connection.
    internal BinderIdleCheckpoint CaptureIdleCheckpoint(IReadOnlyDictionary<int, LinuxFile> files,
        Func<LinuxFile, int>? captureArena = null, Func<LinuxFile, int>? captureParcelFile = null)
    {
        var snapshot = new BinderIdleCheckpoint { Device = Rdev, ManagerUid = _managerUid };
        var seen = new HashSet<Connection>();
        var arenaIds = new HashSet<int>();
        var transactions = new Dictionary<PendingTransaction, int>(ReferenceEqualityComparer.Instance);
        int TransactionId(PendingTransaction transaction)
        {
            if (!transactions.TryGetValue(transaction, out var id))
            {
                id = transactions.Count;
                transactions.Add(transaction, id);
            }
            return id;
        }
        foreach (var (id, file) in files)
        {
            if (id < 0 || !ReferenceEquals(file.OpenedInode, this) || file.PrivateData is not Connection c || !seen.Add(c))
                throw new NotSupportedException($"Binder device=0x{Rdev:x} description={id} has invalid or duplicate connection.");
            if (c.Closed) throw new NotSupportedException($"Binder device=0x{Rdev:x} pid={c.Owner.TGID} description={id} connection closed.");
            var invalidProcess = c.Incoming.Select((message, index) => (message, index))
                .FirstOrDefault(item => !IsCheckpointRequest(item.message) && !IsCheckpointNodeMessage(c, item.message));
            if (invalidProcess.message != null) throw UnsupportedQueue(c, null, invalidProcess.index, invalidProcess.message);
            foreach (var thread in c.Threads.Values)
            {
                if (thread.Closed) throw new NotSupportedException($"Binder device=0x{Rdev:x} pid={c.Owner.TGID} tid={thread.Task.TID} thread closed.");
                var invalidThread = thread.Messages.Select((message, index) => (message, index))
                    .FirstOrDefault(item => !IsCheckpointControlMessage(item.message) && !IsCheckpointNodeMessage(c, item.message));
                if (invalidThread.message != null) throw UnsupportedQueue(c, thread, invalidThread.index, invalidThread.message);
            }
            if (c.Incoming.Concat(c.Threads.Values.SelectMany(thread => thread.Messages))
                .Where(message => message.Command == BrDeadBinder).GroupBy(message => message.Cookie).Any(group => group.Count() != 1))
                throw new NotSupportedException($"Binder device=0x{Rdev:x} pid={c.Owner.TGID} has duplicate queued death notifications.");
            var entry = new BinderIdleConnectionCheckpoint { Description = id, Owner = c.Owner.TGID,
                NextHandle = c.NextHandle, MaxRegisteredLoopers = c.MaxRegisteredLoopers, LooperRequested = c.LooperRequested,
                IncomingNodeMessages = c.Incoming.Count == 0 || c.Incoming.Any(IsCheckpointRequest) ? null : c.Incoming.Select(CaptureNodeMessage).ToList(),
                IncomingRequests = c.Incoming.Any(IsCheckpointRequest) ? c.Incoming.Select(message => new BinderQueuedRequestCheckpoint
                { Transaction = message.Pending == null ? -1 : TransactionId(message.Pending), Code = message.Pending == null ? message.Command : message.Code, Flags = message.Flags, Pid = message.Pid,
                    Uid = message.Uid, Buffer = message.Buffer, DataSize = message.DataSize, OffsetsSize = message.OffsetsSize,
                    Pointer = message.Pointer, Cookie = message.Cookie }).ToList() : null };
            if (c.Arena != null)
            {
                if (captureArena == null || !c.IsArenaMapped())
                    throw new NotSupportedException("Binder arena backing or mapping cannot be captured.");
                entry.ArenaFile = captureArena(c.Arena);
                if (entry.ArenaFile < 0 || !arenaIds.Add(entry.ArenaFile.Value))
                    throw new NotSupportedException("Invalid Binder arena backing identity.");
                entry.ArenaStart = c.ArenaStart;
                entry.ArenaLength = c.ArenaLength;
                try { entry.Allocations = c.CaptureIdleAllocations(captureParcelFile); }
                catch (NotSupportedException error)
                {
                    throw new NotSupportedException($"Binder device=0x{Rdev:x} pid={c.Owner.TGID} description={id}: {error.Message}", error);
                }
            }
            foreach (var (tid, thread) in c.Threads)
                entry.Threads.Add(new BinderIdleThreadCheckpoint { Tid = tid, Looper = thread.Looper, Registered = thread.Registered,
                    Frames = thread.Frames.Select(frame => new BinderFrameCheckpoint
                    { Transaction = TransactionId(frame.Transaction), Outgoing = frame.Outgoing }).ToList(),
                    Messages = thread.Messages.Any(message => !IsCheckpointControlMessage(message)) ? [] : thread.Messages.Select(message => message.Command).ToList(),
                    NodeMessages = thread.Messages.Any(message => !IsCheckpointControlMessage(message)) ? thread.Messages.Select(CaptureNodeMessage).ToList() : null });
            snapshot.Connections.Add(entry);
            if (_contextNode != null && ReferenceEquals(_contextNode.Owner, c))
            {
                snapshot.ManagerDescription = id;
                snapshot.ManagerAcceptsFds = _contextNode.AcceptsFds;
            }
        }
        if (!seen.SetEquals(_connections) || (_contextNode != null && snapshot.ManagerDescription == null))
        {
            var missing = _connections.Except(seen).Select(c =>
            {
                LinuxFile? description = null;
                c.Description?.TryGetTarget(out description);
                int fds = description == null || c.Owner.Syscalls == null ? 0 :
                    c.Owner.Syscalls.FDs.Values.Count(file => ReferenceEquals(file, description));
                int vmas = description == null ? 0 : c.Owner.Mem.VMAs.Count(vma =>
                    ReferenceEquals(vma.File, description) || ReferenceEquals(vma.File?.MmapIoFile, description));
                return
                $"pid={c.Owner.TGID},closed={c.Closed},arena={(c.Arena == null ? "none" : $"0x{c.ArenaStart:x}+{c.ArenaLength}")}," +
                $"threads={c.Threads.Count},nodes={c.Nodes.Count},handles={c.HandlesByNode.Count},incoming={c.Incoming.Count}," +
                $"allocations={c.CheckpointAllocationCount},manager={ReferenceEquals(_contextNode?.Owner, c)}," +
                $"descriptionAlive={description != null},descriptionClosed={description?.IsClosed},ownerFds={fds},ownerVmas={vmas}";
            });
            throw new NotSupportedException($"Binder device=0x{Rdev:x} checkpoint must include every open connection; " +
                $"captured={seen.Count},registered={_connections.Count},missing=[{string.Join("; ", missing)}]," +
                $"managerIncluded={(_contextNode == null || snapshot.ManagerDescription != null)}.");
        }
        var ids = files.ToDictionary(pair => (Connection)pair.Value.PrivateData!, pair => pair.Key);
        var closedOwners = new Dictionary<Connection, int>(ReferenceEqualityComparer.Instance);
        var closedNodes = new HashSet<BinderNode>(ReferenceEqualityComparer.Instance);
        foreach (var (transaction, id) in transactions.ToArray())
        {
            if (!ids.TryGetValue(transaction.Sender, out var sender) ||
                !transaction.Sender.Threads.TryGetValue(transaction.SenderThread.Task.TID, out var senderThread) ||
                !ReferenceEquals(senderThread, transaction.SenderThread) ||
                (transaction.Parent != null && !transactions.ContainsKey(transaction.Parent)))
                throw new NotSupportedException("Binder transaction has an unsupported parent or sender.");
            var frames = files.Values.SelectMany(file => ((Connection)file.PrivateData!).Threads.Values)
                .SelectMany(thread => thread.Frames.Select(frame => (thread, frame)))
                .Where(item => ReferenceEquals(item.frame.Transaction, transaction)).ToArray();
            var queued = files.Values.SelectMany(file => ((Connection)file.PrivateData!).Incoming)
                .Count(message => ReferenceEquals(message.Pending, transaction));
            if (frames.Count(item => item.frame.Outgoing && ReferenceEquals(item.thread, transaction.SenderThread)) != 1 ||
                !((frames.Count(item => !item.frame.Outgoing) == 1 && frames.Length == 2 && queued == 0) ||
                    (frames.Length == 1 && queued == 1)))
                throw new NotSupportedException("Binder transaction is not fully delivered.");
            snapshot.Transactions.Add(new BinderTransactionCheckpoint { Id = id, Sender = sender,
                SenderTid = transaction.SenderThread.Task.TID, AcceptsFds = transaction.AcceptsFds,
                Parent = transaction.Parent == null ? null : transactions[transaction.Parent] });
        }
        foreach (var (id, file) in files)
        {
            var c = (Connection)file.PrivateData!;
            var nodes = c.Nodes.Values.AsEnumerable();
            if (_contextNode != null && ReferenceEquals(_contextNode.Owner, c)) nodes = nodes.Append(_contextNode);
            foreach (var node in nodes)
            {
                if (node.Owner.Closed)
                    throw new NotSupportedException("Binder node has live transactions.");
                snapshot.Nodes.Add(new BinderNodeCheckpoint { Owner = id, Pointer = node.Pointer, Cookie = node.Cookie,
                    AcceptsFds = node.AcceptsFds, StrongCount = node.StrongCount, WeakCount = node.WeakCount,
                    StrongNotified = node.StrongNotified, WeakNotified = node.WeakNotified,
                    StrongAwaitingAck = node.StrongAwaitingAck, WeakAwaitingAck = node.WeakAwaitingAck,
                    OneWayInFlight = node.OneWayInFlight,
                    DeferredOneWay = node.Deferred.Count == 0 ? null : node.Deferred.Select(message =>
                    {
                        if (message.Command != BrTransaction || (message.Flags & TfOneWay) == 0 ||
                            message.Pid != 0 || message.Pending != null || message.Completes != null ||
                            message.Pointer != node.Pointer || message.Cookie != node.Cookie || message.ReleasedNode != null)
                            throw new NotSupportedException("Unsupported deferred Binder transaction.");
                        return new BinderOneWayMessageCheckpoint { Code = message.Code, Flags = message.Flags,
                            Uid = message.Uid, Buffer = message.Buffer, DataSize = message.DataSize, OffsetsSize = message.OffsetsSize };
                    }).ToList() });
            }
            foreach (var reference in c.HandlesByNode.Values)
            {
                var ownerPresent = ids.TryGetValue(reference.Node.Owner, out var owner);
                var nodeValid = reference.Node.Pointer == 0 ? ReferenceEquals(reference.Node, _contextNode) :
                    ReferenceEquals(reference.Node.Owner.Nodes.GetValueOrDefault(reference.Node.Pointer), reference.Node);
                var indexed = ReferenceEquals(c.Handles.GetValueOrDefault(reference.Handle), reference);
                var deadOrdinary = !ownerPresent && reference.Node.Owner.Closed && reference.Handle != 0 && reference.Node.Pointer != 0 &&
                    nodeValid && indexed && (!reference.DeathPending || reference.DeathCookie.HasValue) &&
                    (!reference.ClearPending || reference.DeathPending) &&
                    (reference.DeathCookie == null || c.HandlesByNode.Values.Count(other => other.DeathCookie == reference.DeathCookie) == 1) &&
                    reference.Node.Deferred.Count == 0 && !reference.Node.OneWayInFlight && reference.Node.Owner.CheckpointAllocationCount == 0;
                if ((!ownerPresent || reference.Node.Owner.Closed) && deadOrdinary)
                {
                    if (!closedOwners.TryGetValue(reference.Node.Owner, out owner))
                    {
                        owner = -1 - closedOwners.Count;
                        closedOwners.Add(reference.Node.Owner, owner);
                        (snapshot.ClosedOwners ??= []).Add(new BinderClosedOwnerCheckpoint { Id = owner, Pid = reference.Node.Owner.OwnerPid });
                    }
                    if (closedNodes.Add(reference.Node))
                        snapshot.Nodes.Add(new BinderNodeCheckpoint { Owner = owner, Pointer = reference.Node.Pointer, Cookie = reference.Node.Cookie,
                            AcceptsFds = reference.Node.AcceptsFds, StrongCount = reference.Node.StrongCount, WeakCount = reference.Node.WeakCount,
                            StrongNotified = reference.Node.StrongNotified, WeakNotified = reference.Node.WeakNotified,
                            StrongAwaitingAck = reference.Node.StrongAwaitingAck, WeakAwaitingAck = reference.Node.WeakAwaitingAck });
                }
                else if (!ownerPresent || reference.Node.Owner.Closed || !nodeValid || !indexed || reference.DeathPending || reference.ClearPending)
                    throw new NotSupportedException($"Binder device=0x{Rdev:x} reference holderPid={c.Owner.TGID} ownerPid={reference.Node.Owner.OwnerPid} " +
                        $"handle={reference.Handle} pointer=0x{reference.Node.Pointer:x} ownerPresent={ownerPresent} ownerClosed={reference.Node.Owner.Closed} " +
                        $"nodeValid={nodeValid} holderIndexed={indexed} deathPending={reference.DeathPending} clearPending={reference.ClearPending} " +
                        $"cookiePresent={reference.DeathCookie.HasValue} deferred={reference.Node.Deferred.Count} " +
                        $"oneWayInFlight={reference.Node.OneWayInFlight} ownerAllocations={reference.Node.Owner.CheckpointAllocationCount} " +
                        $"strong={reference.StrongCount} weak={reference.WeakCount} " +
                        $"transferStrong={reference.TransferStrong} transferWeak={reference.TransferWeak} nodeStrong={reference.Node.StrongCount} nodeWeak={reference.Node.WeakCount}.");
                var held = snapshot.Connections.Single(x => x.Description == id).Allocations
                    .SelectMany(a => a.References ?? []).Where(r => r.Handle == reference.Handle).ToArray();
                if (held.Count(r => r.Strong) != reference.TransferStrong || held.Count(r => !r.Strong) != reference.TransferWeak)
                    throw new NotSupportedException("Binder allocation reference escrow is inconsistent.");
                snapshot.References.Add(new BinderReferenceCheckpoint { Holder = id, Owner = owner, Pointer = reference.Node.Pointer,
                    Handle = reference.Handle, StrongCount = reference.StrongCount, WeakCount = reference.WeakCount,
                    DeathCookie = reference.DeathCookie, DeathPending = reference.DeathPending, ClearPending = reference.ClearPending });
            }
        }
        ValidateOneWayCheckpoint(snapshot, invalid => new NotSupportedException(invalid));
        return snapshot;
    }

    private NotSupportedException UnsupportedQueue(Connection connection, BinderThread? thread, int index, Message message) =>
        new($"Binder device=0x{Rdev:x} pid={connection.Owner.TGID} tid={thread?.Task.TID.ToString() ?? "process"} queueIndex={index} " +
            $"command=0x{message.Command:x8} flags=0x{message.Flags:x} buffer=0x{message.Buffer:x} data={message.DataSize} offsets={message.OffsetsSize} " +
            $"pending={message.Pending != null} completes={message.Completes != null} releasedNode={message.ReleasedNode != null}.");

    private static void ValidateOneWayCheckpoint(BinderIdleCheckpoint snapshot, Func<string, Exception> fail)
    {
        var nodes = snapshot.Nodes.ToDictionary(node => (node.Owner, node.Pointer));
        foreach (var entry in snapshot.Connections)
        {
            var requestBuffers = new HashSet<ulong>();
            foreach (var request in entry.IncomingRequests ?? [])
            {
                if (request?.Transaction == -1) continue;
                if (request == null || !requestBuffers.Add(request.Buffer) ||
                    request.DataSize < 0 || request.DataSize > MaxArenaSize || request.OffsetsSize < 0 ||
                    request.OffsetsSize > MaxParcelObjects * 8 || (request.OffsetsSize & 7) != 0 ||
                    !nodes.TryGetValue((entry.Description, request.Pointer), out var node) || node.Cookie != request.Cookie)
                    throw fail("Invalid queued Binder request.");
                var allocation = entry.Allocations.SingleOrDefault(a => entry.ArenaStart + (ulong)a.Offset == request.Buffer);
                if (allocation == null || allocation.Delivered || allocation.OneWayNodePointer != null ||
                    (allocation.SyncTargetPointer.HasValue && allocation.SyncTargetPointer != request.Pointer) ||
                    (long)Align8(request.DataSize) + request.OffsetsSize > allocation.Size)
                    throw fail("Invalid queued Binder request allocation.");
            }
            foreach (var allocation in entry.Allocations)
                if ((!allocation.Delivered && allocation.OneWayNodePointer == null &&
                        !(entry.IncomingRequests ?? []).Any(message => message != null && message.Transaction >= 0 && message.Buffer == entry.ArenaStart + (ulong)allocation.Offset)) ||
                    (allocation.OneWayNodePointer is ulong pointer && !nodes.ContainsKey((entry.Description, pointer))) ||
                    (allocation.SyncTargetPointer is ulong target && (target == 0 || allocation.OneWayNodePointer != null ||
                        !nodes.ContainsKey((entry.Description, target)))))
                    throw fail("Invalid Binder transaction target.");
            foreach (var node in snapshot.Nodes.Where(node => node.Owner == entry.Description))
            {
                var allocations = entry.Allocations.Where(a => a.OneWayNodePointer == node.Pointer).ToArray();
                var deferred = node.DeferredOneWay ?? [];
                if (deferred.Count > MaxMessages || node.OneWayInFlight != (allocations.Length != 0) ||
                    (node.OneWayInFlight && allocations.Count(a => a.Delivered) != 1) ||
                    allocations.Count(a => !a.Delivered) != deferred.Count)
                    throw fail("Invalid Binder one-way progress.");
                var seen = new HashSet<ulong>();
                foreach (var message in deferred)
                {
                    if (message == null || (message.Flags & TfOneWay) == 0 ||
                        (message.Flags & ~(TfOneWay | FlagCollectNotedAppOps | TfRootObject | TfStatusCode | TfAcceptFds | TfClearBuffer)) != 0 ||
                        message.DataSize < 0 || message.DataSize > MaxArenaSize || message.OffsetsSize < 0 ||
                        message.OffsetsSize > MaxParcelObjects * 8 || (message.OffsetsSize & 7) != 0 ||
                        !seen.Add(message.Buffer)) throw fail("Invalid deferred Binder transaction.");
                    var allocation = allocations.SingleOrDefault(a => entry.ArenaStart + (ulong)a.Offset == message.Buffer);
                    if (allocation == null || allocation.Delivered ||
                        (long)Align8(message.DataSize) + message.OffsetsSize > allocation.Size)
                        throw fail("Deferred Binder transaction allocation mismatch.");
                }
            }
        }
    }

    // Resolver returns a borrowed arena file whose restored inode is already mapped
    // in the owning process. The connection takes its own reference after validation.
    internal void RestoreIdleCheckpoint(BinderIdleCheckpoint snapshot, IReadOnlyDictionary<int, LinuxFile> files,
        IReadOnlyDictionary<int, FiberTask> tasks, Func<int, LinuxFile>? resolveArena = null, Func<int, LinuxFile>? resolveParcelFile = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.Device != Rdev || snapshot.Connections == null || snapshot.Nodes == null || snapshot.References == null || snapshot.Transactions == null || snapshot.Connections.Count != files.Count || snapshot.Nodes.Count > MaxReferences || snapshot.References.Count > MaxReferences || snapshot.Transactions.Count > MaxReferences ||
            _contextNode != null || _managerUid != null || files.Count != _connections.Count ||
            (snapshot.ManagerDescription == null && snapshot.ManagerAcceptsFds))
            throw new InvalidDataException("Invalid Binder checkpoint device state.");
        var staged = new List<(BinderIdleConnectionCheckpoint Entry, Connection Connection, List<(BinderIdleThreadCheckpoint, FiberTask)> Threads, LinuxFile? Arena)>();
        var seen = new HashSet<Connection>();
        var descriptions = new HashSet<int>();
        var arenaIds = new HashSet<int>();
        var arenaInodes = new HashSet<Inode>(ReferenceEqualityComparer.Instance);
        foreach (var entry in snapshot.Connections)
        {
            if (entry == null || entry.Description < 0 || !descriptions.Add(entry.Description) ||
                !files.TryGetValue(entry.Description, out var file) || !ReferenceEquals(file.OpenedInode, this) ||
                file.PrivateData is not Connection c || !seen.Add(c) || c.Owner.TGID != entry.Owner || c.Closed ||
                c.Arena != null || c.Threads.Count != 0 || c.Incoming.Count != 0 || c.NextHandle != 1 || c.MaxRegisteredLoopers != 0 || c.LooperRequested || entry.Threads == null)
                throw new InvalidDataException("Invalid Binder connection checkpoint.");
            var threads = new List<(BinderIdleThreadCheckpoint, FiberTask)>();
            var tids = new HashSet<int>();
            foreach (var thread in entry.Threads)
            {
                if (thread == null || thread.Frames == null || thread.Messages == null || thread.Frames.Count > MaxReferences ||
                    (thread.NodeMessages != null && (thread.NodeMessages.Count > MaxMessages || thread.Messages.Count != 0)) ||
                    thread.Messages.Count > MaxMessages || thread.Messages.Any(command => !IsCheckpointControlCommand(command)) || !tids.Add(thread.Tid) || !tasks.TryGetValue(thread.Tid, out var task) ||
                    task.TID != thread.Tid || !ReferenceEquals(task.Process, c.Owner) || (thread.Registered && !thread.Looper))
                    throw new InvalidDataException("Invalid Binder thread checkpoint.");
                threads.Add((thread, task));
            }
            LinuxFile? arena = null;
            if (entry.Allocations == null || entry.Allocations.Count > MaxReferences)
                throw new InvalidDataException("Invalid Binder arena allocations.");
            if (entry.ArenaFile is int arenaId)
            {
                if (arenaId < 0 || !arenaIds.Add(arenaId) || resolveArena == null || entry.ArenaLength <= 0 ||
                    entry.ArenaLength > MaxArenaSize || (entry.ArenaLength & 4095) != 0 || (entry.ArenaStart & 4095) != 0)
                    throw new InvalidDataException("Invalid Binder arena checkpoint.");
                arena = resolveArena(arenaId) ?? throw new InvalidDataException("Missing Binder arena backing.");
                var area = c.Owner.Mem.FindVmArea(entry.ArenaStart);
                if (arena.OpenedInode is not TmpfsInode inode || !arenaInodes.Add(inode) || inode.Size != (ulong)entry.ArenaLength ||
                    area == null || !ReferenceEquals(area.LogicalInode, inode) ||
                    area.Start != entry.ArenaStart || area.Length != (ulong)entry.ArenaLength || area.Offset != 0 ||
                    !area.DontFork || (area.Flags & MapFlags.Shared) == 0 ||
                    (area.Perms & Protection.Read) == 0 || (area.Perms & (Protection.Write | Protection.Exec)) != 0)
                    throw new InvalidDataException("Binder arena mapping mismatch.");
                var end = 0;
                foreach (var allocation in entry.Allocations)
                {
                    if (allocation == null || allocation.Offset < end || (allocation.Offset & 7) != 0 ||
                        allocation.Size <= 0 || (allocation.Size & 7) != 0 || allocation.Offset > entry.ArenaLength - allocation.Size ||
                        (allocation.References != null &&
                            (allocation.References.Count > MaxParcelObjects || allocation.References.Any(reference => reference == null))) ||
                        (allocation.ParcelFdObligations != null && (!allocation.Delivered || allocation.ParcelFdObligations.Count > MaxParcelFds ||
                            allocation.ParcelFdObligations.Any(fd => fd == null || fd.Fd < 0 || fd.File < 0) ||
                            allocation.ParcelFdObligations.Select(fd => fd.Fd).Distinct().Count() != allocation.ParcelFdObligations.Count)))
                        throw new InvalidDataException("Invalid Binder allocation checkpoint.");
                    end = allocation.Offset + allocation.Size;
                }
            }
            else if (entry.ArenaStart != 0 || entry.ArenaLength != 0 || entry.Allocations.Count != 0)
                throw new InvalidDataException("Invalid missing Binder arena.");
            staged.Add((entry, c, threads, arena));
        }
        foreach (var (entry, connection, _, _) in staged)
        {
            var owned = new HashSet<int>();
            var ownerTask = tasks.Values.FirstOrDefault(task => ReferenceEquals(task.Process, connection.Owner));
            foreach (var obligation in entry.Allocations.SelectMany(allocation => allocation.ParcelFdObligations ?? []))
            {
                if (ownerTask == null || resolveParcelFile == null || !owned.Add(obligation.Fd) ||
                    !ReferenceEquals(connection.Owner.Syscalls.GetFD(obligation.Fd, ownerTask), resolveParcelFile(obligation.File)))
                    throw new InvalidDataException("Binder parcel FD does not match the restored owner table.");
            }
        }
        if (!seen.SetEquals(_connections) || (snapshot.ManagerDescription is int manager &&
            (!descriptions.Contains(manager) || snapshot.ManagerUid == null)))
            throw new InvalidDataException("Invalid Binder manager checkpoint.");
        // Validate the complete graph before mutating any connection.
        var connections = staged.ToDictionary(x => x.Entry.Description, x => x.Connection);
        var closedOwnerIds = new HashSet<int>();
        if (snapshot.ClosedOwners != null)
        {
            if (snapshot.ClosedOwners.Count == 0 || snapshot.ClosedOwners.Count > MaxReferences || tasks.Count == 0)
                throw new InvalidDataException("Invalid closed Binder owner table.");
            var scheduler = tasks.Values.First().CommonKernel;
            foreach (var closed in snapshot.ClosedOwners)
            {
                if (closed == null || closed.Id >= 0 || closed.Pid <= 0 || !closedOwnerIds.Add(closed.Id))
                    throw new InvalidDataException("Invalid closed Binder owner identity.");
                connections.Add(closed.Id, new Connection(closed.Pid, scheduler));
            }
        }
        var nodes = new Dictionary<(int, ulong), BinderNode>();
        foreach (var state in snapshot.Nodes)
        {
            if (state == null || !connections.TryGetValue(state.Owner, out var owner) || state.StrongCount < 0 || state.WeakCount < 0 ||
                (closedOwnerIds.Contains(state.Owner) && (state.Pointer == 0 || state.OneWayInFlight || state.DeferredOneWay != null)) ||
                (state.Pointer == 0 && (snapshot.ManagerDescription != state.Owner || state.Cookie != 0 || state.AcceptsFds != snapshot.ManagerAcceptsFds)) ||
                !nodes.TryAdd((state.Owner, state.Pointer), new BinderNode(owner, state.Pointer, state.Cookie, state.AcceptsFds)
                { StrongCount = state.StrongCount, WeakCount = state.WeakCount, StrongNotified = state.StrongNotified,
                    WeakNotified = state.WeakNotified, StrongAwaitingAck = state.StrongAwaitingAck, WeakAwaitingAck = state.WeakAwaitingAck }))
                throw new InvalidDataException("Invalid Binder node checkpoint.");
        }
        // Older idle snapshots have no explicit manager node.
        if (snapshot.ManagerDescription is int managerId && !nodes.ContainsKey((managerId, 0)))
            nodes.Add((managerId, 0), new BinderNode(connections[managerId], 0, 0, snapshot.ManagerAcceptsFds));
        ValidateOneWayCheckpoint(snapshot, invalid => new InvalidDataException(invalid));
        var queuedNodeNotifications = new HashSet<(int, ulong, uint)>();
        var queuedDeathNotifications = new HashSet<(int, ulong)>();
        bool ValidDeath(int holder, ulong cookie) => snapshot.References.Count(reference => reference != null &&
            reference.Holder == holder && reference.Handle != 0 && closedOwnerIds.Contains(reference.Owner) &&
            reference.DeathPending && reference.DeathCookie == cookie) == 1 && queuedDeathNotifications.Add((holder, cookie));
        foreach (var (entry, _, _, _) in staged)
        {
            if (entry.IncomingNodeMessages?.Count > MaxMessages) throw new InvalidDataException("Invalid Binder process queue.");
            if (entry.IncomingNodeMessages?.Any(message => message == null || IsCheckpointControlCommand(message.Command)) == true)
                throw new InvalidDataException("Invalid Binder process notification.");
            foreach (var message in (entry.IncomingNodeMessages ?? []).Concat(entry.Threads.SelectMany(t => t.NodeMessages ?? [])))
            {
                if (message == null) throw new InvalidDataException("Invalid Binder notification.");
                if (IsCheckpointControlCommand(message.Command) && message.Pointer == 0 && message.Cookie == 0) continue;
                if (message.Command == BrClearDeathDone && message.Pointer == 0) continue;
                if (message.Command == BrDeadBinder && message.Pointer == 0 && ValidDeath(entry.Description, message.Cookie)) continue;
                if (message.Command is not (BrIncRefs or BrAcquire) ||
                    !nodes.TryGetValue((entry.Description, message.Pointer), out var node) || node.Cookie != message.Cookie ||
                    !(message.Command == BrIncRefs ? node.WeakAwaitingAck : node.StrongAwaitingAck) ||
                    !queuedNodeNotifications.Add((entry.Description, message.Pointer, message.Command)))
                    throw new InvalidDataException("Invalid Binder node notification.");
            }
            foreach (var message in (entry.IncomingRequests ?? []).Where(message => message?.Transaction == -1))
            {
                if (message.Code == BrClearDeathDone && message.Pointer == 0 && message.Flags == 0 && message.Pid == 0 &&
                    message.Uid == 0 && message.Buffer == 0 && message.DataSize == 0 && message.OffsetsSize == 0) continue;
                if (message.Code == BrDeadBinder && message.Pointer == 0 && message.Flags == 0 && message.Pid == 0 &&
                    message.Uid == 0 && message.Buffer == 0 && message.DataSize == 0 && message.OffsetsSize == 0 &&
                    ValidDeath(entry.Description, message.Cookie)) continue;
                if (message.Code is not (BrIncRefs or BrAcquire) || message.Flags != 0 || message.Pid != 0 ||
                    message.Uid != 0 || message.Buffer != 0 || message.DataSize != 0 || message.OffsetsSize != 0 ||
                    !nodes.TryGetValue((entry.Description, message.Pointer), out var node) || node.Cookie != message.Cookie ||
                    !(message.Code == BrIncRefs ? node.WeakAwaitingAck : node.StrongAwaitingAck) ||
                    !queuedNodeNotifications.Add((entry.Description, message.Pointer, message.Code)))
                    throw new InvalidDataException("Invalid Binder mixed process notification.");
            }
        }
        var handles = new HashSet<(int, uint)>();
        var byNode = new HashSet<(int, int, ulong)>();
        var totals = new Dictionary<(int, ulong), (long Strong, long Weak)>();
        foreach (var state in snapshot.References)
        {
            if (state == null || state.Holder < 0 || !connections.ContainsKey(state.Holder) || !nodes.ContainsKey((state.Owner, state.Pointer)) ||
                state.StrongCount < 0 || state.WeakCount < 0 ||
                (closedOwnerIds.Contains(state.Owner) && state.Handle == 0) ||
                (!closedOwnerIds.Contains(state.Owner) && (state.DeathPending || state.ClearPending)) ||
                (state.DeathPending && state.DeathCookie == null) || (state.ClearPending && !state.DeathPending) ||
                (state.Pointer == 0) != (state.Handle == 0) || !handles.Add((state.Holder, state.Handle)) ||
                !byNode.Add((state.Holder, state.Owner, state.Pointer)) ||
                (state.Handle != 0 && state.Handle >= staged.Single(x => x.Entry.Description == state.Holder).Entry.NextHandle))
                throw new InvalidDataException("Invalid Binder reference checkpoint.");
            var held = staged.Single(x => x.Entry.Description == state.Holder).Entry.Allocations
                .SelectMany(a => a.References ?? []).Where(r => r.Handle == state.Handle).ToArray();
            if (state.StrongCount == 0 && state.WeakCount == 0 && state.DeathCookie == null && held.Length == 0)
                throw new InvalidDataException("Unreferenced Binder handle.");
            var key = (state.Owner, state.Pointer);
            var total = totals.GetValueOrDefault(key);
            totals[key] = (checked(total.Strong + state.StrongCount + held.Count(r => r.Strong)),
                checked(total.Weak + state.WeakCount + held.Count(r => !r.Strong)));
        }
        if (snapshot.References.Where(reference => reference.DeathCookie != null)
            .GroupBy(reference => (reference.Holder, reference.DeathCookie)).Any(group => group.Count() != 1))
            throw new InvalidDataException("Ambiguous Binder death cookie.");
        foreach (var item in staged)
            foreach (var allocation in item.Entry.Allocations)
                if (allocation.References != null && (allocation.References.Count > MaxParcelObjects ||
                    allocation.References.Any(r => r == null || !handles.Contains((item.Entry.Description, r.Handle)))))
                    throw new InvalidDataException("Invalid Binder allocation reference escrow.");
        foreach (var (key, node) in nodes)
        {
            var total = totals.GetValueOrDefault(key);
            if (node.StrongCount != total.Strong || node.WeakCount != total.Weak ||
                (node.StrongAwaitingAck && !node.StrongNotified) || (node.WeakAwaitingAck && !node.WeakNotified))
                throw new InvalidDataException("Invalid Binder node reference counts.");
        }
        if (closedOwnerIds.Any(id => !snapshot.Nodes.Any(node => node.Owner == id)) ||
            snapshot.Nodes.Any(node => closedOwnerIds.Contains(node.Owner) &&
                !snapshot.References.Any(reference => reference.Owner == node.Owner && reference.Pointer == node.Pointer)))
            throw new InvalidDataException("Unreferenced closed Binder owner or node.");
        var transactionStates = new Dictionary<int, BinderTransactionCheckpoint>();
        foreach (var state in snapshot.Transactions)
            if (state == null || state.Id < 0 || !transactionStates.TryAdd(state.Id, state) ||
                !staged.Any(x => x.Entry.Description == state.Sender && x.Threads.Any(t => t.Item1.Tid == state.SenderTid)))
                throw new InvalidDataException("Invalid Binder transaction checkpoint.");
        var requests = new Dictionary<int, (BinderIdleConnectionCheckpoint Entry, BinderQueuedRequestCheckpoint Request)>();
        foreach (var (entry, _, _, _) in staged)
        {
            if (entry.IncomingRequests == null) continue;
            if (entry.IncomingNodeMessages != null || entry.IncomingRequests.Count == 0 || entry.IncomingRequests.Count > MaxMessages)
                throw new InvalidDataException("Invalid Binder request queue.");
            var buffers = new HashSet<ulong>();
            foreach (var request in entry.IncomingRequests)
            {
                if (request?.Transaction == -1) continue;
                if (request == null || !transactionStates.TryGetValue(request.Transaction, out var tx) ||
                    !requests.TryAdd(request.Transaction, (entry, request)) || !buffers.Add(request.Buffer) ||
                    (request.Flags & TfOneWay) != 0 || (request.Flags & ~(FlagCollectNotedAppOps | TfRootObject | TfStatusCode | TfAcceptFds | TfClearBuffer)) != 0 ||
                    request.Pid != connections[tx.Sender].Owner.TGID || request.DataSize < 0 || request.DataSize > MaxArenaSize ||
                    request.OffsetsSize < 0 || request.OffsetsSize > MaxParcelObjects * 8 || (request.OffsetsSize & 7) != 0 ||
                    !nodes.TryGetValue((entry.Description, request.Pointer), out var node) || node.Cookie != request.Cookie)
                    throw new InvalidDataException("Invalid queued Binder request.");
                var allocation = entry.Allocations.SingleOrDefault(a => entry.ArenaStart + (ulong)a.Offset == request.Buffer);
                if (allocation == null || allocation.Delivered || allocation.OneWayNodePointer != null ||
                    (allocation.SyncTargetPointer.HasValue && allocation.SyncTargetPointer != request.Pointer) ||
                    (long)Align8(request.DataSize) + request.OffsetsSize > allocation.Size)
                    throw new InvalidDataException("Invalid queued Binder request allocation.");
            }
        }
        var frameGroups = staged.SelectMany(c => c.Threads.SelectMany(t => t.Item1.Frames.Select(f =>
            (Connection: c.Entry.Description, Thread: t.Item1.Tid, Frame: f)))).GroupBy(f => f.Frame?.Transaction ?? -1).ToArray();
        if (frameGroups.Any(group => !transactionStates.TryGetValue(group.Key, out var tx) ||
                group.Any(f => f.Frame == null) || group.Count() != (requests.ContainsKey(group.Key) ? 1 : 2) ||
                group.Count(f => f.Frame.Outgoing && f.Connection == tx.Sender && f.Thread == tx.SenderTid) != 1 ||
                group.Count(f => !f.Frame.Outgoing) != (requests.ContainsKey(group.Key) ? 0 : 1)) || frameGroups.Length != transactionStates.Count)
            throw new InvalidDataException("Invalid Binder transaction frames.");
        foreach (var (_, _, threads, _) in staged)
            foreach (var (thread, _) in threads)
                for (var i = 0; i < thread.Frames.Count; i++)
                {
                    var frame = thread.Frames[i];
                    if (i > 0 && frame.Outgoing == thread.Frames[i - 1].Outgoing)
                        throw new InvalidDataException("Invalid Binder frame order.");
                    if (frame.Outgoing && transactionStates[frame.Transaction].Parent !=
                        (i == 0 ? null : thread.Frames[i - 1].Transaction))
                        throw new InvalidDataException("Invalid Binder caller ancestry.");
                }
        foreach (var state in transactionStates.Values)
        {
            var path = new HashSet<int>();
            var cursor = state;
            while (cursor.Parent is int parent)
            {
                if (path.Count >= 256 || !path.Add(cursor.Id) || !transactionStates.TryGetValue(parent, out cursor!))
                    throw new InvalidDataException("Invalid Binder transaction ancestry.");
            }
        }
        _managerUid = snapshot.ManagerUid;
        foreach (var (entry, c, threads, arena) in staged)
        {
            if (arena != null)
            {
                arena.Get();
                c.Arena = arena;
                c.ArenaStart = entry.ArenaStart;
                c.ArenaLength = entry.ArenaLength;
                c.RestoreIdleAllocations(entry.Allocations);
            }
            c.NextHandle = entry.NextHandle;
            c.MaxRegisteredLoopers = entry.MaxRegisteredLoopers;
            c.LooperRequested = entry.LooperRequested;
            foreach (var message in entry.IncomingNodeMessages ?? [])
                c.Incoming.Enqueue(new Message(message.Command, Pointer: message.Pointer, Cookie: message.Cookie));
            foreach (var (state, task) in threads)
            {
                var thread = c.GetThread(task);
                thread.Looper = state.Looper;
                thread.Registered = state.Registered;
                foreach (var command in state.Messages) thread.Messages.Enqueue(new Message(command));
                foreach (var message in state.NodeMessages ?? [])
                    thread.Messages.Enqueue(new Message(message.Command, Pointer: message.Pointer, Cookie: message.Cookie));
                if (thread.Registered) c.RegisteredLoopers++;
            }
        }
        var restoredTransactions = new Dictionary<int, PendingTransaction>();
        PendingTransaction RestoreTransaction(int id)
        {
            if (restoredTransactions.TryGetValue(id, out var result)) return result;
            var state = transactionStates[id];
            var sender = connections[state.Sender];
            result = new PendingTransaction(sender, sender.Threads[state.SenderTid], state.AcceptsFds,
                state.Parent is int parent ? RestoreTransaction(parent) : null);
            restoredTransactions.Add(id, result);
            return result;
        }
        foreach (var (entry, connection, _, _) in staged)
            foreach (var request in entry.IncomingRequests ?? [])
                connection.Incoming.Enqueue(request.Transaction == -1
                    ? new Message(request.Code, Pointer: request.Pointer, Cookie: request.Cookie)
                    : new Message(BrTransaction, request.Code, request.Flags, request.Pid,
                        request.Uid, request.Buffer, request.DataSize, RestoreTransaction(request.Transaction),
                        request.Pointer, request.Cookie, request.OffsetsSize));
        foreach (var (entry, connection, _, _) in staged)
            foreach (var thread in entry.Threads)
                foreach (var frame in thread.Frames)
                    connection.Threads[thread.Tid].PushFrame(RestoreTransaction(frame.Transaction), frame.Outgoing);
        foreach (var (key, node) in nodes)
        {
            if (key.Item2 == 0) _contextNode = node;
            else node.Owner.Nodes.Add(node.Pointer, node);
        }
        foreach (var state in snapshot.Nodes)
        {
            var node = nodes[(state.Owner, state.Pointer)];
            node.OneWayInFlight = state.OneWayInFlight;
            foreach (var message in state.DeferredOneWay ?? [])
                node.Deferred.Enqueue(new Message(BrTransaction, message.Code, message.Flags, 0, message.Uid,
                    message.Buffer, message.DataSize, Pointer: node.Pointer, Cookie: node.Cookie, OffsetsSize: message.OffsetsSize));
        }
        foreach (var state in snapshot.References)
        {
            var reference = connections[state.Holder].AddHandle(nodes[(state.Owner, state.Pointer)], state.Handle);
            reference.StrongCount = state.StrongCount;
            reference.WeakCount = state.WeakCount;
            reference.DeathCookie = state.DeathCookie;
            reference.DeathPending = state.DeathPending;
            reference.ClearPending = state.ClearPending;
        }
        foreach (var (entry, connection, _, _) in staged)
        {
            connection.RestoreAllocationReferences(entry.Allocations);
            connection.RestoreTransactionTargets(entry.Allocations, pointer => nodes[(entry.Description, pointer)]);
            var ownerTask = tasks.Values.First(task => ReferenceEquals(task.Process, connection.Owner));
            connection.RestoreParcelFdObligations(entry.Allocations, ownerTask, resolveParcelFile);
        }
    }
}
