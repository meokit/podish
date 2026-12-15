namespace Fiberish.Core;

public partial class KernelScheduler
{
    private long _nextReadyOrder;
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

    private void StampReady(FiberTask task, bool interactive)
    {
        task.InteractiveSelection = interactive;
        task.ReadySince = _timerSystem.CurrentTick;
        if (!task.RetainRealtimePosition) task.ReadyOrder = ++_nextReadyOrder;
    }

#if FIBER_AARCH64_SMP || FIBER_I386_SMP
    // Mixed and i386 cohorts skip incompatible tasks. Preserve their tokens
    // and relative order, removing only the selected positions.
    private void TakeSelectedReadyTasks(Span<int> positions) => _runQueue.TakeSelected(positions);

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
