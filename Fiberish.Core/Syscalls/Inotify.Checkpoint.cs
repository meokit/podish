using System.Buffers.Binary;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.VFS;

namespace Fiberish.Syscalls;

public sealed class InotifyCheckpoint
{
    public int OwnerUid { get; set; }
    public int NextWatchDescriptor { get; set; }
    public int MaxQueuedEvents { get; set; }
    public List<InotifyWatchCheckpoint> Watches { get; set; } = [];
    public List<byte[]> Events { get; set; } = [];
}

public sealed class InotifyWatchCheckpoint
{
    public int Descriptor { get; set; }
    public uint Mask { get; set; }
    public bool IsDirectory { get; set; }
    public CheckpointMountedInode? Target { get; set; }
    public OverlayCheckpointDirectoryIdentity? OverlayDirectory { get; set; }
}

internal sealed class InotifyWatchTarget
{
    internal CheckpointMountedInode? Mounted { get; init; }
    internal OverlayCheckpointDirectoryIdentity? OverlayDirectory { get; init; }
}

public sealed partial class InotifyInode
{
    internal bool CanStartCheckpointRead { get { lock (_lock) return _pendingEvents.Count == 0; } }
    internal int CheckpointReadWaiterCount { get { lock (_lock) return _waiters.Count(w => w.DirectRead); } }
    internal void ValidateCheckpointReadQueue()
    {
        lock (_lock)
            if (_waiters.Any(w => !w.DirectRead || w.PollTask == null))
                throw new NotSupportedException("Mixed inotify read waiters cannot be checkpointed.");
    }
    internal int CheckpointReadOrdinal(FiberTask task)
    {
        lock (_lock)
        {
            ValidateCheckpointReadQueue();
            var index = _waiters.FindIndex(w => ReferenceEquals(w.PollTask, task));
            if (index < 0 || _waiters.Count(w => ReferenceEquals(w.PollTask, task)) != 1)
                throw new CheckpointNotQuiescentException("Inotify read waiter is not uniquely registered.");
            return index;
        }
    }
    internal IDisposable RegisterCheckpointRead(LinuxFile file, FiberTask task, Action ready)
    {
        using var scope = EpollCheckpointRegistrations.PipeReadScope(task);
        return RegisterWaitHandle(file, ready, LinuxConstants.POLLIN)
            ?? throw new InvalidOperationException("Cannot register inotify read wait.");
    }
    internal static OverlayCheckpointDirectoryIdentity CaptureOverlayDirectoryWatch(OverlayCheckpoint checkpoint,
        OverlayInode inode, Dentry entry, Mount mount, byte[] guestPath, Func<byte[], PathLocation> resolve)
    {
        if (inode.SuperBlock is not OverlaySuperBlock overlay || !ReferenceEquals(mount.SB, overlay) ||
            inode.Type != InodeType.Directory || entry.IsUnlinkedFromNamespace || entry.Inode is not OverlayInode entryInode ||
            guestPath.Length == 0 || guestPath[0] != (byte)'/' || guestPath.AsSpan().IndexOf((byte)0) >= 0)
            throw new NotSupportedException("Inotify overlay directory is detached or invalid.");
        var components = new List<byte[]>();
        var visited = new HashSet<Dentry>(ReferenceEqualityComparer.Instance);
        var cursor = entry;
        while (!ReferenceEquals(cursor, overlay.Root))
        {
            if (!visited.Add(cursor) || components.Count >= 256 || cursor.Parent == null ||
                ReferenceEquals(cursor.Parent, cursor) || cursor.IsUnlinkedFromNamespace)
                throw new NotSupportedException("Inotify overlay watch path is detached.");
            var name = cursor.Name.Bytes.ToArray();
            if (name.Length is 0 or > 255 || name.AsSpan().IndexOfAny((byte)0, (byte)'/') >= 0 || FsName.FromBytes(name).IsDotOrDotDot)
                throw new NotSupportedException("Invalid inotify overlay path.");
            components.Add(name);
            cursor = cursor.Parent;
        }
        components.Reverse();
        var identity = new OverlayCheckpointDirectoryIdentity { GuestPath = guestPath.ToArray(), OverlayPath = components };
        if (inode.UpperInode is { } upper)
        {
            if (upper is not TmpfsInode { Type: InodeType.Directory } || !ReferenceEquals(upper.SuperBlock, overlay.UpperSB) ||
                !checkpoint.Upper.Inodes.Any(saved => saved.Id == upper.Ino && saved.Type == InodeType.Directory))
                throw new NotSupportedException("Inotify overlay upper directory is not captured.");
            identity.UpperInodeId = upper.Ino;
        }
        foreach (var lowerDentry in inode.LowerDentries)
        {
            if (lowerDentry.Inode is not LayerInode { Type: InodeType.Directory, SuperBlock: LayerSuperBlock layer } lower)
                throw new NotSupportedException("Inotify overlay lower directory is unsupported.");
            var index = -1;
            for (var i = 0; i < overlay.LowerSBs.Count; i++)
                if (ReferenceEquals(overlay.LowerSBs[i], layer)) { index = i; break; }
            if (index < 0) throw new NotSupportedException("Inotify overlay lower directory is outside the captured image.");
            identity.Lowers.Add(new CheckpointLayerDirectoryIdentity { LayerIndex = index, Path = lower.CheckpointPath });
        }
        var savedIds = checkpoint.Upper.Inodes.Select(item => item.Id).ToHashSet();
        var actual = OverlayCheckpoint.ResolveDirectoryPath(overlay, components);
        var visible = resolve(guestPath);
        if (!visible.IsValid || !ReferenceEquals(visible.Mount, mount) ||
            visible.Dentry?.Inode is not OverlayInode visibleInode || actual.Inode is not OverlayInode actualInode ||
            !OverlayCheckpoint.DirectoryBackingsMatch(identity, overlay, inode, savedIds) ||
            !OverlayCheckpoint.DirectoryBackingsMatch(identity, overlay, entryInode, savedIds) ||
            !OverlayCheckpoint.DirectoryBackingsMatch(identity, overlay, actualInode, savedIds) ||
            !OverlayCheckpoint.DirectoryBackingsMatch(identity, overlay, visibleInode, savedIds))
            throw new NotSupportedException("Inotify overlay watch no longer matches its visible path.");
        return identity;
    }

