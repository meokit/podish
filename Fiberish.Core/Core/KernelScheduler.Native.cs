using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.Core;

public partial class KernelScheduler
{
    // References never leave this side of the call. Scratch space is scheduler-local.
    [StructLayout(LayoutKind.Sequential)]
    private struct Candidate
    {
        internal ulong Generation;
        internal long Order, Since;
        internal ulong Allowed;
        internal int Rank, Slot, Cpu, Sequence;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Edge
    {
        internal nuint Waiter, Owner;
    }

    private Edge[] _edges = [];
    private int[] _ranks = [];
    private readonly Dictionary<FiberTask, int> _rankIndices = new(ReferenceEqualityComparer.Instance);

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

    // Each scheduler has one owner. Rust owns the FIFO and recycles opaque
    // slots. The roots keep even detached tasks alive until their last token
    // is consumed. A TID can be reused while an older token is still queued.
    private sealed class ReadyHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        internal ReadyHandle() : base(true) => SetHandle(fk_ready_new());
        protected override bool ReleaseHandle() { fk_ready_drop(handle); return true; }
    }

    [DllImport(NativeKernel.Library)] private static extern nint fk_ready_new();
    [DllImport(NativeKernel.Library)] private static extern void fk_ready_drop(nint handle);
    [DllImport(NativeKernel.Library)] private static extern void fk_ready_clear(ReadyHandle handle);
    [DllImport(NativeKernel.Library)] private static extern int fk_ready_push(ReadyHandle handle, NativeTask task);
    [DllImport(NativeKernel.Library)] private static extern int fk_ready_pop(ReadyHandle handle);
    [DllImport(NativeKernel.Library)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern unsafe bool fk_ready_snapshot(ReadyHandle handle, Candidate* items, nuint count);
    [DllImport(NativeKernel.Library)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern unsafe bool fk_ready_order(ReadyHandle handle, Candidate* items, nuint count, long now, uint cpus);
    [DllImport(NativeKernel.Library)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern unsafe bool fk_ready_take(ReadyHandle handle, int* positions, nuint count);

    private sealed class NativeReadyQueue : IDisposable
    {
        private readonly ReadyHandle _handle = new();
        private FiberTask?[] _roots = [];
        private Candidate[] _scratch = [];
        // A sorted snapshot also serves the following cohort's peeks and
        // iteration. Pops trim the prefix. Any other mutation invalidates it.
        private int _start = -1;
        public int Count { get; private set; }
        public void Dispose()
        {
            _handle.Dispose();
            Array.Clear(_roots);
            Count = 0;
            _start = -1;
        }

        public bool Contains(FiberTask task)
        {
            var slot = task.ReadySlot;
            if (slot < 0) return false;
            if ((uint)slot >= (uint)_roots.Length || !ReferenceEquals(_roots[slot], task))
                throw new InvalidOperationException("Ready token belongs to a different queue or task.");
            return true;
        }

        public void Enqueue(FiberTask task)
        {
            if (_roots.Length == Count) Array.Resize(ref _roots, Math.Max(8, Count * 2));
            var slot = fk_ready_push(_handle, task.NativeState);
            if (slot < 0) throw new InvalidOperationException("Rust rejected ready token admission.");
            _roots[slot] = task;
            Count++;
            _start = -1;
        }

        private FiberTask Release(int slot)
        {
            var task = _roots[slot]!;
            _roots[slot] = null;
            Count--;
            return task;
        }

        public bool TryDequeue([NotNullWhen(true)] out FiberTask? task)
        {
            task = null;
            if (Count == 0) return false;
            task = Release(fk_ready_pop(_handle));
            if (_start >= 0) _start++;
            return true;
        }

        public bool TryPeek([NotNullWhen(true)] out FiberTask? task)
        {
            task = Count == 0 ? null : _roots[Snapshot()[0].Slot];
            return task != null;
        }

        public void Clear()
        {
            fk_ready_clear(_handle);
            Array.Clear(_roots);
            _start = -1;
            Count = 0;
        }

        private unsafe Span<Candidate> Snapshot()
        {
            if (Count == 0) return [];
            if (_start < 0)
            {
                if (_scratch.Length < Count) _scratch = new Candidate[_roots.Length];
                fixed (Candidate* items = _scratch)
                    if (!fk_ready_snapshot(_handle, items, (nuint)Count))
                        throw new InvalidOperationException("Inconsistent ready queue length.");
                _start = 0;
            }
            return _scratch.AsSpan(_start, Count);
        }

        public unsafe void Order(long now, uint cpuCount)
        {
            var items = Snapshot();
            uint cpus = 1;
            foreach (ref var item in items)
            {
                var task = _roots[item.Slot]!;
                item.Order = task.ReadyOrder;
                item.Since = task.ReadySince;
                item.Rank = task.EffectiveRank;
                if (task.Affinity != ulong.MaxValue) cpus = cpuCount;
            }
            if (cpus > 1)
                foreach (ref var item in items)
                {
                    var task = _roots[item.Slot]!;
                    item.Allowed = task.Status == FiberTaskStatus.Ready ? task.AllowedCpus : 0;
                }
            fixed (Candidate* ptr = items)
                if (!fk_ready_order(_handle, ptr, (nuint)Count, now, cpus))
                    throw new InvalidOperationException("Stale ready queue snapshot.");
            foreach (ref readonly var item in items)
            {
                var task = _roots[item.Slot]!;
                task.PlannedCpu = item.Cpu;
                task.DispatchRank = item.Rank;
            }
        }

        public unsafe void TakeSelected(Span<int> positions)
        {
            if (positions.IsEmpty) return;
            fixed (int* ptr = positions)
                if (!fk_ready_take(_handle, ptr, (nuint)positions.Length))
                    throw new InvalidOperationException("Invalid ready queue selection.");
            _start = -1;
            foreach (var slot in positions) Release(slot);
        }

        public Enumerator GetEnumerator() => new(Snapshot(), _roots);
        public ref struct Enumerator(ReadOnlySpan<Candidate> items, FiberTask?[] roots)
        {
            private readonly ReadOnlySpan<Candidate> _items = items;
            private int _index = -1;
            public FiberTask Current => roots[_items[_index].Slot]!;
            public bool MoveNext() => ++_index < _items.Length;
        }

        public FiberTask[] ToArray()
        {
            var tasks = new FiberTask[Count];
            int i = 0;
            foreach (var task in this) tasks[i++] = task;
            return tasks;
        }
    }

    private void OrderReadyTasks()
    {
        RefreshPriorities();
        if (_runQueue.Count < 2) return;
#if FIBER_AARCH64_SMP || FIBER_I386_SMP
        _runQueue.Order(_timerSystem.CurrentTick, (uint)_configuredVirtualCpuCount);
#else
        _runQueue.Order(_timerSystem.CurrentTick, 1);
#endif
    }
}
