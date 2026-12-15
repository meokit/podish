using System.Runtime.InteropServices;
using Fiberish.Native;
using Fiberish.VFS;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.Core;

// One Rust queue per scheduler session. Only scalar ioctl arguments cross the
// ABI; managed roots stay in C# and are released exactly once.
internal sealed class NativeHostDriverQueue : SafeHandleZeroOrMinusOneIsInvalid
{
    internal NativeHostDriverQueue() : base(true) => SetHandle(fk_host_service_new());
    protected override bool ReleaseHandle() { fk_host_service_drop(handle); return true; }

    [DllImport(NativeKernel.Library)] private static extern nint fk_host_service_new();
    [DllImport(NativeKernel.Library)] private static extern void fk_host_service_drop(nint handle);
    [DllImport(NativeKernel.Library)]
    internal static extern int fk_host_service_submit(NativeHostDriverQueue queue, int fd, uint request,
        ulong arg, out long ticket);
    [DllImport(NativeKernel.Library)]
    internal static extern int fk_host_service_next(NativeHostDriverQueue queue, out long ticket, out int fd,
        out uint request, out ulong arg);
    [DllImport(NativeKernel.Library)]
    internal static extern int fk_host_service_cancel(NativeHostDriverQueue queue, long ticket);
    [DllImport(NativeKernel.Library)]
    internal static extern int fk_host_service_complete(NativeHostDriverQueue queue, long ticket);
    [DllImport(NativeKernel.Library)]
    internal static extern int fk_host_service_close(NativeHostDriverQueue queue);
}

public partial class KernelScheduler
{
    private HostDriverQueue? _hostDriverQueue;

    internal int HostDriverQueuedOperations => _hostDriverQueue?.QueuedCount ?? 0;
    internal int HostDriverActiveOperations => _hostDriverQueue?.ActiveCount ?? 0;
    private HostDriverQueue HostDrivers => _hostDriverQueue ??= new HostDriverQueue(this);

    internal void ShutdownHostDriverQueue() => _hostDriverQueue?.Shutdown();
    private void HostDriverOperationBegin()
    {
        AssertSchedulerThread();
        Interlocked.Increment(ref _cooperativeHostOperations);
    }
    private void HostDriverOperationEnd()
    {
        AssertSchedulerThread();
        if (Interlocked.Decrement(ref _cooperativeHostOperations) < 0)
        {
            Interlocked.Increment(ref _cooperativeHostOperations);
            throw new InvalidOperationException("Unbalanced host driver operation.");
        }
    }

    // Drivers enter the shared host-service FIFO only while a real running
    // SMP task is dispatching. Solo, nonrunning and direct test calls retain
    // the existing synchronous dispatch semantics.
    internal bool ShouldQueueHostDriver(FiberTask task) =>
        !task.IsRetiring && !task.Exited &&
        task.Status == FiberTaskStatus.Running &&
        Running && ReferenceEquals(CurrentTask, task) &&
        (AArch64VirtualCpuCount > 1 || I386VirtualCpuCount > 1);

    // Returns true when the request was accepted and pending receives the
    // task-facing ValueTask. False means result already holds a deterministic
    // rejection errno and no driver side effect was started.
    internal bool QueueHostDriverIoctl(FiberTask task, LinuxFile file, Inode inode,
        uint fd, uint request, ulong arg, out int result, out ValueTask<int> pending)
    {
        pending = default;
        IAsyncIoctl driver;
        bool cooperative;
        if (inode is ICooperativeHostIoctl hostIoctl)
        {
            if (!OwnsBrowserHostOperations)
            {
                result = -(int)Errno.EOPNOTSUPP;
                return false;
            }
            driver = hostIoctl;
            cooperative = true;
        }
        else if (inode is IAsyncIoctl asyncIoctl)
        {
            driver = asyncIoctl;
            cooperative = false;
        }
        else
        {
            result = -(int)Errno.ENOTTY;
            return false;
        }
        if (task.IsRetiring || task.Exited)
        {
            result = -(int)Errno.EIO;
            return false;
        }
        var error = HostDrivers.TryEnqueue(task, file, driver, cooperative, (int)fd, request, arg, out pending);
        if (error != 0)
        {
            result = error;
            return false;
        }
        result = 0;
        return true;
    }

    private sealed class HostDriverOperation
    {
        private readonly HostDriverQueue _owner;
        private readonly Action<FiberTask> _onRetiring;
        private FiberTask? _task;
        private LinuxFile? _file;
        private IAsyncIoctl? _driver;
        private readonly TaskCompletionSource<int> _completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly bool _cooperative;
        private int _state; // 0 queued, 1 started, 2 completed/canceled
        private int _released;
        private int _counted;

