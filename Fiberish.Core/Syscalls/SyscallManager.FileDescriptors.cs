#if FIBER_AARCH64_SMP && !FIBER_NATIVE_KERNEL
using System.Collections;
using System.Collections.Immutable;
using Fiberish.Native;
using Fiberish.VFS;

namespace Fiberish.Syscalls;

public partial class SyscallManager
{
    internal sealed class SharedFdTable
    {
        // DuplicateOf is a hint, never a reference. The source fd may have
        // been closed and reused since this slot was installed.
        private readonly record struct Slot(LinuxFile File, bool CloseOnExec, object Identity, int DuplicateOf = -1);

        private readonly Lock _writers = new();
        private ImmutableDictionary<int, Slot> _slots = ImmutableDictionary<int, Slot>.Empty;
        private HashSet<int>? _reserved;
        // Under _writers, every lower descriptor is occupied or reserved.
        // Copies start at 0 because they do not inherit Binder reservations.
        private int _firstCandidate;
        private int _refCount = 1;

        public SharedFdTable() => Fds = new FileView(this);

        private ImmutableDictionary<int, Slot> Snapshot => Volatile.Read(ref _slots);
        public IReadOnlyDictionary<int, LinuxFile> Fds { get; }
        public bool IsShared => Volatile.Read(ref _refCount) > 1;
        public int CheckpointReferenceCount => Volatile.Read(ref _refCount);

        public SharedFdTable AddRef()
        {
            Interlocked.Increment(ref _refCount);
            return this;
        }

        public bool ReleaseRef() => Interlocked.Decrement(ref _refCount) == 0;

        public SharedFdTable Copy()
        {
            lock (_writers)
            {
                // A new table owns one reference per descriptor, even though
                // publication structurally shares the immutable entries.
                var copy = new SharedFdTable { _slots = _slots };
                foreach (var entry in _slots.Values)
                    entry.File.Get();
                return copy;
            }
        }

        public LinuxFile? GetFile(int fd) => Snapshot.TryGetValue(fd, out var slot) ? slot.File : null;

        public LinuxFile? PinFile(int fd)
        {
            _ = TryPinFile(fd, regularTypeOnly: false, out var file);
            return file;
        }

        public bool TryPinFileForParallelSyscall(int fd, out LinuxFile? file) =>
            TryPinFile(fd, regularTypeOnly: true, out file);

        private bool TryPinFile(int fd, bool regularTypeOnly, out LinuxFile? file)
        {
            file = null;
            while (true)
            {
                var observed = Snapshot;
                if (!observed.TryGetValue(fd, out var slot)) return true;
                // A subtype can perform cleanup before LinuxFile.Close checks
                // the reference count, as MountFile does for its mount handle.
                if (regularTypeOnly && slot.File.GetType() != typeof(LinuxFile)) return false;
                if (slot.File.TryGet())
                {
                    file = slot.File;
                    return true;
                }
                // A new snapshot can already contain a replacement for the fd.
                if (ReferenceEquals(observed, Snapshot)) return true;
            }
        }

        public int GetFlags(int fd)
        {
            return Snapshot.TryGetValue(fd, out var slot) ? (slot.CloseOnExec ? 1 : 0) : -(int)Errno.EBADF;
        }

        public bool SetCloseOnExec(int fd, bool closeOnExec)
        {
            lock (_writers)
            {
                if (!_slots.TryGetValue(fd, out var slot)) return false;
                if (slot.CloseOnExec != closeOnExec)
                    Publish(_slots.SetItem(fd, slot with { CloseOnExec = closeOnExec }));
                return true;
            }
        }

        public int[] CloseOnExecDescriptors() => Snapshot.Where(entry => entry.Value.CloseOnExec)
            .Select(entry => entry.Key).ToArray();

        public int Allocate(LinuxFile file, int minFd, ulong limit, bool closeOnExec)
        {
            lock (_writers)
            {
                var fd = FindFree(minFd, limit);
                if (fd >= 0) Publish(_slots.Add(fd, new Slot(file, closeOnExec, new object())));
                return fd;
            }
        }

