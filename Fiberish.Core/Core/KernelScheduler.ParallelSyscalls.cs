#if FIBER_AARCH64_SMP

namespace Fiberish.Core;

public partial class KernelScheduler
{
    [ThreadStatic]
    private static FiberTask? _parallelSyscallTask;

    private FiberTask? _currentTask;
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
}
#endif
