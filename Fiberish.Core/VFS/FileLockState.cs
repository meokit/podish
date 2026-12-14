using Fiberish.Core;
using Fiberish.Native;
using Fiberish.Memory;

namespace Fiberish.VFS;

public readonly record struct RecordLockQueryResult(
    bool HasConflict,
    short Type,
    long Start,
    long Length,
    int Pid);

public sealed class FileLockCheckpoint
{
    public List<FileRecordLockCheckpoint> Records { get; set; } = [];
    public List<int> SharedFlockDescriptions { get; set; } = [];
    public int? ExclusiveFlockDescription { get; set; }
}

public sealed class FileRecordLockCheckpoint
{
    public string OwnerKind { get; set; } = "";
    public int OwnerId { get; set; }
    public int Pid { get; set; }
    public long Start { get; set; }
    public long End { get; set; }
    public short Type { get; set; }
}

public sealed partial class FileLockState
{
    public const short F_RDLCK = 0;
    public const short F_WRLCK = 1;
    public const short F_UNLCK = 2;

    private static readonly Lock WaitGraphGate = new();
#if !FIBER_NATIVE_KERNEL
    private static readonly Dictionary<object, HashSet<object>> BlockedOnOwners = new(ReferenceEqualityComparer.Instance);
#endif

    private readonly Lock _gate = new();
#if FIBER_NATIVE_KERNEL
    private readonly NativeFileLocks _locks = new();
#else
    private readonly List<RecordLockEntry> _recordLocks = [];
    private readonly HashSet<LinuxFile> _flockShared = new(ReferenceEqualityComparer.Instance);
    private LinuxFile? _flockExclusive;
    private int _flockType; // 0 = none, 1 = SH, 2 = EX
#endif
    private readonly List<LockWaiter> _flockWaiters = [];
    private readonly List<LockWaiter> _recordWaiters = [];

    internal bool HasSnapshotUnsupportedState()
    {
        lock (_gate)
#if FIBER_NATIVE_KERNEL
            return !_locks.IsEmpty || _recordWaiters.Count != 0 || _flockWaiters.Count != 0;
#else
            return _recordLocks.Count != 0 || _flockShared.Count != 0 || _flockExclusive != null ||
                   _recordWaiters.Count != 0 || _flockWaiters.Count != 0;
#endif
    }

    /// <summary>Callbacks identify owners in the complete checkpoint graph and must reject
    /// process or description owners that cannot be tied to this lock's inode.</summary>
    internal FileLockCheckpoint CaptureCheckpoint(Func<Process, int> processId, Func<LinuxFile, int> fileId)
    {
        ArgumentNullException.ThrowIfNull(processId);
        ArgumentNullException.ThrowIfNull(fileId);
        lock (_gate)
        {
            if (_recordWaiters.Count != 0 || _flockWaiters.Count != 0)
                throw new NotSupportedException("Blocked or waking file lockers cannot be checkpointed.");
#if FIBER_NATIVE_KERNEL
            if (_locks.Count > 4096)
#else
            if (_recordLocks.Count > 4096 || _flockShared.Count > 65536 ||
                (_flockType == 0 && (_flockExclusive != null || _flockShared.Count != 0)) ||
                (_flockType == 1 && (_flockExclusive != null || _flockShared.Count == 0)) ||
                (_flockType == 2 && (_flockExclusive == null || _flockShared.Count != 0)) || _flockType is < 0 or > 2)
#endif
                throw new NotSupportedException("Unsupported file lock state.");
            var state = new FileLockCheckpoint();
#if FIBER_NATIVE_KERNEL
            foreach (var entry in _locks.Records())
#else
            foreach (var entry in _recordLocks)
#endif
            {
                var (kind, id) = entry.OwnerKey switch
                {
                    Process process when entry.Pid == process.TGID => ("posix", processId(process)),
                    LinuxFile file when entry.Pid == -1 => ("ofd", fileId(file)),
                    _ => throw new NotSupportedException("Unsupported record lock owner.")
                };
                state.Records.Add(new FileRecordLockCheckpoint { OwnerKind = kind, OwnerId = id, Pid = entry.Pid,
                    Start = entry.Start, End = entry.End, Type = entry.Type });
            }
#if FIBER_NATIVE_KERNEL
            _locks.CaptureFlocks(state, fileId);
            if (state.SharedFlockDescriptions.Count > 65536)
                throw new NotSupportedException("Unsupported file lock state.");
#else
            foreach (var file in _flockShared) state.SharedFlockDescriptions.Add(fileId(file));
            if (_flockExclusive != null) state.ExclusiveFlockDescription = fileId(_flockExclusive);
#endif
            ValidateCheckpoint(state);
            return state;
        }
    }

