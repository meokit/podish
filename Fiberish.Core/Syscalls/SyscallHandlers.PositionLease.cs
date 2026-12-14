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
            if (operation.IsCompleted) return operation;
            var pending = new PendingPosition(_file, _second);
            _file = _second = null;
            try { return CompletePosition(operation, task, pending); }
            catch { pending.Dispose(); throw; }
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref _file, null)?.EndPosition();
            Interlocked.Exchange(ref _second, null)?.EndPosition();
        }
    }

    private static async ValueTask<T> CompletePosition<T>(ValueTask<T> operation, FiberTask? task,
        PendingPosition pending)
    {
        TaskAsyncOperationHandle? cleanup = null;
        try
        {
            if (task != null)
            {
                if (task.TryEnterAsyncOperation(null, out cleanup) && cleanup != null)
                    cleanup.TryAddRegistration(pending);
                else
                    pending.Dispose();
            }
            return await operation;
        }
        finally { cleanup?.TryCompleteWithoutScheduling(); pending.Dispose(); }
    }

    private sealed class PendingPosition(LinuxFile? file, LinuxFile? second) : ITaskAsyncRegistration
    {
        private LinuxFile? _file = file;
        private LinuxFile? _second = second;
        public bool IsActive => _file != null || _second != null;
        public void Cancel() => Dispose();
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

    private static ValueTask<(int, long?)> RunSendfileWithPosition(Engine engine, LinuxFile input,
        LinuxFile output, long? offset, int count)
    {
        var first = offset == null && input.IoInode is not PipeInode ? input : null;
        var second = output.IoInode is not PipeInode && !ReferenceEquals(input, output) ? output :
            first == null && output.IoInode is not PipeInode ? output : null;
        if (first == null && second == null) return DoSendfileCore(engine, input, output, offset, count);
        var task = engine.Owner as FiberTask;
        if (TryBeginPositions(first, second)) return SendfileReserved(engine, input, output, offset, count, first, second, task);
        return WaitThenSendfile(engine, input, output, offset, count, first, second, task);
    }

    private static ValueTask<(int, long?)> SendfileReserved(Engine engine, LinuxFile input, LinuxFile output,
        long? offset, int count, LinuxFile? first, LinuxFile? second, FiberTask? task)
    {
        var lease = new PositionLease(first, second);
        try { return lease.Complete(DoSendfileCore(engine, input, output, offset, count), task); }
        finally { lease.Dispose(); }
    }

    private static async ValueTask<(int, long?)> WaitThenSendfile(Engine engine, LinuxFile input, LinuxFile output,
        long? offset, int count, LinuxFile? first, LinuxFile? second, FiberTask? task)
    {
        if (!await WaitForPositions(first, second, task)) return (-(int)Errno.ERESTARTSYS, null);
        return await SendfileReserved(engine, input, output, offset, count, first, second, task);
    }

    private static ValueTask<int> RunReadWithPosition(Engine engine, LinuxFile file, Iovec[] iovs, int count,
        long offset, int flags)
    {
        if (offset != -1 || file.IoInode is PipeInode || file.IsPathOnly ||
            (file.Flags & FileFlags.O_ACCMODE) == FileFlags.O_WRONLY || file.OpenedInode == null ||
            file.OpenedInode.Type == InodeType.Directory)
            return DoReadVUncoordinated(engine, file, iovs, count, offset, flags);
        var task = engine.Owner as FiberTask;
        if (file.TryBeginPosition()) return ReadReserved(engine, file, iovs, count, offset, flags, task);
        return WaitThenRead(engine, file, iovs, count, offset, flags, task);
    }

    private static ValueTask<int> ReadReserved(Engine engine, LinuxFile file, Iovec[] iovs, int count,
        long offset, int flags, FiberTask? task)
    {
        var lease = new PositionLease(file);
        try { return lease.Complete(DoReadVUncoordinated(engine, file, iovs, count, offset, flags), task); }
        finally { lease.Dispose(); }
    }

    private static async ValueTask<int> WaitThenRead(Engine engine, LinuxFile file, Iovec[] iovs, int count,
        long offset, int flags, FiberTask? task)
    {
        if (!await WaitForPosition(file, task)) return -(int)Errno.ERESTARTSYS;
        return await ReadReserved(engine, file, iovs, count, offset, flags, task);
    }

    private static ValueTask<int> RunWriteWithPosition(SyscallManager sm, Engine engine, LinuxFile file,
        Iovec[] iovs, int count, long offset, int flags)
    {
        if (offset != -1 || file.IoInode is PipeInode || file.WantWrite() < 0 || file.OpenedInode == null)
            return DoWriteVUncoordinated(sm, engine, file, iovs, count, offset, flags);
        var task = engine.Owner as FiberTask;
        if (file.TryBeginPosition()) return WriteReserved(sm, engine, file, iovs, count, offset, flags, task);
        return WaitThenWrite(sm, engine, file, iovs, count, offset, flags, task);
    }

    private static ValueTask<int> WriteReserved(SyscallManager sm, Engine engine, LinuxFile file, Iovec[] iovs,
        int count, long offset, int flags, FiberTask? task)
    {
        var lease = new PositionLease(file);
        try { return lease.Complete(DoWriteVUncoordinated(sm, engine, file, iovs, count, offset, flags), task); }
        finally { lease.Dispose(); }
    }

    private static async ValueTask<int> WaitThenWrite(SyscallManager sm, Engine engine, LinuxFile file, Iovec[] iovs,
        int count, long offset, int flags, FiberTask? task)
    {
        if (!await WaitForPosition(file, task)) return -(int)Errno.ERESTARTSYS;
        return await WriteReserved(sm, engine, file, iovs, count, offset, flags, task);
    }
}
#endif