        internal HostDriverOperation(HostDriverQueue owner, FiberTask task, LinuxFile file, IAsyncIoctl driver,
            bool cooperative)
        {
            _owner = owner;
            _task = task;
            _file = file;
            _driver = driver;
            _cooperative = cooperative;
            _onRetiring = OnRetiring;
            task.Retiring += _onRetiring;
        }

        internal long Ticket { get; set; }
        internal FiberTask? Task => _task;
        internal LinuxFile? File => _file;
        internal IAsyncIoctl? Driver => _driver;
        internal bool Cooperative => _cooperative;
        internal ValueTask<int> Pending => new(_completion.Task);

        internal void CountOperation()
        {
            if (Interlocked.Exchange(ref _counted, 1) == 0)
                _owner.SchedulerHostOperationBegin();
        }

        internal void UncountOperation()
        {
            if (Interlocked.Exchange(ref _counted, 0) == 1)
                _owner.SchedulerHostOperationEnd();
        }

        internal bool TryStart()
        {
            if (_state != 0) return false;
            _state = 1;
            return true;
        }

        internal bool TryCancelQueued()
        {
            if (_state != 0) return false;
            _state = 2;
            return true;
        }

        internal bool TryCompleteStarted()
        {
            if (_state != 1) return false;
            _state = 2;
            return true;
        }

        private void OnRetiring(FiberTask task) => _owner.HandleTaskRetiring(this);

