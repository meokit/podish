#if FIBER_AARCH64_SMP || FIBER_NATIVE_KERNEL
using System.Collections;
using System.Runtime.InteropServices;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.VFS;
using Microsoft.Win32.SafeHandles;
using static Fiberish.Syscalls.NativeDescriptors;

namespace Fiberish.Syscalls;

public partial class SyscallManager
{
    internal sealed partial class SharedFdTable
    {
        // The Rust table maps fd -> compact root index, including for sparse dup2.
        // Only host references live here. Binder uses object identity to reject
        // late parcel releases after an fd (or the root itself) has been reused.
        private struct Root
        {
            public LinuxFile? File;
            public object? BinderIdentity;
        }

        // All native calls borrow the same table. Serialize until corresponding
        // roots are published or pinned, then drop the gate before doing I/O,
        // inode locking, closing a retired file or running a driver callback.
        private readonly Lock _gate = new();
        private readonly TableHandle _table;
        private Root[] _roots;

        public SharedFdTable() : this(new TableHandle(fk_fd_new()), []) { }

        private SharedFdTable(TableHandle table, Root[] roots)
        {
            _table = table;
            _roots = roots;
            Fds = new FileView(this);
        }

        public IReadOnlyDictionary<int, LinuxFile> Fds { get; }
        internal nint Identity => _table.DangerousGetHandle();
        internal bool ShouldUnshare { get { lock (_gate) return fk_fd_tasks_unshare(_table) != 0; } }
        internal SharedFdTable Inherit(bool share)
        {
            lock (_gate)
                return fk_fd_tasks_inherit_shared(_table, share ? 1 : 0) != 0 ? this : Copy();
        }
        public bool IsShared => ShouldUnshare;
        public int CheckpointReferenceCount { get { lock (_gate) return fk_fd_refs(_table); } }

        public SharedFdTable AddRef()
        {
            lock (_gate) fk_fd_ref(_table, 1);
            return this;
        }

        public bool ReleaseRef() { lock (_gate) return fk_fd_ref(_table, -1) == 0; }

        public SharedFdTable Copy()
        {
            lock (_gate)
            {
                var roots = (Root[])_roots.Clone();
                var copy = new SharedFdTable(new TableHandle(fk_fd_fork(_table)), roots);
                foreach (ref var root in roots.AsSpan())
                {
                    root.File?.Get();
                    root.BinderIdentity = null;
                }
                return copy;
            }
        }

        private LinuxFile? Lookup(int fd)
        {
            var index = fk_fd_lookup(_table, fd);
            return index < 0 ? null : _roots[index].File;
        }

        public LinuxFile? GetFile(int fd)
        {
            lock (_gate) return Lookup(fd);
        }

        public LinuxFile? PinFile(int fd)
        {
            lock (_gate)
            {
                var file = Lookup(fd);
                return file?.TryGet() == true ? file : null;
            }
        }

        // Pin both descriptions against one table generation. Any rollback is
        // returned to the caller so Close never runs under the table gate.
        public bool PinPair(int firstFd, int secondFd, out LinuxFile? first, out LinuxFile? second,
            out LinuxFile? rollback)
        {
            lock (_gate)
            {
                first = Lookup(firstFd);
                second = Lookup(secondFd);
                rollback = null;
                if (first == null || second == null) return false;
                if (!first.TryGet()) return false;
                if (ReferenceEquals(first, second)) return true;
                if (second.TryGet()) return true;
                rollback = first;
                first = second = null;
                return false;
            }
        }

#if FIBER_AARCH64_SMP
        public bool TryPinFileForParallelSyscall(int fd, out LinuxFile? file)
        {
            lock (_gate)
            {
                file = Lookup(fd);
                if (file == null) return true;
                if (file.GetType() != typeof(LinuxFile)) { file = null; return false; }
                if (!file.TryGet()) file = null;
                return true;
            }
        }

        // SysClose flushes FUSE and CloseOwnedFile drops POSIX locks even for
        // a non-final close. Subclasses can also work before the ref decrement.
        private static bool CanCloseDuplicate(LinuxFile file) =>
            file.GetType() == typeof(LinuxFile) && file.OpenedInode is { } inode &&
            inode is not FuseInode && !inode.HasFileLockState;

