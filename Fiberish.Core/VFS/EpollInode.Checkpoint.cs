using Fiberish.Syscalls;
using Fiberish.Core;
using Fiberish.Native;

namespace Fiberish.VFS;

internal sealed class EpollCheckpoint
{
    public List<EpollWatchCheckpoint> Watches { get; set; } = [];
    public List<int> Ready { get; set; } = [];
    public List<int> DeferredEdgeRearms { get; set; } = [];
}

internal sealed class EpollWatchCheckpoint
{
    public int Fd { get; set; }
    public int Description { get; set; }
    public uint Events { get; set; }
    public ulong Data { get; set; }
    public short LastObservedEvents { get; set; }
    public bool NeedsEdgeRearm { get; set; }
    public bool IsEdgeArmed { get; set; }
    public bool OneShotDisarmed { get; set; }
    public int? SignalTaskTid { get; set; }
}

public partial class EpollInode
{
    internal void ValidateCheckpointSignalTasks(IReadOnlySet<FiberTask> tasks)
    {
        foreach (var item in _watches.Values)
            if (item.SignalTask != null && !tasks.Contains(item.SignalTask))
                throw new NotSupportedException("Signalfd epoll watch references a task outside the checkpoint.");
    }

    internal void ValidateCheckpointListeners()
    {
        if (_waitQueue.HasCheckpointWaiters)
            throw new NotSupportedException("Epoll has unsupported readiness listeners.");
    }

    internal EpollCheckpoint CaptureCheckpoint(Func<LinuxFile, int> capture)
    {
        AssertSchedulerThread();
        if (_released != 0 || _blockedWaiters.Any(waiter => waiter is not CheckpointWaitRegistration))
            throw new NotSupportedException("An epoll checkpoint cannot include active epoll waiters.");
        var result = new EpollCheckpoint();
        var indices = new Dictionary<EpollItem, int>();
        foreach (var item in _watches.Values)
        {
            if (!IsWatchActive(item) || (item.File.IoInode is SignalFdInode) != (item.SignalTask != null))
                throw new NotSupportedException("Unsupported epoll watch checkpoint state.");
            indices.Add(item, result.Watches.Count);
            result.Watches.Add(new EpollWatchCheckpoint
            {
                Fd = item.Fd, Description = capture(item.File), Events = item.Events, Data = item.Data,
                LastObservedEvents = item.LastObservedEvents, NeedsEdgeRearm = item.NeedsEdgeRearm,
                IsEdgeArmed = item.IsEdgeArmed, OneShotDisarmed = item.OneShotDisarmed, SignalTaskTid = item.SignalTask?.TID
            });
        }
        foreach (var item in _readyList) result.Ready.Add(indices[item]);
        foreach (var item in _deferredEdgeRearms)
            if (item.IsDeferredEdgeRearmQueued && indices.TryGetValue(item, out var index))
                result.DeferredEdgeRearms.Add(index);
        return result;
    }

