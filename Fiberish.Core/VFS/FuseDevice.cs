using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.X86;

namespace Fiberish.VFS;

// Linux FUSE wire protocol (include/uapi/linux/fuse.h), little-endian guest ABI.
internal enum FuseOp : uint
{
    Lookup = 1, Forget = 2, Getattr = 3, Setattr = 4, Readlink = 5, Symlink = 6,
    Mknod = 8, Mkdir = 9, Unlink = 10, Rmdir = 11, Rename = 12, Link = 13,
    Open = 14, Read = 15, Write = 16, Statfs = 17, Release = 18, Fsync = 20,
    Setxattr = 21, Getxattr = 22, Listxattr = 23, Removexattr = 24, Flush = 25,
    Init = 26, Opendir = 27, Readdir = 28, Releasedir = 29, Fsyncdir = 30,
    Access = 34, Create = 35, Destroy = 38, Rename2 = 45,
}

internal readonly record struct FuseReply(int Error, byte[] Data, long ReceivedAt = 0)
{
    public static FuseReply Fail(Errno error) => new(-(int)error, []);
}

internal sealed class FuseConnection
{
    private const int DefaultMaxIo = 128 * 1024;
    internal const int MaxIo = 1024 * 1024;
    internal const int MaxMessage = MaxIo + 4096;
    private const uint MaxPagesFlag = 1u << 22;
    private const int MaxRequests = 1024;
    // Bound queued payload memory independently of the negotiated message size.
    private const int MaxQueuedBytes = 64 * 1024 * 1024;
    private int _queuedBytes;
    private readonly AsyncWaitQueue _requests;
    private readonly AsyncWaitQueue _disconnected;
    private readonly record struct Packet(byte[] Buffer, int Length);
    private readonly Queue<Packet> _incoming = new();
    private readonly Dictionary<ulong, Pending> _pending = new();
    private readonly KernelScheduler _scheduler;
    private readonly Dictionary<FuseOp, OpProfile>? _profile =
        Environment.GetEnvironmentVariable("PODISH_FUSE_PROFILE") == "1" ? new() : null;
    private int _maxPending, _maxQueued;
    private sealed class OpProfile
    {
        public long Queued, Replies, Errors, RoundtripTicks;
    }
    private OpProfile ProfileFor(FuseOp op)
    {
        if (!_profile!.TryGetValue(op, out var p)) _profile.Add(op, p = new OpProfile());
        return p;
    }
    private void RecordEnqueue(FuseOp op, Pending? pending)
    {
        if (_profile == null) return;
        ProfileFor(op).Queued++;
        if (pending != null)
        {
            pending.Op = op;
            pending.Started = Stopwatch.GetTimestamp();
        }
        _maxPending = Math.Max(_maxPending, _pending.Count);
        _maxQueued = Math.Max(_maxQueued, _incoming.Count);
    }
    private void RecordReply(Pending pending, int error)
    {
        if (_profile == null) return;
        var p = ProfileFor(pending.Op);
        p.Replies++;
        if (error != 0) p.Errors++;
        p.RoundtripTicks += Stopwatch.GetTimestamp() - pending.Started;
    }
    private void ReportProfile()
    {
        if (_profile == null || _profile.Count == 0) return;
        Console.Error.WriteLine($"FUSE_PROFILE max_pending={_maxPending} max_queued={_maxQueued}");
        foreach (var pair in _profile.OrderBy(p => (uint)p.Key))
        {
            var p = pair.Value;
            var meanUs = p.Replies == 0 ? 0 : 1_000_000.0 * p.RoundtripTicks / Stopwatch.Frequency / p.Replies;
            Console.Error.WriteLine(FormattableString.Invariant(
                $"FUSE_PROFILE op={pair.Key} sent={p.Queued} replies={p.Replies} errors={p.Errors} mean_roundtrip_us={meanUs:F2}"));
        }
    }
    private ulong _next;
    private Pending? _initializing;
    private int _initError;
    private bool _initialized;
    private bool _dead;
    private bool _mounted;
    private int _deviceRefs = 1;
    internal uint Minor { get; private set; }
    internal int MaxWrite { get; private set; } = DefaultMaxIo;
    internal int MaxRead => Math.Min(MaxWrite, _mountMaxRead);
    private int _mountMaxRead = MaxIo;
    internal bool AtomicTrunc { get; private set; }
    internal bool IsDead => _dead;
    internal bool HasRequests => _incoming.Count > 0;
    internal QueueReadinessWatch ReadWatch => new(1, () => HasRequests, _requests, _requests.Reset);
    internal QueueReadinessWatch DisconnectWatch => new(8, () => IsDead, _disconnected);

