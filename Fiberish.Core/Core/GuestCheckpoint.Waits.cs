using Fiberish.Syscalls;
using Fiberish.Native;
using Fiberish.VFS;

namespace Fiberish.Core;

public sealed class CheckpointParkedTask
{
    public int Tid { get; set; }
    public CheckpointWait Wait { get; set; } = new();
    public long? TimerDelay { get; set; }
    public int TimerOrder { get; set; } = -1;
}

internal static class GuestCheckpointWaits
{
    internal readonly record struct CaptureTime(long TimerTick, long RealtimeNs, long MonotonicNs)
    {
        internal static CaptureTime AtBoundary(KernelScheduler scheduler) =>
            new(scheduler.CheckpointTimerNow, SyscallManager.GetSleepClockNs(LinuxConstants.CLOCK_REALTIME), scheduler.GuestMonotonicNanoseconds);
    }
    internal static int ImageVersion(IReadOnlyList<CheckpointParkedTask> records) => records.Count == 0 ? 1 : 2;

    internal static bool MatchesImageVersion(int version, IReadOnlyList<CheckpointParkedTask>? records) =>
        records != null && version == ImageVersion(records);

    internal static List<CheckpointParkedTask> Capture(KernelScheduler scheduler, FiberTask[] tasks,
        FiberTask[] foreground, FiberTask[] normal, FileGraphCaptureContext graph, CaptureTime captureTime, bool allowMonotonic = false)
    {
        var queued = foreground.Concat(normal).ToHashSet(ReferenceEqualityComparer.Instance);
        var tasksById = tasks.ToDictionary(task => task.TID);
        var records = new List<CheckpointParkedTask>();
        var timers = new Dictionary<Timer, CheckpointParkedTask>(ReferenceEqualityComparer.Instance);
        var keys = new Dictionary<FutexKey, (FutexManager Manager, int Count)>();
        foreach (var task in tasks.Where(t => !queued.Contains(t)))
        {
            var wait = task.CaptureCheckpointWait(key =>
            {
                if (keys.TryGetValue(key, out var item)) keys[key] = (item.Manager, item.Count + 1);
                else keys.Add(key, (task.Process.Syscalls.Futex, 1));
                return CaptureKey(task, key, graph);
            }, out var timer);
            if (wait.Kind is "poll" or "unix-accept" or "netstack-accept" or "pipe-read" or "netlink-recvmsg" or "unix-recvmsg" or "unix-recvfrom" or "unix-read" or "inotify-read") graph.AllowPollWait(task);
            if (wait.RealtimeDeadlineNs != null) wait.RealtimeCapturedNs = captureTime.RealtimeNs;
            if (wait.MonotonicDeadlineNs is long monotonic && (!allowMonotonic || monotonic <= captureTime.MonotonicNs))
                throw new NotSupportedException("Absolute monotonic wait requires a saved guest clock epoch and a future deadline.");
            var record = new CheckpointParkedTask { Tid = task.TID, Wait = wait };
            records.Add(record);
            if (timer != null && !timers.TryAdd(timer, record))
                throw new CheckpointNotQuiescentException("Multiple waits share a timer.");
        }
        if (tasks.Select(t => t.Process.Syscalls.Futex).Distinct<FutexManager>(ReferenceEqualityComparer.Instance)
                .Any(manager => manager.CheckpointTotalWaiterCount != keys.Where(pair => ReferenceEquals(pair.Value.Manager, manager)).Sum(pair => pair.Value.Count)) ||
            keys.Any(pair => pair.Value.Manager.GetWaiterCount(pair.Key) != pair.Value.Count))
            throw new CheckpointNotQuiescentException("Futex queue contains an unsupported or changing waiter.");
        var epollGroups = records.Where(r => r.Wait.Kind == "epoll").GroupBy(r =>
        {
            var task = tasksById[r.Tid];
            return task.Process.Syscalls.GetFD(r.Wait.FileDescriptor, task)?.IoInode as EpollInode;
        }).ToArray();
        foreach (var group in epollGroups)
        {
            if (group.Key == null || group.Key.CheckpointWaiterCount != group.Count() ||
                !group.Select(r => r.Wait.Ordinal).Order().SequenceEqual(Enumerable.Range(0, group.Count())))
                throw new CheckpointNotQuiescentException("Epoll wait queue contains unsupported waiters.");
        }
        if (graph.CapturedEpolls.Any(epoll => epoll.CheckpointWaiterCount !=
                epollGroups.Where(group => ReferenceEquals(group.Key, epoll)).Sum(group => group.Count())))
            throw new CheckpointNotQuiescentException("Epoll wait queue contains excluded waiters.");
        var pipeGroups = records.Where(r => r.Wait.Kind == "pipe-read").GroupBy(r =>
        {
            var task = tasksById[r.Tid];
            return task.Process.Syscalls.GetFD(r.Wait.FileDescriptor, task)?.IoInode as PipeInode;
        }).ToArray();
        foreach (var group in pipeGroups)
        {
            if (group.Key == null || !graph.CapturedPipes.Contains(group.Key) ||
                group.Key.CheckpointReadWaiterCount != group.Count() ||
                !group.Select(r => r.Wait.Ordinal).Order().SequenceEqual(Enumerable.Range(0, group.Count())))
                throw new CheckpointNotQuiescentException("Pipe read queue contains unsupported waiters.");
        }
        if (graph.CapturedPipes.Any(pipe => pipe.CheckpointReadWaiterCount !=
                pipeGroups.Where(group => ReferenceEquals(group.Key, pipe)).Sum(group => group.Count())))
            throw new CheckpointNotQuiescentException("Pipe read queue contains excluded waiters.");
        var netlinkGroups = records.Where(r => r.Wait.Kind == "netlink-recvmsg").GroupBy(r =>
        {
            var task = tasksById[r.Tid];
            return task.Process.Syscalls.GetFD(r.Wait.FileDescriptor, task)?.IoInode as NetlinkSocketInode;
        }).ToArray();
        foreach (var group in netlinkGroups)
        {
            if (group.Key == null || !graph.CapturedNetlinks.Contains(group.Key) ||
                group.Key.CheckpointReceiveWaiterCount != group.Count() ||
                !group.Select(r => r.Wait.Ordinal).Order().SequenceEqual(Enumerable.Range(0, group.Count())))
                throw new CheckpointNotQuiescentException("Netlink receive queue contains unsupported waiters.");
        }
        if (graph.CapturedNetlinks.Any(socket => socket.CheckpointReceiveWaiterCount !=
                netlinkGroups.Where(group => ReferenceEquals(group.Key, socket)).Sum(group => group.Count())))
            throw new CheckpointNotQuiescentException("Netlink receive queue contains excluded waiters.");
        var netstackAcceptGroups = records.Where(r => r.Wait.Kind == "netstack-accept").GroupBy(r =>
        {
            var task = tasksById[r.Tid];
            return task.Process.Syscalls.GetFD(r.Wait.FileDescriptor, task)?.IoInode as NetstackSocketInode;
        }).ToArray();
        foreach (var group in netstackAcceptGroups)
        {
            if (group.Key == null || !graph.CapturedNetstackListeners.Contains(group.Key) ||
                group.Key.CheckpointAcceptWaiterCount != group.Count() ||
                !group.Select(r => r.Wait.Ordinal).Order().SequenceEqual(Enumerable.Range(0, group.Count())))
                throw new CheckpointNotQuiescentException("Netstack accept queue contains unsupported waiters.");
            group.Key.ValidateCheckpointAcceptWaiters();
        }
        if (graph.CapturedNetstackListeners.Any(socket => socket.CheckpointAcceptWaiterCount !=
                netstackAcceptGroups.Where(group => ReferenceEquals(group.Key, socket)).Sum(group => group.Count())))
            throw new CheckpointNotQuiescentException("Netstack accept queue contains excluded waiters.");
        var unixGroups = records.Where(r => r.Wait.Kind is "unix-recvmsg" or "unix-recvfrom" or "unix-read").GroupBy(r =>
        {
            var task = tasksById[r.Tid];
            return task.Process.Syscalls.GetFD(r.Wait.FileDescriptor, task)?.IoInode as UnixSocketInode;
        }).ToArray();
        foreach (var group in unixGroups)
        {
            if (group.Key == null || !graph.CapturedUnixSockets.Contains(group.Key) ||
                group.Key.CheckpointReceiveWaiterCount != group.Count() ||
                !group.Select(r => r.Wait.Ordinal).Order().SequenceEqual(Enumerable.Range(0, group.Count())))
                throw new CheckpointNotQuiescentException("Unix receive queue contains unsupported waiters.");
        }
        if (graph.CapturedUnixSockets.Any(socket => socket.CheckpointReceiveWaiterCount !=
                unixGroups.Where(group => ReferenceEquals(group.Key, socket)).Sum(group => group.Count())))
            throw new CheckpointNotQuiescentException("Unix receive queue contains excluded waiters.");
        var inotifyGroups = records.Where(r => r.Wait.Kind == "inotify-read").GroupBy(r =>
        {
            var task = tasksById[r.Tid];
            return task.Process.Syscalls.GetFD(r.Wait.FileDescriptor, task)?.IoInode as InotifyInode;
        }).ToArray();
        foreach (var group in inotifyGroups)
        {
            if (group.Key == null || !graph.CapturedInotifyDevices.Contains(group.Key) ||
                group.Key.CheckpointReadWaiterCount != group.Count() ||
                !group.Select(r => r.Wait.Ordinal).Order().SequenceEqual(Enumerable.Range(0, group.Count())))
                throw new CheckpointNotQuiescentException("Inotify read queue contains unsupported waiters.");
            group.Key.ValidateCheckpointReadQueue();
        }
        if (graph.CapturedInotifyDevices.Any(device => device.CheckpointReadWaiterCount !=
                inotifyGroups.Where(group => ReferenceEquals(group.Key, device)).Sum(group => group.Count())))
            throw new CheckpointNotQuiescentException("Inotify read queue contains excluded waiters.");
        var fileTimers = new Dictionary<Timer, TimerFdFileCheckpoint>(ReferenceEqualityComparer.Instance);
        foreach (var (inode, state) in graph.CapturedTimerFds)
        {
            if (state.MonotonicDeadlineMs is long absolute &&
                (!allowMonotonic || absolute <= captureTime.MonotonicNs / 1_000_000))
                throw new NotSupportedException("Absolute monotonic timerfd requires a saved guest clock epoch and a future deadline.");
            if (inode.CaptureCheckpointTimer(state, scheduler) is { } timer &&
                (!fileTimers.TryAdd(timer, state) || timers.ContainsKey(timer)))
                throw new CheckpointNotQuiescentException("Timerfd shares a timer with another object.");
        }
        var networkSockets = graph.CapturedNetstackListeners.Concat(graph.CapturedLossNetstackSockets)
            .Concat(graph.CapturedNetstackDatagrams).Distinct<NetstackSocketInode>(ReferenceEqualityComparer.Instance).ToArray();
        var pumpTimers = new List<Timer>();
        foreach (var group in networkSockets.GroupBy(socket => socket.CheckpointNamespace))
        {
            var timer = group.Key.CaptureCheckpointAcceptPump(scheduler,
                group.SelectMany(socket => socket.CheckpointGraphReadinessTargets).ToArray());
            if (timer != null) pumpTimers.Add(timer);
        }
        var ordered = scheduler.CaptureCheckpointTimers(timers.Keys.Concat(fileTimers.Keys).ToArray(), captureTime.TimerTick, pumpTimers);
        for (int i = 0; i < ordered.Count; i++)
        {
            var delay = ordered[i].ExpirationTick - captureTime.TimerTick;
            if (delay <= 0) throw new CheckpointNotQuiescentException("A checkpoint timer is due.");
            if (timers.TryGetValue(ordered[i], out var record))
            {
                record.TimerOrder = i;
                record.TimerDelay = delay;
            }
            else
            {
                var state = fileTimers[ordered[i]];
                state.TimerOrder = i;
                state.TimerDelay = delay;
            }
        }
        foreach (var (inode, state) in graph.CapturedTimerFds)
        {
            var timer = inode.CaptureCheckpointTimer(state, scheduler);
            if ((timer == null) != (state.TimerDelay == null) ||
                (timer != null && (!fileTimers.TryGetValue(timer, out var original) || !ReferenceEquals(state, original))))
                throw new CheckpointNotQuiescentException("Timerfd changed during capture.");
        }
        foreach (var group in networkSockets.GroupBy(socket => socket.CheckpointNamespace))
        {
            var timer = group.Key.CaptureCheckpointAcceptPump(scheduler,
                group.SelectMany(socket => socket.CheckpointGraphReadinessTargets).ToArray());
            if (timer != null && !pumpTimers.Contains(timer) || timer == null && pumpTimers.Count != 0)
                throw new CheckpointNotQuiescentException("Private network wait pump changed during capture.");
        }
        foreach (var record in records)
        {
            var task = tasksById[record.Tid];
            var again = task.CaptureCheckpointWait(key => CaptureKey(task, key, graph), out var timer);
            var first = record.Wait;
            if (again.Kind != first.Kind || again.Ordinal != first.Ordinal || again.Bitset != first.Bitset ||
                again.RealtimeDeadlineNs != first.RealtimeDeadlineNs || again.MonotonicDeadlineNs != first.MonotonicDeadlineNs || again.FileDescriptor != first.FileDescriptor || again.FileArgument != first.FileArgument || again.FileTimed != first.FileTimed ||
                !(again.FileData ?? []).SequenceEqual(first.FileData ?? []) ||
                !SameKey(again.FutexKey, first.FutexKey) ||
                (timer == null ? record.TimerDelay != null : !timers.TryGetValue(timer, out var owner) || !ReferenceEquals(owner, record)))
                throw new CheckpointNotQuiescentException("A wait changed during capture.");
        }
        graph.SetCapturedTasks(tasks);
        return records;
    }

