using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.Syscalls;
using WaitHandle = Fiberish.Core.AsyncWaitQueue;

// For Errno


namespace Fiberish.VFS;

public class PipeQuotaExceededException : Exception
{
    public PipeQuotaExceededException() : base("Pipe user page hard limit exceeded")
    {
    }
}

public class PipeInode : Inode, ITaskWaitSource, IDispatcherWaitSource, IDispatcherEdgeWaitSource,
    IPollNotificationSource
{
    private const int DefaultCapacity = 65536; // 64KB default pipe buffer
    public const int PipeBuf = 4096;
#if FIBER_NATIVE_KERNEL
    private int _capacity => _ring.Capacity;
#else
    private int _capacity;
#endif
    private readonly bool _packetMode;
#if FIBER_NATIVE_KERNEL
    private readonly NativePipe _ring;
    private readonly Lock _state = new();
    private int _count { get { lock (_state) return _ring.Count; } }
    internal bool IsPipeStorageReleased => _ring.IsClosed;
#else
    private int _count;
    private int _head; // Write position
    private int _tail; // Read position
    private byte[] _buffer;
    private readonly Queue<int> _packetLengths = new();
    private int _packetReadOffset;
#endif
#if FIBER_NATIVE_KERNEL
    private List<LinuxFile>? _asyncReaders;
#else
    private HashSet<LinuxFile>? _asyncReaders;
#endif

    // Notification handles
    private readonly WaitHandle _readHandle;
    private readonly PooledReadWriteWaitQueues _waitQueues;
    private readonly WaitHandle _writeHandle;
#if FIBER_NATIVE_KERNEL
    private bool _lifecycleClosed => _ring.LifecycleClosed;
    private bool _readersClosed => _ring.ReadersClosed;
    private bool _writersClosed => _ring.WritersClosed;
    private int _readerCount => _ring.EndpointCount(false);
    private int _writerCount => _ring.EndpointCount(true);
    private ulong _readerGeneration => _ring.EndpointGeneration(false);
    private ulong _writerGeneration => _ring.EndpointGeneration(true);
#else
    private bool _lifecycleClosed;
    private bool _readersClosed;
    private bool _writersClosed;
    private int _readerCount;
    private int _writerCount;
    private ulong _readerGeneration;
    private ulong _writerGeneration;
#endif
#if FIBER_NATIVE_KERNEL
    private int _pipeAccountUid => _ring.AccountingUid;
#else
    private int _pipeAccountUid = -1;
    private int _pipeAccountPages;
    private bool _pipeAccountReleased;
#endif
    private readonly Inode? _namedOwner;
    private AsyncWaitQueue? _openQueue;

    public PipeInode(KernelScheduler scheduler, bool packetMode = false)
        : this(scheduler, packetMode, null)
    {
    }

    internal PipeInode(KernelScheduler scheduler, bool packetMode, Inode? namedOwner)
    {
        _namedOwner = namedOwner;
        _packetMode = packetMode;
        var process = scheduler.CurrentTask?.Process;
        var isUnpriv = process != null && process.EUID != 0 &&
                       !process.HasEffectiveCapability(Process.CapabilitySysResource);
#if FIBER_NATIVE_KERNEL
        _ring = new NativePipe(scheduler.PipeBudget, isUnpriv ? process!.UID : -1, DefaultCapacity, packetMode);
#else
        var initialCap = DefaultCapacity;
        if (isUnpriv && scheduler.PipeMaxSize < initialCap)
            initialCap = Math.Max(4096, NormalizePipeCapacity(scheduler.PipeMaxSize));

        // Reserve the user page budget before renting pooled wait queues or a buffer:
        // the hard limit is a normal rejection path, and partially constructed pipes
        // must not leak scheduler resources.
        var accountUid = -1;
        var accountPages = 0;
        if (isUnpriv)
        {
            accountUid = process!.UID;
            var requestedPages = Math.Max(1, initialCap / PipeBuf);
            accountPages = scheduler.ReservePipePages(accountUid, requestedPages);
            initialCap = accountPages * PipeBuf;
        }

#endif
        PooledReadWriteWaitQueues waitQueues;
        try
        {
            waitQueues = new PooledReadWriteWaitQueues(scheduler);
        }
        catch
        {
#if FIBER_NATIVE_KERNEL
            _ring.Dispose();
#else
            if (accountUid >= 0 && accountPages > 0)
                scheduler.ReleasePipePages(accountUid, accountPages);
#endif
            throw;
        }

        _waitQueues = waitQueues;
        _readHandle = waitQueues.ReadQueue;
        _writeHandle = waitQueues.WriteQueue;
#if !FIBER_NATIVE_KERNEL
        _pipeAccountUid = accountUid;
        _pipeAccountPages = accountPages;
        _capacity = initialCap;
#endif
        Type = InodeType.Fifo;
        Mode = 0x1000 | 0x1FF; // FIFO + 777
        if (namedOwner == null)
            AnonymousInodeLifecycle.Initialize(this, "PipeInode.ctor");
        else
        {
            SuperBlock = namedOwner.SuperBlock;
#if !FIBER_NATIVE_KERNEL
            _readersClosed = _writersClosed = true;
#endif
        }
        try
        {
#if FIBER_NATIVE_KERNEL
            if (_namedOwner != null) _ring.RestoreClosed(true, true);
#else
            _buffer = ArrayPool<byte>.Shared.Rent(_capacity);
#endif
        }
        catch
        {
            ReleasePipeAccount();
            _waitQueues.ReturnToPool();
            throw;
        }
        // Initially writable (empty)
        _writeHandle.Set();
    }

    internal bool CanStartCheckpointRead
    {
#if FIBER_NATIVE_KERNEL
        get { using (EnterStateScope()) return _ring.CanCheckpoint(_namedOwner != null, false, true); }
#else
        get { using (EnterStateScope()) return _namedOwner == null && !_packetMode && !_lifecycleClosed &&
            _count == 0 && !_writersClosed; }
#endif
    }

    internal IDisposable RegisterCheckpointRead(FiberTask task, Action ready)
    {
        using (EnterStateScope())
            if (_count == 0 && !_writersClosed && _readHandle.IsSignaled) _readHandle.Reset();
        using var scope = EpollCheckpointRegistrations.PipeReadScope(task);
        return _readHandle.RegisterCancelable(ready, task.CommonKernel)
            ?? throw new InvalidOperationException("Cannot register pipe read wait.");
    }

    internal void ValidateCheckpointReadQueue() => _readHandle.ValidateExclusivePipeReaderQueue();
    internal int CheckpointReadOrdinal(FiberTask task) => _readHandle.CheckpointPipeReaderOrdinal(task);
    internal int CheckpointReadWaiterCount => _readHandle.CheckpointPipeReaderCount;

    internal PipeFileCheckpoint CaptureCheckpoint()
    {
        _waitQueues.Scheduler.AssertSchedulerThread();
        using var scope = EnterStateScope();
#if FIBER_NATIVE_KERNEL
        if (!_ring.CanCheckpoint(_namedOwner != null, _readHandle.HasCheckpointWaiters || _writeHandle.HasCheckpointWaiters, false))
#else
        if (_namedOwner != null || _lifecycleClosed || _capacity > PipeFileCheckpoint.MaximumCapacity ||
            _asyncReaders?.Count > 0 || _readHandle.HasCheckpointWaiters || _writeHandle.HasCheckpointWaiters ||
            _readersClosed != (_readerCount == 0) || _writersClosed != (_writerCount == 0))
#endif
            throw new NotSupportedException("Pipe has unsupported capacity, endpoint or wait state.");
        var bytes = new byte[_count];
#if FIBER_NATIVE_KERNEL
        _ring.Peek(bytes);
        var packetLengths = _ring.PacketLengths();
#else
        int first = Math.Min(_count, _capacity - _tail);
        _buffer.AsSpan(_tail, first).CopyTo(bytes);
        _buffer.AsSpan(0, _count - first).CopyTo(bytes.AsSpan(first));
        var packetLengths = _packetLengths.ToArray();
        if (_packetReadOffset != 0) packetLengths[0] -= _packetReadOffset;
#endif
        return new PipeFileCheckpoint
        {
            Capacity = _capacity, AccountingUid = _pipeAccountUid, Readers = _readerCount, Writers = _writerCount,
            PacketMode = _packetMode, Bytes = bytes, PacketLengths = packetLengths
        };
    }

    internal static PipeInode RestoreCheckpoint(SuperBlock superBlock, KernelScheduler scheduler, PipeFileCheckpoint snapshot)
    {
        scheduler.AssertSchedulerThread();
        if (scheduler.CurrentTask != null) throw new InvalidOperationException("Restore pipes outside a guest slice.");
        var pipe = new PipeInode(scheduler, snapshot.PacketMode) { SuperBlock = superBlock };
        try
        {
            if (pipe.SetPipeSize(snapshot.Capacity, isPrivileged: true) != snapshot.Capacity)
                throw new IOException("Cannot allocate restored pipe capacity.");
#if FIBER_NATIVE_KERNEL
            if (!pipe._ring.RestoreCharge(scheduler.PipeBudget, snapshot.AccountingUid))
                throw new IOException("Restored pipe exceeds the scheduler's per-user page limit.");
#else
            if (!scheduler.TryReservePipePages(snapshot.AccountingUid, snapshot.Capacity / PipeBuf))
                throw new IOException("Restored pipe exceeds the scheduler's per-user page limit.");
            pipe._pipeAccountUid = snapshot.AccountingUid;
            pipe._pipeAccountPages = snapshot.Capacity / PipeBuf;
#endif
#if FIBER_NATIVE_KERNEL
            pipe._ring.RestoreClosed(snapshot.Readers == 0, snapshot.Writers == 0);
            pipe._ring.Restore(snapshot.Bytes, snapshot.PacketLengths);
#else
            pipe._readersClosed = snapshot.Readers == 0;
            pipe._writersClosed = snapshot.Writers == 0;
            pipe._count = snapshot.Bytes.Length;
            pipe._head = pipe._count % pipe._capacity;
            snapshot.Bytes.CopyTo(pipe._buffer, 0);
            foreach (var length in snapshot.PacketLengths) pipe._packetLengths.Enqueue(length);
#endif
            if (pipe._count > 0 || pipe._writersClosed) pipe._readHandle.Set();
            if (!pipe._readersClosed && !pipe.HasWritableBuffer()) pipe._writeHandle.Reset();
            return pipe;
        }
        catch
        {
            pipe.CloseLifecycleOnce();
            throw;
        }
    }

#if !FIBER_NATIVE_KERNEL
    private static int NormalizePipeCapacity(int requested)
    {
        if (requested <= 4096)
            return 4096;
        var rounded = BitOperations.RoundUpToPowerOf2((uint)requested);
        return rounded > (1u << 30) ? -1 : (int)rounded;
    }

#endif
    public int GetPipeSize()
    {
        using (EnterStateScope())
        {
            return _capacity;
        }
    }

    public int SetPipeSize(int requestedSize, bool isPrivileged)
    {
#if FIBER_NATIVE_KERNEL
        var planned = NativePipe.ResizePlan(requestedSize, _waitQueues.Scheduler.PipeMaxSize, isPrivileged, Array.MaxLength);
        if (planned < 0) return (int)planned;
        var target = (int)planned;
#else
        if (requestedSize < 0)
            return -(int)Errno.EINVAL;

        // Round on a wide axis: INT_MAX rounds to 2 GiB, not an invalid negative size.
        // Linux applies the unprivileged limit before attempting the allocation.
        var targetBytes = (long)BitOperations.RoundUpToPowerOf2((uint)Math.Max(requestedSize, PipeBuf));
        var pipeMax = _waitQueues.Scheduler.PipeMaxSize;
        if (!isPrivileged && targetBytes > pipeMax)
            return -(int)Errno.EPERM;
        // The ABI and checkpoint adapters use signed 32-bit lengths.
        if (targetBytes > Array.MaxLength)
            return -(int)Errno.ENOMEM;
        var target = (int)targetBytes;
#endif

        using (EnterStateScope())
        {
#if FIBER_NATIVE_KERNEL
            if (_ring.IsClosed) return -(int)Errno.EBADF;
            var resized = _ring.Resize(target);
            if (resized < 0) return resized;
#else
            if (_lifecycleClosed)
                return -(int)Errno.EBADF;
            if (target < _count)
                return -(int)Errno.EBUSY;
            if (target == _capacity)
                return _capacity;

            var targetPages = target / PipeBuf;
            var pageDelta = targetPages - _pipeAccountPages;
            if (pageDelta > 0 && _pipeAccountUid >= 0 &&
                !_waitQueues.Scheduler.TryReservePipePages(_pipeAccountUid, pageDelta))
                return -(int)Errno.EPERM;

            byte[] newBuffer;
            try { newBuffer = ArrayPool<byte>.Shared.Rent(target); }
            catch (OutOfMemoryException)
            {
                if (pageDelta > 0 && _pipeAccountUid >= 0)
                    _waitQueues.Scheduler.ReleasePipePages(_pipeAccountUid, pageDelta);
                return -(int)Errno.ENOMEM;
            }
            if (_count > 0)
            {
                var firstChunk = Math.Min(_count, _capacity - _tail);
                new ReadOnlySpan<byte>(_buffer, _tail, firstChunk).CopyTo(newBuffer.AsSpan(0, firstChunk));
                if (_count > firstChunk)
                {
                    var secondChunk = _count - firstChunk;
                    new ReadOnlySpan<byte>(_buffer, 0, secondChunk).CopyTo(newBuffer.AsSpan(firstChunk, secondChunk));
                }
            }

            if (_buffer.Length > 0)
                ArrayPool<byte>.Shared.Return(_buffer, clearArray: false);
            _buffer = newBuffer;
            _capacity = target;
            if (pageDelta < 0 && _pipeAccountUid >= 0)
                _waitQueues.Scheduler.ReleasePipePages(_pipeAccountUid, -pageDelta);
            _pipeAccountPages = targetPages;
            _tail = 0;
            _head = _count % target;
#endif
            if (HasWritableBuffer())
                _writeHandle.Set();
            else
                _writeHandle.Reset();
            return _capacity;
        }
    }

    bool IDispatcherWaitSource.RegisterWait(LinuxFile linuxFile, IReadyDispatcher dispatcher, Action callback,
        short events)
    {
        if (_namedOwner != null)
            return RegisterNamedWait(linuxFile, null, callback, events, false) != null;
        var scheduler = dispatcher.Scheduler
                        ?? throw new InvalidOperationException("Pipe readiness wait requires an explicit scheduler.");
        const short POLLIN = 0x0001;
        const short POLLOUT = 0x0004;
        var registered = false;

        using (EnterStateScope())
        {
            if (_lifecycleClosed)
                return false;

            var readWatch = new QueueReadinessWatch(POLLIN, () => HasReadEvent(linuxFile), _readHandle,
                _readHandle.Reset);
            var writeWatch = !_readersClosed
                ? new QueueReadinessWatch(POLLOUT, HasWritableBuffer, _writeHandle, _writeHandle.Reset)
                : default;

            if ((events & POLLIN) != 0)
                registered |= QueueReadinessRegistration.Register(callback, scheduler, events, readWatch);

            if ((events & POLLOUT) != 0)
                registered |= QueueReadinessRegistration.Register(callback, scheduler, events, writeWatch);
        }

        return registered;
    }

    IDisposable IPollNotificationSource.SubscribePoll(LinuxFile file, IReadyDispatcher dispatcher,
        Func<short, bool> notify, short interests, bool exclusive)
    {
        // A one-way end needs terminal notifications even with an empty mask.
        // RDWR supplies its own reader/writer, so its unused direction cannot
        // acquire HUP/ERR and need not publish irrelevant epoll notifications.
        var mode = file.Flags & FileFlags.O_ACCMODE;
        var read = mode != FileFlags.O_WRONLY &&
                   (mode != FileFlags.O_RDWR || (interests & LinuxConstants.POLLIN) != 0)
            ? _readHandle.SubscribePoll(dispatcher, notify, interests, exclusive) : null;
        var write = mode != FileFlags.O_RDONLY &&
                    (mode != FileFlags.O_RDWR || (interests & LinuxConstants.POLLOUT) != 0)
            ? _writeHandle.SubscribePoll(dispatcher, notify, interests, exclusive) : null;
        return new PollSubscriptions(read, write);
    }

    IDisposable? IDispatcherWaitSource.RegisterWaitHandle(LinuxFile linuxFile, IReadyDispatcher dispatcher,
        Action callback, short events)
    {
        if (_namedOwner != null) return RegisterNamedWait(linuxFile, null, callback, events, false);
        var scheduler = dispatcher.Scheduler
                        ?? throw new InvalidOperationException("Pipe readiness wait requires an explicit scheduler.");
        const short POLLIN = 0x0001;
        const short POLLOUT = 0x0004;
        using (EnterStateScope())
        {
            if (_lifecycleClosed)
                return null;

            var readWatch = new QueueReadinessWatch(POLLIN, () => HasReadEvent(linuxFile), _readHandle,
                _readHandle.Reset);
            var writeWatch = !_readersClosed
                ? new QueueReadinessWatch(POLLOUT, HasWritableBuffer, _writeHandle, _writeHandle.Reset)
                : default;

            return QueueReadinessRegistration.RegisterHandle(callback, scheduler, events, readWatch, writeWatch);
        }
    }

    IDisposable? IDispatcherEdgeWaitSource.RegisterEdgeTriggeredWaitHandle(LinuxFile linuxFile,
        IReadyDispatcher dispatcher, Action callback, short events)
    {
        if (_namedOwner != null) return RegisterNamedWait(linuxFile, null, callback, events, true);
        var scheduler = dispatcher.Scheduler;
        if (scheduler == null)
            return null;
        const short POLLIN = 0x0001;
        const short POLLOUT = 0x0004;
        using (EnterStateScope())
        {
            if (_lifecycleClosed)
                return null;

            var readWatch = new QueueReadinessWatch(POLLIN, () => HasReadEvent(linuxFile), _readHandle,
                _readHandle.Reset);
            var writeWatch = !_readersClosed
                ? new QueueReadinessWatch(POLLOUT, HasWritableBuffer, _writeHandle, _writeHandle.Reset)
                : default;

            return QueueReadinessRegistration.RegisterHandleOnNextSignal(callback, scheduler, events, readWatch,
                writeWatch);
        }
    }

    public bool RegisterWait(LinuxFile linuxFile, FiberTask task, Action callback, short events)
    {
        if (_namedOwner != null) return RegisterNamedWait(linuxFile, task, callback, events, false) != null;
        const short POLLIN = 0x0001;
        const short POLLOUT = 0x0004;
        var registered = false;

        using (EnterStateScope())
        {
            if (_lifecycleClosed)
                return false;

            var readWatch = new QueueReadinessWatch(POLLIN, () => HasReadEvent(linuxFile), _readHandle,
                _readHandle.Reset);
            var writeWatch = !_readersClosed
                ? new QueueReadinessWatch(POLLOUT, HasWritableBuffer, _writeHandle, _writeHandle.Reset)
                : default;

            if ((events & POLLIN) != 0)
                registered |= QueueReadinessRegistration.Register(callback, task, events, readWatch);

            if ((events & POLLOUT) != 0)
                registered |= QueueReadinessRegistration.Register(callback, task, events, writeWatch);
        }

        return registered;
    }

    public IDisposable? RegisterWaitHandle(LinuxFile linuxFile, FiberTask task, Action callback, short events)
    {
        if (_namedOwner != null) return RegisterNamedWait(linuxFile, task, callback, events, false);
        const short POLLIN = 0x0001;
        const short POLLOUT = 0x0004;
        using (EnterStateScope())
        {
            if (_lifecycleClosed)
                return null;

            var readWatch = new QueueReadinessWatch(POLLIN, () => HasReadEvent(linuxFile), _readHandle,
                _readHandle.Reset);
            var writeWatch = !_readersClosed
                ? new QueueReadinessWatch(POLLOUT, HasWritableBuffer, _writeHandle, _writeHandle.Reset)
                : default;

            return QueueReadinessRegistration.RegisterHandle(callback, task, events, readWatch, writeWatch);
        }
    }

#if FIBER_NATIVE_KERNEL
    // Serialize the Rust borrow and wait-queue transition together. No scope
    // may span a suspension, including waits for the opposite FIFO endpoint.
    private Lock.Scope EnterStateScope() => _state.EnterScope();
#else
    private StateScope EnterStateScope([CallerMemberName] string? caller = null)
    {
        return default;
    }
#endif

    public void AddReader()
    {
        using (EnterStateScope())
        {
#if FIBER_NATIVE_KERNEL
            _ring.ChangeEndpoint(0, true);
#else
            _readerCount++;
            _readerGeneration++;
#endif
#if !FIBER_NATIVE_KERNEL
            _readersClosed = false;
#endif
            if (_namedOwner != null)
            {
                _openQueue?.Signal();
                _writeHandle.Signal();
            }
        }
    }

    public void AddWriter()
    {
        using (EnterStateScope())
        {
#if FIBER_NATIVE_KERNEL
            _ring.ChangeEndpoint(1, true);
#else
            _writerCount++;
            _writerGeneration++;
#endif
#if !FIBER_NATIVE_KERNEL
            _writersClosed = false;
#endif
            if (_namedOwner != null)
            {
                if (_count == 0) _readHandle.Reset();
                _openQueue?.Signal();
            }
        }
    }

    public void RemoveReader()
    {
        using (EnterStateScope())
        {
#if FIBER_NATIVE_KERNEL
            _ring.ChangeEndpoint(0, false);
#else
            _readerCount--;
#endif
            if (_readerCount <= 0)
            {
#if !FIBER_NATIVE_KERNEL
                _readersClosed = true;
#endif
                _writeHandle.Set(); // Wake up writers (EPIPE)
            }

            if (EndpointsEmpty())
                CloseLifecycleOnce();
        }
    }

    public void RemoveWriter()
    {
        using (EnterStateScope())
        {
#if FIBER_NATIVE_KERNEL
            _ring.ChangeEndpoint(1, false);
#else
            _writerCount--;
#endif
            if (_writerCount <= 0)
            {
#if !FIBER_NATIVE_KERNEL
                _writersClosed = true;
#endif
                _readHandle.Set(); // Wake up readers (EOF)
            }

            if (EndpointsEmpty())
                CloseLifecycleOnce();
        }
    }

    public override int Ioctl(LinuxFile linuxFile, FiberTask task, uint request, ulong arg)
    {
        if (request == LinuxConstants.FIONREAD)
        {
            int available;
            using (EnterStateScope())
            {
                available = _lifecycleClosed ? 0 : _count;
            }

            Span<byte> buf = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(buf, available);
            return task.CPU.CopyToUser(arg, buf) ? 0 : -(int)Errno.EFAULT;
        }

        return base.Ioctl(linuxFile, task, request, arg);
    }

    public override void Open(LinuxFile linuxFile)
    {
        if (_namedOwner == null) base.Open(linuxFile);
        using (EnterStateScope())
        {
            RefreshAsyncReader(linuxFile);
            const int O_ACCMODE = 3;
            var mode = (int)linuxFile.Flags & O_ACCMODE;
            if (_namedOwner != null)
            {
#if FIBER_NATIVE_KERNEL
                linuxFile.FifoPeerGeneration = _ring.PeerSnapshot(mode);
#else
                // One snapshot serves open rendezvous and initial-HUP suppression.
                linuxFile.FifoPeerGeneration = mode == (int)FileFlags.O_RDONLY
                    ? _writerCount == 0 ? _writerGeneration : ulong.MaxValue
                    : mode == (int)FileFlags.O_WRONLY ? _readerGeneration : ulong.MaxValue;
#endif
            }
            if (mode == (int)FileFlags.O_RDONLY) AddReader();
            else if (mode == (int)FileFlags.O_RDWR)
            {
                AddReader();
                AddWriter();
            }
            else AddWriter();
        }
    }

    internal bool HasReaders { get { using var scope = EnterStateScope(); return _readerCount != 0; } }

    private bool EndpointsEmpty() =>
#if FIBER_NATIVE_KERNEL
        _ring.EndpointsEmpty;
#else
        _readerCount <= 0 && _writerCount <= 0;
#endif

    internal void ReleaseIfUnopened()
    {
        using var scope = EnterStateScope();
        if (_namedOwner != null && EndpointsEmpty()) CloseLifecycleOnce();
    }

    internal bool NeedsOpenPeer(LinuxFile file)
    {
        using var scope = EnterStateScope();
        if (_lifecycleClosed) return false;
#if FIBER_NATIVE_KERNEL
        return _ring.NeedsPeer((int)(file.Flags & FileFlags.O_ACCMODE), file.FifoPeerGeneration,
            (file.Flags & FileFlags.O_NONBLOCK) != 0);
#else
        if ((file.Flags & FileFlags.O_NONBLOCK) != 0) return false;
        return (file.Flags & FileFlags.O_ACCMODE) switch
        {
            FileFlags.O_RDONLY => _writerCount == 0 && _writerGeneration == file.FifoPeerGeneration,
            FileFlags.O_WRONLY => _readerCount == 0 && _readerGeneration == file.FifoPeerGeneration,
            _ => false
        };
#endif
    }

    internal async ValueTask<int> WaitForOpenPeer(LinuxFile file, FiberTask task)
    {
        while (true)
        {
            AsyncWaitQueue queue;
            using (EnterStateScope())
            {
                if (!NeedsOpenPeer(file)) return 0;
                if (task.Exited || task.IsRetiring || task.HasInterruptingPendingSignal())
                    return -(int)Errno.ERESTARTSYS;
                queue = _openQueue ??= _waitQueues.Scheduler.RentAsyncWaitQueue();
                queue.Reset();
            }
            if (await queue.WaitInterruptiblyAsync(task) == AwaitResult.Interrupted)
                return -(int)Errno.ERESTARTSYS;
        }
    }

    private bool HasReadEvent(LinuxFile file)
    {
        using var scope = EnterStateScope();
        if (_lifecycleClosed) return true;
        return
#if FIBER_NATIVE_KERNEL
        _ring.Readable(1, false) > 0 ||
#else
        _count != 0 ||
#endif
        (_writersClosed && (_namedOwner == null || file.FifoPeerGeneration != _writerGeneration));
    }

    private bool HasNamedReadEvent(LinuxFile file, short events)
    {
        using var scope = EnterStateScope();
        if (_lifecycleClosed) return true;
#if FIBER_NATIVE_KERNEL
        var hasData = _ring.Readable(1, false) > 0;
#else
        var hasData = _count > 0;
#endif
        return ((events & 1) != 0 && hasData) ||
               (_writersClosed && file.FifoPeerGeneration != _writerGeneration);
    }

    private IDisposable? RegisterNamedWait(LinuxFile file, FiberTask? task, Action callback, short events, bool edge)
    {
        const short input = 1, output = 4, error = 8, hup = 16;
        var mode = file.Flags & FileFlags.O_ACCMODE;
        var read = mode != FileFlags.O_WRONLY ? new QueueReadinessWatch((short)(input | hup),
            () => HasNamedReadEvent(file, events),
            _readHandle, _readHandle.Reset) : default;
        var write = mode != FileFlags.O_RDONLY ? new QueueReadinessWatch((short)(output | error),
            () => _readersClosed || ((events & output) != 0 && HasWritableBuffer()),
            _writeHandle, _writeHandle.Reset) : default;
        var observe = (short)(events | error | hup);
        if (task != null)
            return edge ? QueueReadinessRegistration.RegisterHandleOnNextSignal(callback, task, observe, read, write)
                : QueueReadinessRegistration.RegisterHandle(callback, task, observe, read, write);
        return edge ? QueueReadinessRegistration.RegisterHandleOnNextSignal(callback, _waitQueues.Scheduler, observe, read, write)
            : QueueReadinessRegistration.RegisterHandle(callback, _waitQueues.Scheduler, observe, read, write);
    }

    public override int ReadToHost(FiberTask? task, LinuxFile linuxFile, Span<byte> buffer, long offset)
    {
        using var scope = EnterStateScope();
        if (buffer.IsEmpty) return 0;
        var count = GetReadableLength(buffer.Length);
        if (count <= 0) return count;
        CopyReadableBytes(buffer[..count]);
        CompleteRead(count);
        return count;
    }

    public int Peek(Span<byte> buffer)
    {
        using var scope = EnterStateScope();
        var count = GetReadableLength(buffer.Length);
        if (count > 0) CopyReadableBytes(buffer[..count]);
        return count;
    }

#if FIBER_NATIVE_KERNEL
    internal int ReserveSpliced(Span<byte> buffer, out ulong token)
    {
        using var scope = EnterStateScope();
        token = 0;
        if (_lifecycleClosed) return 0;
        var count = _ring.ReserveRead(buffer, _writersClosed, out token);
        if (count > 0) _readHandle.Reset();
        return count;
    }

    internal void FinishSpliced(ulong token, int count)
    {
        using var scope = EnterStateScope();
        _ring.FinishRead(token, count);
        if (_count > 0 || _writersClosed) _readHandle.Set();
        else _readHandle.Reset();
        if (count > 0) _writeHandle.Set();
    }
#endif

    internal int PeekReadableLength(int capacity)
    {
        using var scope = EnterStateScope();
        return GetReadableLength(capacity);
    }

    internal int ReadToPreparedUser(Engine engine, ulong address, Span<byte> scratch)
    {
        using var scope = EnterStateScope();
        var count = GetReadableLength(scratch.Length);
        if (count <= 0) return count;
        var bytes = scratch[..count];
        CopyReadableBytes(bytes);
        if (!engine.CopyToUser(address, bytes)) return -(int)Errno.EFAULT;
        CompleteRead(count);
        return count;
    }

    private int GetReadableLength(int capacity)
    {
        if (_lifecycleClosed) return 0;
#if FIBER_NATIVE_KERNEL
        return _ring.Readable(capacity, _writersClosed);
#else
        if (_count > 0)
            return Math.Min(capacity, _packetMode ? _packetLengths.Peek() - _packetReadOffset : _count);
        return _writersClosed ? 0 : -(int)Errno.EAGAIN;
#endif
    }

    private void CopyReadableBytes(Span<byte> buffer)
    {
#if FIBER_NATIVE_KERNEL
        _ring.Peek(buffer);
#else
        var firstChunk = Math.Min(buffer.Length, _capacity - _tail);
        new ReadOnlySpan<byte>(_buffer, _tail, firstChunk).CopyTo(buffer);
        if (buffer.Length > firstChunk)
            new ReadOnlySpan<byte>(_buffer, 0, buffer.Length - firstChunk).CopyTo(buffer[firstChunk..]);
#endif
    }

    private void CompleteRead(int count)
    {
#if FIBER_NATIVE_KERNEL
        _ring.Consume(count, splice: false);
#else
        if (_packetMode)
        {
            // A short packet read discards the unread tail of that packet.
            count = _packetLengths.Dequeue() - _packetReadOffset;
            _packetReadOffset = 0;
        }

        _tail = (_tail + count) % _capacity;
        _count -= count;
#endif
        if (_count == 0) _readHandle.Reset();
        _writeHandle.Set();
    }

    // splice/sendfile advance by accepted bytes, not read(2)'s packet-tail discard.
    internal void ConsumeSpliced(int length)
    {
        using var scope = EnterStateScope();
        if (length < 0 || length > _count) throw new ArgumentOutOfRangeException(nameof(length));
#if FIBER_NATIVE_KERNEL
        _ring.Consume(length, splice: true);
#else
        if (_packetMode)
        {
            var remaining = length;
            while (remaining > 0)
            {
                var packetBytes = _packetLengths.Peek() - _packetReadOffset;
                if (remaining < packetBytes)
                {
                    _packetReadOffset += remaining;
                    break;
                }
                remaining -= packetBytes;
                _packetLengths.Dequeue();
                _packetReadOffset = 0;
            }
        }
        _tail = (_tail + length) % _capacity;
        _count -= length;
#endif
        if (_count == 0) _readHandle.Reset();
        _writeHandle.Set();
    }

    public override int WriteFromHost(FiberTask? task, LinuxFile linuxFile,
        ReadOnlySpan<byte> buffer, long offset)
    {
        _ = task;
        using (EnterStateScope())
        {
            if (buffer.Length == 0) return 0;
            if (_lifecycleClosed)
                return -(int)Errno.EPIPE;

#if FIBER_NATIVE_KERNEL
            var written = _ring.Write(buffer, _readersClosed);
            if (written <= 0) return written;
            if (_ring.Space == 0) _writeHandle.Reset();
            if (_ring.Readable(1, _writersClosed) > 0) _readHandle.Set();
            NotifyAsyncReadersLocked();
            return written;
#else
            if (_readersClosed)
                // Broken pipe
                // Send SIGPIPE to current task?
                return -(int)Errno.EPIPE;

            var space = _capacity - _count;
            if (space > 0)
            {
                // Linux pipe(7): blocking writes of n <= PIPE_BUF bytes must remain atomic,
                // so we only report progress here when the pipe can accept the whole chunk.
                // Non-blocking writes of n <= PIPE_BUF bytes return EAGAIN instead of partial progress.
                var requested = _packetMode ? Math.Min(buffer.Length, PipeBuf) : buffer.Length;
                if (requested <= PipeBuf && space < requested)
                    return -(int)Errno.EAGAIN;

                var toWrite = Math.Min(requested, space);
                var firstChunk = Math.Min(toWrite, _capacity - _head);

                if (firstChunk > 0)
                {
                    buffer[..firstChunk].CopyTo(new Span<byte>(_buffer, _head, firstChunk));
                    _head = (_head + firstChunk) % _capacity;
                }

                if (toWrite > firstChunk)
                {
                    var secondChunk = toWrite - firstChunk;
                    buffer.Slice(firstChunk, secondChunk).CopyTo(new Span<byte>(_buffer, _head, secondChunk));
                    _head = (_head + secondChunk) % _capacity;
                }

                _count += toWrite;
                if (_packetMode) _packetLengths.Enqueue(toWrite);

                // Update handles
                if (_count >= _capacity) _writeHandle.Reset();
                _readHandle.Set(); // Data available
                NotifyAsyncReadersLocked();

                return toWrite;
            }

            return -(int)Errno.EAGAIN;
#endif
        }
    }

    private void NotifyAsyncReadersLocked()
    {
        if (_asyncReaders == null) return;
#if FIBER_NATIVE_KERNEL
        // Delivery can close or change a subscription reentrantly.
        var count = _asyncReaders.Count;
        if (count == 0) return;
        var snapshot = ArrayPool<LinuxFile>.Shared.Rent(count);
        try
        {
            _asyncReaders.CopyTo(snapshot);
            for (var i = 0; i < count; i++) snapshot[i].NotifyAsyncReadable(_waitQueues.Scheduler);
        }
        finally { ArrayPool<LinuxFile>.Shared.Return(snapshot, clearArray: true); }
    }

    internal void RefreshAsyncReader(LinuxFile file) { using (EnterStateScope()) RefreshLocked(file, false); }

    private void RefreshLocked(LinuxFile file, bool remove)
    {
        var flags = remove ? -1 : (int)file.Flags;
        if (flags >= 0 && (flags & 0x2000) != 0)
        {
            _asyncReaders ??= [];
            _asyncReaders.EnsureCapacity(checked(_asyncReaders.Count + 1));
        }
        var change = _ring.Refresh(file, flags);
        if (change > 0) _asyncReaders!.Add(file);
        else if (change < 0)
        {
            var roots = _asyncReaders!;
            roots[-change - 1] = roots[^1];
            roots.RemoveAt(roots.Count - 1);
        }
    }
#else
        var scheduler = _waitQueues.Scheduler;
        foreach (var file in _asyncReaders)
            file.NotifyAsyncReadable(scheduler);
    }

    internal void RefreshAsyncReader(LinuxFile file)
    {
        if (((int)file.Flags & 0x2000) != 0 && (file.Flags & FileFlags.O_ACCMODE) != FileFlags.O_WRONLY)
            (_asyncReaders ??= new HashSet<LinuxFile>(ReferenceEqualityComparer.Instance)).Add(file);
        else
            _asyncReaders?.Remove(file);
    }

