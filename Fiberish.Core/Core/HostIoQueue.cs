using System.Diagnostics;
using Fiberish.Native;

namespace Fiberish.Core;

// All spans expire on return. A busy Begin (-EAGAIN) has accepted nothing
// and must arrange a wakeup when capacity returns. Poll consumes one reply.
// Cancel releases a mailbox. A backend must still drain accepted mutations.
internal interface IHostIoTransport
{
    int Begin(KernelScheduler scheduler, NativeIoQueue.Submission request, ReadOnlySpan<byte> source);
    int Poll(int id, Span<byte> destination);
    void Cancel(int id);
    long CompletedAt(int id) => 0;
}

// One scheduler owns a volume. Only this bridge borrows Rust buffers. Workers
// publish private replies and wake the owner without accessing queue memory.
internal sealed partial class HostIoQueue(IHostIoTransport transport) : IDisposable
{
    private const int IoError = -(int)Errno.EIO;
    private const int Pending = -(int)Errno.EAGAIN;
    private readonly NativeIoQueue _queue = new();
    private readonly Lock _gate = new();
    private KernelScheduler? _owner;
#if FIBER_NATIVE_KERNEL
    // Hostfs attaches the original open handle to a ticket, independently of
    // which waiter dispatches it. Only an accepted Begin transfers ownership.
    private readonly Dictionary<int, Lease> _bindings = [];
#endif

    // Stopwatch ticks per volume. For transports without worker timestamps,
    // service time includes notification latency.
    private readonly Dictionary<int, long> _timestamps = [];
    internal long QueueTicks { get; private set; }
    internal long ServiceTicks { get; private set; }
    internal long WakeTicks { get; private set; }

    private sealed class Lease(HostIoQueue owner) : IDisposable
    {
        internal int Id;
#if FIBER_NATIVE_KERNEL
        internal Func<NativeIoQueue.Submission, byte[], int>? Operation;
        internal IDisposable? Handle;
#endif
        public void Dispose()
        {
            lock (owner._gate)
            {
                if (Id > 0) owner.Retire(Id);
#if FIBER_NATIVE_KERNEL
                Handle?.Dispose();
                Handle = null;
#endif
            }
        }
    }

    private void Wake() => BrowserSchedulerHostBridge.WakeHostIoWaiters(_owner);

    private void Retire(int id)
    {
        if (_queue.IsClosed) return;
#if FIBER_NATIVE_KERNEL
        _bindings.Remove(id);
#endif
        var actions = NativeIoQueue.Retire(_queue, id);
        _timestamps.Remove(id);
        if ((actions & 1) != 0) transport.Cancel(id);
        if ((actions & 2) != 0) Wake();
    }

    private unsafe int Submit(HostIoOperation op, long ino, long offset, ReadOnlySpan<byte> source, int length)
    {
        fixed (byte* p = source)
            return NativeIoQueue.Submit(_queue, (int)op, ino, offset, length, p);
    }

    private unsafe void Dispatch()
    {
        while (NativeIoQueue.Next(_queue, out var request) != 0)
        {
            var start = Stopwatch.GetTimestamp();
            var source = request.Op == (int)HostIoOperation.Write
                ? new ReadOnlySpan<byte>(NativeIoQueue.Buffer(_queue, request.Id), request.Length) : default;
            int rc;
#if FIBER_NATIVE_KERNEL
            if (_bindings.TryGetValue(request.Id, out var binding))
            {
                rc = ((NativeHostIoTransport)transport).Begin(_owner!, request, source, binding.Operation, binding.Handle);
                if (rc == 0)
                {
                    binding.Handle = null;
                    binding.Operation = null;
                    _bindings.Remove(request.Id);
                }
            }
            else
#endif
                rc = transport.Begin(_owner!, request, source);
            if (rc == Pending)
            {
                NativeIoQueue.Defer(_queue, request.Id);
                return;
            }
            QueueTicks += start - _timestamps[request.Id];
            _timestamps[request.Id] = start;
            if (rc == 0) continue;
            // No IRQ follows a rejected submission. Its waiter may already sleep.
            NativeIoQueue.Complete(_queue, request.Id, rc < 0 ? rc : IoError);
            Wake();
        }
    }

    private void DrainDetached()
    {
        // A timed-out writer cannot be restarted. Keep its barrier until a
        // later pump sees the terminal reply, even after task retirement.
        var id = 0;
        while ((id = NativeIoQueue.Detached(_queue, id)) > 0)
        {
            var rc = transport.Poll(id, default);
            if (rc == Pending) continue;
            if (NativeIoQueue.Complete(_queue, id, rc) != 0)
                NativeIoQueue.Complete(_queue, id, IoError);
            Wake();
        }
    }