        public bool TryCloseDuplicate(int fd)
        {
            var file = GetFile(fd);
            if (file == null || !CanCloseDuplicate(file)) return false;

            lock (_gate)
            {
                var sibling = fk_fd_sibling(_table, fd);
                if (sibling < 0 || !ReferenceEquals(_roots[sibling].File, file) ||
                    !ReferenceEquals(Lookup(fd), file)) return false;
                _roots[fk_fd_remove(_table, fd)] = default;
                // The sibling is still live under this gate, so Close cannot
                // reach the final release or run backend callbacks here.
                file.Close();
                return true;
            }
        }
#endif

        public int GetFlags(int fd)
        {
            lock (_gate) return fk_fd_flags(_table, fd);
        }

        public bool SetCloseOnExec(int fd, bool closeOnExec)
        {
            lock (_gate) return fk_fd_set_flags(_table, fd, closeOnExec ? 1 : 0) == 0;
        }

        // Preallocate before mutating Rust state. New roots are <= live count,
        // or a recycled hole within the already allocated host array.
        private void EnsureRoom()
        {
            if (fk_fd_count(_table) == _roots.Length)
                Array.Resize(ref _roots, Math.Max(4, checked(_roots.Length * 2)));
        }

        public int Allocate(LinuxFile file, int minFd, ulong limit, bool closeOnExec)
        {
            lock (_gate)
            {
                EnsureRoom();
                var fd = fk_fd_alloc(_table, minFd, limit, closeOnExec ? 1 : 0, out var index);
                if (fd >= 0) _roots[index] = new Root { File = file };
                return fd;
            }
        }

        public int DuplicatePinned(LinuxFile file, int minFd, ulong limit, bool closeOnExec)
        {
            if (!file.TryGet()) return -(int)Errno.EBADF;
            int fd;
            try
            {
                lock (_gate)
                {
                    EnsureRoom();
                    fd = fk_fd_alloc_dup(_table, minFd, limit, closeOnExec ? 1 : 0, out var root);
                    if (fd >= 0) _roots[root] = new Root { File = file };
                }
            }
            catch { file.Close(); throw; }
            if (fd < 0) file.Close();
            return fd;
        }

        public int Duplicate(int source, int minFd, ulong limit, bool closeOnExec) =>
            DuplicateCore(source, minFd, limit, closeOnExec, false, out _);

        public int DuplicateTo(int source, int target, bool closeOnExec, out LinuxFile? retired) =>
            DuplicateCore(source, target, ulong.MaxValue, closeOnExec, true, out retired);

        private int DuplicateCore(int source, int target, ulong limit, bool closeOnExec, bool exact,
            out LinuxFile? retired)
        {
            lock (_gate)
            {
                retired = null;
                EnsureRoom();
                var fd = fk_fd_dup(_table, source, target, limit, closeOnExec ? 1 : 0, exact ? 1 : 0,
                    out var src, out var dst);
                if (fd < 0 || dst < 0) return fd; // Includes dup2(fd,fd).
                var file = _roots[src].File!;
                if (exact) file.Get();
                else if (!file.TryGet())
                {
                    fk_fd_remove(_table, fd);
                    return -(int)Errno.EBADF;
                }
                retired = _roots[dst].File;
                _roots[dst] = new Root { File = file };
                return fd;
            }
        }

        public int Reserve(ulong limit)
        {
            lock (_gate) return fk_fd_reserve(_table, limit);
        }

        public void Unreserve(int fd)
        {
            lock (_gate) fk_fd_unreserve(_table, fd);
        }

        public object PublishReserved(int fd, LinuxFile file, bool closeOnExec)
        {
            var identity = new object();
            lock (_gate)
            {
                EnsureRoom();
                var index = fk_fd_install(_table, fd, closeOnExec ? 1 : 0, 1);
                if (index < 0) throw new InvalidOperationException("Missing or consumed FD reservation");
                _roots[index] = new Root { File = file, BinderIdentity = identity };
                return identity;
            }
        }