    internal static void ValidateCheckpoint(FileLockCheckpoint? state)
    {
        if (state?.Records == null || state.SharedFlockDescriptions == null || state.Records.Count > 4096 ||
            state.SharedFlockDescriptions.Count > 65536 ||
            (state.ExclusiveFlockDescription != null && state.SharedFlockDescriptions.Count != 0) ||
            (state.ExclusiveFlockDescription is int exclusive && exclusive < 0) ||
            state.SharedFlockDescriptions.Any(id => id < 0) ||
            state.SharedFlockDescriptions.Distinct().Count() != state.SharedFlockDescriptions.Count)
            throw new InvalidDataException("Invalid flock checkpoint.");
        for (var i = 0; i < state.Records.Count; i++)
        {
            var entry = state.Records[i];
            if (entry == null || entry.OwnerId < 0 || entry.Start < 0 || entry.End < entry.Start ||
                entry.Type is not (F_RDLCK or F_WRLCK) ||
                (entry.OwnerKind == "posix" ? entry.OwnerId <= 0 || entry.Pid != entry.OwnerId :
                    entry.OwnerKind != "ofd" || entry.Pid != -1))
                throw new InvalidDataException("Invalid record lock checkpoint.");
            for (var j = 0; j < i; j++)
            {
                var other = state.Records[j];
                if (entry.Start > other.End || other.Start > entry.End) continue;
                var sameOwner = entry.OwnerKind == other.OwnerKind && entry.OwnerId == other.OwnerId;
                if (sameOwner || entry.Type == F_WRLCK || other.Type == F_WRLCK)
                    throw new InvalidDataException("Overlapping conflicting record locks.");
            }
        }
    }

    /// <summary>The resolvers must return only owners belonging to this exact restored inode;
    /// process owners must retain an eligible description so ordinary close releases their locks.</summary>
    internal void RestoreCheckpoint(FileLockCheckpoint state, Func<int, Process?> process, Func<int, LinuxFile?> file)
    {
        ArgumentNullException.ThrowIfNull(process);
        ArgumentNullException.ThrowIfNull(file);
        ValidateCheckpoint(state);
        var descriptionIds = new Dictionary<LinuxFile, int>(ReferenceEqualityComparer.Instance);
        var descriptions = new Dictionary<int, LinuxFile>();
        LinuxFile ResolveDescription(int id)
        {
            var value = file(id);
            if (value == null || value.IsClosed ||
                (descriptions.TryGetValue(id, out var sameId) && !ReferenceEquals(value, sameId)) ||
                (descriptionIds.TryGetValue(value, out var sameFile) && sameFile != id))
                throw new InvalidDataException("Invalid lock description identity.");
            descriptions[id] = value;
            descriptionIds[value] = id;
            return value;
        }
        var records = new List<RecordLockEntry>(state.Records.Count);
        foreach (var saved in state.Records)
        {
            object owner;
            if (saved.OwnerKind == "posix")
            {
                var restored = process(saved.OwnerId);
                if (restored == null || restored.TGID != saved.Pid)
                    throw new InvalidDataException("Missing POSIX lock owner.");
                owner = restored;
            }
            else
            {
                owner = ResolveDescription(saved.OwnerId);
            }
            records.Add(new RecordLockEntry(owner, saved.Pid, saved.Start, saved.End, saved.Type));
        }
        var shared = new HashSet<LinuxFile>(ReferenceEqualityComparer.Instance);
        foreach (var id in state.SharedFlockDescriptions)
        {
            var restored = ResolveDescription(id);
            if (!shared.Add(restored))
                throw new InvalidDataException("Invalid shared flock owner.");
        }
        LinuxFile? exclusive = null;
        if (state.ExclusiveFlockDescription is int description)
        {
            exclusive = ResolveDescription(description);
        }
        lock (_gate)
        {
#if FIBER_NATIVE_KERNEL
            if (!_locks.IsEmpty || _recordWaiters.Count != 0 || _flockWaiters.Count != 0)
                throw new InvalidDataException("Cannot restore file locks into a nonempty lock domain.");
            _locks.Restore(records, shared, exclusive);
#else
            if (_recordLocks.Count != 0 || _flockType != 0 || _flockShared.Count != 0 || _flockExclusive != null ||
                _recordWaiters.Count != 0 || _flockWaiters.Count != 0)
                throw new InvalidDataException("Cannot restore file locks into a nonempty lock domain.");
            _recordLocks.AddRange(records);
            foreach (var owner in shared) _flockShared.Add(owner);
            _flockExclusive = exclusive;
            _flockType = exclusive != null ? 2 : shared.Count != 0 ? 1 : 0;
#endif
        }
    }

