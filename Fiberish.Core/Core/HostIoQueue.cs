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
internal sealed class HostIoQueue(IHostIoTransport transport) : IDisposable
{
    private const int IoError = -(int)Errno.EIO;
    private const int Pending = -(int)Errno.EAGAIN;
    private readonly NativeIoQueue _queue = new();
    private readonly Lock _gate = new();
    private KernelScheduler? _owner;

    // Stopwatch ticks per volume. For transports without worker timestamps,
    // service time includes notification latency.
    private readonly Dictionary<int, long> _timestamps = [];
    internal long QueueTicks { get; private set; }
    internal long ServiceTicks { get; private set; }
    internal long WakeTicks { get; private set; }

    private sealed class Lease(HostIoQueue owner, int id) : IDisposable
    {
        public void Dispose() => owner.Retire(id);
    }

    private void Wake() => BrowserSchedulerHostBridge.WakeHostIoWaiters(_owner);

    private void Retire(int id)
    {
        lock (_gate)
        {
            if (_queue.IsClosed) return;
            var actions = NativeIoQueue.Retire(_queue, id);
            _timestamps.Remove(id);
            if ((actions & 1) != 0) transport.Cancel(id);
            if ((actions & 2) != 0) Wake();
        }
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
            var rc = transport.Begin(_owner!, request, source);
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
        ReadOnlyMemory<byte> source, Memory<byte> destination, int timeoutMs = 30_000)
    {
        if ((op != HostIoOperation.Read && !destination.IsEmpty) ||
            (op != HostIoOperation.Write && !source.IsEmpty)) return -(int)Errno.EINVAL;
        var deadline = Environment.TickCount64 + timeoutMs;
        var submitted = Stopwatch.GetTimestamp();
        var id = 0;
        IDisposable? registration = null;
        var reason = WakeReason.None;
        try
        {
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
                        id = Submit(op, ino, offset, source.Span, source.Length + destination.Length);
                        if (id > 0)
                        {
                            _timestamps.Add(id, submitted);
                            registration = BrowserSchedulerHostBridge.TrackHostIoRequest(task, new Lease(this, id));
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
        finally
        {
            registration?.Dispose();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_queue.IsClosed) return;
            int id;
            while ((id = NativeIoQueue.Shutdown(_queue)) > 0) transport.Cancel(id);
            _timestamps.Clear();
            _queue.Dispose();
            if (_owner != null) Wake();
        }
    }
}