    internal bool TryCloneFrom(FuseConnection source)
    {
        if (_dead || _mounted || source._dead || !source._mounted ||
            !ReferenceEquals(_scheduler, source._scheduler)) return false;
        source._deviceRefs++;
        DropDevice();
        return true;
    }

    internal void DropDevice()
    {
        if (--_deviceRefs == 0) Disconnect();
    }

    private sealed class Pending(KernelScheduler scheduler)
    {
        public readonly AsyncWaitQueue Ready = new(scheduler, urgent: true);
        public FuseReply? Reply;
        public FuseOp Op;
        public long Started;
    }

    public FuseConnection(KernelScheduler scheduler)
    {
        _scheduler = scheduler;
        _requests = new AsyncWaitQueue(scheduler, urgent: true);
        _disconnected = new AsyncWaitQueue(scheduler);
    }

    public bool Mount(FiberTask task, int maxRead = MaxIo)
    {
        if (_dead || _mounted) return false;
        _mountMaxRead = maxRead;
        _mounted = true;
        // INIT is queued without waiting: the same guest thread may mount
        // and only then enter the userspace daemon event loop.
        var body = new byte[16];
        U32(body, 0, 7); U32(body, 4, 31); U32(body, 8, DefaultMaxIo);
        U32(body, 12, (1u << 3) | (1u << 5) | MaxPagesFlag); // ATOMIC_O_TRUNC | BIG_WRITES | MAX_PAGES
        _initializing = Queue(FuseOp.Init, 0, body, task, out _);
        return true;
    }

    public ValueTask<FuseReply> Request(FuseOp op, ulong node, byte[] body, FiberTask task) =>
        RequestMemory(op, node, body.AsMemory(), task);

    internal async ValueTask<FuseReply> RequestMemory(FuseOp op, ulong node, ReadOnlyMemory<byte> body, FiberTask task)
    {
        if (_dead || !_mounted) return FuseReply.Fail(Errno.ENOTCONN);
        if (!_initialized)
        {
            var initializing = _initializing!;
            var init = await Wait(initializing, task);
            if (init.Error != 0) return init;
            // Initial response parsed when written by daemon.
            if (!_initialized) return new FuseReply(_initError != 0 ? _initError : -(int)Errno.EIO, []);
        }
        if (_initError != 0) return new FuseReply(_initError, []);
        if (_pending.Count >= MaxRequests || _incoming.Count >= MaxRequests || body.Length > MaxMessage - 40 ||
            body.Length + 40 > MaxQueuedBytes - _queuedBytes)
            return FuseReply.Fail(Errno.EAGAIN);
        var pending = Queue(op, node, body.Span, task, out var unique);
        var reply = await Wait(pending, task);
        // The request may already have been processed by its daemon. Never
        // replay a mutating operation merely because a signal interrupted it.
        if (reply.Error == -(int)Errno.EINTR)
            _pending.Remove(unique);
        return reply;
    }

    // Release/forget are enqueued from synchronous lifetime cleanup. Linux
    // expects RELEASE to receive a reply but close need not wait for it.
    public bool SendCleanup(FuseOp op, ulong node, byte[] body, FiberTask? task, bool expectReply)
    {
        if (_dead || !_initialized || _initError != 0 || _incoming.Count >= MaxRequests ||
            _pending.Count >= MaxRequests || body.Length + 40 > MaxQueuedBytes - _queuedBytes)
            return false;
        var packet = Build(op, node, body, task, out var unique);
        Pending? pending = null;
        if (expectReply) _pending.Add(unique, pending = new Pending(_scheduler));
        Enqueue(packet);
        RecordEnqueue(op, pending);
        _requests.Signal();
        return true;
    }

