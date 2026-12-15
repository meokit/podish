#if FIBER_AARCH64_SMP && !FIBER_NATIVE_KERNEL
using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.VFS;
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
        private int _browserBorrows;
        private int[]? _browserFds;
        private int _browserFdCount;
        private int _browserCopyCount;
        private HostPageRef[]? _browserPins;
        private int _browserPinCount;
        private bool _browserGranted;

        // The first half holds worker misses, the second holds surviving
        // copies. A burst of duplicates must not evict the hot source fd.
        internal void RememberBrowserFd(int fd)
        {
            if (fd < 0) return;
            _browserFds ??= new int[2 * BrowserGrantLimit];
            RememberFd(_browserFds.AsSpan(0, BrowserGrantLimit), ref _browserFdCount, fd);
        }

        private static void RememberFd(Span<int> recent, ref int count, int fd)
        {
            var index = recent[..count].IndexOf(fd);
            if (index == 0) return;
            if (index < 0)
            {
                if (count < recent.Length) ++count;
                index = count - 1;
            }
            recent[..index].CopyTo(recent[1..]);
            recent[0] = fd;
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
            Span<int> granted = stackalloc int[BrowserGrantLimit];
            Span<ulong> pages = stackalloc ulong[BrowserReadPageLimit];
            var count = 0;
            LinuxFile? pinnedFile = null;
            ulong bytes = 0;

            // Alternate recent sources and survivors. All hints may be stale,
            // including a dup's original descriptor after close or dup2.
            for (var i = 0; i < 2 * BrowserGrantLimit && count < BrowserGrantLimit; i++)
            {
                var copy = (i & 1) != 0;
                var index = i / 2;
                if (index >= (copy ? _browserCopyCount : _browserFdCount)) continue;
                var fd = _browserFds![(copy ? BrowserGrantLimit : 0) + index];
                if (granted[..count].Contains(fd)) continue;
                var root = fk_fd_lookup(_table, fd);
                if (root < 0 || _roots[root].File is not { } file || !CanCloseDuplicate(file) ||
                    file.ReferenceCount is <= 0 or > int.MaxValue - BrowserDuplicateLimit)
                    continue;

                // Rust also requires the sibling to be an original slot that
                // cannot itself close, excluding chains and mutual duplicates.
                var close = HasLiveSibling(fd, root, file);
                if (copy && !close) continue;

                if (!_browserGranted)
                {
                    // Rust reuses vacant roots first. Leave room for every new
                    // descriptor before a worker can observe a successful dup.
                    var required = checked(fk_fd_count(_table) + BrowserDuplicateLimit);
                    if (_roots.Length < required)
                        Array.Resize(ref _roots, Math.Max(required, checked(_roots.Length * 2)));
                    _browserPins ??= new HostPageRef[BrowserGrantLimit * BrowserReadPageLimit];
                }

                // Consecutive aliases share one page lease. Reserve cleanup
                // slots first, so even a partial or failed lookup is unwound.
                if (!ReferenceEquals(pinnedFile, file))
                {
                    var pins = _browserPins.AsSpan(_browserPinCount, BrowserReadPageLimit);
                    _browserPinCount += BrowserReadPageLimit;
                    pins.Clear();
                    pages.Clear();
                    if (!TryBorrowBrowserReadPages(file, pins, pages, out bytes))
                    {
                        pages.Clear();
                        bytes = 0;
                    }
                    pinnedFile = file;
                }
                fk_fd_browser_grant(_table, root, pages[0], pages[1], pages[2], pages[3], bytes, close ? 1 : 0);
                _browserGranted = true;
                // _roots[root].File retains the SafeHandle until all lanes have joined.
                // Temporary duplicates inherit the same grant and shared position.
                if (bytes != 0) fk_fd_browser_description(_table, root, file.DescriptionState);
                else if (!file.IsPathOnly && (file.Flags & FileFlags.O_ACCMODE) != FileFlags.O_WRONLY &&
                         file.IoInode is SilkInode { BrowserReadQueue: { } queue } inode &&
                         ReferenceEquals(file.OpenedInode, inode))
                    queue.GrantRead(_table, root, inode);
                granted[count++] = fd;
            }
        }

        // Resolve the original root before finish can recycle it for a dup.
        internal void TakeBrowserRead(FiberTask task)
        {
            if (!_browserGranted) return;
            var id = fk_fd_browser_take_io(_table, task.TID, out var root);
            if (id <= 0) return;
            var file = _roots[root].File!;
            var inode = (SilkInode)file.IoInode!;
            task.BrowserRead = new(inode.BrowserReadQueue!, id, file, inode, inode.MappingReadVersion);
            ++task.CommonKernel.BrowserIoSubmitted;
        }

        private unsafe void FinishBrowserDescriptors()
        {
            const int capacity = BrowserDuplicateLimit + BrowserGrantLimit;
            var bindings = stackalloc BrowserBinding[capacity];
            var count = fk_fd_browser_finish(_table, bindings, capacity);
            if ((uint)count > capacity)
                throw new InvalidOperationException("Invalid browser descriptor change count.");

            // Rust redirects surviving copies to live original descriptions
            // before retiring any roots. A later binding can reuse that root.
            for (var i = 0; i < count; ++i)
            {
                ref var binding = ref bindings[i];
                ref var target = ref _roots[binding.TargetRoot];
                if (binding.SourceRoot == -1)
                {
                    var retired = target.File!;
                    if (retired.ReferenceCount <= 1)
                        throw new InvalidOperationException("Browser duplicate lost its live sibling.");
                    target = default;
                    retired.Close();
                    continue;
                }
                var file = _roots[binding.SourceRoot].File!;
                file.Get();
                target = new Root { File = file };
                RememberFd(_browserFds.AsSpan(BrowserGrantLimit), ref _browserCopyCount, binding.Fd);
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
