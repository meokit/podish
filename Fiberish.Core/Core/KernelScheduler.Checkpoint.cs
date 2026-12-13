namespace Fiberish.Core;

public partial class KernelScheduler
{
    // The persisted format allows up to 64 CPUs regardless of this build's SMP feature gates.
    public const int CheckpointMaximumVirtualCpuCount = 64;

    internal int RestoreCheckpointVirtualCpu(int cpu, bool isAArch64) =>
        cpu < GetVirtualCpuCount(isAArch64) ? cpu : 0;

    private Action? _checkpointAtSliceBoundary;

    public void ScheduleAtCheckpointBoundary(Action capture)
    {
        ArgumentNullException.ThrowIfNull(capture);
        ScheduleFromAnyThread(() => _checkpointAtSliceBoundary += capture);
    }

    private void RunCheckpointRequests()
    {
        var capture = _checkpointAtSliceBoundary;
        _checkpointAtSliceBoundary = null;
        capture?.Invoke();
    }

    // Returns the two queues independently, preserving the scheduler's priority and
    // order. A stale/duplicate admission is not serializable as a runnable task.
    internal (FiberTask[] Foreground, FiberTask[] Normal) CaptureCheckpointRunQueues()
    {
        AssertSchedulerThread();
        while (_events.Reader.TryPeek(out var wake) && wake.Kind == SchedulerWorkItemKind.WakeScheduler &&
               _events.Reader.TryRead(out _))
            _wakePending = 0;
#if FIBER_AARCH64_SMP || FIBER_I386_SMP
        if (_guestExecutionActive)
            throw new CheckpointNotQuiescentException("Guest vCPU execution is still active.");
#endif
        if (CurrentTask != null || _processes.Values.Any(p => p.RunningTask != null) ||
            _synchronousRunDepth > 1 || _deferredFutexWaker != null)
            throw new CheckpointNotQuiescentException("Scheduler has active execution.");
        if (_cooperativeHostOperations != 0)
            throw new CheckpointNotQuiescentException("Scheduler has a host operation in progress.");
        if (_events.Reader.TryPeek(out _) || _urgentEvents.Reader.TryPeek(out _))
            throw new CheckpointNotQuiescentException("Scheduler has queued work.");
        // Once detached, a terminated task's queued token can only be discarded.
        var runnable = _runQueue.ToArray();
        var foreground = runnable.Where(task => task.InteractiveSelection && !IsDetachedCheckpointQueueEntry(task)).ToArray();
        var normal = runnable.Where(task => !task.InteractiveSelection && !IsDetachedCheckpointQueueEntry(task)).ToArray();
        var queued = foreground.Concat(normal).ToArray();
        if (queued.Distinct(ReferenceEqualityComparer.Instance).Count() != queued.Length)
            throw new CheckpointNotQuiescentException("A task is listed more than once in the runnable queues.");
        foreach (var task in queued)
        {
            if (!task.IsReadyQueued)
                throw new CheckpointNotQuiescentException($"Queued task {task.TID} lacks a dequeue token ({task.Status}, {task.ExecutionMode}).");
            if (!_tasks.TryGetValue(task.TID, out var registered) || !ReferenceEquals(task, registered) ||
                !_processes.TryGetValue(task.PID, out var process) || !ReferenceEquals(process, task.Process))
                throw new CheckpointNotQuiescentException($"Queued task {task.TID} is outside the registered process graph ({task.Status}, {task.ExecutionMode}).");
        }
        if (queued.Any(task => task.Status != FiberTaskStatus.Ready))
            throw new CheckpointNotQuiescentException("Scheduler has a pending dequeue token for a waiting task.");
        foreach (var task in queued) task.AssertCheckpointRunnable();
        return (foreground, normal);
    }

    private bool IsDetachedCheckpointQueueEntry(FiberTask task) =>
        task.Status == FiberTaskStatus.Terminated &&
        (!_tasks.TryGetValue(task.TID, out var registered) || !ReferenceEquals(registered, task));

    internal void RestoreCheckpointRunQueues(IReadOnlyList<FiberTask> foreground, IReadOnlyList<FiberTask> normal)
    {
        AssertSchedulerThread();
        var all = foreground.Concat(normal).ToArray();
        if (all.Distinct(ReferenceEqualityComparer.Instance).Count() != all.Length ||
            all.Any(t => !_tasks.TryGetValue(t.TID, out var registered) || !ReferenceEquals(t, registered)))
            throw new InvalidDataException("Invalid restored run queues.");
        // Registration schedules each restored task before parked waits and the
        // saved queues are installed. Discard those provisional tokens together
        // with their queue entries, including tokens for restored waiting tasks.
        foreach (var task in _runQueue) task.IsReadyQueued = false;
        _runQueue.Clear();
        foreach (var task in foreground) { task.IsReadyQueued = true; StampReady(task, true); _runQueue.Enqueue(task); }
        foreach (var task in normal) { task.IsReadyQueued = true; StampReady(task, false); _runQueue.Enqueue(task); }
    }