    internal void RestoreCheckpoint(EpollCheckpoint state, Func<int, LinuxFile> resolve, Func<int, FiberTask?>? resolveTask = null)
    {
        AssertSchedulerThread();
        if (state?.Watches == null || state.Ready == null || state.DeferredEdgeRearms == null ||
            state.Watches.Count > 65536 || _watches.Count != 0 || _released != 0)
            throw new InvalidDataException("Invalid epoll checkpoint.");
        try
        {
        var items = new List<EpollItem>(state.Watches.Count);
        var keys = new HashSet<(int, LinuxFile)>();
        foreach (var watch in state.Watches)
        {
            if (watch == null || watch.Fd < 0 || watch.Description < 0 ||
                (watch.NeedsEdgeRearm && watch.IsEdgeArmed) ||
                ((watch.NeedsEdgeRearm || watch.IsEdgeArmed) && (watch.Events & LinuxConstants.EPOLLET) == 0) ||
                (watch.OneShotDisarmed && ((watch.Events & LinuxConstants.EPOLLONESHOT) == 0 || (watch.Events & 0xffff) != 0)))
                throw new InvalidDataException("Invalid epoll watch.");
            var events = watch.Events;
            if (SyscallManager.ValidateAndNormalizeEpollCtlEvents(ref events) != 0 || events != watch.Events)
                throw new InvalidDataException("Invalid epoll event mask.");
            var file = resolve(watch.Description);
            FiberTask? signalTask = null;
            if (watch.SignalTaskTid is int tid && (tid <= 0 || (signalTask = resolveTask?.Invoke(tid)) == null))
                throw new InvalidDataException("Missing signalfd watch task.");
            if (file == null || file.IsClosed || (file.IoInode is SignalFdInode) != (signalTask != null) ||
                !SyscallManager.IsEpollSupportedInode(file.IoInode) || !keys.Add((watch.Fd, file)) ||
                Ctl(signalTask, LinuxConstants.EPOLL_CTL_ADD, watch.Fd, file, watch.Events, watch.Data) != 0)
                throw new InvalidDataException("Invalid epoll watch target.");
            var item = _watches[(watch.Fd, file)];
            item.WaitRegistration?.Dispose();
            item.WaitRegistration = null;
#if FIBER_NATIVE_KERNEL
            _native.Restore(item, watch.LastObservedEvents, watch.OneShotDisarmed);
#else
            item.IsReady = false;
            item.LastObservedEvents = watch.LastObservedEvents;
            item.OneShotDisarmed = watch.OneShotDisarmed;
#endif
            item.NeedsEdgeRearm = watch.NeedsEdgeRearm;
            item.IsEdgeArmed = false;
            items.Add(item);
        }
        _readyList.Clear();
        _waitQueue.Reset();
        var ready = new HashSet<int>();
        foreach (var index in state.Ready)
        {
            if (index < 0 || index >= items.Count || !ready.Add(index) || items[index].OneShotDisarmed)
                throw new InvalidDataException("Invalid epoll ready queue.");
#if !FIBER_NATIVE_KERNEL
            items[index].IsReady = true;
#endif
            _readyList.Add(items[index]);
        }
        var deferred = new HashSet<int>();
        foreach (var index in state.DeferredEdgeRearms)
        {
            if (index < 0 || index >= items.Count || !deferred.Add(index) || !items[index].NeedsEdgeRearm || ready.Contains(index))
                throw new InvalidDataException("Invalid epoll deferred queue.");
            EnqueueDeferredEdgeRearm(items[index]);
        }
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            var watch = state.Watches[i];
            if (item.NeedsEdgeRearm && !deferred.Contains(i))
                throw new InvalidDataException("Missing epoll deferred rearm.");
            if (watch.IsEdgeArmed)
            {
                if (ready.Contains(i) || watch.OneShotDisarmed) throw new InvalidDataException("Invalid armed epoll watch.");
                RearmEdgeTriggeredItem(item);
                if (!item.IsEdgeArmed) throw new InvalidDataException("Cannot restore epoll edge registration.");
                if (item.File.IoInode is NetstackSocketInode { IsCheckpointLossReady: true })
                {
                    var current = (short)(PollWatch(item, (short)(item.Events & 0xffff)) & item.Mask);
#if FIBER_NATIVE_KERNEL
                    if (_native.Observe(item, current, risingOnly: true))
#else
                    var rising = (short)(current & ~item.LastObservedEvents);
                    item.LastObservedEvents = current;
                    if (rising != 0)
#endif
                    {
                        item.WaitRegistration?.Dispose();
                        item.WaitRegistration = null;
                        item.IsEdgeArmed = false;
                        NotifyReady(item);
                    }
                }
            }
            else if (!item.IsReady && !item.NeedsEdgeRearm && !item.OneShotDisarmed && !item.PersistentNotifications)
            {
                CheckAndRegister(item);
                // The source may have become ready during restore; keep its new event.
            }
        }
        if (_readyList.Count != 0) _waitQueue.Signal();
        }
        catch
        {
            foreach (var item in _watches.Values.ToArray()) RemoveWatch(item);
            _deferredEdgeRearms.Clear();
            throw;
        }
    }
}