    internal static FileGraphSnapshot FinishFileGraph(KernelScheduler scheduler, FiberTask[] foreground,
        FiberTask[] normal, FileGraphCaptureContext graph)
    {
        var snapshot = graph.Snapshot;
        var (checkedForeground, checkedNormal) = scheduler.CaptureCheckpointRunQueues();
        if (!foreground.SequenceEqual(checkedForeground) || !normal.SequenceEqual(checkedNormal))
            throw new CheckpointNotQuiescentException("Run queues changed during capture.");
        return snapshot;
    }

    private static bool SameKey(CheckpointFutexKey? a, CheckpointFutexKey? b) =>
        a == null ? b == null : b != null && a.Kind == b.Kind && a.IdentityId == b.IdentityId &&
            a.PageValue == b.PageValue && a.OffsetWithinPage == b.OffsetWithinPage;

    private static CheckpointFutexKey CaptureKey(FiberTask task, FutexKey key, FileGraphCaptureContext graph)
    {
        int id;
        string kind;
        if (key.Kind == FutexKeyKind.Private && ReferenceEquals(key.Identity, task.Process.Mem))
        { kind = "private"; id = task.PID; }
        else if (key.Kind == FutexKeyKind.SharedFile && key.Identity is Inode inode)
        {
            var file = task.Process.Mem.VMAs.Select(vma => vma.File)
                .FirstOrDefault(file => ReferenceEquals(file?.OpenedInode, inode));
            (kind, id) = graph.CaptureSharedFutexInode(inode, file);
        }
        else throw new NotSupportedException("Unsupported futex key identity.");
        return new CheckpointFutexKey { Kind = kind, IdentityId = id, PageValue = key.PageValue, OffsetWithinPage = key.OffsetWithinPage };
    }