    private unsafe int Poll(int id, Span<byte> destination)
    {
        var buffer = destination.IsEmpty ? default :
            new Span<byte>(NativeIoQueue.Buffer(_queue, id), destination.Length);
        var count = transport.Poll(id, buffer);
        if (count == Pending) return Pending;
        var now = Stopwatch.GetTimestamp();
        var start = _timestamps[id];
        var done = transport.CompletedAt(id);
        if (done < start || done > now) done = now;
        ServiceTicks += done - start;
        WakeTicks += now - done;
        if (NativeIoQueue.Complete(_queue, id, count) != 0)
            NativeIoQueue.Complete(_queue, id, IoError);
        if (NativeIoQueue.Status(_queue, id, out var result) != 2) return IoError;
        if (!destination.IsEmpty && result > 0)
            new ReadOnlySpan<byte>(NativeIoQueue.Buffer(_queue, id), result).CopyTo(destination);
        return result;
    }

    internal ValueTask<int> ReadAsync(FiberTask task, long ino, long offset,
        Memory<byte> destination, int timeoutMs = 30_000) =>
        destination.IsEmpty ? ValueTask.FromResult(0) :
            ExecuteAsync(task, HostIoOperation.Read, ino, offset, default, destination, timeoutMs);

    internal async ValueTask<int> ExecuteAsync(FiberTask task, HostIoOperation op, long ino, long offset,
        ReadOnlyMemory<byte> source, Memory<byte> destination,
#if FIBER_NATIVE_KERNEL
        int timeoutMs = 30_000, Func<NativeIoQueue.Submission, byte[], int>? nativeOperation = null,
        IDisposable? nativeLease = null)
#elif FIBER_AARCH64_SMP
        int timeoutMs = 30_000, Fiberish.VFS.LinuxFile? laneFile = null)
#else
        int timeoutMs = 30_000)
#endif
    {
        var lease = new Lease(this);
#if FIBER_NATIVE_KERNEL
        if (nativeOperation != null || nativeLease != null)
        {
            if (transport is not NativeHostIoTransport)
            {
                nativeLease?.Dispose();
                return -(int)Errno.EINVAL;
            }
            lease.Operation = nativeOperation;
            lease.Handle = nativeLease;
        }
#endif
        if (task.IsRetiring || task.Exited)
        {
            lease.Dispose();
            return IoError;
        }
        // Register before capacity waits as well. A retiring task need not
        // resume the async state machine to release its original handle.
        using var registration = BrowserSchedulerHostBridge.TrackHostIoRequest(task, lease);
        if ((op != HostIoOperation.Read && !destination.IsEmpty) ||
            (op != HostIoOperation.Write && !source.IsEmpty)) return -(int)Errno.EINVAL;
        var deadline = Environment.TickCount64 + timeoutMs;
        var submitted = Stopwatch.GetTimestamp();
        var id = 0;
        var reason = WakeReason.None;
        while (true)
        {
            bool interruptible;
            lock (_gate)
            {
                if (_queue.IsClosed) return IoError;
                if (task.IsRetiring || task.Exited) return IoError;
                _owner ??= task.CommonKernel;
                if (_owner != task.CommonKernel) return IoError;
                DrainDetached();
                // Another waiter may have dispatched this ticket since
                // the signal arrived. Only unissued mutations may restart.
                var state = id > 0 && reason != WakeReason.None ? NativeIoQueue.Status(_queue, id, out _) : 0;
                if (state == 0 && (reason == WakeReason.Timer || Environment.TickCount64 >= deadline))
                    return IoError;
                if (reason == WakeReason.Signal && (op == HostIoOperation.Read || state == 0))
                    return -(int)Errno.ERESTARTSYS;
                if (id <= 0)
                {
#if FIBER_AARCH64_SMP && !FIBER_NATIVE_KERNEL
                    if (laneFile != null && op == HostIoOperation.Read)
                        id = AdoptRead(task, laneFile, ino, offset, destination.Length);
#endif
                    if (id <= 0) id = Submit(op, ino, offset, source.Span, source.Length + destination.Length);
                    if (id > 0)
                    {
                        _timestamps.Add(id, submitted);
                        lease.Id = id;
#if FIBER_NATIVE_KERNEL
                        if (lease.Operation != null || lease.Handle != null) _bindings.Add(id, lease);
#endif
                        source = default;
                    }
                    else if (id != Pending) return id;
                }
                Dispatch();
                interruptible = true;
                if (id > 0)
                {
                    switch (NativeIoQueue.Status(_queue, id, out var result))
                    {
                        case 0: break;
                        case 1:
                            result = Poll(id, destination.Span);
                            if (result != Pending) return result;
                            interruptible = op == HostIoOperation.Read;
                            break;
                        case 2: return result;
                        default: return IoError;
                    }
                }
            }
            var remaining = deadline - Environment.TickCount64;
            if (remaining <= 0 || reason == WakeReason.Timer) return IoError;
            reason = await new BrowserSchedulerHostBridge.HostIoWait(task, (int)remaining, interruptible);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_queue.IsClosed) return;
            int id;
            while ((id = NativeIoQueue.Shutdown(_queue)) > 0) transport.Cancel(id);
#if FIBER_NATIVE_KERNEL
            foreach (var lease in _bindings.Values)
            {
                lease.Handle?.Dispose();
                lease.Handle = null;
            }
            _bindings.Clear();
#endif
            _timestamps.Clear();
            _queue.Dispose();
            if (_owner != null) Wake();
        }
    }
}
