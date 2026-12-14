#if FIBER_NATIVE_KERNEL
using System.Runtime.InteropServices;
using Fiberish.Core;
using Fiberish.Native;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.VFS;

public sealed partial class FileLockState
{
    // FileLockState._gate protects both the native domain and this identity map.
    // The global wait graph still uses actual process/file reference identity
    // across all inodes. Native tokens never appear in saved images.
    private sealed class NativeFileLocks : SafeHandleZeroOrMinusOneIsInvalid
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct Record
        {
            internal ulong Owner;
            internal long Start;
            internal long End;
            internal int Pid;
            internal int Kind;
        }

        private readonly Dictionary<object, ulong> _ids = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<ulong, object> _owners = [];
        private ulong _nextId;
        internal bool IsEmpty => _owners.Count == 0;
        internal int Count => fk_lock_count(this);

        internal NativeFileLocks() : base(true) => SetHandle(fk_lock_new());

        protected override bool ReleaseHandle()
        {
            fk_lock_drop(handle);
            return true;
        }

        private ulong Bind(object owner)
        {
            if (_ids.TryGetValue(owner, out var id)) return id;
            id = checked(++_nextId);
            _ids.Add(owner, id);
            _owners.Add(id, owner);
            return id;
        }

        private void ForgetIfIdle(object owner, ulong id)
        {
            if (fk_lock_held(this, id) != 0) return;
            _ids.Remove(owner);
            _owners.Remove(id);
        }

        internal RecordLockQueryResult GetLock(object owner, short type, long start, long end)
        {
            var request = new Record { Owner = _ids.GetValueOrDefault(owner), Kind = type, Start = start, End = end };
            if (fk_lock_conflict(this, in request, 0, out var hit) < 0) return default;
            return new RecordLockQueryResult(true, (short)hit.Kind, hit.Start,
                hit.End == long.MaxValue ? 0 : hit.End - hit.Start + 1, hit.Pid);
        }

        internal int SetLock(object owner, int pid, short type, long start, long end, bool collectBlockers,
            out List<object>? blockers)
        {
            blockers = null;
            if (type == F_UNLCK && !_ids.ContainsKey(owner)) return 0;
            var request = new Record { Owner = Bind(owner), Pid = pid, Kind = type, Start = start, End = end };
            var result = fk_lock_set(this, in request);
            if (type == F_UNLCK || result < 0) ForgetIfIdle(owner, request.Owner);
            if (result < 0 && collectBlockers)
            {
                blockers = SnapshotBlockers(in request);
            }
            return result;
        }

        private unsafe List<object> SnapshotBlockers(in Record request)
        {
            var capacity = Count;
            Span<ulong> ids = capacity <= 128 ? stackalloc ulong[capacity] : new ulong[capacity];
            nuint count;
            fixed (ulong* output = ids) count = fk_lock_blockers(this, in request, output, (nuint)capacity);
            if (count > (nuint)capacity) throw new InvalidOperationException("Lock blockers changed under the domain gate.");
            var result = new List<object>((int)count);
            for (var i = 0; i < (int)count; i++) result.Add(_owners[ids[i]]);
            return result;
        }

        internal bool Release(object owner)
        {
            if (!_ids.TryGetValue(owner, out var id)) return false;
            var changed = fk_lock_release(this, id) != 0;
            ForgetIfIdle(owner, id);
            return changed;
        }

        internal int Flock(LinuxFile file, int op)
        {
            // Anonymous inode cleanup can issue LOCK_UN without a file
            // description. It has no flock owner to release in this domain.
            if (op == LinuxConstants.LOCK_UN && (file == null || !_ids.ContainsKey(file))) return 0;
            var id = Bind(file);
            var result = fk_lock_flock(this, id, op);
            if (op == LinuxConstants.LOCK_UN || result < 0) ForgetIfIdle(file, id);
            return result;
        }

        internal IEnumerable<RecordLockEntry> Records()
        {
            var count = Count;
            for (var i = 0; i < count; i++)
            {
                if (fk_lock_record(this, i, out var entry) < 0)
                    throw new InvalidOperationException("Record lock changed during checkpoint");
                yield return new RecordLockEntry(_owners[entry.Owner], entry.Pid,
                    entry.Start, entry.End, (short)entry.Kind);
            }
        }

        internal void CaptureFlocks(FileLockCheckpoint state, Func<LinuxFile, int> fileId)
        {
            foreach (var (id, owner) in _owners)
            {
                switch (fk_lock_flock_kind(this, id))
                {
                    case LinuxConstants.LOCK_SH: state.SharedFlockDescriptions.Add(fileId((LinuxFile)owner)); break;
                    case LinuxConstants.LOCK_EX: state.ExclusiveFlockDescription = fileId((LinuxFile)owner); break;
                }
            }
        }

        internal void Restore(List<RecordLockEntry> records, HashSet<LinuxFile> shared, LinuxFile? exclusive)
        {
            foreach (var entry in records)
            {
                var record = new Record { Owner = Bind(entry.OwnerKey), Pid = entry.Pid, Start = entry.Start,
                    End = entry.End, Kind = entry.Type };
                fk_lock_restore(this, in record);
            }
            foreach (var file in shared) Flock(file, LinuxConstants.LOCK_SH);
            if (exclusive != null) Flock(exclusive, LinuxConstants.LOCK_EX);
        }

        private const string Lib = NativeKernel.Library;
        [DllImport(Lib)] private static extern nint fk_lock_new();
        [DllImport(Lib)] private static extern void fk_lock_drop(nint state);
        [DllImport(Lib)] private static extern int fk_lock_count(NativeFileLocks state);
        [DllImport(Lib)] private static extern int fk_lock_record(NativeFileLocks state, int index, out Record entry);
        [DllImport(Lib)] private static extern void fk_lock_restore(NativeFileLocks state, in Record entry);
        [DllImport(Lib)] private static extern int fk_lock_conflict(NativeFileLocks state, in Record request,
            int from, out Record entry);
        [DllImport(Lib)] private static extern unsafe nuint fk_lock_blockers(NativeFileLocks state, in Record request, ulong* output, nuint capacity);
        [DllImport(Lib)] private static extern int fk_lock_set(NativeFileLocks state, in Record entry);
        [DllImport(Lib)] private static extern int fk_lock_release(NativeFileLocks state, ulong owner);
        [DllImport(Lib)] private static extern int fk_lock_held(NativeFileLocks state, ulong owner);
        [DllImport(Lib)] private static extern int fk_lock_flock_kind(NativeFileLocks state, ulong owner);
        [DllImport(Lib)] private static extern int fk_lock_flock(NativeFileLocks state, ulong owner, int operation);
    }
}
#endif