        public int Duplicate(int source, int minFd, ulong limit, bool closeOnExec)
        {
            // Serialize lookup, allocation and publication only with writers
            // of this CLONE_FILES table. Other tables and readers stay independent.
            lock (_writers)
            {
                if (!_slots.TryGetValue(source, out var slot)) return -(int)Errno.EBADF;
                if (minFd < 0 || (ulong)minFd >= limit) return -(int)Errno.EINVAL;
                var fd = FindFree(minFd, limit);
                if (fd < 0) return fd;
                var next = _slots.Add(fd, new Slot(slot.File, closeOnExec, new object(), source));
                if (!slot.File.TryGet()) return -(int)Errno.EBADF;
                Publish(next);
                return fd;
            }
        }

        public bool TryCloseDuplicate(int fd)
        {
            // Do not run a backend lock lookup under the fd table lock.
            // FUSE flushes and POSIX locks have per-close side effects even
            // when the open file description still has another reference.
            if (!Snapshot.TryGetValue(fd, out var slot) || slot.DuplicateOf < 0 ||
                slot.File.GetType() != typeof(LinuxFile) ||
                slot.File.OpenedInode is not { } inode || inode is FuseInode || inode.HasFileLockState)
                return false;

            lock (_writers)
            {
                if (!_slots.TryGetValue(fd, out var current) || current.DuplicateOf < 0 ||
                    !ReferenceEquals(current.File, slot.File) || current.DuplicateOf == fd ||
                    !_slots.TryGetValue(current.DuplicateOf, out var source) ||
                    !ReferenceEquals(source.File, current.File))
                    return false;

                // Keep the proven sibling alive until the decrement. Pins
                // alone would not prove that a worker cannot run CloseFinal.
                RemoveSlot(fd);
                current.File.Close();
                return true;
            }
        }

        public int Reserve(ulong limit)
        {
            lock (_writers)
            {
                var fd = FindFree(0, limit);
                if (fd >= 0) (_reserved ??= []).Add(fd);
                return fd;
            }
        }

        private int FindFree(int fd, ulong limit)
        {
            // High F_DUPFD minima can skip a hole. Only a search starting at
            // the known prefix may extend it, and the result can still fail
            // to be installed (e.g. TryGet on the source file).
            var extendPrefix = (uint)fd <= (uint)_firstCandidate;
            if (extendPrefix) fd = _firstCandidate;
            while ((ulong)fd < limit)
            {
                if (!_slots.ContainsKey(fd) && _reserved?.Contains(fd) != true)
                {
                    if (extendPrefix) _firstCandidate = fd;
                    return fd;
                }
                if (fd == int.MaxValue) break;
                fd++;
            }
            return -(int)Errno.EMFILE;
        }

        public void Unreserve(int fd)
        {
            lock (_writers)
            {
                if (_reserved?.Remove(fd) == true && fd < _firstCandidate)
                    _firstCandidate = fd;
            }
        }

        private void RemoveSlot(int fd)
        {
            Publish(_slots.Remove(fd));
            if ((uint)fd < (uint)_firstCandidate) _firstCandidate = fd;
        }

        public object PublishReserved(int fd, LinuxFile file, bool closeOnExec)
        {
            var identity = new object();
            lock (_writers)
                Publish(_slots.Add(fd, new Slot(file, closeOnExec, identity)));
            return identity;
        }

        public LinuxFile? Install(int fd, LinuxFile file)
        {
            lock (_writers)
            {
                _slots.TryGetValue(fd, out var previous);
                Publish(_slots.SetItem(fd, new Slot(file, false, new object())));
                return previous.File;
            }
        }