    internal static Inode ResolveOverlayDirectoryWatch(OverlayCheckpointRestore checkpoint,
        OverlayCheckpointDirectoryIdentity identity, Func<byte[], PathLocation> resolve)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        var expected = checkpoint.ResolveOpenDirectory(identity);
        var visible = resolve(identity.GuestPath);
        var overlay = checkpoint.SuperBlock;
        if (!visible.IsValid || !ReferenceEquals(visible.Mount?.SB, overlay) ||
            visible.Dentry?.Inode is not OverlayInode inode || expected.Inode is not OverlayInode expectedInode ||
            !OverlayCheckpoint.DirectoryBackingsMatch(identity, overlay, expectedInode, checkpoint.Upper.Inodes.Keys.ToHashSet(), checkpoint.Upper.Inodes) ||
            !OverlayCheckpoint.DirectoryBackingsMatch(identity, overlay, inode, checkpoint.Upper.Inodes.Keys.ToHashSet(), checkpoint.Upper.Inodes))
            throw new InvalidDataException("Inotify overlay watch path or backing changed.");
        return inode;
    }

    internal void ValidateCheckpointWaiters()
    {
        lock (_lock)
            if (_waiters.Any(waiter => !EpollCheckpointRegistrations.Includes(waiter.Owner, waiter.PollTask)))
                throw new NotSupportedException("Inotify has unsupported wait registrations.");
    }

    internal InotifyCheckpoint CaptureCheckpoint(Func<Inode, CheckpointMountedInode> captureInode) =>
        CaptureCheckpoint((inode, _, _) => new InotifyWatchTarget { Mounted = captureInode(inode) });

    internal InotifyCheckpoint CaptureCheckpoint(Func<Inode, Dentry?, Mount?, InotifyWatchTarget> captureInode)
    {
        ArgumentNullException.ThrowIfNull(captureInode);
        lock (_lock)
        {
            if (!_instanceSlotHeld || _instanceSlotReleased != 0 || _nextWatchDescriptor <= 0)
                throw new NotSupportedException("Unsupported inotify lifecycle.");
            var result = new InotifyCheckpoint { OwnerUid = OwnerUid, NextWatchDescriptor = _nextWatchDescriptor,
                MaxQueuedEvents = Runtime.MaxQueuedEvents };
            foreach (var watch in _watchesByDescriptor.Values)
            {
                var inode = watch.TargetInode;
                if (inode == null || !ReferenceEquals(inode.SuperBlock, watch.WatchSb) || inode.Ino != watch.WatchIno)
                    throw new NotSupportedException("Inotify watch has no stable target inode.");
                var target = captureInode(inode, watch.TargetDentry, watch.TargetMount);
                result.Watches.Add(new InotifyWatchCheckpoint { Descriptor = watch.WatchDescriptor, Mask = watch.Mask,
                    IsDirectory = watch.IsDirectory, Target = target.Mounted, OverlayDirectory = target.OverlayDirectory });
            }
            foreach (var payload in _pendingEvents) result.Events.Add(payload.ToArray());
            ValidateCheckpoint(result);
            return result;
        }
    }

    internal static void ValidateCheckpoint(InotifyCheckpoint? state)
    {
        if (state?.Watches == null || state.Events == null || state.OwnerUid < 0 || state.NextWatchDescriptor <= 0 ||
            state.MaxQueuedEvents < 0 || state.MaxQueuedEvents > 65536 || state.Watches.Count > 65536 ||
            state.Events.Count > state.MaxQueuedEvents + 1)
            throw new InvalidDataException("Invalid inotify checkpoint.");
        var descriptors = new HashSet<int>();
        var targets = new HashSet<CheckpointMountedInode>();
        foreach (var watch in state.Watches)
            if (watch == null || watch.Descriptor <= 0 || watch.Descriptor >= state.NextWatchDescriptor ||
                (watch.Target == null) == (watch.OverlayDirectory == null) ||
                (watch.Target is { } target && (target.MountId <= 0 || target.InodeId == 0 || !targets.Add(target))) ||
                (watch.OverlayDirectory != null && (!watch.IsDirectory || !ValidOverlayDirectory(watch.OverlayDirectory))) ||
                (watch.Mask & LinuxConstants.IN_ALL_EVENTS) == 0 || !descriptors.Add(watch.Descriptor))
                throw new InvalidDataException("Invalid inotify watch.");
        static bool ValidOverlayDirectory(OverlayCheckpointDirectoryIdentity identity) =>
            identity.GuestPath is { Length: > 0 and <= 4096 } && identity.GuestPath[0] == (byte)'/' &&
            identity.GuestPath.AsSpan().IndexOf((byte)0) < 0 && identity.OverlayPath != null &&
            identity.OverlayPath.Count <= 256 && identity.OverlayPath.All(name => name is { Length: > 0 and <= 255 } &&
                name.AsSpan().IndexOfAny((byte)0, (byte)'/') < 0 && !FsName.FromBytes(name).IsDotOrDotDot) &&
            identity.Lowers != null && identity.Lowers.Count <= 256 &&
            identity.Lowers.All(lower => lower != null && lower.LayerIndex >= 0 && !string.IsNullOrEmpty(lower.Path)) &&
            (identity.UpperInodeId is > 0 || identity.Lowers.Count != 0);
        long total = 0;
        var overflow = false;
        foreach (var payload in state.Events)
        {
            if (payload == null || payload.Length < InotifyEventHeaderSize || payload.Length > 65552 ||
                (payload.Length & 3) != 0 || BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(12)) != payload.Length - InotifyEventHeaderSize)
                throw new InvalidDataException("Invalid inotify event.");
            var wd = BinaryPrimitives.ReadInt32LittleEndian(payload);
            var mask = BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(4));
            var cookie = BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(8));
            if (mask == 0 || (wd <= 0 && !(wd == -1 && mask == LinuxConstants.IN_Q_OVERFLOW && cookie == 0 && payload.Length == 16)))
                throw new InvalidDataException("Invalid inotify event identity.");
            if (mask == LinuxConstants.IN_Q_OVERFLOW)
            {
                if (wd != -1 || overflow) throw new InvalidDataException("Invalid inotify overflow marker.");
                overflow = true;
            }
            if (payload.Length > 16)
            {
                var name = payload.AsSpan(16);
                var nul = name.IndexOf((byte)0);
                if (nul <= 0 || name[nul..].IndexOfAnyExcept((byte)0) >= 0)
                    throw new InvalidDataException("Invalid inotify event name.");
            }
            total += payload.Length;
            if (total > 16 * 1024 * 1024) throw new InvalidDataException("Inotify event queue exceeds checkpoint limit.");
        }
    }

    internal static InotifyInode CreateCheckpoint(SuperBlock superBlock, InotifyCheckpoint state)
    {
        ValidateCheckpoint(state);
        var inode = new InotifyInode(0, superBlock, state.OwnerUid);
        if (!inode.InstanceSlotHeld) throw new InvalidDataException("Inotify instance quota exceeded.");
        try
        {
            if (inode.Runtime.MaxQueuedEvents != state.MaxQueuedEvents)
                throw new InvalidDataException("Inotify queue limit mismatch.");
            inode._nextWatchDescriptor = state.NextWatchDescriptor;
            foreach (var data in state.Events)
            {
                var payload = data.ToArray();
                inode._pendingEvents.Enqueue(payload);
                var wd = BinaryPrimitives.ReadInt32LittleEndian(payload);
                var mask = BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(4));
                var cookie = BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(8));
                if (wd == -1 && mask == LinuxConstants.IN_Q_OVERFLOW) inode._overflowQueued = true;
                inode.SetLastEventLocked(wd, mask, cookie, payload);
            }
            return inode;
        }
        catch { inode.ReleaseUserLimits(); throw; }
    }

    internal void RestoreCheckpointWatches(InotifyCheckpoint state, Func<CheckpointMountedInode, Inode> resolveInode) =>
        RestoreCheckpointWatchesResolved(state, watch => watch.Target != null ? resolveInode(watch.Target) :
            throw new InvalidDataException("Unsupported inotify watch target."));

    internal void RestoreCheckpointWatchesResolved(InotifyCheckpoint state, Func<InotifyWatchCheckpoint, Inode> resolveInode)
    {
        ValidateCheckpoint(state);
        ArgumentNullException.ThrowIfNull(resolveInode);
        lock (_lock)
        {
            if (_watchesByDescriptor.Count != 0 || _instanceSlotReleased != 0)
                throw new InvalidDataException("Inotify watch state already restored.");
            try
            {
                foreach (var saved in state.Watches)
                {
                    var inode = resolveInode(saved) ?? throw new InvalidDataException("Missing inotify target.");
                    if (inode.Ino == 0 || (inode.Type == InodeType.Directory) != saved.IsDirectory ||
                        _watchDescriptorsByInode.ContainsKey((inode.SuperBlock, inode.Ino)) || !Runtime.TryAcquireWatch(OwnerUid))
                        throw new InvalidDataException("Invalid inotify watch target or quota.");
                    var watch = new WatchState(saved.Descriptor, saved.Mask, saved.IsDirectory, inode.SuperBlock, inode.Ino)
                        { TargetInode = inode };
                    _watchesByDescriptor.Add(watch.WatchDescriptor, watch);
                    _watchDescriptorsByInode.Add((watch.WatchSb, watch.WatchIno), watch.WatchDescriptor);
                    InotifyEvents.Register(this, watch);
                }
            }
            catch { UnregisterAllWatches(); throw; }
        }
    }
}
