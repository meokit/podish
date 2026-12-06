namespace Podish.Core.Graphics;

/// <summary>
/// Observes actual native GPU fences without a blocking wait per submission.
/// A single process-wide worker polls every outstanding fence, so a stalled
/// context cannot hide the completion of another queue behind it.
/// </summary>
internal sealed class NativeGpuRetirementPump
{
    internal static readonly NativeGpuRetirementPump Shared = new();
    internal const int Pending = 1;
    private const int PollDelayMs = 1;
    private const int IdleDelayMs = 25;
    private readonly object _gate = new();
    private readonly List<Work> _incoming = [];
    private bool _running;
    private int _workerStarts;
    internal int WorkerStarts => Volatile.Read(ref _workerStarts);

    private sealed class Work(Func<int> poll, Action<int> retire)
    {
        internal readonly Func<int> Poll = poll;
        internal readonly Action<int> Retire = retire;
        internal readonly TaskCompletionSource Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal Task Enqueue(Func<int> poll, Action<int> retire)
    {
        var work = new Work(poll, retire);
        lock (_gate)
        {
            _incoming.Add(work);
            if (!_running)
            {
                _running = true;
                try
                {
                    _ = Task.Run(Run);
                    Interlocked.Increment(ref _workerStarts);
                }
                catch
                {
                    _running = false;
                    _incoming.Remove(work);
                    throw;
                }
            }
            Monitor.Pulse(_gate);
        }
        return work.Done.Task;
    }

    private void Run()
    {
        var active = new List<Work>();
        while (true)
        {
            lock (_gate)
            {
                if (active.Count == 0 && _incoming.Count == 0)
                {
                    // Keep the worker through a short gap between frame
                    // submissions; leave no permanent idle host thread.
                    Monitor.Wait(_gate, IdleDelayMs);
                    if (_incoming.Count == 0)
                    {
                        _running = false;
                        return;
                    }
                }
                active.AddRange(_incoming);
                _incoming.Clear();
            }

            // Never block on an individual fence. Terminal observation
            // consumes the native token exactly once and owns its cleanup.
            int remaining = 0;
            for (int i = 0; i < active.Count; ++i)
            {
                var work = active[i];
                int result;
                try { result = work.Poll(); }
                catch { result = -1; }
                if (result == Pending)
                {
                    active[remaining++] = work;
                    continue;
                }
                try
                {
                    work.Retire(result);
                    work.Done.TrySetResult();
                }
                catch (Exception error) { work.Done.TrySetException(error); }
            }
            active.RemoveRange(remaining, active.Count - remaining);
            lock (_gate)
            {
                if (active.Count != 0 && _incoming.Count == 0)
                    Monitor.Wait(_gate, PollDelayMs);
            }
        }
    }
}