    internal FiberTask[] CaptureCheckpointTasks()
    {
        AssertSchedulerThread();
        foreach (var (tid, task) in _tasks)
            if (task.TID != tid || !_processes.TryGetValue(task.PID, out var process) || !ReferenceEquals(process, task.Process))
                throw new CheckpointNotQuiescentException("A registered task does not belong to the current process graph.");
        return _tasks.Values.ToArray();
    }

    internal List<Timer> CaptureCheckpointTimers(IReadOnlyCollection<Timer> supported, long captureTick,
        IReadOnlyCollection<Timer>? derived = null)
    {
        AssertSchedulerThread();
        var timers = _timerSystem.CaptureLiveTimers();
        var known = supported.ToHashSet<Timer>(ReferenceEqualityComparer.Instance);
        var derivedSet = (derived ?? []).ToHashSet<Timer>(ReferenceEqualityComparer.Instance);
        var live = timers.ToHashSet<Timer>(ReferenceEqualityComparer.Instance);
        var unknown = timers.Where(t => !known.Contains(t) && !derivedSet.Contains(t)).ToArray();
        var missing = known.Concat(derivedSet).Where(t => !live.Contains(t)).ToArray();
        var due = timers.Where(t => known.Contains(t) && t.ExpirationTick <= captureTick).ToArray();
        if (known.Count != supported.Count || derivedSet.Count != (derived?.Count ?? 0) || known.Overlaps(derivedSet) ||
            unknown.Length != 0 || missing.Length != 0 || due.Length != 0)
        {
            static string Describe(Timer timer, long tick)
            {
                var method = timer.Callback?.Method;
                var owner = method?.DeclaringType?.FullName ?? "<unknown>";
                if (owner.Length > 140) owner = owner[^140..];
                return $"{owner}.{method?.Name ?? "<none>"}(delta={timer.ExpirationTick - tick}, canceled={timer.Canceled})";
            }
            static string Details(IEnumerable<Timer> values, long tick) =>
                string.Join(", ", values.Take(12).Select(timer => Describe(timer, tick)));
            throw new CheckpointNotQuiescentException($"Checkpoint timers are not quiescent " +
                $"(live={timers.Count}, known={known.Count}, derived={derivedSet.Count}, " +
                $"unknown={unknown.Length}, missing={missing.Length}, due={due.Length}, " +
                $"duplicateOrOverlap={known.Count != supported.Count || derivedSet.Count != (derived?.Count ?? 0) || known.Overlaps(derivedSet)}; " +
                $"unknown=[{Details(unknown, captureTick)}]; missing=[{Details(missing, captureTick)}]; due=[{Details(due, captureTick)}]).");
        }
        return timers.Where(t => known.Contains(t)).ToList();
    }

    internal long CheckpointTimerNow => Math.Max(_timerSystem.CurrentTick, _runStartTick + (long)_sw.Elapsed.TotalMilliseconds);

    internal Timer RestoreCheckpointTimer(long deadline, Action callback) =>
        _timerSystem.ScheduleAbsolute(deadline, callback);

    internal void RemoveCheckpointTimers(IEnumerable<Timer> timers) => _timerSystem.RemoveCheckpointTimers(timers);

    internal void AssertCheckpointRestoreTarget()
    {
        AssertSchedulerThread();
        while (_events.Reader.TryPeek(out var wake) && wake.Kind == SchedulerWorkItemKind.WakeScheduler &&
               _events.Reader.TryRead(out _))
            _wakePending = 0;
        bool hasOrdinaryWork = _events.Reader.TryPeek(out var queued);
        bool hasUrgentWork = _urgentEvents.Reader.TryPeek(out var urgent);
        static string Describe(SchedulerWorkItem item) => item.Action is { } action
            ? $"{item.Kind}:{action.Method.DeclaringType?.FullName}.{action.Method.Name}"
            : item.Kind.ToString();
        var nextTimer = _timerSystem.GetNextIdleExpiration();
        if (_processes.Count != 0 || _tasks.Count != 0 || CurrentTask != null || _synchronousRunDepth != 0 ||
            _deferredFutexWaker != null || _cooperativeHostOperations != 0 || hasOrdinaryWork || hasUrgentWork || nextTimer != null)
            throw new InvalidOperationException($"Restore requires an empty, stopped scheduler. " +
                $"Processes={_processes.Count}, tasks={_tasks.Count}, current={CurrentTask?.TID}, runDepth={_synchronousRunDepth}, " +
                $"hostOperations={_cooperativeHostOperations}, work={(hasOrdinaryWork ? Describe(queued) : "none")}, " +
                $"urgent={(hasUrgentWork ? Describe(urgent) : "none")}, timer={nextTimer}.");
    }

    internal void RestoreCheckpointIds(int pid, int nextId, int initPid)
    {
        if (pid <= 0 || nextId < pid || initPid < 0) throw new InvalidDataException("Invalid scheduler IDs.");
        _nextTaskId = nextId;
        _initPid = initPid;
    }

    internal int SnapshotNextTaskId => _nextTaskId;
}