        public LinuxFile? Install(int fd, LinuxFile file)
        {
            lock (_gate)
            {
                EnsureRoom();
                var index = fk_fd_install(_table, fd, 0, 0);
                if (index < 0) throw new ArgumentOutOfRangeException(nameof(fd));
                var retired = _roots[index].File;
                _roots[index] = new Root { File = file };
                return retired;
            }
        }

        public object? BinderSlotIdentity(int fd, LinuxFile file)
        {
            lock (_gate)
            {
                var index = fk_fd_lookup(_table, fd);
                if (index < 0 || !ReferenceEquals(_roots[index].File, file)) return null;
                return _roots[index].BinderIdentity ??= new object();
            }
        }

        public LinuxFile? RemoveBinderSlot(int fd, LinuxFile file, object identity) =>
            RemoveCore(fd, file, identity);

        public LinuxFile? Remove(int fd, LinuxFile? expected = null) => RemoveCore(fd, expected, null);

        private LinuxFile? RemoveCore(int fd, LinuxFile? expected, object? identity)
        {
            lock (_gate)
            {
                var index = fk_fd_lookup(_table, fd);
                if (index < 0) return null;
                var slot = _roots[index];
                if (expected != null && !ReferenceEquals(slot.File, expected)) return null;
                if (identity != null && !ReferenceEquals(slot.BinderIdentity, identity)) return null;
                fk_fd_remove(_table, fd);
                _roots[index] = default;
                return slot.File;
            }
        }

        public IEnumerable<LinuxFile> Drain() => ChangeRange(0, uint.MaxValue, false);

        public unsafe IReadOnlyList<LinuxFile> ChangeRange(uint first, uint last, bool markCloseOnExec,
            bool onlyCloseOnExec = false)
        {
            lock (_gate)
            {
                if (markCloseOnExec)
                {
                    fk_fd_range(_table, first, last, 1, 0, null, 0);
                    return Array.Empty<LinuxFile>();
                }
                var size = fk_fd_count(_table);
                if (size == 0 || onlyCloseOnExec && fk_fd_has_cloexec(_table) == 0)
                    return Array.Empty<LinuxFile>();
                Span<int> indices = size <= 128 ? stackalloc int[size] : new int[size];
                var files = new LinuxFile[size];
                int count;
                fixed (int* p = indices)
                    count = fk_fd_range(_table, first, last, 0, onlyCloseOnExec ? 1 : 0, p, (nuint)size);
                for (var i = 0; i < count; i++)
                {
                    files[i] = _roots[indices[i]].File!;
                    _roots[indices[i]] = default;
                }
                if (count == size) _roots = [];
                return new ArraySegment<LinuxFile>(files, 0, count);
            }
        }

        private unsafe int Snapshot(Span<Binding> entries, bool cloexecOnly)
        {
            fixed (Binding* p = entries)
                return fk_fd_snapshot(_table, cloexecOnly ? 1 : 0, p, (nuint)entries.Length);
        }

        public int[] CloseOnExecDescriptors()
        {
            lock (_gate)
            {
                var size = fk_fd_count(_table);
                Span<Binding> entries = size <= 128 ? stackalloc Binding[size] : new Binding[size];
                var count = Snapshot(entries, true);
                if (count == 0) return Array.Empty<int>();
                var fds = new int[count];
                for (var i = 0; i < count; i++) fds[i] = entries[i].Fd;
                return fds;
            }
        }

        private KeyValuePair<int, LinuxFile>[] Files()
        {
            lock (_gate)
            {
                var size = fk_fd_count(_table);
                Span<Binding> entries = size <= 128 ? stackalloc Binding[size] : new Binding[size];
                Snapshot(entries, false);
                var files = new KeyValuePair<int, LinuxFile>[size];
                for (var i = 0; i < size; i++) files[i] = new(entries[i].Fd, _roots[entries[i].Root].File!);
                return files;
            }
        }

        internal static LinuxFile? PinView(IReadOnlyDictionary<int, LinuxFile> view, int fd) =>
            view is FileView native ? native.Pin(fd) : null;