    internal static void Validate(IReadOnlyList<CheckpointParkedTask>? records, IEnumerable<int> tids, IEnumerable<int> queue)
    {
        if (records == null || records.Any(r => r?.Wait == null)) throw new InvalidDataException("Invalid parked tasks.");
        var all = tids.ToArray(); var ready = queue.ToArray(); var parked = records.Select(r => r.Tid).ToArray();
        if (ready.Distinct().Count() != ready.Length || parked.Distinct().Count() != parked.Length ||
            ready.Intersect(parked).Any() || !ready.Concat(parked).ToHashSet().SetEquals(all))
            throw new InvalidDataException("Invalid task queues.");
        var timed = records.Where(r => r.TimerDelay != null).ToArray();
        if (records.Any(r => (r.Wait.RealtimeDeadlineNs == null) != (r.Wait.RealtimeCapturedNs == null) ||
            (r.Wait.RealtimeDeadlineNs != null && (r.Wait.Kind is not ("futex" or "sleep") || r.TimerDelay == null ||
                r.Wait.RealtimeDeadlineNs <= 0 || r.Wait.RealtimeCapturedNs <= 0))))
            throw new InvalidDataException("Invalid absolute wait deadline.");
        if (records.Any(r => r.Wait.MonotonicDeadlineNs != null &&
            (r.Wait.Kind is not ("futex" or "sleep") || r.TimerDelay == null || r.Wait.MonotonicDeadlineNs <= 0 ||
                r.Wait.RealtimeDeadlineNs != null)))
            throw new InvalidDataException("Invalid monotonic wait deadline.");
        if (records.Any(r => r.Wait.FileTimed && r.Wait.Kind is not ("epoll" or "poll" or "unix-accept" or "signal-wait")))
            throw new InvalidDataException("Invalid file wait timer marker.");
        if (records.Any(r => r.TimerDelay == null && (r.TimerOrder != -1 || r.Wait.Kind == "sleep" || r.Wait.FileTimed)) ||
            records.Any(r => r.TimerDelay != null && r.Wait.Kind is ("epoll" or "poll" or "unix-accept" or "signal-wait") && !r.Wait.FileTimed) ||
            timed.Any(r => r.TimerDelay <= 0 || r.TimerDelay > int.MaxValue || r.TimerOrder < 0) ||
            timed.Select(r => r.TimerOrder).Distinct().Count() != timed.Length)
            throw new InvalidDataException("Invalid wait timers.");
    }

