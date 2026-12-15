#if FIBER_NATIVE_KERNEL
using System.Diagnostics;
using Fiberish.Native;

namespace Fiberish.Core;

// A volume owns its tickets. The process shares a bounded set of blocking I/O
// threads so that mounting a new filesystem does not create more threads.
internal sealed class NativeHostIoTransport(
    Func<NativeIoQueue.Submission, byte[], int>? execute = null) : IHostIoTransport, IDisposable
{
    internal const int WorkerCount = 4;
    private const int Pending = -(int)Errno.EAGAIN;
    private const int IoError = -(int)Errno.EIO;
    private readonly Dictionary<int, Work> _active = [];
    // Physical completion is independent of scheduler delivery. SilkFS
    // shutdown waits on this count before its final synchronous writeback.
    private readonly object _drain = new();
    private int _running;
    private int _outstanding;
    private bool _disposed;
    private (int Id, long Timestamp) _last;

    private static class Pool
    {
        private const int Capacity = WorkerCount * NativeIoQueue.Depth;
        private static readonly Queue<Work> Ready = new(Capacity);
        private static readonly HashSet<KernelScheduler> Blocked = [];

        static Pool()
        {
            for (var i = 0; i < WorkerCount; i++)
                new Thread(Run) { IsBackground = true, Name = $"Fiberish I/O {i}" }.UnsafeStart();
        }

        internal static bool TryQueue(Work work)
        {
            lock (Ready)
            {
                if (Ready.Count == Capacity)
                {
                    Blocked.Add(work.Scheduler);
                    return false;
                }
                Ready.Enqueue(work);
                Monitor.Pulse(Ready);
                return true;
            }
        }

        private static void Run()
        {
            while (true)
            {
                Work work;
                KernelScheduler[]? wake = null;
                lock (Ready)
                {
                    while (Ready.Count == 0) Monitor.Wait(Ready);
                    work = Ready.Dequeue();
                    if (Blocked.Count != 0)
                    {
                        wake = [.. Blocked];
                        Blocked.Clear();
                    }
                }
                if (wake != null)
                    foreach (var scheduler in wake)
                        Post(scheduler, () => BrowserSchedulerHostBridge.WakeHostIoWaiters(scheduler));
                work.Run();
            }
        }
    }

    private static void Post(KernelScheduler scheduler, Action completion)
    {
        try { scheduler.ScheduleFromAnyThread(completion); }
        catch (ObjectDisposedException) { /* Scheduler exited during the host call. */ }
    }

    private sealed class Work(NativeHostIoTransport owner, KernelScheduler scheduler,
        NativeIoQueue.Submission request, Func<NativeIoQueue.Submission, byte[], int> operation,
        IDisposable? lease)
    {
        internal KernelScheduler Scheduler => scheduler;
        internal readonly byte[] Bytes = new byte[request.Length];
        internal volatile bool Cancelled;
        internal int Result = Pending;
        internal long CompletedAt;

        internal void Run()
        {
            var result = IoError;
            try
            {
                // An issued mutation must finish even when its caller exits.
                using (lease)
                    if (!Cancelled || request.Op != (int)HostIoOperation.Read)
                        result = operation(request, Bytes);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Exceptions must never terminate a worker or strand the ticket.
                result = IoError;
            }
            CompletedAt = Stopwatch.GetTimestamp();
            lock (owner._drain)
                if (--owner._running == 0) Monitor.PulseAll(owner._drain);
            Post(scheduler, () =>
            {
                // A canceled request keeps its physical slot until delivery.
                owner._outstanding--;
                Result = result == Pending ? IoError : result;
                BrowserSchedulerHostBridge.WakeHostIoWaiters(scheduler);
            });
        }
    }

    public int Begin(KernelScheduler scheduler, NativeIoQueue.Submission request, ReadOnlySpan<byte> source) =>
        Begin(scheduler, request, source, null, null);

    internal int Begin(KernelScheduler scheduler, NativeIoQueue.Submission request, ReadOnlySpan<byte> source,
        Func<NativeIoQueue.Submission, byte[], int>? operation, IDisposable? lease)
    {
        if (_disposed) return IoError;
        operation ??= execute;
        if (operation == null || _active.ContainsKey(request.Id)) return -(int)Errno.EINVAL;
        if (_outstanding >= NativeIoQueue.Depth) return Pending;
        var work = new Work(this, scheduler, request, operation, lease);
        source.CopyTo(work.Bytes);
        lock (_drain)
        {
            if (!Pool.TryQueue(work)) return Pending;
            _running++;
        }
        _active.Add(request.Id, work);
        _outstanding++;
        return 0;
    }

    public int Poll(int id, Span<byte> destination)
    {
        if (!_active.TryGetValue(id, out var work)) return IoError;
        if (work.Result == Pending) return Pending;
        _active.Remove(id);
        _last = (id, work.CompletedAt);
        if (!destination.IsEmpty && work.Result > 0)
        {
            if (work.Result > destination.Length || work.Result > work.Bytes.Length) return IoError;
            work.Bytes.AsSpan(0, work.Result).CopyTo(destination);
        }
        return work.Result;
    }

    public long CompletedAt(int id) => _last.Id == id ? _last.Timestamp : 0;

    public void Cancel(int id)
    {
        if (_active.Remove(id, out var work)) work.Cancelled = true;
    }

    internal void Drain()
    {
        lock (_drain)
            while (_running != 0) Monitor.Wait(_drain);
    }

    public void Dispose()
    {
        _disposed = true;
        foreach (var work in _active.Values) work.Cancelled = true;
        _active.Clear();
    }
}
#endif