#endif
    public override ValueTask<int> ReadV(Engine engine, LinuxFile file, FiberTask? task,
        ArraySegment<Iovec> iovs, long offset, int flags)
    {
        if (_packetMode) return ReadPacketV(engine, file, task, iovs);
        return ReadVViaHostBuffer(engine, file, task, iovs, offset, flags);
    }

    public override ValueTask<int> WriteV(Engine engine, LinuxFile file, FiberTask? task,
        ArraySegment<Iovec> iovs, long offset, int flags)
    {
        if (_packetMode) return WritePacketV(engine, file, task, iovs);
        // PIPE_BUF applies to the whole writev, including guest page boundaries.
        // Keep the common single-page/scalar path direct; gather only when an
        // atomic record would otherwise be split by the generic I/O loop.
        long total = 0;
        foreach (var iov in iovs)
        {
            total += iov.Len;
            if (total > PipeBuf) break;
        }
        if (total is > 0 and <= PipeBuf && (iovs.Count > 1 ||
            (iovs[0].BaseAddr & LinuxConstants.PageOffsetMask) + iovs[0].Len > PipeBuf))
            return WriteAtomicV(engine, file, task, iovs, (int)total, flags);
        return WriteVViaHostBuffer(engine, file, task, iovs, offset, flags);
    }

    private ValueTask<int> WriteAtomicV(Engine engine, LinuxFile file, FiberTask? task,
        ArraySegment<Iovec> iovs, int length, int flags)
    {
        if (_readersClosed)
        {
            task?.PostSignal((int)Signal.SIGPIPE);
            return ValueTask.FromResult(-(int)Errno.EPIPE);
        }
        if (GetWritableBytes() >= length)
            return ValueTask.FromResult(WriteAtomicVReady(engine, file, task, iovs, length));
        if ((file.Flags & FileFlags.O_NONBLOCK) != 0 || (flags & 8) != 0 || task == null)
            return ValueTask.FromResult(-(int)Errno.EAGAIN);
        return WriteAtomicVSlow(engine, file, task, iovs, length, flags);
    }

    private async ValueTask<int> WriteAtomicVSlow(Engine engine, LinuxFile file, FiberTask task,
        ArraySegment<Iovec> iovs, int length, int flags)
    {
        while (!_readersClosed && GetWritableBytes() < length)
            if (await WaitForWrite(file, task, length) == AwaitResult.Interrupted)
                return -(int)Errno.ERESTARTSYS;
        return await WriteAtomicV(engine, file, task, iovs, length, flags);
    }

    private int WriteAtomicVReady(Engine engine, LinuxFile file, FiberTask? task,
        ArraySegment<Iovec> iovs, int length)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            var copied = 0;
            foreach (var iov in iovs)
            {
                uint done = 0;
                while (done < iov.Len)
                {
                    var address = iov.BaseAddr + done;
                    var chunk = (int)Math.Min(iov.Len - done,
                        LinuxConstants.PageSize - (address & LinuxConstants.PageOffsetMask));
                    if (!engine.CopyFromUser(address, buffer.AsSpan(copied, chunk)))
                        return -(int)Errno.EFAULT;
                    done += (uint)chunk;
                    copied += chunk;
                }
            }
            return WriteFromHost(task, file, buffer.AsSpan(0, copied), 0);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async ValueTask<int> ReadPacketV(Engine engine, LinuxFile file, FiberTask? task,
        ArraySegment<Iovec> iovs)
    {
        var capacity = Math.Min(PipeBuf, iovs.Sum(iov => (long)iov.Len));
        if (capacity == 0) return 0;
        var buffer = ArrayPool<byte>.Shared.Rent((int)capacity);
        try
        {
            while (true)
            {
                var count = Peek(buffer.AsSpan(0, (int)capacity));
                if (count == -(int)Errno.EAGAIN)
                {
                    if ((file.Flags & FileFlags.O_NONBLOCK) != 0 || task == null) return count;
                    if (await WaitForRead(file, task) == AwaitResult.Interrupted) return -(int)Errno.ERESTARTSYS;
                    continue;
                }
                if (count <= 0) return count;
                var copied = 0;
                foreach (var iov in iovs)
                {
                    var length = (int)Math.Min(iov.Len, (uint)(count - copied));
                    if (length != 0 && !engine.CopyToUser(iov.BaseAddr, buffer.AsSpan(copied, length)))
                        return -(int)Errno.EFAULT;
                    copied += length;
                    if (copied == count) break;
                }
                // Consume once, after the scatter copy: guest page/iovec
                // boundaries must not accidentally split or discard a packet.
                return ReadToHost(task, file, buffer.AsSpan(0, count), 0);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async ValueTask<int> WritePacketV(Engine engine, LinuxFile file, FiberTask? task,
        ArraySegment<Iovec> iovs)
    {
        var remaining = iovs.Sum(iov => (long)iov.Len);
        if (remaining == 0) return 0;
        var buffer = ArrayPool<byte>.Shared.Rent(PipeBuf);
        var total = 0;
        var index = 0;
        uint offset = 0;
        try
        {
            while (remaining > 0)
            {
                var packetSize = (int)Math.Min(PipeBuf, remaining);
                var copied = 0;
                while (copied < packetSize)
                {
                    var iov = iovs[index];
                    var length = (int)Math.Min(iov.Len - offset, (uint)(packetSize - copied));
                    if (length != 0 && !engine.CopyFromUser(iov.BaseAddr + offset, buffer.AsSpan(copied, length)))
                        return total > 0 ? total : -(int)Errno.EFAULT;
                    copied += length;
                    offset += (uint)length;
                    if (offset == iov.Len) { index++; offset = 0; }
                }
                while (true)
                {
                    var rc = WriteFromHost(task, file, buffer.AsSpan(0, packetSize), 0);
                    if (rc == -(int)Errno.EAGAIN && (file.Flags & FileFlags.O_NONBLOCK) == 0 && task != null)
                    {
                        if (await WaitForWrite(file, task, packetSize) == AwaitResult.Interrupted)
                            return total > 0 ? total : -(int)Errno.ERESTARTSYS;
                        continue;
                    }
                    if (rc == -(int)Errno.EPIPE) task?.PostSignal((int)Signal.SIGPIPE);
                    if (rc <= 0) return total > 0 ? total : rc;
                    total += rc;
                    remaining -= rc;
                    break;
                }
            }
            return total;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public override async ValueTask<AwaitResult> WaitForRead(LinuxFile linuxFile, FiberTask task)
    {
        using (EnterStateScope())
        {
            if (_lifecycleClosed)
                return AwaitResult.Completed;

#if FIBER_NATIVE_KERNEL
            if (GetReadableLength(1) != -(int)Errno.EAGAIN)
#else
            if (_count > 0 || _writersClosed)
#endif
                return AwaitResult.Completed;

            if (_readHandle.IsSignaled)
                _readHandle.Reset();
        }

        var result = await _readHandle.WaitInterruptiblyAsync(task);
        return result;
    }

    public override async ValueTask<AwaitResult> WaitForWrite(LinuxFile linuxFile, FiberTask task,
        int minWritableBytes = 1)
    {
        minWritableBytes = Math.Clamp(minWritableBytes, 1, _capacity);

        while (true)
        {
            using (EnterStateScope())
            {
                if (_lifecycleClosed)
                    return AwaitResult.Completed;

                if (_readersClosed || GetWritableBytes() >= minWritableBytes)
                    return AwaitResult.Completed;

                // poll(2) documents POLLOUT as "writing is now possible", not "the full
                // pending write fits right now". For pipe(7) atomic writes <= PIPE_BUF we
                // may therefore need to ignore intermediate write-space wakeups until enough
                // capacity accumulates for the requested chunk.
                if (_writeHandle.IsSignaled)
                    _writeHandle.Reset();
            }

            var result = await _writeHandle.WaitInterruptiblyAsync(task);
            if (result == AwaitResult.Interrupted)
                return AwaitResult.Interrupted;
        }
    }

    public int Capacity => GetPipeSize();

    public bool IsPacketMode => _packetMode;

    public int GetWritableBytes()
    {
        using (EnterStateScope())
        {
            // A closed lifecycle or reader must reach WriteFromHost so it can
            // report EPIPE/SIGPIPE instead of being mistaken for a full pipe.
            if (_lifecycleClosed || _readersClosed) return _capacity;
#if FIBER_NATIVE_KERNEL
            return _ring.Space;
#else
            return Math.Max(0, _capacity - _count);
#endif
        }
    }

    /// <summary>
    ///     Linux tracks pipe fill in page-sized buffers: a pipe with a partially consumed
    ///     buffer is still full for poll(2)/epoll purposes until that buffer is released.
    ///     Report writability only when a whole page-sized slot is free.
    /// </summary>
#if FIBER_NATIVE_KERNEL
    private bool HasWritableBuffer()
    {
        lock (_state) return _ring.Space >= PipeBuf;
    }
#else
    private bool HasWritableBuffer() => _capacity - _count >= PipeBuf;
#endif

    public int TrySetCapacity(int requested) => SetPipeSize(requested,
        _waitQueues.Scheduler.CurrentTask?.Process.HasEffectiveCapability(Process.CapabilitySysResource) ?? false);

    public override short Poll(LinuxFile linuxFile, short events)
    {
#if !FIBER_NATIVE_KERNEL
        const short POLLIN = 0x0001;
        const short POLLOUT = 0x0004;
#endif
        const short POLLERR = 0x0008;
        const short POLLHUP = 0x0010;

        short revents = 0;

        using (EnterStateScope())
        {
            const int O_ACCMODE = 3;
            var mode = (int)linuxFile.Flags & O_ACCMODE;
            var canRead = mode == (int)FileFlags.O_RDONLY || mode == (int)FileFlags.O_RDWR;
            var canWrite = mode == (int)FileFlags.O_WRONLY || mode == (int)FileFlags.O_RDWR;

            if (_lifecycleClosed)
            {
                if (canRead)
                    revents |= POLLHUP;
                if (canWrite)
                    revents |= POLLERR;
                return revents;
            }

#if FIBER_NATIVE_KERNEL
            revents = _ring.Poll(mode, events, _readersClosed,
                _writersClosed && (_namedOwner == null || linuxFile.FifoPeerGeneration != _writerGeneration));
#else
            // Sampling readiness is a hot path, not a wait registration: do not
            // allocate predicate/reset delegates or a closure on every poll.
            if (canRead && _count > 0 && (events & POLLIN) != 0) revents |= POLLIN;
            if (canWrite && !_readersClosed && HasWritableBuffer() && (events & POLLOUT) != 0)
                revents |= POLLOUT;

            if (canRead)
                if (_writersClosed && (_namedOwner == null || linuxFile.FifoPeerGeneration != _writerGeneration))
                    revents |= POLLHUP;

            if (canWrite)
                if (_readersClosed)
                    revents |= POLLERR;
#endif
        }

        return revents;
    }

    public override bool RegisterWait(LinuxFile linuxFile, Action callback, short events)
    {
        if (_namedOwner != null) return RegisterNamedWait(linuxFile, null, callback, events, false) != null;
        return false;
    }

    public override IDisposable? RegisterWaitHandle(LinuxFile linuxFile, Action callback, short events)
    {
        if (_namedOwner != null) return RegisterNamedWait(linuxFile, null, callback, events, false);
        return null;
    }

    public override IDisposable? RegisterEdgeTriggeredWaitHandle(LinuxFile linuxFile, Action callback, short events)
    {
        if (_namedOwner != null) return RegisterNamedWait(linuxFile, null, callback, events, true);
        const short POLLIN = 0x0001;
        const short POLLOUT = 0x0004;
        using (EnterStateScope())
        {
            if (_lifecycleClosed)
                return null;

            var readWatch = new QueueReadinessWatch(POLLIN, () => HasReadEvent(linuxFile), _readHandle,
                _readHandle.Reset);
            var writeWatch = !_readersClosed
                ? new QueueReadinessWatch(POLLOUT, HasWritableBuffer, _writeHandle, _writeHandle.Reset)
                : default;

            return QueueReadinessRegistration.RegisterHandleOnNextSignal(callback, _waitQueues.Scheduler, events,
                readWatch, writeWatch);
        }
    }

    public override void Release(LinuxFile linuxFile)
    {
        if (_namedOwner != null)
        {
            lock (_namedOwner.NamedPipeGate) ReleaseCore(linuxFile);
        }
        else ReleaseCore(linuxFile);
    }

    private void ReleaseCore(LinuxFile linuxFile)
    {
        if (_namedOwner == null) base.Release(linuxFile);
        using (EnterStateScope())
        {
#if FIBER_NATIVE_KERNEL
            RefreshLocked(linuxFile, true);
#else
            _asyncReaders?.Remove(linuxFile);
#endif
        }

        const int O_ACCMODE = 3;
        var mode = (int)linuxFile.Flags & O_ACCMODE;
        if (mode == (int)FileFlags.O_RDONLY)
        {
            RemoveReader();
        }
        else if (mode == (int)FileFlags.O_RDWR)
        {
            RemoveReader();
            RemoveWriter();
        }
        else
        {
            RemoveWriter();
        }
    }

    protected override void OnEvictCache()
    {
        ReturnHandlesToPool();
        ReturnBufferToPool();
        base.OnEvictCache();
    }

    private void CloseLifecycleOnce()
    {
#if FIBER_NATIVE_KERNEL
        using (EnterStateScope())
        {
            if (!_ring.BeginClose()) return;
            _asyncReaders?.Clear();
        }
#else
        if (_lifecycleClosed) return;
        _lifecycleClosed = true;
        _asyncReaders?.Clear();
        _count = 0;
        _packetLengths.Clear();
        _packetReadOffset = 0;
        _head = 0;
        _tail = 0;
#endif
#if !FIBER_NATIVE_KERNEL
        _readerCount = 0;
        _writerCount = 0;
#endif
#if !FIBER_NATIVE_KERNEL
        _readersClosed = true;
        _writersClosed = true;
#endif
        _readHandle.Reset();
        _writeHandle.Reset();
#if !FIBER_NATIVE_KERNEL
        ReleasePipeAccount();
#endif
        ReturnHandlesToPool();
        if (_namedOwner == null)
            AnonymousInodeLifecycle.CloseAliasesAndFinalize(this, "PipeInode.CloseLifecycleOnce");
        else
        {
            if (ReferenceEquals(_namedOwner.NamedPipe, this)) _namedOwner.NamedPipe = null;
            if (_openQueue != null)
            {
                _waitQueues.Scheduler.ReturnAsyncWaitQueue(_openQueue);
                _openQueue = null;
            }
        }

        ReturnBufferToPool();
    }

    private void ReturnBufferToPool()
    {
#if FIBER_NATIVE_KERNEL
        lock (_state) _ring.Dispose();
#else
        if (_buffer.Length == 0)
            return;

        ArrayPool<byte>.Shared.Return(_buffer, clearArray: false);
        _buffer = Array.Empty<byte>();
#endif
    }

    private void ReleasePipeAccount()
    {
#if FIBER_NATIVE_KERNEL
        _ring.Dispose();
#else
        if (_pipeAccountReleased) return;
        _pipeAccountReleased = true;
        if (_pipeAccountUid >= 0 && _pipeAccountPages > 0)
            _waitQueues.Scheduler.ReleasePipePages(_pipeAccountUid, _pipeAccountPages);
        _pipeAccountPages = 0;
#endif
    }

    private void ReturnHandlesToPool()
    {
        _waitQueues.ReturnToPool();
    }

#if !FIBER_NATIVE_KERNEL
    private readonly struct StateScope : IDisposable
    {
        public void Dispose()
        {
        }
    }
#endif
}