    public async ValueTask<int> FlockAsync(LinuxFile linuxFile, FiberTask? task, int operation)
    {
        var nonBlock = (operation & LinuxConstants.LOCK_NB) != 0;
#if FIBER_NATIVE_KERNEL
        var op = Fiberish.Syscalls.NativeFdPolicy.FlockOp(operation);
        if (op < 0) return op;
#else
        var op = operation & ~LinuxConstants.LOCK_NB;
        if (op != LinuxConstants.LOCK_SH && op != LinuxConstants.LOCK_EX && op != LinuxConstants.LOCK_UN)
            return -(int)Errno.EINVAL;
#endif

        while (true)
        {
            LockWaiter? waiter = null;
            LockWaiter[]? toWake = null;
            var returnImmediate = false;

            lock (_gate)
            {
#if FIBER_NATIVE_KERNEL
                var result = _locks.Flock(linuxFile, op);
                if (result < 0)
                {
                    if (nonBlock || task == null) return -(int)Errno.EAGAIN;
                    waiter = new LockWaiter(task.CommonKernel);
                    _flockWaiters.Add(waiter);
                }
                else
                {
                    if (result > 0) toWake = [.. _flockWaiters];
                    returnImmediate = true;
                }
#else
                if (op == LinuxConstants.LOCK_UN)
                {
                    if (ReleaseFlockLocked(linuxFile))
                    {
                        toWake = [.. _flockWaiters];
                    }
                    returnImmediate = true;
                }
                else
                {
                    var canAcquire = op == LinuxConstants.LOCK_SH
                        ? _flockExclusive == null || ReferenceEquals(_flockExclusive, linuxFile)
                        : _flockType == 0 ||
                          ReferenceEquals(_flockExclusive, linuxFile) ||
                          (_flockShared.Count == 1 && _flockShared.Contains(linuxFile) && _flockExclusive == null);

                    if (canAcquire)
                    {
                        var downgraded = ReferenceEquals(_flockExclusive, linuxFile) && op == LinuxConstants.LOCK_SH;
                        if (op == LinuxConstants.LOCK_SH)
                        {
                            if (ReferenceEquals(_flockExclusive, linuxFile))
                                _flockExclusive = null;
                            _flockShared.Add(linuxFile);
                            _flockType = 1;
                        }
                        else
                        {
                            _flockShared.Remove(linuxFile);
                            _flockExclusive = linuxFile;
                            _flockType = 2;
                        }

                        if (downgraded)
                        {
                            toWake = [.. _flockWaiters];
                        }
                        returnImmediate = true;
                    }
                    else
                    {
                        if (nonBlock || task == null)
                            return -(int)Errno.EAGAIN;

                        waiter = new LockWaiter(task.CommonKernel);
                        _flockWaiters.Add(waiter);
                    }
                }
#endif
            }

            if (returnImmediate)
            {
                SignalWaiters(toWake);
                return 0;
            }

            try
            {
                if (await waiter!.Queue.WaitInterruptiblyAsync(task!) == AwaitResult.Interrupted)
                    return -(int)Errno.ERESTARTSYS;
            }
            finally
            {
                lock (_gate) _flockWaiters.Remove(waiter!);
            }
        }
    }

    public RecordLockQueryResult GetLock(object ownerKey, short type, long start, long end)
    {
        lock (_gate)
        {
#if FIBER_NATIVE_KERNEL
            return _locks.GetLock(ownerKey, type, start, end);
#else
            foreach (var entry in _recordLocks)
            {
                if (Conflicts(ownerKey, type, start, end, entry))
                {
                    var len = entry.End == long.MaxValue ? 0 : entry.End - entry.Start + 1;
                    return new RecordLockQueryResult(true, entry.Type, entry.Start, len, entry.Pid);
                }
            }

            return default;
#endif
        }
    }

