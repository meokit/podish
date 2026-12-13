namespace Fiberish.Core;

public partial class KernelScheduler
{
    private long _nextReadyOrder;
#if !FIBER_NATIVE_KERNEL
    private readonly List<FiberTask> _ranked = [];
#endif
    private readonly Dictionary<object, (FiberTask Waiter, FiberTask Owner)> _dependencies =
        new(ReferenceEqualityComparer.Instance);

    internal void DonatePriority(object key, FiberTask waiter, FiberTask owner)
    {
        WithdrawPriority(key);
        _dependencies[key] = (waiter, owner);
    }

    internal void WithdrawPriority(object key)
    {
        if (_dependencies.Remove(key, out var edge)) edge.Owner.InheritedRank = 0;
    }

#if !FIBER_NATIVE_KERNEL
    // Rebuild only while there are dependencies. Taking the maximum converges
    // even for nested Binder callbacks into an earlier caller.
    internal void RefreshPriorities()
    {
        if (_dependencies.Count == 0) return;
        foreach (var edge in _dependencies.Values) edge.Owner.InheritedRank = 0;
        bool changed;
        do
        {
            changed = false;
            foreach (var (waiter, owner) in _dependencies.Values)
            {
                if (waiter.Exited || owner.Exited || waiter.EffectiveRank <= owner.EffectiveRank) continue;
                owner.InheritedRank = waiter.EffectiveRank;
                changed = true;
            }
        } while (changed);
    }

#endif
    private void StampReady(FiberTask task, bool interactive)
    {
        task.InteractiveSelection = interactive;
        task.ReadySince = _timerSystem.CurrentTick;
        if (!task.RetainRealtimePosition) task.ReadyOrder = ++_nextReadyOrder;
    }

#if !FIBER_NATIVE_KERNEL
    // All three SMP collectors consume this order. Leave the common equal-rank
    // FIFO untouched and reuse the scratch list when a reorder is needed.
    private void OrderReadyTasks()
    {
        RefreshPriorities();
        if (_runQueue.Count < 2) return;
        var now = _timerSystem.CurrentTick;
        FiberTask? previous = null;
        var sorted = true;
#if FIBER_AARCH64_SMP || FIBER_I386_SMP
        var constrained = false;
#endif
        foreach (var task in _runQueue)
        {
#if FIBER_AARCH64_SMP || FIBER_I386_SMP
            task.PlannedCpu = -1;
            constrained |= task.Affinity != ulong.MaxValue;
#endif
            var rank = task.EffectiveRank;
            // Give a long-waiting ordinary thread a turn below the RT classes.
            task.DispatchRank = rank < 100 && now - task.ReadySince >= 100 ? 99 : rank;
            if (previous != null && Compare(previous, task) > 0) sorted = false;
            previous = task;
        }
        if (!sorted)
        {
            _ranked.AddRange(_runQueue);
            _ranked.Sort(Compare);
            _runQueue.Clear();
            foreach (var task in _ranked) _runQueue.Enqueue(task);
            _ranked.Clear();
        }
#if FIBER_AARCH64_SMP || FIBER_I386_SMP
        if (constrained && _configuredVirtualCpuCount > 1) PlanCpus();
#endif

        static int Compare(FiberTask a, FiberTask b) => a.DispatchRank != b.DispatchRank
            ? b.DispatchRank.CompareTo(a.DispatchRank) : a.ReadyOrder.CompareTo(b.ReadyOrder);
    }

#if FIBER_AARCH64_SMP || FIBER_I386_SMP
    private readonly FiberTask?[] _placement = new FiberTask?[MaxVirtualCpuCount];

    // Preserve priority order among compatible tasks. A pinned candidate
    // may move an earlier flexible task to an unused CPU, never displace it.
    private void PlanCpus()
    {
        ulong occupied = 0;
        var count = _runQueue.Count;
        var available = ulong.MaxValue >> (64 - _configuredVirtualCpuCount);
        while (count-- > 0)
        {
            var task = _runQueue.Dequeue();
            ulong seen = 0;
            if (occupied != available && task.Status == FiberTaskStatus.Ready && Place(task, ref seen))
                _runQueue.Enqueue(task);
            else
                _ranked.Add(task);
        }
        foreach (var task in _ranked) _runQueue.Enqueue(task);
        _ranked.Clear();
        Array.Clear(_placement);

        bool Place(FiberTask task, ref ulong seen)
        {
            var options = task.AllowedCpus;
            while ((options & ~seen) != 0)
            {
                var free = options & ~occupied;
                var cpu = System.Numerics.BitOperations.TrailingZeroCount(free != 0 ? free : options & ~seen);
                seen |= 1UL << cpu;
                if (_placement[cpu] is { } peer && !Place(peer, ref seen)) continue;
                _placement[cpu] = task;
                task.PlannedCpu = cpu;
                occupied |= 1UL << cpu;
                return true;
            }
            return false;
        }
    }

#endif
#endif
#if FIBER_AARCH64_SMP || FIBER_I386_SMP
    // Mixed and i386 cohorts skip incompatible tasks. Preserve their tokens
    // and relative order, removing only the selected positions.
    private void TakeSelectedReadyTasks(Span<int> positions)
    {
#if FIBER_NATIVE_KERNEL
        _runQueue.TakeSelected(positions);
#else
        if (positions.IsEmpty) return;
        var count = _runQueue.Count;
        int selected = 0;
        for (int i = 0; i < count; i++)
        {
            var task = _runQueue.Dequeue();
            if (selected < positions.Length && i == positions[selected])
            {
                task.IsReadyQueued = false;
                selected++;
            }
            else _runQueue.Enqueue(task);
        }
#endif
    }

    // Worker slots are dense, guest CPU numbers need not be. Prefer the
    // corresponding CPU, then any unused one allowed by the guest mask.
    private static bool AssignCpu(FiberTask task, int lane, ref ulong used)
    {
        var free = task.AllowedCpus & ~used;
        if (free == 0) return false;
        if (task.PlannedCpu >= 0) lane = task.PlannedCpu;
        var cpu = (free & (1UL << lane)) != 0 ? lane : System.Numerics.BitOperations.TrailingZeroCount(free);
        used |= 1UL << cpu;
        task.LastVirtualCpu = cpu;
        return true;
    }
#endif
}
