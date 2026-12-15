#if FIBER_NATIVE_KERNEL
using System.Diagnostics;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.SilkFS;

namespace Fiberish.VFS;

// One transport per volume. Opening the file can itself block, so only a
// worker touches a host handle. The scheduler exclusively owns the ticket map.
internal sealed class NativeSilkPayloadReader : ISilkAsyncPayloadReader, IHostIoTransport, IDisposable
{
    private const int Pending = -(int)Errno.EAGAIN;
    private const int IoError = -(int)Errno.EIO;
    private readonly NativeSilkPayloadStore _store;
    private readonly HostIoQueue _queue;
    private readonly Dictionary<int, Read> _reads = [];
    private int _workers;
    private (int Id, long Timestamp) _lastCompletion;

    internal NativeSilkPayloadReader(NativeSilkPayloadStore store)
    {
        _store = store;
        _queue = new HostIoQueue(this);
    }

    public ValueTask<int> ReadAsync(FiberTask task, long ino, long offset, Memory<byte> destination) =>
        _queue.ReadAsync(task, ino, offset, destination);

    public int Begin(KernelScheduler scheduler, NativeIoQueue.Submission request, ReadOnlySpan<byte> source)
    {
        if (request.Op != (int)HostIoOperation.Read) return -(int)Errno.EINVAL;
        // Cancellation releases a Rust ticket immediately, but an in-flight
        // host call still owns its buffer and counts against the worker limit.
        if (_workers >= NativeIoQueue.Depth) return Pending;
        var read = new Read(this, scheduler, request);
        _reads.Add(request.Id, read);
        _workers++;
        if (ThreadPool.UnsafeQueueUserWorkItem(static item => item.Run(), read, preferLocal: false))
            return 0;
        _workers--;
        _reads.Remove(request.Id);
        return IoError;
    }

    public int Poll(int id, Span<byte> destination)
    {
        if (!_reads.TryGetValue(id, out var read)) return IoError;
        if (read.Result == Pending) return Pending;
        _reads.Remove(id);
        _lastCompletion = (id, read.CompletedAt);
        if (read.Result > destination.Length) return IoError;
        if (read.Result > 0) read.Buffer.AsSpan(0, read.Result).CopyTo(destination);
        return read.Result;
    }

    public long CompletedAt(int id) => _lastCompletion.Id == id ? _lastCompletion.Timestamp : 0;

    public void Cancel(int id)
    {
        if (_reads.Remove(id, out var read)) read.Cancelled = true;
    }

    public void Dispose() => _queue.Dispose();

    private sealed class Read(NativeSilkPayloadReader owner, KernelScheduler scheduler, NativeIoQueue.Submission request)
    {
        internal readonly byte[] Buffer = new byte[request.Length];
        internal volatile bool Cancelled;
        internal int Result = Pending;
        internal long CompletedAt;

        internal void Run()
        {
            var count = IoError;
            try
            {
                if (!Cancelled)
                {
                    using var handle = owner._store.Open(request.Ino, FileMode.Open, FileAccess.Read);
                    if (!Cancelled) count = handle.Read(Buffer, request.Offset);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                count = IoError;
            }

            CompletedAt = Stopwatch.GetTimestamp();
            // Post even a canceled completion to release physical capacity.
            // Never dereference a task, Rust ticket, or guest address here.
            scheduler.Schedule(() =>
            {
                owner._workers--;
                Result = count;
                BrowserSchedulerHostBridge.WakeHostIoWaiters(scheduler);
            });
        }
    }
}
#endif