        public int DuplicateTo(int source, int target, bool closeOnExec, out LinuxFile? retired)
        {
            lock (_writers)
            {
                retired = null;
                if (!_slots.TryGetValue(source, out var sourceSlot)) return -(int)Errno.EBADF;
                if (source == target) return target;
                if (_reserved?.Contains(target) == true) return -(int)Errno.EBUSY;

                _slots.TryGetValue(target, out var previous);
                var next = _slots.SetItem(target, new Slot(sourceSlot.File, closeOnExec, new object(), source));
                sourceSlot.File.Get();
                Publish(next);
                retired = previous.File;
                return target;
            }
        }

        public LinuxFile? Remove(int fd, LinuxFile? expected = null)
        {
            lock (_writers)
            {
                if (!_slots.TryGetValue(fd, out var slot) || expected != null && !ReferenceEquals(slot.File, expected)) return null;
                RemoveSlot(fd);
                return slot.File;
            }
        }

        public object? BinderSlotIdentity(int fd, LinuxFile file) =>
            Snapshot.TryGetValue(fd, out var slot) && ReferenceEquals(slot.File, file) ? slot.Identity : null;

        public LinuxFile? RemoveBinderSlot(int fd, LinuxFile file, object identity)
        {
            lock (_writers)
            {
                if (!_slots.TryGetValue(fd, out var slot) || !ReferenceEquals(slot.File, file) ||
                    !ReferenceEquals(slot.Identity, identity)) return null;
                RemoveSlot(fd);
                return slot.File;
            }
        }

        public IEnumerable<LinuxFile> Drain()
        {
            lock (_writers)
            {
                var old = _slots;
                Publish(ImmutableDictionary<int, Slot>.Empty);
                _firstCandidate = 0;
                return Files(old);
            }
        }

        public IReadOnlyList<LinuxFile> ChangeRange(uint first, uint last, bool markCloseOnExec, bool onlyCloseOnExec = false)
        {
            lock (_writers)
            {
                List<LinuxFile>? retired = null;
                ImmutableDictionary<int, Slot>.Builder? changed = null;
                foreach (var (fd, slot) in _slots)
                {
                    if ((uint)fd < first || (uint)fd > last || (onlyCloseOnExec && !slot.CloseOnExec)) continue;
                    if (markCloseOnExec && slot.CloseOnExec) continue;

                    changed ??= _slots.ToBuilder();
                    if (markCloseOnExec)
                        changed[fd] = slot with { CloseOnExec = true };
                    else
                    {
                        changed.Remove(fd);
                        (retired ??= []).Add(slot.File);
                    }
                }
                if (changed != null)
                {
                    Publish(changed.ToImmutable());
                    if (!markCloseOnExec && first < (uint)_firstCandidate) _firstCandidate = (int)first;
                }
                return retired ?? (IReadOnlyList<LinuxFile>)Array.Empty<LinuxFile>();
            }
        }

        private void Publish(ImmutableDictionary<int, Slot> next) => Volatile.Write(ref _slots, next);

        private static IEnumerable<LinuxFile> Files(ImmutableDictionary<int, Slot> slots)
        {
            foreach (var slot in slots.Values)
                yield return slot.File;
        }

        private sealed class FileView(SharedFdTable table) : IReadOnlyDictionary<int, LinuxFile>
        {
            public int Count => table.Snapshot.Count;
            public IEnumerable<int> Keys => table.Snapshot.Keys;
            public IEnumerable<LinuxFile> Values => Files(table.Snapshot);
            public LinuxFile this[int fd] => table.Snapshot[fd].File;
            public bool ContainsKey(int fd) => table.Snapshot.ContainsKey(fd);

            public bool TryGetValue(int fd, out LinuxFile file)
            {
                file = table.GetFile(fd)!;
                return file != null;
            }

            public IEnumerator<KeyValuePair<int, LinuxFile>> GetEnumerator()
            {
                foreach (var (fd, slot) in table.Snapshot)
                    yield return new KeyValuePair<int, LinuxFile>(fd, slot.File);
            }

            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        }
    }
}
#endif