    internal static void Restore(KernelScheduler scheduler, IReadOnlyList<CheckpointParkedTask> records,
        IReadOnlyDictionary<int, FiberTask> tasks, FileGraphRestoreContext graph, long? savedMonotonicNs = null)
    {
        if (records.Any(record => record.Wait.MonotonicDeadlineNs != null &&
            (savedMonotonicNs == null || savedMonotonicNs < 0 || record.Wait.MonotonicDeadlineNs <= savedMonotonicNs)))
            throw new InvalidDataException("Absolute monotonic wait has no valid guest clock epoch.");
        var bindings = new Dictionary<int, (Timer Timer, Action<Action> Bind)>();
        var fileTimers = graph.RestoredTimerFds.Where(item => item.State.TimerDelay != null).ToArray();
        if (fileTimers.Any(item => item.State.MonotonicDeadlineMs is long absolute &&
            (savedMonotonicNs == null || savedMonotonicNs < 0 || absolute <= savedMonotonicNs / 1_000_000)))
            throw new InvalidDataException("Absolute monotonic timerfd has no valid guest clock epoch.");
        var orders = records.Where(record => record.TimerDelay != null).Select(record => record.TimerOrder)
            .Concat(fileTimers.Select(item => item.State.TimerOrder)).Order().ToArray();
        if (!orders.SequenceEqual(Enumerable.Range(0, orders.Length)))
            throw new InvalidDataException("Invalid checkpoint timer ordering.");
        var restoredTimers = new List<Timer>();
        // The timer wheel is stopped during image loading, but the scheduler's
        // wall stopwatch is already running. Start restored delays at rearm.
        var timerBase = scheduler.CheckpointTimerNow;
        try
        {
            var timedWaits = records.Where(r => r.TimerDelay != null).ToDictionary(r => r.TimerOrder);
            var timedFiles = fileTimers.ToDictionary(item => item.State.TimerOrder);
            foreach (var order in orders)
            {
                if (timedFiles.TryGetValue(order, out var fileTimer))
                {
                    var delay = fileTimer.State.TimerDelay!.Value;
                    // Restored guest monotonic time starts at the captured epoch.
                    // Keep an absolute timerfd at least until its guest deadline
                    // when wheel ticks and sub-millisecond epochs round apart.
                    if (fileTimer.State.MonotonicDeadlineMs is long deadlineMs)
                    {
                        var remaining = deadlineMs - scheduler.GuestMonotonicMilliseconds;
                        if (remaining > delay) delay = remaining;
                    }
                    var timer = scheduler.RestoreCheckpointTimer(checked(timerBase + delay), fileTimer.Inode.CreateCheckpointTimerCallback());
                    restoredTimers.Add(timer);
                    fileTimer.Inode.RestoreCheckpointTimer(scheduler, timer, delay);
                    continue;
                }
                var record = timedWaits[order];
                Action? callback = null;
                var waitDelay = record.TimerDelay!.Value;
                if (record.Wait.RealtimeDeadlineNs is long absolute && record.Wait.RealtimeCapturedNs is long captured)
                {
                    var nowNs = SyscallManager.GetSleepClockNs(LinuxConstants.CLOCK_REALTIME);
                    var expiry = Math.Min(absolute, captured > long.MaxValue - waitDelay * 1_000_000L
                        ? long.MaxValue : captured + waitDelay * 1_000_000L);
                    var remaining = Math.Max(0L, expiry - nowNs);
                    waitDelay = Math.Max(1L, (remaining + 999_999L) / 1_000_000L);
                }
                var deadline = checked(timerBase + waitDelay);
                var waitTimer = scheduler.RestoreCheckpointTimer(deadline, () => callback?.Invoke());
                restoredTimers.Add(waitTimer);
                bindings.Add(record.Tid, (waitTimer, action => callback = action));
            }
            foreach (var record in records.OrderBy(r => r.Wait.Ordinal))
            {
                var task = tasks[record.Tid];
                FutexKey Resolve(CheckpointFutexKey key)
                {
                    if (key.OffsetWithinPage >= 4096 || (key.OffsetWithinPage & 3) != 0)
                        throw new InvalidDataException("Invalid futex offset.");
                    if (key.Kind == "private" && key.IdentityId == task.PID && (key.PageValue & 4095) == 0)
                        return FutexKey.Private(task.Process.Mem, key.PageValue, key.OffsetWithinPage);
                    if (key.Kind == "shared" && key.PageValue <= uint.MaxValue)
                        return FutexKey.SharedFile(graph.ResolveSharedFutexInode(key.IdentityId), (uint)key.PageValue, key.OffsetWithinPage);
                    if (key.Kind == "shared-file" && key.PageValue <= uint.MaxValue)
                        return FutexKey.SharedFile(graph.ResolveSharedFutexFile(key.IdentityId), (uint)key.PageValue, key.OffsetWithinPage);
                    throw new InvalidDataException("Invalid futex key.");
                }
                Func<Action, Timer>? bind = null;
                if (bindings.TryGetValue(record.Tid, out var binding))
                    bind = action => { binding.Bind(action); return binding.Timer; };
                task.RestoreCheckpointWait(record.Wait, Resolve, bind);
            }
        }
        catch
        {
            scheduler.RemoveCheckpointTimers(restoredTimers);
            throw;
        }
    }
}
