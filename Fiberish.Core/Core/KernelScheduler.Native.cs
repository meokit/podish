#if FIBER_NATIVE_KERNEL
using System.Runtime.InteropServices;

namespace Fiberish.Core;

public partial class KernelScheduler
{
    // References never leave this side of the call. Scratch space is scheduler-local.
    [StructLayout(LayoutKind.Sequential)]
    private struct Candidate
    {
        internal long Order, Since;
        internal ulong Allowed;
        internal int Rank, Index, Cpu, Ready;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Edge
    {
        internal nuint Waiter, Owner;
    }

    private Candidate[] _candidates = [];
    private FiberTask[] _readyRoots = [];
    private Edge[] _edges = [];
    private int[] _ranks = [];
    private readonly Dictionary<FiberTask, int> _rankIndices = new(ReferenceEqualityComparer.Instance);

    [DllImport(NativeKernel.Library)]
    private static extern unsafe void fk_schedule(Candidate* items, nuint count, long now, uint cpus);
    [DllImport(NativeKernel.Library)]
    private static extern unsafe void fk_inherit(int* ranks, nuint count, Edge* edges, nuint len);

    internal unsafe void RefreshPriorities()
    {
        if (_dependencies.Count == 0) return;
        if (_edges.Length < _dependencies.Count)
        {
            _edges = new Edge[_dependencies.Count * 2];
            _ranks = new int[_edges.Length * 2];
        }

        int count = 0;
        foreach (var (waiter, owner) in _dependencies.Values)
        {
            owner.InheritedRank = 0;
            if (waiter.Exited || owner.Exited) continue;
            _edges[count++] = new Edge { Waiter = Index(waiter), Owner = Index(owner) };
        }
        fixed (int* ranks = _ranks)
        fixed (Edge* edges = _edges)
            fk_inherit(ranks, (nuint)_rankIndices.Count, edges, (nuint)count);
        foreach (var (task, index) in _rankIndices)
            task.InheritedRank = _ranks[index] > task.BaseRank ? _ranks[index] : 0;
        _rankIndices.Clear();

        nuint Index(FiberTask task)
        {
            if (!_rankIndices.TryGetValue(task, out var index))
            {
                index = _rankIndices.Count;
                _rankIndices.Add(task, index);
                _ranks[index] = task.BaseRank;
            }
            return (nuint)index;
        }
    }

    private unsafe void OrderReadyTasks()
    {
        RefreshPriorities();
        int count = _runQueue.Count;
        if (count < 2) return;
        if (_candidates.Length < count)
        {
            _candidates = new Candidate[count * 2];
            _readyRoots = new FiberTask[_candidates.Length];
        }

        uint cpus = 1;
        int index = 0;
        foreach (var task in _runQueue)
        {
            _readyRoots[index] = task;
            ref var candidate = ref _candidates[index];
            candidate.Index = index++;
            candidate.Order = task.ReadyOrder;
            candidate.Since = task.ReadySince;
            candidate.Rank = task.EffectiveRank;
#if FIBER_AARCH64_SMP || FIBER_I386_SMP
            if (task.Affinity != ulong.MaxValue) cpus = (uint)_configuredVirtualCpuCount;
#endif
        }
        if (cpus > 1)
        {
            for (var i = 0; i < count; i++)
            {
                _candidates[i].Allowed = _readyRoots[i].AllowedCpus;
                _candidates[i].Ready = _readyRoots[i].Status == FiberTaskStatus.Ready ? 1 : 0;
            }
        }
        fixed (Candidate* items = _candidates)
            fk_schedule(items, (nuint)count, _timerSystem.CurrentTick, cpus);
        var changed = false;
        for (var i = 0; i < count; i++)
        {
            ref var item = ref _candidates[i];
            var task = _readyRoots[item.Index];
            task.PlannedCpu = item.Cpu;
            task.DispatchRank = item.Rank;
            changed |= item.Index != i;
        }
        if (changed)
        {
            _runQueue.Clear();
            for (var i = 0; i < count; i++) _runQueue.Enqueue(_readyRoots[_candidates[i].Index]);
        }
        Array.Clear(_readyRoots, 0, count);
    }
}
#endif