        internal void ReleaseRoots()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0) return;
            var task = Interlocked.Exchange(ref _task, null);
            var file = Interlocked.Exchange(ref _file, null);
            Interlocked.Exchange(ref _driver, null);
            if (task != null) task.Retiring -= _onRetiring;
            file?.Close();
        }

        internal void CompleteValueTask(int result, Exception? error)
        {
            if (error != null) _completion.TrySetException(error);
            else _completion.TrySetResult(result);
        }
    }

    private sealed class HostDriverQueue
    {
        private readonly KernelScheduler _scheduler;
        private readonly NativeHostDriverQueue _queue = new();
        private readonly Lock _gate = new();
        private readonly Dictionary<long, HostDriverOperation> _operations = [];
        private long _activeTicket;
        private int _queuedCount;
        private int _activeCount;
        private bool _pumpQueued;
        private bool _closed;
        private bool _nativeDisposed;

        internal HostDriverQueue(KernelScheduler scheduler)
        {
            _scheduler = scheduler;
        }

        internal int QueuedCount { get { lock (_gate) return _queuedCount; } }
        internal int ActiveCount { get { lock (_gate) return _activeCount; } }
        internal void SchedulerHostOperationBegin() => _scheduler.HostDriverOperationBegin();
        internal void SchedulerHostOperationEnd() => _scheduler.HostDriverOperationEnd();

        // File and task roots are acquired before the Rust FIFO accepts the
        // entry. Any rejection releases them once without starting a driver.
        internal int TryEnqueue(FiberTask task, LinuxFile file, IAsyncIoctl driver, bool cooperative,
            int fd, uint request, ulong arg, out ValueTask<int> pending)
        {
            pending = default;
            lock (_gate)
            {
                if (_closed || _nativeDisposed) return -(int)Errno.EIO;
            }
            if (!file.TryGet()) return -(int)Errno.EBADF;
            HostDriverOperation operation;
            try
            {
                operation = new HostDriverOperation(this, task, file, driver, cooperative);
            }
            catch
            {
                file.Close();
                throw;
            }

            long ticket = 0;
            int rc;
            lock (_gate)
            {
                if (_closed || _nativeDisposed)
                    rc = -(int)Errno.EIO;
                else
                {
                    rc = NativeHostDriverQueue.fk_host_service_submit(_queue, fd, request, arg, out ticket);
                    if (rc == 0)
                    {
                        operation.Ticket = ticket;
                        _operations.Add(ticket, operation);
                        _queuedCount++;
                        operation.CountOperation();
                    }
                }
            }

            if (rc != 0)
            {
                operation.ReleaseRoots();
                return rc;
            }
            pending = operation.Pending;
            SchedulePump();
            return 0;
        }

        private void SchedulePump()
        {
            lock (_gate)
            {
                if (_closed || _nativeDisposed || _pumpQueued || _scheduler._disposed) return;
                _pumpQueued = true;
            }
            _scheduler.ScheduleFromAnyThread(Pump);
        }

        // Owner scheduler work starts one FIFO driver outside any queue lock.
        private void Pump()
        {
            HostDriverOperation? operation = null;
            long ticket = 0;
            int fd = 0;
            uint request = 0;
            ulong arg = 0;
            var reschedule = false;
            lock (_gate)
            {
                _pumpQueued = false;
                if (_closed || _nativeDisposed || _activeTicket != 0) return;
                if (NativeHostDriverQueue.fk_host_service_next(_queue, out ticket, out fd, out request, out arg) == 0)
                    return;
                if (_operations.TryGetValue(ticket, out var found) && found.TryStart())
                {
                    operation = found;
                    _activeTicket = ticket;
                    _queuedCount--;
                    _activeCount++;
                }
                else
                {
                    NativeHostDriverQueue.fk_host_service_complete(_queue, ticket);
                    reschedule = true;
                }
            }

            if (operation == null)
            {
                if (reschedule) SchedulePump();
                return;
            }
            StartDriver(operation, fd, request, arg);
        }

        private void StartDriver(HostDriverOperation operation, int fd, uint request, ulong arg)
        {
            var task = operation.Task;
            var file = operation.File;
            var driver = operation.Driver;
            if (task == null || file == null || driver == null)
            {
                CompleteStarted(operation, -(int)Errno.EIO, null);
                return;
            }
            if (operation.Cooperative && !_scheduler.OwnsBrowserHostOperations)
            {
                CompleteStarted(operation, -(int)Errno.EOPNOTSUPP, null);
                return;
            }

            var previousContext = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(_scheduler.AsyncSyscallCompletionContext);
            try
            {
                ValueTask<int> pending;
                try
                {
                    pending = driver.IoctlAsync(file, task, request, arg);
                }
                catch (Exception error)
                {
                    CompleteStarted(operation, 0, error);
                    return;
                }
                if (pending.IsCompletedSuccessfully)
                {
                    CompleteStarted(operation, pending.Result, null);
                    return;
                }
                _ = AwaitDriverAsync(operation, pending);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previousContext);
            }
        }

        private async ValueTask AwaitDriverAsync(HostDriverOperation operation, ValueTask<int> pending)
        {
            int result = 0;
            Exception? error = null;
            try
            {
                result = await pending;
            }
            catch (Exception ex)
            {
                error = ex;
            }
            CompleteStarted(operation, result, error);
        }

        private void CompleteStarted(HostDriverOperation operation, int result, Exception? error)
        {
            bool schedule = false;
            bool disposeNative = false;
            var ticket = operation.Ticket;
            lock (_gate)
            {
                if (!operation.TryCompleteStarted()) return;
                if (_activeTicket == ticket) _activeTicket = 0;
                _activeCount--;
                _operations.Remove(ticket);
                if (!_nativeDisposed)
                {
                    NativeHostDriverQueue.fk_host_service_complete(_queue, ticket);
                    if (_closed)
                    {
                        if (_activeCount == 0)
                        {
                            _nativeDisposed = true;
                            disposeNative = true;
                        }
                    }
                    else
                        schedule = _queuedCount != 0;
                }
            }

            operation.ReleaseRoots();
            operation.UncountOperation();
            operation.CompleteValueTask(result, error);
            if (schedule) SchedulePump();
            if (disposeNative) _queue.Dispose();
        }

        internal void HandleTaskRetiring(HostDriverOperation operation)
        {
            bool canceled = false;
            lock (_gate)
            {
                if (!operation.TryCancelQueued()) return;
                if (_operations.Remove(operation.Ticket)) _queuedCount--;
                if (!_closed && !_nativeDisposed)
                    NativeHostDriverQueue.fk_host_service_cancel(_queue, operation.Ticket);
                canceled = true;
            }
            if (!canceled) return;
            operation.ReleaseRoots();
            operation.UncountOperation();
            operation.CompleteValueTask(-(int)Errno.EINTR, null);
            SchedulePump();
        }

        // Shutdown rejects new submissions, drops queued entries, and keeps
        // the native handle until an already-started driver's late reply
        // releases its roots and active ticket exactly once.
        internal void Shutdown()
        {
            List<HostDriverOperation> canceled = [];
            bool disposeNative = false;
            lock (_gate)
            {
                if (_closed) return;
                _closed = true;
                _pumpQueued = false;
                if (!_nativeDisposed)
                    NativeHostDriverQueue.fk_host_service_close(_queue);
                foreach (var item in _operations.ToArray())
                    if (item.Value.TryCancelQueued() && _operations.Remove(item.Key))
                    {
                        _queuedCount--;
                        canceled.Add(item.Value);
                    }
                if (_activeCount == 0 && !_nativeDisposed)
                {
                    _nativeDisposed = true;
                    disposeNative = true;
                }
            }

            foreach (var operation in canceled)
            {
                operation.ReleaseRoots();
                operation.UncountOperation();
                operation.CompleteValueTask(-(int)Errno.EIO, null);
            }
            if (disposeNative) _queue.Dispose();
        }
    }
}