        private sealed class FileView(SharedFdTable table) : IReadOnlyDictionary<int, LinuxFile>
        {
            internal LinuxFile? Pin(int fd) => table.PinFile(fd);
            public int Count { get { lock (table._gate) return fk_fd_count(table._table); } }
            public IEnumerable<int> Keys => table.Files().Select(pair => pair.Key);
            public IEnumerable<LinuxFile> Values => table.Files().Select(pair => pair.Value);
            public LinuxFile this[int fd] => table.GetFile(fd) ?? throw new KeyNotFoundException();
            public bool ContainsKey(int fd) => table.GetFile(fd) != null;

            public bool TryGetValue(int fd, out LinuxFile file)
            {
                file = table.GetFile(fd)!;
                return file != null;
            }

            public IEnumerator<KeyValuePair<int, LinuxFile>> GetEnumerator() =>
                ((IEnumerable<KeyValuePair<int, LinuxFile>>)table.Files()).GetEnumerator();

            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        }
    }
}

internal static unsafe class NativeDescriptors
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct Binding { internal int Fd, Root; }

    internal sealed class TableHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        internal TableHandle(nint value) : base(true) => SetHandle(value);

        protected override bool ReleaseHandle()
        {
            fk_fd_drop(handle);
            return true;
        }
    }

    private const string Lib = NativeKernel.Library;

#if !FIBER_NATIVE_KERNEL
    [StructLayout(LayoutKind.Sequential)]
    internal struct BrowserBinding { internal int SourceRoot, TargetRoot; }

    [DllImport(Lib)] internal static extern void fk_fd_browser_grant(TableHandle table, int root, ulong page, uint bytes);
    [DllImport(Lib)] internal static extern int fk_fd_browser_finish(TableHandle table, BrowserBinding* output, int capacity);
#endif

    [DllImport(Lib)] internal static extern nint fk_fd_new();
    [DllImport(Lib)] internal static extern int fk_fd_tasks_inherit_shared(TableHandle table, int share);
    [DllImport(Lib)] internal static extern int fk_fd_tasks_unshare(TableHandle table);
    [DllImport(Lib)] private static extern void fk_fd_drop(nint table);
    [DllImport(Lib)] internal static extern nint fk_fd_fork(TableHandle table);
    [DllImport(Lib)] internal static extern int fk_fd_refs(TableHandle table);
    [DllImport(Lib)] internal static extern int fk_fd_ref(TableHandle table, int delta);
    [DllImport(Lib)] internal static extern int fk_fd_count(TableHandle table);
    [DllImport(Lib)] internal static extern int fk_fd_has_cloexec(TableHandle table);
    [DllImport(Lib)] internal static extern int fk_fd_lookup(TableHandle table, int fd);
    [DllImport(Lib)] internal static extern int fk_fd_sibling(TableHandle table, int fd);
    [DllImport(Lib)] internal static extern int fk_fd_flags(TableHandle table, int fd);
    [DllImport(Lib)] internal static extern int fk_fd_set_flags(TableHandle table, int fd, int cloexec);
    [DllImport(Lib)] internal static extern int fk_fd_reserve(TableHandle table, ulong limit);
    [DllImport(Lib)] internal static extern void fk_fd_unreserve(TableHandle table, int fd);
    [DllImport(Lib)] internal static extern int fk_fd_install(TableHandle table, int fd, int cloexec, int reserved);
    [DllImport(Lib)] internal static extern int fk_fd_alloc(TableHandle table, int min, ulong limit, int cloexec, out int root);
    [DllImport(Lib)] internal static extern int fk_fd_alloc_dup(TableHandle table, int min, ulong limit, int cloexec, out int root);
    [DllImport(Lib)] internal static extern int fk_fd_dup(TableHandle table, int source, int min, ulong limit,
        int cloexec, int exact, out int src, out int dst);
    [DllImport(Lib)] internal static extern int fk_fd_remove(TableHandle table, int fd);
    [DllImport(Lib)] internal static extern int fk_fd_snapshot(TableHandle table, int cloexecOnly, Binding* output, nuint capacity);
    [DllImport(Lib)] internal static extern int fk_fd_range(TableHandle table, uint first, uint last,
        int mark, int cloexecOnly, int* output, nuint capacity);
}
#endif
