using Fiberish.Native;

namespace Fiberish.Core;

internal interface IHostReadTransport
{
    int Begin(NativeIoQueue.Submission request);
    int Poll(int id, Span<byte> destination);
    void Cancel(int id);
}

// Only the scheduler owner enters this bridge. Worker replies signal the
// shared host I/O IRQ and never call managed code or write guest memory.
internal sealed class BrowserHostReads(IHostReadTransport transport) : IDisposable
{
    private const int IoError = -(int)Errno.EIO;
    private const int Pending = -(int)Errno.EAGAIN;
    private readonly NativeIoQueue _queue = new();

    private sealed class Lease(BrowserHostReads owner, int id) : IDisposable
    {
        public void Dispose() => owner.Retire(id);
    }

    private void Retire(int id)
    {
        if (_queue.IsClosed) return;
        var actions = NativeIoQueue.Retire(_queue, id);
        if ((actions & 1) != 0) transport.Cancel(id);
        if ((actions & 2) != 0) BrowserSchedulerHostBridge.WakeHostIoWaiters();
    }

    private void Dispatch()
    {
        while (NativeIoQueue.Next(_queue, out var request) != 0)
        {
            var rc = transport.Begin(request);
            if (rc == 0) continue;
            // No worker IRQ follows a rejected submission. The request can
            // belong to a different task that is already asleep.
            NativeIoQueue.Complete(_queue, request.Id, rc < 0 ? rc : IoError);
            BrowserSchedulerHostBridge.WakeHostIoWaiters();
        }
    }

    internal async ValueTask<int> ReadAsync(FiberTask task, long ino, long offset,
        Memory<byte> destination, int timeoutMs = 30_000)
    {
        if (destination.IsEmpty) return 0;
        var deadline = Environment.TickCount64 + timeoutMs;
        var id = 0;
        IDisposable? registration = null;
        try
        {
            while (!_queue.IsClosed)
            {
                if (id <= 0)
                {
                    id = NativeIoQueue.Read(_queue, ino, offset, destination.Length);
                    if (id > 0)
                        registration = BrowserSchedulerHostBridge.TrackHostIoRequest(task, new Lease(this, id));
                    else if (id != Pending)
                        return id;
                }

                Dispatch();
                if (id > 0)
                {
                    switch (NativeIoQueue.Status(_queue, id, out var result))
                    {
                        case 0: break; // Queued behind the active transport window.
                        case 1:
                            var count = transport.Poll(id, destination.Span);
                            if (count == Pending) break;
                            if (NativeIoQueue.Complete(_queue, id, count) != 0) return IoError;
                            continue;
                        case 2: return result;
                        default: return IoError;
                    }
                }

                var remaining = deadline - Environment.TickCount64;
                if (remaining <= 0) return IoError;
                var reason = await new BrowserSchedulerHostBridge.HostIoWait(task, (int)remaining);
                if (reason == WakeReason.Signal) return -(int)Errno.ERESTARTSYS;
                if (reason == WakeReason.Timer) return IoError;
            }
            return IoError;
        }
        finally
        {
            registration?.Dispose();
        }
    }

    public void Dispose()
    {
        _queue.Dispose();
        BrowserSchedulerHostBridge.WakeHostIoWaiters();
    }
}