    private Pending Queue(FuseOp op, ulong node, ReadOnlySpan<byte> body, FiberTask task, out ulong unique)
    {
        var packet = Build(op, node, body, task, out unique);
        var pending = new Pending(_scheduler);
        _pending.Add(unique, pending);
        Enqueue(packet);
        RecordEnqueue(op, pending);
        _requests.Signal();
        return pending;
    }

    private void Enqueue(Packet packet)
    {
        _incoming.Enqueue(packet);
        _queuedBytes += packet.Length;
    }

    private Packet Build(FuseOp op, ulong node, ReadOnlySpan<byte> body, FiberTask? task, out ulong unique)
    {
        unique = ++_next;
        var length = 40 + body.Length;
        var packet = ArrayPool<byte>.Shared.Rent(length);
        packet.AsSpan(0, 40).Clear();
        U32(packet, 0, (uint)length); U32(packet, 4, (uint)op);
        U64(packet, 8, unique); U64(packet, 16, node);
        if (task != null)
        {
            U32(packet, 24, unchecked((uint)task.Process.FSUID));
            U32(packet, 28, unchecked((uint)task.Process.FSGID));
            U32(packet, 32, unchecked((uint)task.Process.TGID));
        }
        body.CopyTo(packet.AsSpan(40));
        return new Packet(packet, length);
    }

    private async ValueTask<FuseReply> Wait(Pending pending, FiberTask task)
    {
        while (pending.Reply is null)
        {
            if (_dead) return FuseReply.Fail(Errno.ENOTCONN);
            var result = await pending.Ready.WaitInterruptiblyAsync(task);
            if (result == AwaitResult.Interrupted && pending.Reply is null)
                return FuseReply.Fail(Errno.EINTR);
        }
        return pending.Reply.Value;
    }

    public async ValueTask<int> Read(Engine engine, FiberTask task, LinuxFile file, ArraySegment<Iovec> iovs)
    {
        var capacity = Capacity(iovs);
        if (capacity < 0) return -(int)Errno.EINVAL;
        if (capacity == 0) return 0;
        while (!_dead && _incoming.Count == 0)
        {
            if ((file.Flags & FileFlags.O_NONBLOCK) != 0) return -(int)Errno.EAGAIN;
            _requests.Reset();
            if (await _requests.WaitInterruptiblyAsync(task) == AwaitResult.Interrupted)
                return -(int)Errno.EINTR;
        }
        if (_dead) return -(int)Errno.ENODEV;
        var packet = _incoming.Peek();
        if (packet.Length > capacity) return -(int)Errno.EINVAL;
        if (!CopyOut(engine, iovs, packet.Buffer.AsSpan(0, packet.Length))) return -(int)Errno.EFAULT;
        _incoming.Dequeue();
        _queuedBytes -= packet.Length;
        ArrayPool<byte>.Shared.Return(packet.Buffer);
        if (_incoming.Count == 0) _requests.Reset();
        return packet.Length;
    }

