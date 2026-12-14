#if FIBER_NATIVE_KERNEL
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.VFS;

namespace Fiberish.Syscalls;

public partial class SyscallManager
{
    // Rust owns the reservation bit. No mutex or managed monitor is held while
    // a filesystem callback executes or awaits. Only contention allocates.
    private struct PositionLease(LinuxFile? file, LinuxFile? second = null) : IDisposable
    {
        private LinuxFile? _file = file;
        private LinuxFile? _second = second;

        internal ValueTask<T> Complete<T>(ValueTask<T> operation, FiberTask? task)
        {
            // A suspended callback may itself depend on another operation that
            // changes the offset. Release before awaiting; the existing I/O
            // continuations re-read/revalidate the shared position after waits.
            if (!operation.IsCompleted) Dispose();
            return operation;
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref _file, null)?.EndPosition();
            Interlocked.Exchange(ref _second, null)?.EndPosition();
        }
    }

    private static async ValueTask<bool> WaitForPosition(LinuxFile file, FiberTask? task)
    {
        while (!file.TryBeginPosition())
        {
            if (task == null) { Thread.Yield(); continue; }
            if (await new SleepAwaitable(1, task) == AwaitResult.Interrupted) return false;
        }
        return true;
    }

    private static bool TryBeginPositions(LinuxFile? first, LinuxFile? second)
    {
        if (first != null && !first.TryBeginPosition()) return false;
        if (second != null && !ReferenceEquals(first, second) && !second.TryBeginPosition())
        {
            first?.EndPosition();
            return false;
        }
        return true;
    }

    private static async ValueTask<bool> WaitForPositions(LinuxFile? first, LinuxFile? second, FiberTask? task)
    {
        while (!TryBeginPositions(first, second))
        {
            if (task == null) { Thread.Yield(); continue; }
            if (await new SleepAwaitable(1, task) == AwaitResult.Interrupted) return false;
        }
        return true;
    }

    private static ValueTask<int> RunPairWithPosition(LinuxFile? first, LinuxFile? second, FiberTask? task,
        Func<ValueTask<int>> operation)
    {
        if (ReferenceEquals(first, second)) second = null;
        if (first == null && second == null) return operation();
        if (TryBeginPositions(first, second)) return RunReserved(first, second, task, operation);
        return WaitThenRunPair(first, second, task, operation);
    }

    private static ValueTask<int> RunReserved(LinuxFile? first, LinuxFile? second, FiberTask? task,
        Func<ValueTask<int>> operation)
    {
        var lease = new PositionLease(first, second);
        try { return lease.Complete(operation(), task); }
        finally { lease.Dispose(); }
    }

    private static async ValueTask<int> WaitThenRunPair(LinuxFile? first, LinuxFile? second, FiberTask? task,
        Func<ValueTask<int>> operation)
    {
        if (!await WaitForPositions(first, second, task)) return -(int)Errno.ERESTARTSYS;
        return await RunReserved(first, second, task, operation);
    }

    // Vector I/O claims the position only around each synchronous commit, after
    // any user-page or driver await has completed.
    private static ValueTask<int> RunReadWithPosition(Engine engine, LinuxFile file, Iovec[] iovs, int count,
        long offset, int flags) => DoReadVUncoordinated(engine, file, iovs, count, offset, flags);

    private static ValueTask<int> RunWriteWithPosition(SyscallManager sm, Engine engine, LinuxFile file,
        Iovec[] iovs, int count, long offset, int flags) =>
        DoWriteVUncoordinated(sm, engine, file, iovs, count, offset, flags);
}
#endif