    public async ValueTask<int> SetLockAsync(object ownerKey, int pid, short type, long start, long end,
        bool blocking, FiberTask? task)
    {
        while (true)
        {
            LockWaiter? waiter = null;
            LockWaiter[]? toWake = null;
            List<object>? blockingOwners = null;
            var returnImmediate = false;

            lock (_gate)
            {
#if FIBER_NATIVE_KERNEL
                var result = _locks.SetLock(ownerKey, pid, type, start, end, blocking && task != null,
                    out blockingOwners);
                if (result < 0)
                {
                    if (blockingOwners == null || task == null) return -(int)Errno.EAGAIN;
                    if (!TryRegisterWaitEdge(task!.Process.Mem.MemoryContext, ownerKey, blockingOwners)) return -(int)Errno.EDEADLK;
                    waiter = new LockWaiter(task.CommonKernel);
                    _recordWaiters.Add(waiter);
                }
                else
                {
                    if (result > 0) toWake = [.. _recordWaiters];
                    returnImmediate = true;
                }
#else
                if (type == F_UNLCK)
                {
                    if (RemoveOwnerRangeLocked(ownerKey, start, end))
                    {
                        toWake = [.. _recordWaiters];
                    }
                    returnImmediate = true;
                }
                else
                {
                    for (var i = 0; i < _recordLocks.Count; i++)
                    {
                        var entry = _recordLocks[i];
                        if (!Conflicts(ownerKey, type, start, end, entry))
                            continue;

                        if (!blocking || task == null)
                            return -(int)Errno.EAGAIN;

                        blockingOwners ??= [];
                        if (!blockingOwners.Contains(entry.OwnerKey))
                            blockingOwners.Add(entry.OwnerKey);
                    }

                    if (blockingOwners == null)
                    {
                        if (PlaceOwnerLockLocked(ownerKey, pid, type, start, end))
                        {
                            toWake = [.. _recordWaiters];
                        }
                        returnImmediate = true;
                    }
                    else
                    {
                        if (!TryRegisterWaitEdge(task!.Process.Mem.MemoryContext, ownerKey, blockingOwners))
                            return -(int)Errno.EDEADLK;

                        waiter = new LockWaiter(task!.CommonKernel);
                        _recordWaiters.Add(waiter);
                    }
                }
#endif
            }

            if (returnImmediate)
            {
                SignalWaiters(toWake);
                return 0;
            }

            try
            {
                if (await waiter!.Queue.WaitInterruptiblyAsync(task!) == AwaitResult.Interrupted)
                    return -(int)Errno.ERESTARTSYS;
            }
            finally
            {
                lock (_gate) _recordWaiters.Remove(waiter!);
                ClearWaitEdges(task!.Process.Mem.MemoryContext, ownerKey);
            }
        }
    }

    public void ReleasePosixLocks(object ownerKey)
    {
        LockWaiter[]? toWake = null;
        lock (_gate)
        {
            if (RemoveAllOwnerLocksLocked(ownerKey))
            {
                toWake = [.. _recordWaiters];
            }
        }
        SignalWaiters(toWake);
    }

    public void ReleaseFileDescriptorLocks(LinuxFile file)
    {
        LockWaiter[]? flockWaiters = null;
        LockWaiter[]? recordWaiters = null;
        lock (_gate)
        {
            if (ReleaseFlockLocked(file))
            {
                flockWaiters = [.. _flockWaiters];
            }
            if (RemoveAllOwnerLocksLocked(file))
            {
                recordWaiters = [.. _recordWaiters];
            }
        }
        SignalWaiters(flockWaiters);
        SignalWaiters(recordWaiters);
    }

    private static void SignalWaiters(LockWaiter[]? waiters)
    {
        if (waiters == null) return;
        foreach (var waiter in waiters)
            if (waiter.Scheduler.IsSchedulerThread)
                waiter.Queue.Signal();
            else
                waiter.Scheduler.Schedule(waiter.Queue.Signal);
    }

    private sealed class LockWaiter(KernelScheduler scheduler)
    {
        public KernelScheduler Scheduler { get; } = scheduler;
        public AsyncWaitQueue Queue { get; } = new(scheduler);
    }

#if FIBER_NATIVE_KERNEL
    private bool ReleaseFlockLocked(LinuxFile file) => _locks.Flock(file, LinuxConstants.LOCK_UN) > 0;
    private bool RemoveAllOwnerLocksLocked(object ownerKey) => _locks.Release(ownerKey);
#else
    private bool ReleaseFlockLocked(LinuxFile file)
    {
        var changed = false;
        if (ReferenceEquals(_flockExclusive, file))
        {
            _flockExclusive = null;
            changed = true;
        }

        if (_flockShared.Remove(file))
            changed = true;

        if (_flockExclusive == null && _flockShared.Count == 0)
            _flockType = 0;

        return changed;
    }

    private static bool Conflicts(object ownerKey, short type, long start, long end, in RecordLockEntry existing)
    {
        if (ReferenceEquals(ownerKey, existing.OwnerKey))
            return false;
        if (start > existing.End || existing.Start > end)
            return false;
        return type == F_WRLCK || existing.Type == F_WRLCK;
    }

