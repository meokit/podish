#if FIBER_AARCH64_SMP
using System.Collections.Immutable;

namespace Fiberish.Core;

public partial class KernelScheduler
{
#if !FIBER_NATIVE_KERNEL
    private sealed record ParallelRegistry(
        ImmutableDictionary<int, FiberTask> Tasks,
        ImmutableDictionary<int, Process> Processes);

#endif
    [ThreadStatic]
    private static FiberTask? _parallelSyscallTask;

    private FiberTask? _currentTask;
#if !FIBER_NATIVE_KERNEL
    private ParallelRegistry _parallelRegistry = new(ImmutableDictionary<int, FiberTask>.Empty,
        ImmutableDictionary<int, Process>.Empty);

#endif
    private FiberTask? ParallelSyscallTask =>
        ReferenceEquals(_parallelSyscallTask?.CommonKernel, this) ? _parallelSyscallTask : null;

    public FiberTask? CurrentTask
    {
        get => ParallelSyscallTask ?? _currentTask;
        internal set => _currentTask = value;
    }

    internal static Engine? ParallelSyscallEngine => _parallelSyscallTask?.CPU;

    internal static bool IsParallelSyscallEngine(Engine engine) => ReferenceEquals(ParallelSyscallEngine, engine);

    internal readonly struct ParallelSyscallTaskContext : IDisposable
    {
        private readonly FiberTask? _previous;

        internal ParallelSyscallTaskContext(FiberTask task)
        {
            _previous = _parallelSyscallTask;
            _parallelSyscallTask = task;
        }

        public void Dispose() => _parallelSyscallTask = _previous;
    }

#if !FIBER_NATIVE_KERNEL
    // The owner is the only writer. Published entries are borrowed for the duration
    // of a synchronous worker syscall. Task/address-space teardown follows the round join.
    private void PublishTask(int id, FiberTask? task)
    {
        if (AArch64VirtualCpuCount == 1) return;
        var current = _parallelRegistry;
        var tasks = task == null ? current.Tasks.Remove(id) : current.Tasks.SetItem(id, task);
        Volatile.Write(ref _parallelRegistry, current with { Tasks = tasks });
    }

    private void PublishProcess(int id, Process? process)
    {
        if (AArch64VirtualCpuCount == 1) return;
        var current = _parallelRegistry;
        var processes = process == null ? current.Processes.Remove(id) : current.Processes.SetItem(id, process);
        Volatile.Write(ref _parallelRegistry, current with { Processes = processes });
    }
#endif
}
#endif
