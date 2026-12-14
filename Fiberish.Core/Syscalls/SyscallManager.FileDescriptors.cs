#if FIBER_AARCH64_SMP && !FIBER_NATIVE_KERNEL
using Fiberish.Core;
using Fiberish.Memory;
using static Fiberish.Syscalls.NativeDescriptors;

namespace Fiberish.Syscalls;

public partial class SyscallManager
{
    internal static ulong BrowserNoFileLimit(FiberTask task) => GetNoFileLimit(task.Process);

    // Called only on the scheduler thread. A missing registration must fall
    // back to the owner, never recreate a task's table or use another task's.
    internal SharedFdTable? BorrowBrowserFdTable(FiberTask task)
    {
        if (IsClosed || task.Exited || task.Status == FiberTaskStatus.Terminated ||
            !_taskFdTables.TryGetValue(task, out var table))
            return null;
        table.AcquireBrowserBorrow();
        return table;
    }

    internal sealed partial class SharedFdTable
    {
        // Must match the per-table limits in fd.rs.
        private const int BrowserGrantLimit = 8;
        private const int BrowserDuplicateLimit = 64;
        private int _browserBorrows;
        private int[]? _browserFds;
        private int _browserFdCount;
        private HostPageRef[]? _browserPins;
        private int _browserPinCount;
        private bool _browserGranted;

        // Remember numbers only. Neither an fd nor its root identifies the
        // same description after a close, so rebuild every grant on each join.
        internal void RememberBrowserFd(int fd)
        {
            if (fd < 0) return;
            var fds = _browserFds ??= new int[BrowserGrantLimit];
            var index = Array.IndexOf(fds, fd, 0, _browserFdCount);
            if (index == 0) return;
            if (index < 0)
            {
                if (_browserFdCount < BrowserGrantLimit) ++_browserFdCount;
                index = _browserFdCount - 1;
            }
            Array.Copy(fds, 0, fds, 1, index);
            fds[0] = fd;
        }

        // The owner holds the gate through the synchronous worker join. Lanes
        // sharing a CLONE_FILES table reenter it on the same scheduler thread.
        // Pin the raw handle only once, without changing guest reference counts.
        internal void AcquireBrowserBorrow()
        {
            _gate.Enter();
            if (_browserBorrows != 0)
            {
                ++_browserBorrows;
                return;
            }

            var acquired = false;
            try
            {
                _table.DangerousAddRef(ref acquired);
                _browserBorrows = 1;
                if (_browserFdCount != 0) GrantBrowserDescriptors();
            }
            catch
            {
                if (acquired) ReleaseBrowserBorrow();
                else _gate.Exit();
                throw;
            }
        }

        private void GrantBrowserDescriptors()
        {
            for (var i = 0; i < _browserFdCount; i++)
            {
                var root = fk_fd_lookup(_table, _browserFds![i]);
                if (root < 0 || _roots[root].File is not { } file || !CanCloseDuplicate(file) ||
                    file.ReferenceCount is <= 0 or > int.MaxValue - BrowserDuplicateLimit)
                    continue;

                if (!_browserGranted)
                {
                    // Rust reuses vacant roots first. Leave room for every new
                    // descriptor before a worker can observe a successful dup.
                    var required = checked(fk_fd_count(_table) + BrowserDuplicateLimit);
                    if (_roots.Length < required)
                        Array.Resize(ref _roots, Math.Max(required, checked(_roots.Length * 2)));
                    _browserPins ??= new HostPageRef[BrowserGrantLimit];
                }

                if (TryBorrowBrowserReadPage(file, out var pin, out var page, out var bytes))
                    _browserPins![_browserPinCount++] = pin;
                else
                    (page, bytes) = (0, 0);
                fk_fd_browser_grant(_table, root, page, bytes);
                _browserGranted = true;
            }
        }

        private unsafe void FinishBrowserDescriptors()
        {
            // Every source is a base descriptor that remains live through the
            // join. Transient copies closed within the round need no host ref.
            var bindings = stackalloc BrowserBinding[BrowserDuplicateLimit];
            var count = fk_fd_browser_finish(_table, bindings, BrowserDuplicateLimit);
            if ((uint)count > BrowserDuplicateLimit)
                throw new InvalidOperationException("Invalid browser duplicate count.");
            for (var i = 0; i < count; ++i)
            {
                var file = _roots[bindings[i].SourceRoot].File!;
                file.Get();
                _roots[bindings[i].TargetRoot] = new Root { File = file };
            }
        }

        private void ReleaseBrowserPins()
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo? failure = null;
            while (_browserPinCount != 0)
            {
                var slot = --_browserPinCount;
                var pin = _browserPins![slot];
                _browserPins[slot] = default;
                try { pin.Unpin(); }
                catch (Exception ex) { failure ??= System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex); }
            }
            failure?.Throw();
        }

        internal void ReleaseBrowserBorrow()
        {
            try
            {
                if (--_browserBorrows != 0) return;
                try
                {
                    if (_browserGranted) FinishBrowserDescriptors();
                }
                finally
                {
                    _browserGranted = false;
                    try { if (_browserPinCount != 0) ReleaseBrowserPins(); }
                    finally { _table.DangerousRelease(); }
                }
            }
            finally { _gate.Exit(); }
        }
    }
}
#endif