    private bool RemoveAllOwnerLocksLocked(object ownerKey)
    {
        var removed = false;
        for (var i = _recordLocks.Count - 1; i >= 0; i--)
        {
            if (ReferenceEquals(_recordLocks[i].OwnerKey, ownerKey))
            {
                _recordLocks.RemoveAt(i);
                removed = true;
            }
        }

        return removed;
    }

    private bool RemoveOwnerRangeLocked(object ownerKey, long start, long end)
    {
        var changed = false;
        for (var i = _recordLocks.Count - 1; i >= 0; i--)
        {
            var entry = _recordLocks[i];
            if (!ReferenceEquals(entry.OwnerKey, ownerKey))
                continue;
            if (start > entry.End || entry.Start > end)
                continue;

            changed = true;
            _recordLocks.RemoveAt(i);

            if (entry.Start < start)
                _recordLocks.Add(entry with { End = start - 1 });
            if (entry.End > end)
                _recordLocks.Add(entry with { Start = end + 1 });
        }

        return changed;
    }

    private bool PlaceOwnerLockLocked(object ownerKey, int pid, short type, long start, long end)
    {
        var downgraded = false;
        for (var i = _recordLocks.Count - 1; i >= 0; i--)
        {
            var entry = _recordLocks[i];
            if (!ReferenceEquals(entry.OwnerKey, ownerKey))
                continue;
            if (start > entry.End || entry.Start > end)
                continue;

            if (entry.Type == F_WRLCK && type == F_RDLCK)
                downgraded = true;

            _recordLocks.RemoveAt(i);
            if (entry.Start < start)
                _recordLocks.Add(entry with { End = start - 1 });
            if (entry.End > end)
                _recordLocks.Add(entry with { Start = end + 1 });
        }

        var mergedStart = start;
        var mergedEnd = end;
        for (var i = _recordLocks.Count - 1; i >= 0; i--)
        {
            var entry = _recordLocks[i];
            if (!ReferenceEquals(entry.OwnerKey, ownerKey) || entry.Type != type)
                continue;

            var touchesLeft = entry.End != long.MaxValue && entry.End + 1 == mergedStart;
            var touchesRight = mergedEnd != long.MaxValue && mergedEnd + 1 == entry.Start;
            if (!touchesLeft && !touchesRight)
                continue;

            mergedStart = Math.Min(mergedStart, entry.Start);
            mergedEnd = Math.Max(mergedEnd, entry.End);
            _recordLocks.RemoveAt(i);
        }

        _recordLocks.Add(new RecordLockEntry(ownerKey, pid, mergedStart, mergedEnd, type));
        return downgraded;
    }

#endif
    private static bool TryRegisterWaitEdge(MemoryRuntimeContext runtime, object waiterOwner, List<object> blockers)
    {
        lock (WaitGraphGate)
        {
#if FIBER_NATIVE_KERNEL
            return NativeFileWaitGraph.For(runtime).Register(waiterOwner, blockers);
#else
            var visited = new HashSet<object>(ReferenceEqualityComparer.Instance);
            var stack = new Stack<object>();
            for (var i = 0; i < blockers.Count; i++)
            {
                var b = blockers[i];
                if (ReferenceEquals(b, waiterOwner))
                    return false;
                stack.Push(b);
            }

            while (stack.Count > 0)
            {
                var cur = stack.Pop();
                if (!visited.Add(cur))
                    continue;
                if (BlockedOnOwners.TryGetValue(cur, out var nextSet))
                {
                    foreach (var next in nextSet)
                    {
                        if (ReferenceEquals(next, waiterOwner))
                            return false;
                        if (!visited.Contains(next))
                            stack.Push(next);
                    }
                }
            }

            if (!BlockedOnOwners.TryGetValue(waiterOwner, out var set))
            {
                set = new HashSet<object>(ReferenceEqualityComparer.Instance);
                BlockedOnOwners[waiterOwner] = set;
            }
            else
            {
                set.Clear();
            }

            for (var i = 0; i < blockers.Count; i++)
                set.Add(blockers[i]);

            return true;
#endif
        }
    }

    private static void ClearWaitEdges(MemoryRuntimeContext runtime, object waiterOwner)
    {
        lock (WaitGraphGate)
        {
#if FIBER_NATIVE_KERNEL
            NativeFileWaitGraph.For(runtime).Clear(waiterOwner);
#else
            BlockedOnOwners.Remove(waiterOwner);
#endif
        }
    }

    private readonly record struct RecordLockEntry(object OwnerKey, int Pid, long Start, long End, short Type);
}