    public int Write(Engine engine, ArraySegment<Iovec> iovs)
    {
        var capacity = Capacity(iovs);
        if (_dead) return -(int)Errno.ENODEV;
        if (capacity < 16 || capacity > MaxMessage) return -(int)Errno.EINVAL;
        var buffer = ArrayPool<byte>.Shared.Rent(capacity);
        try
        {
            return WriteReply(engine, iovs, buffer.AsSpan(0, capacity));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private int WriteReply(Engine engine, ArraySegment<Iovec> iovs, Span<byte> packet)
    {
        if (!CopyIn(engine, iovs, packet)) return -(int)Errno.EFAULT;
        if (R32(packet, 0) != packet.Length) return -(int)Errno.EINVAL;
        var error = unchecked((int)R32(packet, 4));
        var unique = R64(packet, 8);
        if (unique == 0 || error > 0 || error < -4095 || (error != 0 && packet.Length != 16))
            return -(int)Errno.EINVAL;
        if (!_pending.Remove(unique, out var pending)) return -(int)Errno.ENOENT;
        RecordReply(pending, error);
        var reply = new FuseReply(error, packet[16..].ToArray(), Stopwatch.GetTimestamp());
        if (ReferenceEquals(pending, _initializing)) FinishInit(reply);
        pending.Reply = reply;
        pending.Ready.Signal();
        return packet.Length;
    }

    private void FinishInit(FuseReply reply)
    {
        if (reply.Error != 0 || reply.Data.Length < 24 || R32(reply.Data, 0) != 7 || R32(reply.Data, 4) < 23)
        {
            _initError = reply.Error != 0 ? reply.Error : -(int)Errno.EIO;
            return;
        }
        Minor = Math.Min(31u, R32(reply.Data, 4));
        AtomicTrunc = (R32(reply.Data, 12) & (1 << 3)) != 0;
        var flags = R32(reply.Data, 12);
        var maxIo = DefaultMaxIo;
        if (Minor >= 28 && (flags & MaxPagesFlag) != 0 && reply.Data.Length >= 32)
        {
            var pages = BinaryPrimitives.ReadUInt16LittleEndian(reply.Data.AsSpan(28));
            if (pages > 0) maxIo = Math.Min(MaxIo, pages * LinuxConstants.PageSize);
        }
        MaxWrite = (int)Math.Clamp(R32(reply.Data, 20), 4096u, (uint)maxIo);
        _initialized = true;
    }

    public void Disconnect()
    {
        if (_dead) return;
        _dead = true;
        ReportProfile();
        while (_incoming.TryDequeue(out var packet))
            ArrayPool<byte>.Shared.Return(packet.Buffer);
        _queuedBytes = 0;
        foreach (var pending in _pending.Values)
        {
            pending.Reply = FuseReply.Fail(Errno.ENOTCONN);
            pending.Ready.Signal();
        }
        _pending.Clear();
        _requests.Signal();
        _disconnected.Signal();
    }

    internal static int Capacity(ArraySegment<Iovec> iovs)
    {
        long sum = 0;
        foreach (var iov in iovs) sum += iov.Len;
        return sum > int.MaxValue ? -1 : (int)sum;
    }

    internal static bool CopyOut(Engine engine, ArraySegment<Iovec> iovs, ReadOnlySpan<byte> data)
    {
        foreach (var iov in iovs)
        {
            var n = (int)Math.Min(iov.Len, (uint)data.Length);
            if (n != 0 && !engine.CopyToUser(iov.BaseAddr, data[..n])) return false;
            data = data[n..];
            if (data.Length == 0) return true;
        }
        return data.Length == 0;
    }

    internal static bool CopyIn(Engine engine, ArraySegment<Iovec> iovs, Span<byte> data)
    {
        foreach (var iov in iovs)
        {
            var n = (int)Math.Min(iov.Len, (uint)data.Length);
            if (n != 0 && !engine.CopyFromUser(iov.BaseAddr, data[..n])) return false;
            data = data[n..];
            if (data.Length == 0) return true;
        }
        return data.Length == 0;
    }

    internal static void U32(Span<byte> data, int offset, uint value) =>
        BinaryPrimitives.WriteUInt32LittleEndian(data[offset..], value);
    internal static void U64(Span<byte> data, int offset, ulong value) =>
        BinaryPrimitives.WriteUInt64LittleEndian(data[offset..], value);
    internal static uint R32(ReadOnlySpan<byte> data, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);
    internal static ulong R64(ReadOnlySpan<byte> data, int offset) =>
        BinaryPrimitives.ReadUInt64LittleEndian(data[offset..]);
}

internal sealed class FuseDeviceInode : Inode, ITaskContextBoundInode, ITaskWaitSource, IDispatcherWaitSource, IDispatcherEdgeWaitSource
{
    public FuseDeviceInode(SuperBlock sb)
    {
        SuperBlock = sb;
        Ino = 0x00f00001;
        Type = InodeType.CharDev; Mode = 0x1b6;
        Rdev = (10u << 8) | 229;
        SetInitialLinkCount(1);
    }

    public void BindTaskContext(LinuxFile file, FiberTask task) =>
        file.PrivateData ??= new FuseConnection(task.CommonKernel);
    public override void Release(LinuxFile file)
    {
        (file.PrivateData as FuseConnection)?.DropDevice();
        file.PrivateData = null;
    }

    public override ValueTask<int> ReadV(Engine engine, LinuxFile file, FiberTask? task, ArraySegment<Iovec> iovs,
        long offset, int flags) =>
        task != null && file.PrivateData is FuseConnection connection
            ? connection.Read(engine, task, file, iovs) : ValueTask.FromResult(-(int)Errno.EBADF);
    public override ValueTask<int> WriteV(Engine engine, LinuxFile file, FiberTask? task, ArraySegment<Iovec> iovs,
        long offset, int flags) => ValueTask.FromResult(file.PrivateData is FuseConnection connection
            ? connection.Write(engine, iovs) : -(int)Errno.EBADF);
    public override int Ioctl(LinuxFile file, FiberTask task, uint request, ulong arg)
    {
        const uint FuseDevIocClone = 0x8004e500;
        if (request != FuseDevIocClone) return -(int)Errno.ENOTTY;
        Span<byte> bytes = stackalloc byte[4];
        if (!task.CPU.CopyFromUser(arg, bytes)) return -(int)Errno.EFAULT;
        var old = task.Process.Syscalls.GetFD(unchecked((int)FuseConnection.R32(bytes, 0)), task);
        if (old == null) return -(int)Errno.EBADF;
        if (old.OpenedInode is not FuseDeviceInode || old.PrivateData is not FuseConnection source ||
            file.PrivateData is not FuseConnection target || !target.TryCloneFrom(source))
            return -(int)Errno.EINVAL;
        file.PrivateData = source;
        return 0;
    }

    public bool RegisterWait(LinuxFile file, FiberTask task, Action callback, short events) =>
        file.PrivateData is FuseConnection c && QueueReadinessRegistration.Register(callback, task, (short)(events | 8), c.ReadWatch, c.DisconnectWatch);
    public IDisposable? RegisterWaitHandle(LinuxFile file, FiberTask task, Action callback, short events) =>
        file.PrivateData is FuseConnection c ? QueueReadinessRegistration.RegisterHandle(callback, task, (short)(events | 8), c.ReadWatch, c.DisconnectWatch) : null;
    bool IDispatcherWaitSource.RegisterWait(LinuxFile file, IReadyDispatcher dispatcher, Action callback, short events) =>
        file.PrivateData is FuseConnection c && dispatcher.Scheduler is { } scheduler &&
        QueueReadinessRegistration.Register(callback, scheduler, (short)(events | 8), c.ReadWatch, c.DisconnectWatch);
    IDisposable? IDispatcherWaitSource.RegisterWaitHandle(LinuxFile file, IReadyDispatcher dispatcher, Action callback, short events) =>
        file.PrivateData is FuseConnection c && dispatcher.Scheduler is { } scheduler ?
            QueueReadinessRegistration.RegisterHandle(callback, scheduler, (short)(events | 8), c.ReadWatch, c.DisconnectWatch) : null;
    IDisposable? IDispatcherEdgeWaitSource.RegisterEdgeTriggeredWaitHandle(LinuxFile file, IReadyDispatcher dispatcher, Action callback, short events) =>
        file.PrivateData is FuseConnection c && dispatcher.Scheduler is { } scheduler ?
            QueueReadinessRegistration.RegisterHandleOnNextSignal(callback, scheduler, (short)(events | 8), c.ReadWatch, c.DisconnectWatch) : null;

    public override short Poll(LinuxFile file, short events) =>
        file.PrivateData is not FuseConnection connection || connection.IsDead ? (short)8 :
            (short)(events & (connection.HasRequests ? 5 : 4));
}
