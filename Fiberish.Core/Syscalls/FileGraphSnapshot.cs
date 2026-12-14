using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Fiberish.Core;
using Fiberish.Native;
using AnonVma = Fiberish.Memory.AnonVma;
using MemoryRuntimeContext = Fiberish.Memory.MemoryRuntimeContext;
using Fiberish.VFS;

namespace Fiberish.Syscalls;

/// <summary>One graph of open descriptions shared by descriptor tables and VMAs.</summary>
public sealed class FileGraphSnapshot
{
    public List<byte[]> PrivatePages { get; set; } = [];
    public ushort? AggregatePrivateNetworkCursor { get; set; }
    [JsonInclude] internal List<List<int>> SharedFutexFiles { get; set; } = [];
    public List<FileDescriptionSnapshot> Descriptions { get; set; } = [];
    public List<GhostFileSnapshot> Ghosts { get; set; } = [];
    public List<AnonymousFileCheckpoint> AnonymousFiles { get; set; } = [];
    [JsonInclude] internal List<BinderDeviceCheckpoint> BinderDevices { get; set; } = [];
    [JsonInclude] internal Dictionary<int, EpollCheckpoint> Epolls { get; set; } = [];
    [JsonInclude] internal UnixSocketCheckpoint UnixSockets { get; set; } = new();
    [JsonInclude] internal Dictionary<int, int> UnixSocketDescriptions { get; set; } = [];
    [JsonInclude] internal Dictionary<int, CheckpointMountedInode> UnixSocketPaths { get; set; } = [];
    [JsonInclude] internal Dictionary<int, OverlayCheckpointSocketIdentity> UnixOverlaySocketPaths { get; set; } = [];
    [JsonInclude] internal Dictionary<int, DmaHeapBufferCheckpoint> DmaBuffers { get; set; } = [];
    [JsonInclude] internal Dictionary<int, InotifyCheckpoint> InotifyDevices { get; set; } = [];
    [JsonInclude] internal Dictionary<int, NetlinkSocketCheckpoint> NetlinkSockets { get; set; } = [];
    [JsonInclude] internal Dictionary<int, NetstackIdleSocketCheckpoint> IdlePrivateSockets { get; set; } = [];
    [JsonInclude] internal Dictionary<int, NetstackFreshListenerCheckpoint> FreshPrivateListeners { get; set; } = [];
    [JsonInclude] internal Dictionary<int, NetstackLostExternalStreamCheckpoint> LostExternalStreams { get; set; } = [];
    [JsonInclude] internal Dictionary<int, NetstackLostExternalDatagramCheckpoint> PrivateDatagrams { get; set; } = [];
    [JsonInclude] internal Dictionary<int, FileLockCheckpoint> Locks { get; set; } = [];

    internal bool HasExtendedBinderState => BinderDevices?.Any(device =>
        device?.State?.Nodes?.Any(node => node?.OneWayInFlight == true || node?.DeferredOneWay != null) == true ||
        device?.State?.Connections?.Any(connection =>
            connection?.IncomingNodeMessages != null ||
            connection?.Allocations?.Any(allocation => allocation?.References != null || allocation?.OneWayNodePointer != null || allocation?.SyncTargetPointer != null) == true ||
            connection?.Threads?.Any(thread => thread?.NodeMessages != null) == true) == true) == true;
    internal bool HasQueuedBinderRequests => BinderDevices?.Any(device => device?.State?.Connections?.Any(connection =>
        connection?.IncomingRequests != null) == true) == true;
    internal bool HasClosedBinderOwners => BinderDevices?.Any(device => device?.State?.ClosedOwners != null) == true;
    internal bool HasOrphanBinderDeaths => BinderDevices?.Any(device => device?.State?.References?.Any(reference =>
        reference != null && reference.Owner < 0 && (reference.DeathCookie != null || reference.DeathPending ||
            reference.ClearPending)) == true) == true;
    internal bool HasBinderParcelFds => BinderDevices?.Any(device => device?.State?.Connections?.Any(connection =>
        connection?.Allocations?.Any(allocation => allocation?.ParcelFdObligations != null) == true) == true) == true;
    internal string? RequiredBinderGraphKind => HasBinderParcelFds ? FileGraphCaptureContext.BinderParcelFdsKind :
        HasOrphanBinderDeaths ? FileGraphCaptureContext.OrphanBinderDeathsKind :
        HasClosedBinderOwners ? FileGraphCaptureContext.ClosedBinderOwnerKind :
        HasQueuedBinderRequests ? FileGraphCaptureContext.QueuedBinderKind :
        HasExtendedBinderState ? FileGraphCaptureContext.ExtendedBinderKind : null;
    internal int FeatureVersionOffset => (Locks?.Count > 0 ? 128 : 0) + (HasExtendedBinderState ? 4096 : 0) +
        (HasQueuedBinderRequests ? 8192 : 0) + (AggregatePrivateNetworkCursor != null ? 16384 : 0) +
        (HasClosedBinderOwners ? 32768 : 0) + (HasOrphanBinderDeaths ? 65536 : 0) +
        (SharedFutexFiles?.Count > 0 ? 262144 : 0) + (UnixOverlaySocketPaths?.Count > 0 ? 524288 : 0) +
        (HasBinderParcelFds ? 2097152 : 0);
}

public sealed class OverlayPinnedGraphIdentity
{
    public OverlayPinnedUpperIdentity Backing { get; set; } = new();
    public OverlayCheckpointDirectoryIdentity Parent { get; set; } = new();
    public byte[] Name { get; set; } = [];
    public int DentryId { get; set; }
    public bool Unlinked { get; set; }
    public byte[] HistoricalPath { get; set; } = [];
    public List<OverlayHistoricalDirectory>? HistoricalParents { get; set; }
}

public sealed class OverlayHistoricalDirectory
{
    public int DentryId { get; set; }
    public byte[] Name { get; set; } = [];
    public bool Unlinked { get; set; }
    public bool CanonicalDentry { get; set; }
    public OverlayCheckpointDirectoryIdentity Canonical { get; set; } = new();
}

public sealed class GhostFileSnapshot
{
    public int Id { get; set; }
    public byte[] Content { get; set; } = [];
}

internal sealed class GhostSnapshotInode(ulong ino, TmpfsSuperBlock sb, HostfsFileSnapshot original)
    : TmpfsInode(ino, sb)
{
    internal HostfsFileSnapshot Original { get; } = original;
}

/// <summary>Capture requires all participating tasks, mappings, and descriptions to be quiescent.</summary>
public sealed class FileGraphCaptureContext(Func<LinuxFile, string> guestPath, CheckpointDynamicMounts? mounts = null,
    SyscallManager? syscalls = null, OverlayCheckpoint? rootOverlay = null, bool isolatedPrivateNetwork = false,
    bool allowExternalTcpLoss = false, bool allowPrivateDatagrams = false, bool allowExternalUdpLoss = false,
    bool aggregatePrivateNetwork = false)
{
#if FIBER_NATIVE_KERNEL
    private readonly NativeCaptureMemory _captureMemory = new();
    private readonly List<AnonVma> _captureAnonRoots = [];
    internal int CaptureAnonRoot(AnonVma root)
    {
        _captureAnonRoots.EnsureCapacity(checked(_captureAnonRoots.Count + 1));
        var id = _captureMemory.Root(NativeCaptureIds<AnonVma>.IdentityOf(root));
        if (id <= 0) throw new InvalidOperationException("Invalid anonymous snapshot root");
        if (id > _captureAnonRoots.Count) _captureAnonRoots.Add(root);
        return id;
    }
    internal unsafe int CapturePrivatePage(IntPtr pointer)
    {
        var action = _captureMemory.Page(pointer, out var id);
        if (action == 0) throw new InvalidOperationException("Invalid private snapshot page");
        if (action == 2 && id != 0)
        {
            try { _snapshot.PrivatePages.Add(new ReadOnlySpan<byte>((void*)pointer, LinuxConstants.PageSize).ToArray()); }
            catch { _captureMemory.CancelPage(pointer, id); throw; }
        }
        return id;
    }
#else
    private readonly Dictionary<AnonVma, int> _snapshotAnonRoots = new(ReferenceEqualityComparer.Instance);
    internal int CaptureAnonRoot(AnonVma root)
    {
        if (_snapshotAnonRoots.TryGetValue(root, out var id)) return id;
        id = _snapshotAnonRoots.Count + 1;
        _snapshotAnonRoots.Add(root, id);
        return id;
    }
    private readonly Dictionary<IntPtr, int> _snapshotPrivatePages = [];
    internal unsafe int CapturePrivatePage(IntPtr pointer)
    {
        if (_snapshotPrivatePages.TryGetValue(pointer, out var id)) return id;
        var data = new ReadOnlySpan<byte>((void*)pointer, LinuxConstants.PageSize);
        id = data.IndexOfAnyExcept((byte)0) < 0 ? 0 : _snapshot.PrivatePages.Count + 1;
        _snapshotPrivatePages.Add(pointer, id);
        if (id != 0) _snapshot.PrivatePages.Add(data.ToArray());
        return id;
    }
#endif

    public const string HostKind = "fiberish.hostfs.v1";
    public const string ConsoleKind = "fiberish.console.v1";
    internal const string ControllingTtyKind = "fiberish.controlling-tty.v1";
    public const string ImmutableTmpfsKind = "fiberish.tmpfs.readonly.v1";
    internal const string ImmutableLayerKind = "fiberish.layer.readonly.v1";
    internal const string MountedTmpfsKind = "fiberish.tmpfs.mount.v1";
    internal const string OverlayUpperKind = "fiberish.overlay.upper.v1";
    internal const string OverlayPinnedKind = "fiberish.overlay.pinned-upper.v1";
    internal const string OverlayHistoricalPinnedKind = "fiberish.overlay.pinned-upper.v2";
    internal const string RootDirectoryKind = "fiberish.root-directory.v1";
    internal const string DirectoryKind = "fiberish.directory.v1";
    public const string StatelessDeviceKind = "fiberish.device.stateless.v1";
    internal const string AnonymousKind = "fiberish.anon-file.v1";
    internal const string DeviceAnonymousKind = "fiberish.device-anon.v1";
    internal const string LostDeviceMappingKind = "fiberish.device-lost-mapping.v1";
    internal const string LegacyBinderKind = "fiberish.binder.idle.v1";
    internal const string BinderKind = "fiberish.binder.graph.v2";
    internal const string ExtendedBinderKind = "fiberish.binder.graph.v3";
    internal const string QueuedBinderKind = "fiberish.binder.graph.v4";
    internal const string ClosedBinderOwnerKind = "fiberish.binder.graph.v5";
    internal const string OrphanBinderDeathsKind = "fiberish.binder.graph.v6";
    internal const string BinderParcelFdsKind = "fiberish.binder.graph.v7";
    internal const string BinderPathKind = "fiberish.binder.path.v1";
    internal static bool IsBinderKind(string kind) =>
        kind is BinderKind or LegacyBinderKind or ExtendedBinderKind or QueuedBinderKind or ClosedBinderOwnerKind or
            OrphanBinderDeathsKind or BinderParcelFdsKind;
    internal static bool IsBinderDevicePath(string path, Inode? inode) => inode is BinderDeviceInode binder &&
        binder.Rdev == (path switch { "/dev/binder" => 0x0a3fUL, "/dev/hwbinder" => 0x0a3eUL,
            "/dev/vndbinder" => 0x0a3dUL, _ => 0UL });
    internal const string EpollKind = "fiberish.epoll.v1";
    internal const string UnixSocketKind = "fiberish.unix-socket.v1";
    internal const string DmaBufferKind = "fiberish.dma-heap.v1";
    internal const string InotifyKind = "fiberish.inotify.v1";
    internal const string NetlinkKind = "fiberish.netlink.v1";
    internal const string IdlePrivateSocketKind = "fiberish.private-socket.idle.v1";
    internal const string FreshPrivateListenerKind = "fiberish.private-socket.fresh-listener.v1";
    internal const string LostExternalStreamKind = "fiberish.private-socket.external-tcp-loss.v1";
    internal const string LostPendingStreamKind = "fiberish.private-socket.pending-tcp-loss.v1";
    internal const string LostExternalDatagramKind = "fiberish.private-socket.external-udp-loss.v1";
    internal const string HostlessDatagramKind = "fiberish.private-socket.hostless-udp.v1";
    internal const int MaximumAnonymousPipeBytes = 64 * 1024 * 1024;
    internal const int MaximumMemfdPageBytes = 64 * 1024 * 1024;
#if FIBER_NATIVE_KERNEL
    private readonly NativeCaptureIds<LinuxFile> _ids = new();
#else
    private readonly Dictionary<LinuxFile, int> _ids = new(ReferenceEqualityComparer.Instance);
#endif
    private readonly Dictionary<Inode, LinuxFile> _singleDeviceDescriptions = new(ReferenceEqualityComparer.Instance);
#if FIBER_NATIVE_KERNEL
    private readonly NativeCaptureIds<Inode> _lostMappingIds = new();
#else
    private readonly Dictionary<Inode, int> _lostMappingIds = new(ReferenceEqualityComparer.Instance);
#endif
    private readonly Dictionary<UnixSocketInode, HashSet<FiberTask>> _approvedDaemonSockets = new(ReferenceEqualityComparer.Instance);

    /// <summary>Admit a daemon-owned socket and only the specified host-service waiter's registrations.</summary>
    public void ApproveDaemonSocket(LinuxFile file, FiberTask task)
    {
        if (file.OpenedInode is not UnixSocketInode socket || task.ExecutionMode != TaskExecutionMode.HostService ||
            task.Process.Kind != ProcessKind.VirtualDaemon)
            throw new NotSupportedException("Invalid daemon socket admission.");
        if (!_approvedDaemonSockets.TryGetValue(socket, out var tasks))
            _approvedDaemonSockets.Add(socket, tasks = new HashSet<FiberTask>(ReferenceEqualityComparer.Instance));
        tasks.Add(task);
    }
#if FIBER_NATIVE_KERNEL
    private readonly NativeCaptureIds<Dentry> _pinnedDentryIds = new();
    private readonly NativeCaptureIds<Dentry> _historicalDirectoryIds = new();
    private readonly NativeCaptureIds<Inode> _anonymousIds = new();
    private readonly NativeCaptureIds<Inode> _sharedFutexFileIds = new();
#else
    private readonly Dictionary<Dentry, int> _pinnedDentryIds = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Dentry, int> _historicalDirectoryIds = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Inode, int> _anonymousIds = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Inode, int> _sharedFutexFileIds = new(ReferenceEqualityComparer.Instance);
#endif
    private readonly List<(int Id, Inode Inode)> _deferredIo = [];
    private readonly List<(FileDescriptionSnapshot Entry, LinuxFile File, IFilePrivateSnapshot Codec)> _deferredEvdev = [];
    private readonly HashSet<EpollInode> _capturedEpolls = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<PipeInode> _capturedPipes = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<FiberTask> _capturedPollTasks = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<int, UnixSocketInode> _socketDescriptions = [];
    private readonly List<(TimerFdInode Inode, TimerFdFileCheckpoint State)> _timerFds = [];
    private readonly List<SignalFdInode> _signalFds = [];
    private readonly List<InotifyInode> _inotifyDevices = [];
    private readonly Dictionary<int, NetlinkSocketInode> _netlinkSockets = [];
    private readonly Dictionary<NetstackSocketInode, (int Id, LinuxFile File)> _privateListeners = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<NetstackSocketInode, (int Id, LinuxFile File)> _lostExternalStreams = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<NetstackSocketInode, (int Id, LinuxFile File, bool Loss)> _privateDatagrams = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<int> _procStatPids = [];
    private HashSet<Process>? _capturedProcesses;
    private readonly Dictionary<LayerSuperBlock, byte[]> _layerDigests =
        rootOverlay?.CreateLayerDigestCache() ?? new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<int, LinuxFile> _binderFiles = [];
#if FIBER_NATIVE_KERNEL
    private readonly NativeCaptureIds<Inode> _ghostIds = new();
#else
    private readonly Dictionary<Inode, int> _ghostIds = new(ReferenceEqualityComparer.Instance);
#endif
    private readonly Dictionary<Inode, List<FileDescriptionSnapshot>> _hostDescriptions = new(ReferenceEqualityComparer.Instance);
    private long _ghostBytes;
    private long _anonymousPipeCapacity;
    private long _memfdPageBytes;
    private readonly FileGraphSnapshot _snapshot = new();
    internal IReadOnlySet<EpollInode> CapturedEpolls => _capturedEpolls;
    internal IReadOnlySet<PipeInode> CapturedPipes => _capturedPipes;
    internal IReadOnlyCollection<NetlinkSocketInode> CapturedNetlinks => _netlinkSockets.Values;
    internal IReadOnlyCollection<NetstackSocketInode> CapturedNetstackListeners => _privateListeners.Keys;
    internal IReadOnlyCollection<NetstackSocketInode> CapturedLossNetstackSockets => _lostExternalStreams.Keys;
    internal IReadOnlyCollection<NetstackSocketInode> CapturedNetstackDatagrams => _privateDatagrams.Keys;
    internal IReadOnlyCollection<UnixSocketInode> CapturedUnixSockets => _socketDescriptions.Values;
    internal IReadOnlyCollection<InotifyInode> CapturedInotifyDevices => _inotifyDevices;
    internal IReadOnlyList<(TimerFdInode Inode, TimerFdFileCheckpoint State)> CapturedTimerFds => _timerFds;
    internal void AllowPollWait(FiberTask task) => _capturedPollTasks.Add(task);

    internal ushort CaptureAggregateNetwork()
    {
        var ns = syscalls?.TryGetPrivateNetNamespace() ?? throw new NotSupportedException("Missing private network.");
        var sockets = _privateListeners.Keys.Concat(_lostExternalStreams.Keys).Concat(_privateDatagrams.Keys)
            .Distinct<NetstackSocketInode>(ReferenceEqualityComparer.Instance).ToArray();
        if (sockets.Any(socket => !ReferenceEquals(socket.CheckpointNamespace, ns)))
            throw new NotSupportedException("Private socket belongs to another namespace.");
        return ns.CaptureAggregateCheckpoint(sockets.Select(socket => socket.CheckpointListener).OfType<Fiberish.Core.Net.LoopbackNetNamespace.TcpListenerSocket>().ToArray(),
            sockets.Select(socket => socket.CheckpointUdp).OfType<Fiberish.Core.Net.LoopbackNetNamespace.UdpDatagramSocket>().ToArray(),
            sockets.Select(socket => socket.CheckpointReservedTcpPort).Where(port => port != 0).ToArray());
    }

    internal void SetCapturedTasks(IEnumerable<FiberTask> tasks)
    {
        var capturedTasks = tasks.ToHashSet<FiberTask>(ReferenceEqualityComparer.Instance);
        _capturedProcesses = capturedTasks.Select(task => task.Process).ToHashSet<Process>(ReferenceEqualityComparer.Instance);
        foreach (var epoll in _capturedEpolls) epoll.ValidateCheckpointSignalTasks(capturedTasks);
    }

    public FileGraphSnapshot Snapshot
    {
        get
        {
            // Only registrations owned by captured epolls can be rebuilt from the file graph.
            using var scope = EpollCheckpointRegistrations.CaptureScope(_capturedEpolls, _capturedPollTasks);
            ushort? aggregateCursor = aggregatePrivateNetwork ? CaptureAggregateNetwork() : null;
            foreach (var epoll in _capturedEpolls) epoll.ValidateCheckpointListeners();
            foreach (var (timer, _) in _timerFds) timer.ValidateCheckpointWaiters();
            foreach (var signalFd in _signalFds) signalFd.ValidateCheckpointWaiters();
            foreach (var inotify in _inotifyDevices) inotify.ValidateCheckpointWaiters();
            foreach (var (entry, file, codec) in _deferredEvdev)
                entry.PrivateData = codec.CaptureFilePrivateSnapshot(file);
            _deferredEvdev.Clear();
            if (_procStatPids.Count != 0 && (_capturedProcesses == null ||
                !_procStatPids.IsSubsetOf(_capturedProcesses.Select(process => process.TGID))))
                throw new NotSupportedException("A proc stat target is outside the captured process graph.");
            CaptureDeferredIo();
            if (isolatedPrivateNetwork && !aggregatePrivateNetwork && _privateListeners.Count == 0 &&
                syscalls?.TryGetPrivateNetNamespace()?.IsCheckpointFreshEmpty() != true)
                throw new NotSupportedException("The isolated private network has uncaptured native state.");
            foreach (var (listener, (id, file)) in _privateListeners)
            {
                listener.ValidateCheckpointAcceptTasks(_capturedPollTasks);
                _snapshot.FreshPrivateListeners[id] = aggregatePrivateNetwork
                    ? listener.CaptureAggregateListenerCheckpoint(file, externalProducersExcluded: true)
                    : listener.CaptureFreshListenerCheckpoint(file, externalProducersExcluded: true, allowCheckpointAcceptWaiters: true);
            }
            foreach (var (socket, (id, file)) in _lostExternalStreams)
            {
                var state = socket.CaptureLostExternalStreamCheckpoint(file, acceptExternalLoss: true, allowCheckpointReadiness: true);
                _snapshot.LostExternalStreams[id] = state;
                if (state.PendingConnect) _snapshot.Descriptions[id].Kind = LostPendingStreamKind;
            }
            foreach (var (socket, (id, file, loss)) in _privateDatagrams)
                _snapshot.PrivateDatagrams[id] = loss
                    ? socket.CaptureLostExternalDatagramCheckpoint(file, acceptExternalLoss: true, nativeProducersExcluded: true, allowCheckpointReadiness: true)
                    : socket.CaptureHostlessDatagramCheckpoint(file, nativeProducersExcluded: true, allowCheckpointReadiness: true);
            foreach (var (id, netlink) in _netlinkSockets)
            {
                var network = netlink.CheckpointProtocol == LinuxConstants.NETLINK_ROUTE
                    ? syscalls?.GuestNetworkState : null;
                var managedNat = isolatedPrivateNetwork && network?.SourceNamespace != null &&
                    ReferenceEquals(network.SourceNamespace, syscalls?.TryGetPrivateNetNamespace());
                _snapshot.NetlinkSockets[id] = netlink.CaptureCheckpoint(network, managedNat);
            }
            if (_socketDescriptions.Count != 0)
            {
                if (_approvedDaemonSockets.Keys.Any(socket => !_socketDescriptions.Values.Contains(socket)))
                    throw new NotSupportedException("An approved daemon socket has no captured file description.");
                _snapshot.UnixSocketPaths.Clear();
                _snapshot.UnixOverlaySocketPaths.Clear();
                var sockets = UnixSocketInode.CaptureGraph(_socketDescriptions.Values, CaptureUnixSocketPath, _approvedDaemonSockets);
                _snapshot.UnixSockets = sockets.Snapshot;
                _snapshot.UnixSocketDescriptions = _socketDescriptions.ToDictionary(pair => pair.Key, pair => sockets.Ids[pair.Value]);
                if (_snapshot.UnixSocketDescriptions.Values.Distinct().Count() != _socketDescriptions.Count)
                    throw new NotSupportedException("Multiple independent descriptions of one Unix socket are unsupported.");
            }
            CaptureFileLocks();
            foreach (var (inode, id) in _sharedFutexFileIds)
            {
                var descriptions = _ids.Where(pair => ReferenceEquals(pair.Key.OpenedInode, inode)).Select(pair => pair.Value).Order().ToArray();
                if (!descriptions.SequenceEqual(_snapshot.SharedFutexFiles[id]))
                    throw new CheckpointNotQuiescentException("Shared futex file aliases changed during capture.");
            }
            if (_sharedFutexFileIds.Count != 0)
            {
                // Record the whole supported file partition, including files without
                // waiters, so restore cannot collapse a distinct mapped inode onto a
                // futex key and make an unrelated future wake match it.
                var otherFiles = _ids.Where(pair => pair.Key.OpenedInode is { Type: InodeType.File } &&
                    _snapshot.Descriptions[pair.Value].Kind is MountedTmpfsKind or OverlayUpperKind or OverlayPinnedKind or OverlayHistoricalPinnedKind)
                    .GroupBy(pair => pair.Key.OpenedInode!, (IEqualityComparer<Inode>)ReferenceEqualityComparer.Instance);
                foreach (var group in otherFiles)
                {
                    if (_sharedFutexFileIds.ContainsKey(group.Key)) continue;
                    var descriptions = group.Select(pair => pair.Value).Order().ToList();
                    if (descriptions.Count > 65536 || _snapshot.SharedFutexFiles.Count >= 65536)
                        throw new NotSupportedException("Shared futex identity partition exceeds checkpoint limits.");
                    _sharedFutexFileIds.Add(group.Key, _snapshot.SharedFutexFiles.Count);
                    _snapshot.SharedFutexFiles.Add(descriptions);
                }
            }
            FileGraphRestoreContext.ValidateAnonymousReferences(_snapshot, capturing: true);
            if (aggregateCursor is ushort cursor && CaptureAggregateNetwork() != cursor)
                throw new CheckpointNotQuiescentException("Private network inventory changed during file graph capture.");
            _snapshot.AggregatePrivateNetworkCursor = aggregateCursor;
            return _snapshot;
        }
    }

    public int Capture(LinuxFile file) => Capture(file, binderArena: false);

    private bool IsDetachedSharedBacking(Inode? inode) =>
        AnonymousFileCheckpoint.IsDetachedMemfd(inode) || AnonymousFileCheckpoint.IsDmaHeapBacking(inode) ||
        (inode != null && _anonymousIds.TryGetValue(inode, out var id) && _snapshot.AnonymousFiles[id].BinderArena != null);

    internal bool IsSharedBacking(LinuxFile? file)
    {
        file = file?.MmapIoFile ?? file;
        return file?.OpenedInode is ILostDeviceMappingSnapshot ||
            (file?.OpenedInode is HostInode or GhostSnapshotInode or StaleSnapshotInode &&
                file.OpenedInode.Type == InodeType.File && !file.IsPathOnly) ||
            IsDetachedSharedBacking(file?.OpenedInode) || IsImmutableSharedBacking(file) || IsCapturedOverlayUpperSharedBacking(file) ||
            (file?.OpenedInode is TmpfsInode { Type: InodeType.File } mounted &&
                file.Mount is { } mount && mounts?.TryGetCapturedFilesystem(mount, out _) == true &&
                ReferenceEquals(mounted, file.Dentry.Inode) && ReferenceEquals(mounted.SuperBlock, mount.SB));
    }

    internal bool IsImmutableSharedBacking(LinuxFile? file) => file != null &&
        TryGetImmutableLayerIdentity(file.MmapIoFile ?? file, _layerDigests, out _);

    private bool IsCapturedOverlayUpperSharedBacking(LinuxFile? file)
    {
        if (file?.OpenedInode is not OverlayInode || rootOverlay == null || syscalls == null) return false;
        try
        {
            // The graph capture validates the live upper identity and historical
            // ancestry before a shared mapping is admitted.
            var id = Capture(file);
            return _snapshot.Descriptions[id].Kind is OverlayUpperKind or OverlayPinnedKind or OverlayHistoricalPinnedKind;
        }
        catch (Exception error) when (error is NotSupportedException or InvalidDataException) { return false; }
    }

    internal void CaptureBinderState(SyscallManager syscalls)
    {
        _snapshot.BinderDevices = syscalls.CaptureBinderCheckpoint(_binderFiles, file => Capture(file, binderArena: true), Capture);
        if (_snapshot.RequiredBinderGraphKind is { } kind)
            foreach (var id in _binderFiles.Keys)
                _snapshot.Descriptions[id].Kind = kind;
    }

    internal (string Kind, int Id) CaptureSharedFutexInode(Inode inode, LinuxFile? backingFile)
    {
        if (_anonymousIds.TryGetValue(inode, out var anonymousId) &&
            _snapshot.AnonymousFiles[anonymousId] is not { Memfd: null, DmaHeapBacking: null })
            return ("shared", anonymousId);
        if (_sharedFutexFileIds.TryGetValue(inode, out var existing)) return ("shared-file", existing);
        var descriptions = _ids.Where(pair => ReferenceEquals(pair.Key.OpenedInode, inode)).Select(pair => pair.Value).Order().ToList();
        if (descriptions.Count == 0 || descriptions.Any(id => _snapshot.Descriptions[id].Kind is not
            (MountedTmpfsKind or OverlayUpperKind or OverlayPinnedKind or OverlayHistoricalPinnedKind)))
        {
            var path = backingFile != null && backingFile.TryGetGuestPath(out var guestPath) ? guestPath : "<unavailable>";
            var codecs = string.Join(",", descriptions.Select(id => _snapshot.Descriptions[id].Kind));
            throw new NotSupportedException($"Shared futex backing is not an exactly captured tmpfs or overlay upper inode " +
                $"(path={path}, inode={inode.GetType().Name}, superblock={inode.SuperBlock?.GetType().Name ?? "none"}, " +
                $"ino={inode.Ino}, codecs=[{codecs}]).");
        }
        var id = _snapshot.SharedFutexFiles.Count;
        _snapshot.SharedFutexFiles.Add(descriptions);
        _sharedFutexFileIds.Add(inode, id);
        return ("shared-file", id);
    }

    private int Capture(LinuxFile file, bool binderArena)
    {
        ArgumentNullException.ThrowIfNull(file);
        // A mapping hold can retain its original open description after close(fd).
        file = file.MmapIoFile ?? file;
        if (_ids.TryGetValue(file, out var id)) return id;
        if (file.OpenedInode is ILostDeviceMappingSnapshot && _lostMappingIds.TryGetValue(file.OpenedInode, out id))
            return id;
        if (_ids.Count >= 65536 || file.GetType() != typeof(LinuxFile) || file.NamedPipe != null || file.IsTmpFile ||
            file.OpenedInode is { } inodeWithLease && inodeWithLease.GetLockTargetInode().GetLease() != FileLockState.F_UNLCK ||
            file.AsyncOwnerType != 0 ||
            file.AsyncOwnerId != 0 || file.AsyncSignal != 0 || file.DnotifyMask != 0 || file.DnotifyFd != -1 ||
            file.DnotifyPid != 0 || file.DnotifyScheduler != null)
            throw new NotSupportedException("Unsupported open description state.");
        if (file.OpenedInode is EpollInode epoll)
        {
            id = _ids.Count;
            _ids.Add(file, id);
            _snapshot.Descriptions.Add(new FileDescriptionSnapshot
            {
                Id = id, Kind = EpollKind, GuestPath = "", Flags = file.Flags, Position = file.Position
            });
            _snapshot.Epolls.Add(id, epoll.CaptureCheckpoint(Capture));
            _capturedEpolls.Add(epoll);
            return id;
        }
        if (file.OpenedInode is UnixSocketInode socket)
        {
            id = _ids.Count;
            _ids.Add(file, id);
            _snapshot.Descriptions.Add(new FileDescriptionSnapshot
            {
                Id = id, Kind = UnixSocketKind, GuestPath = "", Flags = file.Flags, Position = file.Position
            });
            _socketDescriptions.Add(id, socket);
            return id;
        }
        if (DmaHeapCheckpoint.IsBuffer(file.OpenedInode))
        {
            id = _ids.Count;
            _ids.Add(file, id);
            _snapshot.Descriptions.Add(new FileDescriptionSnapshot
            {
                Id = id, Kind = DmaBufferKind, GuestPath = "", Flags = file.Flags, Position = file.Position
            });
            // The system DMA heap exposes coherent guest tmpfs, with no native graphics import interface.
            _snapshot.DmaBuffers.Add(id, DmaHeapCheckpoint.Capture(file.OpenedInode!, Capture, externalConsumersAbsent: true));
            return id;
        }
        if (file.OpenedInode is InotifyInode inotify)
        {
            id = _ids.Count;
            _ids.Add(file, id);
            _snapshot.Descriptions.Add(new FileDescriptionSnapshot
            {
                Id = id, Kind = InotifyKind, GuestPath = "", Flags = file.Flags, Position = file.Position
            });
            _snapshot.InotifyDevices.Add(id, inotify.CaptureCheckpoint(CaptureWatchTarget));
            _inotifyDevices.Add(inotify);
            return id;
        }
        if (file.OpenedInode is NetlinkSocketInode netlink)
        {
            id = _ids.Count;
            _ids.Add(file, id);
            _snapshot.Descriptions.Add(new FileDescriptionSnapshot
            {
                Id = id, Kind = NetlinkKind, GuestPath = "", Flags = file.Flags, Position = file.Position
            });
            _netlinkSockets.Add(id, netlink);
            return id;
        }
        if (file.OpenedInode is NetstackSocketInode netstack)
        {
            if (!netstack.IsInCheckpointNamespace(syscalls?.TryGetPrivateNetNamespace()))
                throw new NotSupportedException("Private network socket belongs to an uncaptured namespace.");
            id = _ids.Count;
            string kind;
            if (isolatedPrivateNetwork && netstack.IsCheckpointListener)
            {
                if (!_privateListeners.TryAdd(netstack, (id, file)) || _privateListeners.Count != 1)
                    throw new NotSupportedException("A fresh private listener must be the only native listener and have one open description.");
                kind = FreshPrivateListenerKind;
            }
            else if (allowExternalTcpLoss && netstack.IsCheckpointExternalStream)
            {
                if (!_lostExternalStreams.TryAdd(netstack, (id, file)))
                    throw new NotSupportedException("An external TCP socket has multiple open descriptions.");
                kind = LostExternalStreamKind;
            }
            else if (allowPrivateDatagrams && (netstack.IsCheckpointExternalDatagram || netstack.IsCheckpointHostlessDatagram))
            {
                var loss = netstack.IsCheckpointExternalDatagram;
                if (loss && !allowExternalUdpLoss)
                    throw new NotSupportedException("External UDP loss requires explicit admission.");
                if (!_privateDatagrams.TryAdd(netstack, (id, file, loss)))
                    throw new NotSupportedException("A private UDP socket has multiple open descriptions.");
                kind = loss ? LostExternalDatagramKind : HostlessDatagramKind;
            }
            else
            {
                _snapshot.IdlePrivateSockets.Add(id, netstack.CaptureIdleCheckpoint(file));
                kind = IdlePrivateSocketKind;
            }
            _ids.Add(file, id);
            _snapshot.Descriptions.Add(new FileDescriptionSnapshot
            {
                Id = id, Kind = kind, GuestPath = "", Flags = file.Flags, Position = file.Position
            });
            return id;
        }
        if (file.OpenedInode is IDeviceAnonymousSnapshot deviceAnonymous)
        {
            if (deviceAnonymous is ISingleDescriptionDeviceSnapshot &&
                _singleDeviceDescriptions.TryGetValue(file.OpenedInode, out var prior) && !ReferenceEquals(prior, file))
                throw new NotSupportedException("Multiple descriptions of one device allocation are unsupported.");
            string devicePath = deviceAnonymous.SnapshotDevicePath;
            if (syscalls == null || string.IsNullOrEmpty(devicePath) || devicePath[0] != '/' ||
                syscalls.PathWalk(devicePath).Dentry?.Inode is not IDeviceAnonymousSnapshotFactory)
                throw new NotSupportedException("Anonymous device snapshot factory is unavailable.");
            byte[] data = deviceAnonymous.CaptureAnonymousSnapshot();
            if (data == null || data.Length > 16 * 1024 * 1024)
                throw new NotSupportedException("Invalid anonymous device snapshot.");
            id = _ids.Count;
            _ids.Add(file, id);
            if (deviceAnonymous is ILostDeviceMappingSnapshot) _lostMappingIds.Add(file.OpenedInode, id);
            if (deviceAnonymous is ISingleDescriptionDeviceSnapshot) _singleDeviceDescriptions[file.OpenedInode] = file;
            _snapshot.Descriptions.Add(new FileDescriptionSnapshot { Id = id,
                Kind = deviceAnonymous is ILostDeviceMappingSnapshot ? LostDeviceMappingKind : DeviceAnonymousKind,
                GuestPath = devicePath, PrivateData = data, Flags = file.Flags, Position = file.Position });
            return id;
        }
        bool anonymous = binderArena || AnonymousFileCheckpoint.CanCapture(file.OpenedInode) ||
            IsDetachedSharedBacking((file.MmapIoFile ?? file).OpenedInode);
        var path = anonymous ? "" : guestPath(file);
        if (!anonymous && (string.IsNullOrEmpty(path) || path[0] != '/'))
            throw new NotSupportedException("A snapshot description needs an absolute guest path.");
        var entry = new FileDescriptionSnapshot
        {
            Id = _ids.Count, GuestPath = path, Flags = file.Flags, Position = file.Position
        };
        if (anonymous)
        {
            var inode = file.OpenedInode!;
            if (!_anonymousIds.TryGetValue(inode, out var anonymousId))
            {
                anonymousId = _snapshot.AnonymousFiles.Count;
                var state = new AnonymousFileCheckpoint();
                if (inode is PipeInode or EventFdInode)
                {
                    _deferredIo.Add((anonymousId, inode));
                    if (inode is PipeInode pipe) _capturedPipes.Add(pipe);
                }
                else
                {
                    var bytes = MaximumMemfdPageBytes - _memfdPageBytes;
                    state = binderArena
                        ? new AnonymousFileCheckpoint { BinderArena = TmpfsCheckpoint.CaptureDetached((TmpfsInode)inode, bytes) }
                        : AnonymousFileCheckpoint.Capture(inode, bytes);
                }
                _memfdPageBytes += state.ShmemBytes();
                if (_memfdPageBytes > MaximumMemfdPageBytes)
                    throw new NotSupportedException("Memfd resident page data exceeds the checkpoint limit.");
                _snapshot.AnonymousFiles.Add(state);
                _anonymousIds.Add(inode, anonymousId);
                if (inode is TimerFdInode timerFd && (state.ArmedTimerFd ?? state.TimerFd) is { } timerState)
                    _timerFds.Add((timerFd, timerState));
                if (inode is SignalFdInode signalFd) _signalFds.Add(signalFd);
            }
            entry.Kind = AnonymousKind;
            entry.AnonymousId = anonymousId;
        }
        else if (file.OpenedInode is HostInode or StaleSnapshotInode)
        {
            entry.Kind = HostKind;
            entry.Hostfs = HostfsSnapshotCodec.Capture(file);
            if (file.OpenedInode is HostInode host)
                RegisterGhostCandidate(host, file, entry);
        }
        else if (file.OpenedInode is GhostSnapshotInode ghost)
        {
            entry.Kind = HostKind;
            entry.Hostfs = ghost.Original with { Size = ghost.Size, Flags = file.Flags, Position = file.Position, IsStale = true };
            RegisterGhostCandidate(ghost, file, entry);
        }
        else if (path == "/" && GetRootDirectoryKind(file.LivePath, syscalls) is byte rootKind &&
                 file.Position == 0 && (file.Flags & FileFlags.O_ACCMODE) == FileFlags.O_RDONLY)
        {
            entry.Kind = RootDirectoryKind;
            entry.PrivateData = [rootKind];
        }
        else if (file.OpenedInode is TmpfsInode mountedInode && file.Mount is { } mount &&
                 mounts?.TryGetCapturedFilesystem(mount, out _) == true)
        {
            if (mountedInode.Type is not (InodeType.File or InodeType.Directory or InodeType.Symlink or InodeType.Socket) ||
                !ReferenceEquals(mountedInode, file.Dentry.Inode) || !ReferenceEquals(mountedInode.SuperBlock, mount.SB))
                throw new NotSupportedException("Open description has an unsupported mounted tmpfs inode.");
            entry.Kind = MountedTmpfsKind;
            entry.PrivateData = [];
            entry.MountedInode = CaptureMountedInode(mount, mountedInode, "open-description", path);
        }
        else if (TryCaptureDirectory(file, out var directory))
        {
            entry.Kind = DirectoryKind;
            entry.PrivateData = [];
            entry.Directory = directory;
        }
        else if (file.OpenedInode is TmpfsInode { Type: InodeType.File } && file.Mount?.IsReadOnly == true &&
                 (file.Flags & FileFlags.O_ACCMODE) == FileFlags.O_RDONLY && !file.IsPathOnly)
        {
            entry.Kind = ImmutableTmpfsKind;
            entry.PrivateData = ComputeImmutableFileHash(file);
        }
        else if (TryGetImmutableLayerIdentity(file, _layerDigests, out var layerIdentity))
        {
            entry.Kind = ImmutableLayerKind;
            entry.PrivateData = layerIdentity;
        }
        else if (file.OpenedInode is OverlayInode { Type: InodeType.File } && rootOverlay != null && syscalls != null)
        {
            var guestBytes = syscalls.GetAbsolutePathBytes(file.LivePath);
            PathLocation ResolveOverlay(byte[] bytes) => syscalls.PathWalker.PathWalk(bytes, bytes.Length);
            try
            {
                entry.OverlayFile = rootOverlay.CaptureOpenFile(file, guestBytes, ResolveOverlay);
                entry.Kind = OverlayUpperKind;
            }
            catch (Exception original) when (original is NotSupportedException or InvalidDataException)
            {
                // Only a genuinely replaced or missing pathname qualifies; never
                // turn an identity-validation failure on a visible file into a fallback.
                var rootMount = syscalls.RootMount;
                var current = ResolveOverlay(guestBytes);
                var upper = OverlayCheckpoint.GetPinnedUpperForCheckpoint(file, rootOverlay.SourceSuperBlock);
                if (rootMount == null || !ReferenceEquals(file.Mount, rootMount) ||
                    file.Dentry.Parent is not { } parent || !ReferenceEquals(parent.SuperBlock, rootOverlay.SourceSuperBlock) ||
                    !ReferenceEquals(file.Dentry.Inode, file.OpenedInode) ||
                    (current.IsValid && !ReferenceEquals(current.Mount, rootMount)) ||
                    !OverlayCheckpoint.GetAbsoluteOpenPath(file).AsSpan().SequenceEqual(guestBytes) ||
                    (current.IsValid && current.Dentry?.Inode is OverlayInode visible && ReferenceEquals(visible.UpperInode, upper)))
                    throw new NotSupportedException("Overlay pinned file lacks a distinct, root-mounted historical path.", original);
                var slash = Array.LastIndexOf(guestBytes, (byte)'/');
                if (slash < 0 || slash == guestBytes.Length - 1) throw new NotSupportedException("Invalid historical overlay path.");
                var parentPath = slash == 0 ? "/"u8.ToArray() : guestBytes[..slash];
                OverlayCheckpointDirectoryIdentity parentIdentity;
                List<OverlayHistoricalDirectory>? historical = null;
                try
                {
                    using var parentFile = new LinuxFile(new PathLocation(parent, rootMount), FileFlags.O_PATH);
                    parentIdentity = rootOverlay.CaptureOpenDirectory(parentFile, parentPath, ResolveOverlay);
                }
                catch (Exception parentFailure) when (parentFailure is NotSupportedException or InvalidDataException)
                {
                    var ancestry = new List<Dentry>(); var cursor = parent;
                    var seen = new HashSet<Dentry>(ReferenceEqualityComparer.Instance);
                    while (!ReferenceEquals(cursor, rootMount.Root))
                    {
                        if (!seen.Add(cursor) || ancestry.Count >= 256 || cursor.Parent == null || ReferenceEquals(cursor.Parent, cursor))
                            throw new NotSupportedException("Historical overlay parent ancestry is detached or cyclic.", parentFailure);
                        ancestry.Add(cursor); cursor = cursor.Parent;
                    }
                    ancestry.Reverse(); historical = [];
                    foreach (var ancestor in ancestry)
                    {
                        var (canonical, canonicalPath) = rootOverlay.FindCanonicalHistoricalDirectory(ancestor);
                        var location = ResolveOverlay(canonicalPath);
                        if (!location.IsValid || !ReferenceEquals(location.Mount, rootMount))
                            throw new NotSupportedException("Historical overlay parent canonical path is hidden by another mount.", parentFailure);
                        using var canonicalFile = new LinuxFile(new PathLocation(canonical, rootMount), FileFlags.O_PATH);
                        var identity = rootOverlay.CaptureOpenDirectory(canonicalFile, canonicalPath, ResolveOverlay);
                        if (!_historicalDirectoryIds.TryGetValue(ancestor, out var ancestorId))
                        { ancestorId = _historicalDirectoryIds.Count; _historicalDirectoryIds.Add(ancestor, ancestorId); }
                        historical.Add(new OverlayHistoricalDirectory { DentryId = ancestorId, Name = ancestor.Name.Bytes.ToArray(),
                            Unlinked = ancestor.IsUnlinkedFromNamespace, CanonicalDentry = ReferenceEquals(ancestor, canonical), Canonical = identity });
                    }
                    if (historical.Count == 0) throw new NotSupportedException("Historical overlay root cannot be detached.", parentFailure);
                    parentIdentity = historical[^1].Canonical;
                }
                if (!_pinnedDentryIds.TryGetValue(file.Dentry, out var dentryId))
                { dentryId = _pinnedDentryIds.Count; _pinnedDentryIds.Add(file.Dentry, dentryId); }
                entry.Kind = historical == null ? OverlayPinnedKind : OverlayHistoricalPinnedKind;
                entry.PinnedOverlay = new OverlayPinnedGraphIdentity { Backing = rootOverlay.CapturePinnedUpper(file),
                    Parent = parentIdentity, Name = file.Dentry.Name.Bytes.ToArray(), DentryId = dentryId,
                    Unlinked = file.Dentry.IsUnlinkedFromNamespace, HistoricalPath = guestBytes.ToArray(), HistoricalParents = historical };
            }
            entry.PrivateData = [];
        }
        else if (TryStatelessDevice(file.OpenedInode, path, out var device))
        {
            entry.Kind = StatelessDeviceKind;
            entry.PrivateData = [device];
        }
        else if (file.OpenedInode is ConsoleInode console)
        {
            entry.Kind = ConsoleKind;
            entry.PrivateData = [console.IsSnapshotInput ? (byte)1 : (byte)0];
        }
        else if (file.OpenedInode?.GetType() == typeof(ControllingTtyInode) && path == "/dev/tty")
        {
            if (file.PrivateData != null && !ReferenceEquals(file.PrivateData, syscalls?.Tty))
                throw new NotSupportedException("An open /dev/tty is bound to a separate terminal.");
            entry.Kind = ControllingTtyKind;
            entry.PrivateData = [file.PrivateData != null ? (byte)1 : (byte)0];
        }
        else if (file.OpenedInode is BinderDeviceInode)
        {
            if (file.IsPathOnly)
            {
                var visible = syscalls?.PathWalk(path) ?? default;
                if (file.PrivateData != null || !IsBinderDevicePath(path, file.OpenedInode) ||
                    !ReferenceEquals(visible.Dentry, file.Dentry) || !ReferenceEquals(visible.Mount, file.Mount))
                    throw new NotSupportedException("Binder path-only description has invalid device identity.");
                entry.Kind = BinderPathKind;
            }
            else { entry.Kind = BinderKind; _binderFiles.Add(entry.Id, file); }
            entry.PrivateData = [];
        }
        else if (ProcMountsCheckpoint.Supports(file.OpenedInode))
        {
            if (path != "/proc/mounts" || syscalls == null)
                throw new NotSupportedException("Proc mounts file requires the captured root runtime.");
            var visibleProc = syscalls.PathWalk("/proc");
            if (visibleProc.Mount == null || !ReferenceEquals(visibleProc.Mount, file.Mount) ||
                !ReferenceEquals(visibleProc.Dentry, visibleProc.Mount.Root))
                throw new NotSupportedException("A hidden proc mounts description cannot be checkpointed.");
            entry.Kind = ProcMountsCheckpoint.Kind;
            entry.PrivateData = ProcMountsCheckpoint.Capture(file);
        }
        else if (ProcStatCheckpoint.Supports(file.OpenedInode))
        {
            var proc = syscalls?.PathWalk("/proc") ?? default;
            if (proc.Mount == null || !ReferenceEquals(proc.Mount, file.Mount) ||
                !ReferenceEquals(proc.Dentry, proc.Mount.Root) || file.Dentry.IsUnlinkedFromNamespace)
                throw new NotSupportedException("A hidden or detached proc stat description cannot be checkpointed.");
            var state = ProcStatCheckpoint.Capture(file);
            if (!MatchesProcStatPath(path, state) || !file.TryGetGuestPath(out var actualPath) || actualPath != path)
                throw new NotSupportedException("Proc stat path does not match the target process.");
            entry.Kind = ProcStatCheckpoint.Kind;
            entry.PrivateData = state;
            _procStatPids.Add(BinaryPrimitives.ReadInt32LittleEndian(state));
        }
        else if (file.OpenedInode is IFilePrivateSnapshot codec)
        {
            if (string.IsNullOrEmpty(codec.SnapshotKind) || codec.SnapshotKind is HostKind or ConsoleKind or ControllingTtyKind or ImmutableTmpfsKind or
                    ImmutableLayerKind or MountedTmpfsKind or OverlayUpperKind or OverlayPinnedKind or OverlayHistoricalPinnedKind or
                    RootDirectoryKind or DirectoryKind or StatelessDeviceKind or AnonymousKind or DeviceAnonymousKind or LostDeviceMappingKind or
                    LegacyBinderKind or BinderKind or ExtendedBinderKind or QueuedBinderKind or ClosedBinderOwnerKind or
                    OrphanBinderDeathsKind or BinderParcelFdsKind or BinderPathKind or
                    EpollKind or UnixSocketKind or DmaBufferKind or InotifyKind or NetlinkKind or
                    IdlePrivateSocketKind or FreshPrivateListenerKind or LostExternalStreamKind or LostPendingStreamKind or LostExternalDatagramKind or HostlessDatagramKind or ProcMountsCheckpoint.Kind or ProcStatCheckpoint.Kind)
                throw new NotSupportedException("Invalid file-private codec kind.");
            entry.Kind = codec.SnapshotKind;
            // Evdev readiness may be registered with an epoll that is still
            // being discovered. Validate its waiters only once the complete
            // captured epoll set is known in Snapshot's capture scope.
            if (codec is EvdevInode)
            {
                entry.PrivateData = [];
                _deferredEvdev.Add((entry, file, codec));
            }
            else entry.PrivateData = codec.CaptureFilePrivateSnapshot(file);
            if (entry.PrivateData == null || entry.PrivateData.Length > 16 * 1024 * 1024)
                throw new NotSupportedException("Invalid file-private snapshot size.");
        }
        else throw new NotSupportedException($"Unsupported open description at {path}.");
        id = entry.Id;
        _ids.Add(file, id);
        _snapshot.Descriptions.Add(entry);
        return id;
    }

    internal static bool MatchesProcStatPath(string path, byte[]? state)
    {
        if (state is not { Length: >= sizeof(int) and <= 1_048_580 }) return false;
        int pid = BinaryPrimitives.ReadInt32LittleEndian(state);
        return pid > 0 && path == string.Create(CultureInfo.InvariantCulture, $"/proc/{pid}/stat");
    }

    private CheckpointMountedInode CaptureMountedInode(Mount mount, Inode inode, string context, string? path)
    {
        var hasId = mounts?.TryGetCheckpointMountId(mount, out _) == true;
        var id = hasId && mounts!.TryGetCheckpointMountId(mount, out var foundId) ? foundId : 0;
        var captured = mounts?.TryGetCapturedFilesystem(mount, out var filesystem) == true ? filesystem : null;
        if (!hasId || captured == null || (context != "open-description" && inode.LinkCount == 0) ||
            !captured.Inodes.Any(record => record.Id == inode.Ino))
            throw new NotSupportedException($"Mounted inode is absent from the saved namespace: context={context}, " +
                $"path={path ?? "<unavailable>"}, kind={inode.GetType().Name}, type={inode.Type}, ino={inode.Ino}, " +
                $"nlink={inode.LinkCount}, mount-id={(hasId ? id.ToString() : "none")}, " +
                $"mount-fstype={mount.FsType}, same-superblock={ReferenceEquals(inode.SuperBlock, mount.SB)}, " +
                $"filesystem-captured={captured != null}.");
        return new CheckpointMountedInode(id, inode.Ino);
    }

    internal bool TryCaptureMountedDirectory(PathLocation location, out CheckpointMountedInode? identity)
    {
        identity = null;
        if (location.Mount is not { } mount || location.Dentry?.Inode is not TmpfsInode { Type: InodeType.Directory } inode ||
            mounts?.TryGetCapturedFilesystem(mount, out _) != true)
            return false;
        identity = CaptureMountedInode(mount, inode, "directory", LinuxFile.TryBuildGuestPath(location.Dentry, mount, out var path) ? path : null);
        return true;
    }

    internal bool TryCaptureDirectory(LinuxFile file, out CheckpointDirectoryIdentity? identity)
    {
        identity = null;
        if (syscalls == null || file.OpenedInode is not { Type: InodeType.Directory } inode) return false;
        PathLocation Resolve(byte[] path) => syscalls.PathWalker.PathWalk(path, path.Length);
        if (inode is LayerInode)
            identity = new CheckpointDirectoryIdentity { Layer = LayerDirectoryCheckpoint.Capture(file,
                syscalls.GetAbsolutePathBytes(file.LivePath), Resolve, layer => GetLayerDigest(layer, _layerDigests)) };
        else if (inode is OverlayInode && rootOverlay != null)
            identity = new CheckpointDirectoryIdentity { Overlay = rootOverlay.CaptureOpenDirectory(file,
                syscalls.GetAbsolutePathBytes(file.LivePath), Resolve) };
        return identity != null;
    }

    private InotifyWatchTarget CaptureWatchTarget(Inode inode, Dentry? dentry, Mount? watchMount)
    {
        if (mounts != null && syscalls != null)
            foreach (var mount in syscalls.Mounts)
                if (ReferenceEquals(mount.SB, inode.SuperBlock) && ReferenceEquals(mount.Root, mount.SB.Root) &&
                    mounts.TryGetCapturedFilesystem(mount, out _))
                    return new InotifyWatchTarget { Mounted = CaptureMountedInode(mount, inode, "inotify-watch", dentry != null && watchMount != null &&
                        LinuxFile.TryBuildGuestPath(dentry, watchMount, out var watchPath) ? watchPath : null) };
        if (rootOverlay != null && syscalls != null && inode is OverlayInode overlay &&
            inode.Type == InodeType.Directory && dentry != null && watchMount != null &&
            ReferenceEquals(inode.SuperBlock, syscalls.RootMount?.SB))
        {
            var pathBytes = syscalls.GetAbsolutePathBytes(new PathLocation(dentry, watchMount));
            return new InotifyWatchTarget { OverlayDirectory = InotifyInode.CaptureOverlayDirectoryWatch(
                rootOverlay, overlay, dentry, watchMount, pathBytes,
                path => syscalls.PathWalker.PathWalk(path, path.Length)) };
        }
        var path = "<unavailable>";
        if (dentry != null && watchMount != null && LinuxFile.TryBuildGuestPath(dentry, watchMount, out var guestPath))
            path = guestPath;
        throw new NotSupportedException($"Inotify watch target {path} ({inode.GetType().Name}, {inode.Type}, " +
            $"sb={inode.SuperBlock.GetType().Name}, ino={inode.Ino}) has no supported captured identity.");
    }

    private void CaptureFileLocks()
    {
        var seen = new HashSet<FileLockState>(ReferenceEqualityComparer.Instance);
        _snapshot.Locks.Clear();
        foreach (var (file, id) in _ids)
        {
            var locks = file.OpenedInode?.GetCheckpointFileLocks();
            if (locks == null || !locks.HasSnapshotUnsupportedState() || !seen.Add(locks)) continue;
            if (file.OpenedInode is HostInode or StaleSnapshotInode or GhostSnapshotInode)
                throw new NotSupportedException("Held file locks on external Hostfs are unsupported.");
            var state = locks.CaptureCheckpoint(
                process => _capturedProcesses?.Contains(process) == true && ProcessHasLockDomain(process, locks) ? process.TGID : 0,
                owner => _ids.TryGetValue(owner, out var ownerId) && ReferenceEquals(owner.OpenedInode?.GetCheckpointFileLocks(), locks) ? ownerId : -1);
            _snapshot.Locks.Add(id, state);
        }
    }

    internal static bool ProcessHasLockDomain(Process process, FileLockState locks) =>
        process.Syscalls?.FDs.Values.Any(file => ReferenceEquals(file.OpenedInode?.GetCheckpointFileLocks(), locks)) == true;

    private int CaptureUnixSocketPath(UnixSocketInode socket)
    {
        if (syscalls == null || socket.GetLocalSunPathRaw() is not { Length: > 0 } raw)
            throw new NotSupportedException("A Unix pathname socket requires a saved tmpfs mount.");
        var name = raw.AsSpan();
        int terminator = name.IndexOf((byte)0);
        if (terminator >= 0) name = name[..terminator];
        if (!socket.TryGetCheckpointPathBinding(syscalls, name, out var inode))
            throw new NotSupportedException("The Unix socket binding is no longer at its original absolute path.");
        var path = name.ToArray();
        var location = syscalls.PathWalker.PathWalk(path, path.Length);
        if (location.Mount == null || !ReferenceEquals(location.Dentry?.Inode, inode))
            throw new NotSupportedException("The Unix socket binding cannot be identified in the mount graph.");
        int id = _snapshot.UnixSocketPaths.Count + _snapshot.UnixOverlaySocketPaths.Count + 1;
        if (inode is OverlayInode && rootOverlay != null && syscalls.RootMount is { } root && ReferenceEquals(location.Mount, root))
            _snapshot.UnixOverlaySocketPaths.Add(id, rootOverlay.CaptureSocketBinding(location, path, root));
        else
            _snapshot.UnixSocketPaths.Add(id, CaptureMountedInode(location.Mount, inode!, "unix-binding", System.Text.Encoding.UTF8.GetString(path)));
        return id;
    }
    internal static bool TryGetImmutableLayerIdentity(LinuxFile file, Dictionary<LayerSuperBlock, byte[]> digests,
        out byte[]? identity)
    {
        identity = null;
        if (file.IsPathOnly || (file.Flags & FileFlags.O_ACCMODE) != FileFlags.O_RDONLY)
            return false;

        var layer = file.OpenedInode as LayerInode;
        bool overlayBacked = file.OpenedInode is OverlayInode;
        if (file.OpenedInode is OverlayInode overlay &&
            (overlay.UpperInode != null || !overlay.TryGetCheckpointLowerBacking(file, out layer) ||
             !ReferenceEquals(overlay.LowerInode, layer)))
            return false;
        if (layer is not { Type: InodeType.File, SuperBlock: LayerSuperBlock superBlock }) return false;
        var digest = GetLayerDigest(superBlock, digests);

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(digest);
        hash.AppendData(overlayBacked ? [1] : [0]);
        hash.AppendData(Encoding.UTF8.GetBytes(layer.CheckpointPath));
        identity = hash.GetHashAndReset();
        return true;
    }

    internal static byte[] GetLayerDigest(LayerSuperBlock layer, Dictionary<LayerSuperBlock, byte[]> digests)
    {
        if (!digests.TryGetValue(layer, out var digest))
            digests.Add(layer, digest = OverlayCheckpoint.LayerDigest(layer));
        return digest;
    }

    private void CaptureDeferredIo()
    {
        if (_deferredIo.Count == 0) return;
        long capacity = _anonymousPipeCapacity;
        foreach (var (id, inode) in _deferredIo)
        {
            var state = AnonymousFileCheckpoint.Capture(inode, 0);
            capacity += state.Pipe?.Capacity ?? 0;
            if (capacity > MaximumAnonymousPipeBytes)
                throw new NotSupportedException("Anonymous pipe capacity exceeds the checkpoint limit.");
            _snapshot.AnonymousFiles[id] = state;
        }
        _anonymousPipeCapacity = capacity;
        _deferredIo.Clear();
    }
    internal static bool TryStatelessDevice(Inode? inode, string path, out byte kind)
    {
        kind = 0;
        if (inode == null || inode.Type != InodeType.CharDev) return false;
        if (path == "/dev/null" && inode.GetType() == typeof(NullInode) && inode.Rdev == 0x0103) kind = 1;
        else if (path == "/dev/zero" && inode.GetType() == typeof(ZeroInode) && inode.Rdev == 0x0105) kind = 2;
        else if ((path == "/dev/random" || path == "/dev/urandom") &&
                 inode.GetType() == typeof(RandomInode) && inode.Rdev == 0x0109)
            kind = path == "/dev/random" ? (byte)3 : (byte)4;
        else if (path == "/dev/dma_heap/system" && inode.GetType() == typeof(DmaHeapDeviceInode) && inode.Rdev == 0xf900)
            kind = 5;
        else if (path == "/dev/hw_random" && inode.GetType() == typeof(RandomInode) && inode.Rdev == 0x0ab7)
            kind = 6;
        return kind != 0;
    }

    internal static byte? GetRootDirectoryKind(PathLocation location, SyscallManager? syscalls)
    {
        var mount = syscalls?.RootMount;
        if (mount == null || !ReferenceEquals(location.Mount, mount) || !ReferenceEquals(location.Dentry, mount.Root) ||
            location.Dentry?.Inode?.Type != InodeType.Directory)
            return null;
        return mount.SB switch
        {
            OverlaySuperBlock => 1,
            LayerSuperBlock => 2,
            TmpfsSuperBlock => 3,
            _ => null
        };
    }

    private void RegisterGhostCandidate(Inode inode, LinuxFile file, FileDescriptionSnapshot entry)
    {
        if (!_hostDescriptions.TryGetValue(inode, out var descriptions))
            _hostDescriptions.Add(inode, descriptions = []);
        descriptions.Add(entry);
        if (_ghostIds.TryGetValue(inode, out var existing)) { entry.GhostId = existing; return; }
        var budget = (int)Math.Min(16 * 1024 * 1024, 64 * 1024 * 1024 - _ghostBytes);
        byte[]? content = null;
        if (budget < 0) return;
        if (inode is HostInode host)
            _ = host.TryCaptureUnlinkedSnapshot(file, budget, out content);
        else if (inode is GhostSnapshotInode && inode.Size <= (ulong)budget)
        {
            var bytes = new byte[(int)inode.Size];
            var offset = 0;
            while (offset < bytes.Length)
            {
                var count = Math.Min(65536, bytes.Length - offset);
                if (inode.ReadToHost(null, file, bytes.AsSpan(offset, count), offset) != count) return;
                offset += count;
            }
            content = bytes;
        }
        if (content == null) return;
        var id = _snapshot.Ghosts.Count;
        _ghostIds.Add(inode, id);
        _snapshot.Ghosts.Add(new GhostFileSnapshot { Id = id, Content = content });
        _ghostBytes += content.Length;
        foreach (var previous in descriptions) previous.GhostId = id;
    }

    internal static byte[] ComputeImmutableFileHash(LinuxFile file)
    {
        var inode = file.OpenedInode ?? throw new InvalidDataException("Missing inode.");
        if (inode.Size > 256UL * 1024 * 1024) throw new NotSupportedException("Immutable file is too large.");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[65536];
        long offset = 0;
        while ((ulong)offset < inode.Size)
        {
            var count = (int)Math.Min((ulong)buffer.Length, inode.Size - (ulong)offset);
            var read = inode.ReadToHost(null, file, buffer.AsSpan(0, count), offset);
            if (read != count) throw new IOException("Could not read immutable file for snapshot verification.");
            hash.AppendData(buffer, 0, count);
            offset += count;
        }
        return hash.GetHashAndReset();
    }

}

/// <summary>Owns one reference per restored description. Each GetOwnedReference
/// returns an additional reference for the caller to transfer to its FD or VMA.</summary>
public sealed class FileGraphRestoreContext : IDisposable
{
#if FIBER_NATIVE_KERNEL
    private readonly NativeRestoreFiles _nativeGraph = new();
    private readonly List<AnonVma> _snapshotAnonRoots = [];
    internal AnonVma RestoreAnonRoot(int id, MemoryRuntimeContext context)
    {
        var action = _nativeGraph.Root(id, _snapshotAnonRoots.Count, out var slot);
        if (action == 0) throw new InvalidDataException("Invalid checkpoint anonymous root ID.");
        if (action == 2)
        {
            try { _snapshotAnonRoots.Add(new AnonVma(context)); }
            catch { _nativeGraph.CancelRoot(id); throw; }
        }
        return _snapshotAnonRoots[slot];
    }
    internal void ValidatePrivateBinding(int backingId, int rootId, uint index)
    {
        if (!_nativeGraph.Binding(backingId, rootId, index))
            throw new InvalidDataException("Checkpoint private backing has conflicting owners.");
    }
    private IReadOnlyList<byte[]> _snapshotPrivatePageData = [];
    internal byte[] PrivatePageData(int id)
    {
        var length = id > 0 && id <= _snapshotPrivatePageData.Count ? _snapshotPrivatePageData[id - 1]?.Length ?? -1 : -1;
        return NativeRestoreFiles.ValidPageData(id, _snapshotPrivatePageData.Count, length)
            ? _snapshotPrivatePageData[id - 1] : throw new InvalidDataException("Invalid checkpoint private backing ID.");
    }
    internal bool TryGetPrivatePage(int id, out IntPtr pointer)
    {
        pointer = IntPtr.Zero;
        return _nativeGraph.Page(id, ref pointer, false);
    }
    internal void RememberPrivatePage(int id, IntPtr pointer)
    {
        if (!_nativeGraph.Page(id, ref pointer, true)) throw new InvalidDataException("Duplicate checkpoint private backing ID.");
    }
#else
    private readonly Dictionary<int, AnonVma> _snapshotAnonRoots = [];
    internal AnonVma RestoreAnonRoot(int id, MemoryRuntimeContext context)
    {
        if (id <= 0) throw new InvalidDataException("Invalid checkpoint anonymous root ID.");
        if (!_snapshotAnonRoots.TryGetValue(id, out var root))
            _snapshotAnonRoots.Add(id, root = new AnonVma(context));
        return root;
    }
    private readonly Dictionary<int, (int Root, uint Index)> _snapshotPrivateBindings = [];
    internal void ValidatePrivateBinding(int backingId, int rootId, uint index)
    {
        var binding = (rootId, index);
        if (_snapshotPrivateBindings.TryGetValue(backingId, out var existing))
        {
            if (existing != binding) throw new InvalidDataException("Checkpoint private backing has conflicting owners.");
        }
        else _snapshotPrivateBindings.Add(backingId, binding);
    }
    private readonly Dictionary<int, IntPtr> _snapshotPrivatePages = [];
    private IReadOnlyList<byte[]> _snapshotPrivatePageData = [];
    internal byte[] PrivatePageData(int id) => id > 0 && id <= _snapshotPrivatePageData.Count && _snapshotPrivatePageData[id - 1]?.Length == 4096
        ? _snapshotPrivatePageData[id - 1] : throw new InvalidDataException("Invalid checkpoint private backing ID.");
    internal bool TryGetPrivatePage(int id, out IntPtr pointer) => _snapshotPrivatePages.TryGetValue(id, out pointer);
    internal void RememberPrivatePage(int id, IntPtr pointer)
    {
        if (id <= 0 || !_snapshotPrivatePages.TryAdd(id, pointer))
            throw new InvalidDataException("Duplicate checkpoint private backing ID.");
    }

#endif

    private readonly IReadOnlyList<List<int>> _sharedFutexFiles;
    private readonly Dictionary<int, FileDescriptionSnapshot> _entries = [];
#if FIBER_NATIVE_KERNEL
    private readonly NativeRestoreFileObjects _files;
#else
    private readonly Dictionary<int, LinuxFile> _files = [];
#endif
    private readonly Dictionary<int, GhostFileSnapshot> _ghosts = [];
    private readonly Dictionary<int, Dentry> _ghostDentries = [];
    private readonly Dictionary<int, Inode> _anonymousInodes = [];
    private readonly Dictionary<int, Dentry> _detachedShmemDentries = [];
    private readonly List<(TimerFdInode Inode, TimerFdFileCheckpoint State)> _timerFds = [];
    private readonly Dictionary<LayerSuperBlock, byte[]> _layerDigests;
    private TmpfsSuperBlock? _ghostSuperBlock;
    private readonly Func<FileDescriptionSnapshot, PathLocation> _resolve;
    private readonly IReadOnlyList<AnonymousFileCheckpoint> _anonymousFiles;
    private readonly IReadOnlyList<BinderDeviceCheckpoint> _binderDevices;
    private readonly IReadOnlyDictionary<int, EpollCheckpoint> _epolls;
    private readonly List<int> _epollRestoreOrder;
    private readonly UnixSocketCheckpoint _unixSockets;
    private readonly IReadOnlyDictionary<int, int> _socketDescriptions;
    private readonly IReadOnlyDictionary<int, CheckpointMountedInode> _socketPaths;
    private readonly IReadOnlyDictionary<int, OverlayCheckpointSocketIdentity> _overlaySocketPaths;
    private readonly IReadOnlyDictionary<int, DmaHeapBufferCheckpoint> _dmaBuffers;
    private readonly IReadOnlyDictionary<int, InotifyCheckpoint> _inotify;
    private readonly IReadOnlyDictionary<int, NetlinkSocketCheckpoint> _netlinkSockets;
    private readonly IReadOnlyDictionary<int, NetstackIdleSocketCheckpoint> _idlePrivateSockets;
    private readonly IReadOnlyDictionary<int, NetstackFreshListenerCheckpoint> _freshPrivateListeners;
    private readonly IReadOnlyDictionary<int, NetstackLostExternalStreamCheckpoint> _lostExternalStreams;
    private readonly IReadOnlyDictionary<int, NetstackLostExternalDatagramCheckpoint> _privateDatagrams;
    private readonly IReadOnlyDictionary<int, FileLockCheckpoint> _locks;
    private Dictionary<int, UnixSocketInode>? _restoredSockets;
    private readonly SyscallManager? _syscalls;
    private readonly KernelScheduler? _scheduler;
    private readonly CheckpointDynamicMountRestore? _mounts;
    private readonly OverlayCheckpointRestore? _rootOverlay;
    private readonly bool _capturedManagedNat;
    private bool _disposed;
    internal IReadOnlyList<(TimerFdInode Inode, TimerFdFileCheckpoint State)> RestoredTimerFds => _timerFds;
    internal IReadOnlyCollection<NetstackSocketInode> RestoredNetstackDatagrams => _files
        .Where(pair => _entries[pair.Key].Kind is FileGraphCaptureContext.LostExternalDatagramKind or FileGraphCaptureContext.HostlessDatagramKind)
        .Select(pair => (NetstackSocketInode)pair.Value.OpenedInode!).ToArray();

    public FileGraphRestoreContext(FileGraphSnapshot snapshot, Func<FileDescriptionSnapshot, PathLocation> resolvePath,
        SyscallManager? syscalls = null, KernelScheduler? scheduler = null, CheckpointDynamicMountRestore? mounts = null,
        OverlayCheckpointRestore? rootOverlay = null, bool isolatedPrivateNetwork = false, bool allowExternalTcpLoss = false,
        bool allowPrivateDatagrams = false, bool allowExternalUdpLoss = false, bool aggregatePrivateNetwork = false)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
#if FIBER_NATIVE_KERNEL
        _files = new NativeRestoreFileObjects(_nativeGraph);
#endif
        _snapshotPrivatePageData = snapshot.PrivatePages ?? throw new InvalidDataException("Invalid private page table.");
        _sharedFutexFiles = snapshot.SharedFutexFiles ?? throw new InvalidDataException("Missing shared futex identity table.");
        if ((snapshot.AggregatePrivateNetworkCursor != null) != aggregatePrivateNetwork ||
            snapshot.AggregatePrivateNetworkCursor is < 49152)
            throw new InvalidDataException("Aggregate private network requires explicit coordinated restore.");
        _resolve = resolvePath ?? throw new ArgumentNullException(nameof(resolvePath));
        _syscalls = syscalls;
        _scheduler = scheduler;
        _mounts = mounts;
        _rootOverlay = rootOverlay;
        _capturedManagedNat = isolatedPrivateNetwork;
        _layerDigests = rootOverlay?.Checkpoint.CreateLayerDigestCache(rootOverlay.SuperBlock) ?? new(ReferenceEqualityComparer.Instance);
        if (snapshot.Descriptions == null || snapshot.Descriptions.Count > 65536 || snapshot.Ghosts == null || snapshot.Ghosts.Count > 65536)
            throw new InvalidDataException("Invalid file graph.");
        ValidateAnonymousReferences(snapshot, capturing: false);
        _anonymousFiles = snapshot.AnonymousFiles;
        _binderDevices = snapshot.BinderDevices ?? throw new InvalidDataException("Missing Binder checkpoint table.");
        _epolls = snapshot.Epolls ?? throw new InvalidDataException("Missing epoll checkpoint table.");
        _unixSockets = snapshot.UnixSockets ?? throw new InvalidDataException("Missing Unix socket checkpoint table.");
        _socketDescriptions = snapshot.UnixSocketDescriptions ?? throw new InvalidDataException("Missing Unix socket descriptions.");
        _socketPaths = snapshot.UnixSocketPaths ?? throw new InvalidDataException("Missing Unix socket paths.");
        _overlaySocketPaths = snapshot.UnixOverlaySocketPaths ?? throw new InvalidDataException("Missing overlay Unix socket paths.");
        _dmaBuffers = snapshot.DmaBuffers ?? throw new InvalidDataException("Missing DMA buffer checkpoint table.");
        _inotify = snapshot.InotifyDevices ?? throw new InvalidDataException("Missing inotify checkpoint table.");
        _netlinkSockets = snapshot.NetlinkSockets ?? throw new InvalidDataException("Missing netlink checkpoint table.");
        _idlePrivateSockets = snapshot.IdlePrivateSockets ?? throw new InvalidDataException("Missing private network socket table.");
        _freshPrivateListeners = snapshot.FreshPrivateListeners ?? throw new InvalidDataException("Missing private listener table.");
        if (_freshPrivateListeners.Count > 1 || (_freshPrivateListeners.Count != 0 && !isolatedPrivateNetwork))
            throw new InvalidDataException("Fresh private listeners require an isolated private namespace.");
        _lostExternalStreams = snapshot.LostExternalStreams ?? throw new InvalidDataException("Missing external TCP loss table.");
        if (_lostExternalStreams.Count != 0 && !allowExternalTcpLoss)
            throw new InvalidDataException("External TCP loss requires explicit admission.");
        _privateDatagrams = snapshot.PrivateDatagrams ?? throw new InvalidDataException("Missing private UDP socket table.");
        if (_privateDatagrams.Count != 0 && !allowPrivateDatagrams)
            throw new InvalidDataException("Private UDP sockets require explicit admission.");
        if (!allowExternalUdpLoss && _privateDatagrams.Values.Any(state => state?.HostTrafficLost == true))
            throw new InvalidDataException("External UDP loss requires explicit admission.");
        _locks = snapshot.Locks ?? throw new InvalidDataException("Missing file lock checkpoint table.");
        if (_binderDevices.Count > 3 || (_binderDevices.Count != 0 && (_syscalls == null || _scheduler == null)))
            throw new InvalidDataException("Binder checkpoint requires a destination runtime and scheduler.");
        if (_anonymousFiles.Count != 0 && (_syscalls == null || _scheduler == null))
            throw new InvalidDataException("Anonymous checkpoint files require a destination runtime and scheduler.");
        long totalGhostBytes = 0;
        foreach (var ghost in snapshot.Ghosts)
        {
#if FIBER_NATIVE_KERNEL
            if (ghost == null || ghost.Content == null || !NativeRestoreFiles.GhostBudget(ghost.Id, ghost.Content.Length, totalGhostBytes) ||
                !_ghosts.TryAdd(ghost.Id, ghost)) throw new InvalidDataException("Invalid ghost file or data budget.");
            totalGhostBytes += ghost.Content.Length;
#else
            if (ghost == null || ghost.Id < 0 || ghost.Content == null || ghost.Content.Length > 16 * 1024 * 1024 ||
                !_ghosts.TryAdd(ghost.Id, ghost)) throw new InvalidDataException("Invalid ghost file.");
            totalGhostBytes += ghost.Content.Length;
            if (totalGhostBytes > 64 * 1024 * 1024) throw new InvalidDataException("Ghost file data exceeds limit.");
#endif
        }
        var ghostIdentities = new Dictionary<int, HostfsFileSnapshot>();
        foreach (var entry in snapshot.Descriptions)
        {
            if (entry == null ||
#if FIBER_NATIVE_KERNEL
                !NativeRestoreFiles.DescriptionFields(entry.Id, true, !string.IsNullOrEmpty(entry.Kind), entry.Position, (uint)entry.Flags) ||
#else
                entry.Id < 0 || string.IsNullOrEmpty(entry.Kind) || entry.Position < 0 ||
                (entry.Flags & FileFlags.O_ACCMODE) == FileFlags.O_ACCMODE ||
#endif
#if FIBER_NATIVE_KERNEL
                !_nativeGraph.Description(entry.Id))
#else
                !_entries.TryAdd(entry.Id, entry))
#endif
                throw new InvalidDataException("Invalid file graph description.");
#if FIBER_NATIVE_KERNEL
            _entries.Add(entry.Id, entry);
#endif
            if ((entry.Kind == FileGraphCaptureContext.MountedTmpfsKind) != (entry.MountedInode != null) ||
                (entry.MountedInode is { } mounted && (mounted.MountId <= 0 || mounted.InodeId == 0 || _mounts == null)))
                throw new InvalidDataException("Invalid mounted tmpfs description.");
            if ((entry.Kind == FileGraphCaptureContext.OverlayUpperKind) != (entry.OverlayFile != null) ||
                (entry.OverlayFile != null && _rootOverlay == null))
                throw new InvalidDataException("Invalid overlay file description.");
            if ((entry.Kind is FileGraphCaptureContext.OverlayPinnedKind or FileGraphCaptureContext.OverlayHistoricalPinnedKind) != (entry.PinnedOverlay != null) ||
                (entry.PinnedOverlay != null && (_rootOverlay == null || entry.PinnedOverlay.Backing == null ||
                    entry.PinnedOverlay.Parent == null || entry.PinnedOverlay.Name == null || entry.PinnedOverlay.DentryId < 0 ||
                    (entry.Kind == FileGraphCaptureContext.OverlayHistoricalPinnedKind) != (entry.PinnedOverlay.HistoricalParents != null))))
                throw new InvalidDataException("Invalid pinned overlay file description.");
            if ((entry.Kind == FileGraphCaptureContext.DirectoryKind) != (entry.Directory != null) ||
                (entry.Directory != null && (entry.Position != 0 || entry.PrivateData?.Length != 0)))
                throw new InvalidDataException("Invalid directory description.");
            if (entry.Kind == FileGraphCaptureContext.AnonymousKind) continue;
            if (entry.Kind is FileGraphCaptureContext.DeviceAnonymousKind or FileGraphCaptureContext.LostDeviceMappingKind)
            {
                if (_syscalls == null || _scheduler == null || string.IsNullOrEmpty(entry.GuestPath) ||
                    entry.GuestPath[0] != '/' || entry.PrivateData == null || entry.PrivateData.Length > 16 * 1024 * 1024 ||
                    entry.Hostfs != null || entry.GhostId.HasValue || (entry.Flags & FileFlags.O_PATH) != 0)
                    throw new InvalidDataException("Invalid anonymous device description.");
                continue;
            }
            if (entry.Kind == FileGraphCaptureContext.DmaBufferKind)
            {
                if (entry.GuestPath != "" || entry.PrivateData != null || entry.Hostfs != null || entry.GhostId.HasValue ||
                    (entry.Flags & FileFlags.O_PATH) != 0 || !_dmaBuffers.ContainsKey(entry.Id))
                    throw new InvalidDataException("Invalid DMA buffer descriptor.");
                continue;
            }
            if (entry.Kind == FileGraphCaptureContext.InotifyKind)
            {
                if (entry.GuestPath != "" || entry.PrivateData != null || entry.Hostfs != null || entry.GhostId.HasValue ||
                    (entry.Flags & (FileFlags.O_PATH | FileFlags.O_ACCMODE)) != FileFlags.O_RDONLY || !_inotify.ContainsKey(entry.Id))
                    throw new InvalidDataException("Invalid inotify descriptor.");
                continue;
            }
            if (entry.Kind == FileGraphCaptureContext.NetlinkKind)
            {
                if (entry.GuestPath != "" || entry.PrivateData != null || entry.Hostfs != null || entry.GhostId.HasValue ||
                    (entry.Flags & (FileFlags.O_PATH | FileFlags.O_ACCMODE)) != FileFlags.O_RDWR || !_netlinkSockets.ContainsKey(entry.Id))
                    throw new InvalidDataException("Invalid netlink descriptor.");
                continue;
            }
            if (entry.Kind is FileGraphCaptureContext.IdlePrivateSocketKind or FileGraphCaptureContext.FreshPrivateListenerKind)
            {
                if (entry.GuestPath != "" || entry.PrivateData != null || entry.Hostfs != null || entry.GhostId.HasValue ||
                    (entry.Flags & (FileFlags.O_PATH | FileFlags.O_ACCMODE)) != FileFlags.O_RDWR ||
                    (entry.Kind == FileGraphCaptureContext.IdlePrivateSocketKind
                        ? !_idlePrivateSockets.ContainsKey(entry.Id) : !_freshPrivateListeners.ContainsKey(entry.Id)))
                    throw new InvalidDataException("Invalid private network socket description.");
                continue;
            }
            if (entry.Kind is FileGraphCaptureContext.LostExternalStreamKind or FileGraphCaptureContext.LostPendingStreamKind)
            {
                if (entry.GuestPath != "" || entry.PrivateData != null || entry.Hostfs != null || entry.GhostId.HasValue ||
                    (entry.Flags & (FileFlags.O_PATH | FileFlags.O_ACCMODE)) != FileFlags.O_RDWR ||
                    (entry.Kind == FileGraphCaptureContext.LostPendingStreamKind && (entry.Flags & FileFlags.O_NONBLOCK) == 0) ||
                    !_lostExternalStreams.ContainsKey(entry.Id))
                    throw new InvalidDataException("Invalid external TCP loss description.");
                continue;
            }
            if (entry.Kind is FileGraphCaptureContext.LostExternalDatagramKind or FileGraphCaptureContext.HostlessDatagramKind)
            {
                if (entry.GuestPath != "" || entry.PrivateData != null || entry.Hostfs != null || entry.GhostId.HasValue ||
                    (entry.Flags & (FileFlags.O_PATH | FileFlags.O_ACCMODE)) != FileFlags.O_RDWR ||
                    !_privateDatagrams.TryGetValue(entry.Id, out var datagram) || datagram == null ||
                    datagram.HostTrafficLost != (entry.Kind == FileGraphCaptureContext.LostExternalDatagramKind))
                    throw new InvalidDataException("Invalid private UDP loss marker or description.");
                continue;
            }
            if (entry.Kind is FileGraphCaptureContext.EpollKind or FileGraphCaptureContext.UnixSocketKind)
            {
                if (entry.GuestPath != "" || entry.PrivateData != null || entry.Hostfs != null || entry.GhostId.HasValue ||
                    (entry.Flags & (FileFlags.O_PATH | FileFlags.O_ACCMODE)) != FileFlags.O_RDWR ||
                    (entry.Kind == FileGraphCaptureContext.EpollKind ? !_epolls.ContainsKey(entry.Id) : !_socketDescriptions.ContainsKey(entry.Id)))
                    throw new InvalidDataException("Invalid anonymous descriptor in the file graph.");
                continue;
            }
            if (string.IsNullOrEmpty(entry.GuestPath) || entry.GuestPath[0] != '/' ||
                (entry.Kind == FileGraphCaptureContext.HostKind
                    ? entry.Hostfs == null || entry.PrivateData != null ||
                      !SyscallManager.IsValidHostfsSnapshot(entry.Hostfs) || entry.Hostfs.Flags != entry.Flags ||
                      entry.Hostfs.Position != entry.Position
                    : entry.Hostfs != null || entry.PrivateData == null || entry.PrivateData.Length > 16 * 1024 * 1024) ||
                (entry.Kind == FileGraphCaptureContext.ConsoleKind &&
                 (entry.PrivateData!.Length != 1 || entry.PrivateData[0] > 1)) ||
                (entry.Kind == FileGraphCaptureContext.ControllingTtyKind &&
                 (entry.GuestPath != "/dev/tty" || entry.PrivateData!.Length != 1 || entry.PrivateData[0] > 1)) ||
                (entry.Kind is FileGraphCaptureContext.ImmutableTmpfsKind or FileGraphCaptureContext.ImmutableLayerKind &&
                    entry.PrivateData!.Length != 32) ||
                (entry.Kind is FileGraphCaptureContext.MountedTmpfsKind or FileGraphCaptureContext.OverlayUpperKind or FileGraphCaptureContext.OverlayPinnedKind or
                    FileGraphCaptureContext.OverlayHistoricalPinnedKind &&
                    entry.PrivateData!.Length != 0) ||
                (entry.Kind == FileGraphCaptureContext.RootDirectoryKind &&
                    (entry.GuestPath != "/" || entry.Position != 0 || entry.PrivateData!.Length != 1 ||
                     entry.PrivateData[0] is < 1 or > 3 || (entry.Flags & FileFlags.O_ACCMODE) != FileFlags.O_RDONLY)) ||
                (entry.Kind == FileGraphCaptureContext.StatelessDeviceKind &&
                 (entry.PrivateData!.Length != 1 || entry.PrivateData[0] is < 1 or > 6)) ||
                (entry.Kind == FileGraphCaptureContext.BinderPathKind &&
                 ((entry.Flags & FileFlags.O_PATH) == 0 || entry.PrivateData!.Length != 0 || entry.Position != 0)) ||
                (entry.Kind == ProcMountsCheckpoint.Kind && (entry.GuestPath != "/proc/mounts" || _scheduler == null || _syscalls == null ||
                    (entry.Flags & (FileFlags.O_ACCMODE | FileFlags.O_PATH)) != FileFlags.O_RDONLY)) ||
                (entry.Kind == ProcStatCheckpoint.Kind && (_scheduler == null || _syscalls == null ||
                    !FileGraphCaptureContext.MatchesProcStatPath(entry.GuestPath, entry.PrivateData) ||
                    (entry.Flags & (FileFlags.O_ACCMODE | FileFlags.O_PATH)) != FileFlags.O_RDONLY)) ||
                (entry.GhostId is { } ghostId && (entry.Kind != FileGraphCaptureContext.HostKind ||
                    entry.Hostfs!.Type != InodeType.File || !_ghosts.ContainsKey(ghostId))))
                throw new InvalidDataException("Invalid file graph description.");
            if (entry.GhostId is { } id)
            {
                var host = entry.Hostfs!;
                if (ghostIdentities.TryGetValue(id, out var first))
                {
                    if (first.HostRoot != host.HostRoot || first.IdentityScheme != host.IdentityScheme ||
                        first.IdentityValue0 != host.IdentityValue0 || first.IdentityValue1 != host.IdentityValue1 ||
                        first.HostGeneration != host.HostGeneration)
                        throw new InvalidDataException("Conflicting ghost file identity.");
                }
                else ghostIdentities.Add(id, host);
            }
        }
        if (ghostIdentities.Count != _ghosts.Count) throw new InvalidDataException("Unreferenced ghost file.");
        ValidateBinderReferences(snapshot.RequiredBinderGraphKind);
        _epollRestoreOrder = GetEpollRestoreOrder();
        ValidateUnixSocketReferences();
        foreach (var (id, dma) in _dmaBuffers)
            if (_syscalls == null || !_entries.TryGetValue(id, out var entry) || entry.Kind != FileGraphCaptureContext.DmaBufferKind ||
                dma == null || !_entries.TryGetValue(dma.BackingFileId, out var backing) ||
                backing.AnonymousId is not int backingId || _anonymousFiles[backingId].DmaHeapBacking is not { } state ||
                state.Size != dma.Size)
                throw new InvalidDataException("Invalid DMA buffer backing reference.");
        foreach (var (id, inotify) in _inotify)
        {
            if (_syscalls == null || !_entries.TryGetValue(id, out var entry) || entry.Kind != FileGraphCaptureContext.InotifyKind)
                throw new InvalidDataException("Invalid inotify descriptor reference.");
            InotifyInode.ValidateCheckpoint(inotify);
            foreach (var watch in inotify.Watches)
                _ = ResolveInotifyWatch(watch);
        }
        foreach (var (id, netlink) in _netlinkSockets)
            if (_syscalls == null || _scheduler == null || !_entries.TryGetValue(id, out var entry) ||
                entry.Kind != FileGraphCaptureContext.NetlinkKind || netlink == null)
                throw new InvalidDataException("Invalid netlink descriptor reference.");
        foreach (var (id, socket) in _idlePrivateSockets)
            if (_syscalls?.TryGetPrivateNetNamespace() == null || !_entries.TryGetValue(id, out var entry) ||
                entry.Kind != FileGraphCaptureContext.IdlePrivateSocketKind || socket == null)
                throw new InvalidDataException("Invalid idle private socket descriptor reference.");
        foreach (var (id, listener) in _freshPrivateListeners)
            if (_syscalls?.TryGetPrivateNetNamespace() == null || _scheduler == null || !_entries.TryGetValue(id, out var entry) ||
                entry.Kind != FileGraphCaptureContext.FreshPrivateListenerKind || listener == null)
                throw new InvalidDataException("Invalid fresh private listener descriptor reference.");
        foreach (var (id, socket) in _lostExternalStreams)
            if (_syscalls?.TryGetPrivateNetNamespace() == null || _scheduler == null || !_entries.TryGetValue(id, out var entry) ||
                entry.Kind is not (FileGraphCaptureContext.LostExternalStreamKind or FileGraphCaptureContext.LostPendingStreamKind) || socket == null ||
                socket.PendingConnect != (entry.Kind == FileGraphCaptureContext.LostPendingStreamKind))
                throw new InvalidDataException("Invalid external TCP loss description reference.");
        foreach (var (id, datagram) in _privateDatagrams)
            if (_syscalls?.TryGetPrivateNetNamespace() == null || _scheduler == null || !_entries.TryGetValue(id, out var entry) ||
                datagram == null || entry.Kind is not (FileGraphCaptureContext.LostExternalDatagramKind or FileGraphCaptureContext.HostlessDatagramKind) ||
                datagram.HostTrafficLost != (entry.Kind == FileGraphCaptureContext.LostExternalDatagramKind))
                throw new InvalidDataException("Invalid private UDP description reference.");
        foreach (var (id, locks) in _locks)
        {
            if (_scheduler == null || !_entries.TryGetValue(id, out var entry) || entry.Kind == FileGraphCaptureContext.HostKind)
                throw new InvalidDataException("Invalid file lock domain.");
            FileLockState.ValidateCheckpoint(locks);
        }
    }

    private void ValidateUnixSocketReferences()
    {
        if (_socketDescriptions.Count > _entries.Count || _unixSockets.Sockets == null || _unixSockets.Sockets.Count > 65536 ||
            (_socketDescriptions.Count != 0 && (_syscalls == null || _scheduler == null)))
            throw new InvalidDataException("Invalid Unix socket checkpoint table.");
        var sockets = new Dictionary<int, UnixSocketCheckpointRecord>();
        var pathIds = new HashSet<int>();
        foreach (var socket in _unixSockets.Sockets)
        {
            if (socket == null || socket.Id <= 0 || socket.Pending == null || !sockets.TryAdd(socket.Id, socket))
                throw new InvalidDataException("Invalid Unix socket checkpoint identity.");
            if (socket.PathInodeId != 0)
            {
                if (!pathIds.Add(socket.PathInodeId) ||
                    (_socketPaths.ContainsKey(socket.PathInodeId) == _overlaySocketPaths.ContainsKey(socket.PathInodeId)))
                    throw new InvalidDataException("Invalid Unix socket pathname identity.");
                var inode = ResolveUnixPathInode(socket.PathInodeId);
                if (inode.Type != InodeType.Socket) throw new InvalidDataException("Invalid Unix socket pathname reference.");
                if (_overlaySocketPaths.TryGetValue(socket.PathInodeId, out var overlayPath))
                {
                    var local = socket.Local == null ? Span<byte>.Empty : socket.Local.AsSpan();
                    int end = local.IndexOf((byte)0); if (end >= 0) local = local[..end];
                    if (!local.SequenceEqual(overlayPath.GuestPath))
                        throw new InvalidDataException("Overlay Unix socket bound address changed.");
                }
            }
        }
        if (pathIds.Count != _socketPaths.Count + _overlaySocketPaths.Count) throw new InvalidDataException("Unreferenced Unix socket pathname.");

        var reachable = new HashSet<int>();
        var remaining = new Queue<int>();
        foreach (var (id, socketId) in _socketDescriptions)
        {
            if (!_entries.TryGetValue(id, out var entry) || entry.Kind != FileGraphCaptureContext.UnixSocketKind ||
                !reachable.Add(socketId))
                throw new InvalidDataException("Invalid Unix socket description reference.");
            remaining.Enqueue(socketId);
        }
        if (sockets.Values.Any(socket => socket.HasBinding && !reachable.Contains(socket.Id)))
            throw new InvalidDataException("A bound Unix socket has no open description.");
        while (remaining.TryDequeue(out var id))
        {
            if (!sockets.TryGetValue(id, out var socket))
                throw new InvalidDataException("Unknown Unix socket object.");
            if (socket.PeerId != 0 && reachable.Add(socket.PeerId)) remaining.Enqueue(socket.PeerId);
            foreach (var peer in socket.Pending)
                if (reachable.Add(peer)) remaining.Enqueue(peer);
        }
        if (reachable.Count != sockets.Count) throw new InvalidDataException("Unreferenced Unix socket object.");
    }

    private List<int> GetEpollRestoreOrder()
    {
        if (_epolls.Count > _entries.Count || (_epolls.Count != 0 && (_syscalls == null || _scheduler == null)))
            throw new InvalidDataException("Epoll checkpoint requires a destination runtime and scheduler.");

#if FIBER_NATIVE_KERNEL
        foreach (var (id, epoll) in _epolls)
        {
            if (!_entries.TryGetValue(id, out var entry) || entry.Kind != FileGraphCaptureContext.EpollKind ||
                epoll?.Watches == null || epoll.Watches.Count > 65536)
                throw new InvalidDataException("Invalid epoll checkpoint references.");
            _nativeGraph.EpollNode(id);
            foreach (var watch in epoll.Watches)
            {
                if (watch == null || !_entries.ContainsKey(watch.Description))
                    throw new InvalidDataException("Unknown epoll watch description.");
                if (_epolls.ContainsKey(watch.Description)) _nativeGraph.EpollEdge(id, watch.Description);
            }
        }
        return _nativeGraph.EpollOrder(_epolls.Count);
#else
        var dependencies = new Dictionary<int, int>();
        var parents = new Dictionary<int, List<int>>();
        var leaves = new Queue<int>();
        foreach (var (id, epoll) in _epolls)
        {
            if (!_entries.TryGetValue(id, out var entry) || entry.Kind != FileGraphCaptureContext.EpollKind ||
                epoll?.Watches == null || epoll.Watches.Count > 65536)
                throw new InvalidDataException("Invalid epoll checkpoint references.");
            var children = new HashSet<int>();
            foreach (var watch in epoll.Watches)
            {
                if (watch == null || !_entries.ContainsKey(watch.Description))
                    throw new InvalidDataException("Unknown epoll watch description.");
                if (!_epolls.ContainsKey(watch.Description) || !children.Add(watch.Description)) continue;
                if (!parents.TryGetValue(watch.Description, out var dependents))
                    parents.Add(watch.Description, dependents = []);
                dependents.Add(id);
            }
            dependencies.Add(id, children.Count);
            if (children.Count == 0) leaves.Enqueue(id);
        }
        var order = new List<int>(_epolls.Count);
        while (leaves.TryDequeue(out var id))
        {
            order.Add(id);
            if (!parents.TryGetValue(id, out var dependents)) continue;
            foreach (var parent in dependents)
                if (--dependencies[parent] == 0)
                    leaves.Enqueue(parent);
        }
        if (order.Count != _epolls.Count) throw new InvalidDataException("Cyclic epoll checkpoint graph.");
        return order;
#endif
    }

    private void ValidateBinderReferences(string? requiredKind)
    {
        var files = new HashSet<int>();
        var arenas = new HashSet<int>();
        foreach (var device in _binderDevices)
        {
            if (device?.State?.Connections == null || device.State.Connections.Count > _entries.Count)
                throw new InvalidDataException("Invalid Binder device checkpoint references.");
            foreach (var connection in device.State.Connections)
            {
                if (connection == null || !_entries.TryGetValue(connection.Description, out var file) ||
                    (requiredKind == null
                        ? file.Kind is not (FileGraphCaptureContext.BinderKind or FileGraphCaptureContext.LegacyBinderKind)
                        : file.Kind != requiredKind) ||
                    file.GuestPath != device.Path ||
                    !files.Add(file.Id))
                    throw new InvalidDataException("Invalid Binder description reference.");
                if (connection.ArenaFile is int id && (!_entries.TryGetValue(id, out var arena) ||
                    arena.AnonymousId is not int anonymousId || _anonymousFiles[anonymousId].BinderArena == null ||
                    !arenas.Add(anonymousId)))
                    throw new InvalidDataException("Invalid Binder arena reference.");
            }
        }
        if (files.Count != _entries.Values.Count(entry => FileGraphCaptureContext.IsBinderKind(entry.Kind)) ||
            arenas.Count != _anonymousFiles.Count(file => file.BinderArena != null))
            throw new InvalidDataException("Unreferenced Binder checkpoint object.");
    }

    internal static void ValidateAnonymousReferences(FileGraphSnapshot snapshot, bool capturing)
    {
#if FIBER_NATIVE_KERNEL
        using var plan = new NativeRestoreFiles();
        plan.ValidateAnonymous(snapshot, capturing);
#else
        if (snapshot.AnonymousFiles == null || snapshot.AnonymousFiles.Count > snapshot.Descriptions.Count)
            throw new InvalidDataException("Invalid anonymous checkpoint table.");
        var endpoints = new (int Read, int Write, int Descriptions)[snapshot.AnonymousFiles.Count];
        foreach (var entry in snapshot.Descriptions)
        {
            if (entry == null) throw new InvalidDataException("Missing file graph description.");
            if (entry.Kind != FileGraphCaptureContext.AnonymousKind)
            {
                if (entry.AnonymousId.HasValue) throw new InvalidDataException("Unexpected anonymous file identity.");
                continue;
            }
            if (entry.AnonymousId is not int id || id < 0 || id >= endpoints.Length || entry.GuestPath != "" ||
                entry.PrivateData != null || entry.Hostfs != null || entry.GhostId.HasValue || (entry.Flags & FileFlags.O_PATH) != 0)
                throw new InvalidDataException("Invalid anonymous file description.");
            ref var count = ref endpoints[id];
            count.Descriptions++;
            var mode = entry.Flags & FileFlags.O_ACCMODE;
            if (mode == FileFlags.O_RDONLY || mode == FileFlags.O_RDWR) count.Read++;
            if (mode == FileFlags.O_WRONLY || mode == FileFlags.O_RDWR) count.Write++;
        }
        long totalCapacity = 0, totalMemfdBytes = 0;
        for (int id = 0; id < endpoints.Length; id++)
        {
            var state = snapshot.AnonymousFiles[id] ?? throw new InvalidDataException("Missing anonymous checkpoint object.");
            state.Validate();
            var count = endpoints[id];
            if (state.Shmem != null)
            {
                totalMemfdBytes += state.ShmemBytes();
                if (count.Descriptions == 0 || totalMemfdBytes > FileGraphCaptureContext.MaximumMemfdPageBytes)
                    throw new InvalidDataException("Invalid memfd references or total resident data.");
                continue;
            }
            if (state.Pipe == null)
            {
                if (count.Descriptions != 1 || count.Read != 1 || count.Write != 1)
                    throw new InvalidDataException("Invalid eventfd or timerfd description count or access mode.");
                continue;
            }
            totalCapacity += state.Pipe.Capacity;
            if (totalCapacity > FileGraphCaptureContext.MaximumAnonymousPipeBytes)
                throw new InvalidDataException("Invalid total pipe capacity in checkpoint.");
            if (state.Pipe.Readers != count.Read || state.Pipe.Writers != count.Write)
            {
                const string message = "The file graph does not include every open pipe endpoint.";
                if (capturing) throw new NotSupportedException(message);
                throw new InvalidDataException(message);
            }
        }
#endif
    }

    public LinuxFile GetOwnedReference(int id)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_entries.TryGetValue(id, out var entry)) throw new InvalidDataException("Unknown file description ID.");
        if (!_files.TryGetValue(id, out var file))
        {
            file = entry.Kind switch
            {
                FileGraphCaptureContext.EpollKind => OpenEpoll(entry),
                FileGraphCaptureContext.UnixSocketKind => OpenUnixSocket(entry),
                FileGraphCaptureContext.DmaBufferKind => OpenDmaBuffer(entry),
                FileGraphCaptureContext.InotifyKind => OpenInotify(entry),
                FileGraphCaptureContext.NetlinkKind => OpenNetlinkSocket(entry),
                FileGraphCaptureContext.IdlePrivateSocketKind => OpenIdlePrivateSocket(entry),
                FileGraphCaptureContext.FreshPrivateListenerKind => OpenFreshPrivateListener(entry),
                FileGraphCaptureContext.LostExternalStreamKind => OpenLostExternalStream(entry),
                FileGraphCaptureContext.LostPendingStreamKind => OpenLostExternalStream(entry),
                FileGraphCaptureContext.LostExternalDatagramKind or FileGraphCaptureContext.HostlessDatagramKind => OpenPrivateDatagram(entry),
                FileGraphCaptureContext.DirectoryKind => OpenDirectory(entry.Directory!, entry.Flags),
                FileGraphCaptureContext.OverlayPinnedKind or FileGraphCaptureContext.OverlayHistoricalPinnedKind => OpenPinnedOverlay(entry),
                ProcMountsCheckpoint.Kind => OpenProcMounts(entry),
                ProcStatCheckpoint.Kind => OpenProcStat(entry),
                FileGraphCaptureContext.DeviceAnonymousKind or FileGraphCaptureContext.LostDeviceMappingKind => OpenDeviceAnonymous(entry),
                _ => entry.AnonymousId is int anonymousId ? OpenAnonymous(entry, anonymousId) : OpenNamed(entry)
            };
            _files.Add(id, file);
        }
        file.Get();
        return file;
    }

    private LinuxFile OpenDeviceAnonymous(FileDescriptionSnapshot entry)
    {
        if (_syscalls!.PathWalk(entry.GuestPath).Dentry?.Inode is not IDeviceAnonymousSnapshotFactory factory)
            throw new InvalidDataException("Anonymous device snapshot factory is unavailable.");
        var file = factory.RestoreAnonymousSnapshot(_syscalls, _scheduler!, entry.PrivateData!);
        if (entry.Kind == FileGraphCaptureContext.LostDeviceMappingKind &&
            (file.OpenedInode is not ILostDeviceMappingSnapshot || file.OpenedInode.Size != 0))
        {
            file.Close();
            throw new InvalidDataException("Device mapping did not restore as inaccessible.");
        }
        file.Flags = entry.Flags;
        file.Position = entry.Position;
        return file;
    }

    internal bool IsSharedBacking(int id) => _entries.TryGetValue(id, out var entry) &&
        ((entry.Kind is FileGraphCaptureContext.LostDeviceMappingKind or FileGraphCaptureContext.ImmutableLayerKind or FileGraphCaptureContext.OverlayUpperKind or
            FileGraphCaptureContext.OverlayPinnedKind or FileGraphCaptureContext.OverlayHistoricalPinnedKind) ||
            (entry.Kind == FileGraphCaptureContext.HostKind && entry.Hostfs?.Type == InodeType.File &&
                (entry.Flags & FileFlags.O_PATH) == 0) ||
            (entry.AnonymousId is int anonymousId && _anonymousFiles[anonymousId].Shmem != null) ||
            (entry.MountedInode is { } mounted && ResolveMountedInode(mounted) is TmpfsInode { Type: InodeType.File }));

    internal bool IsImmutableSharedBacking(int id) => _entries.TryGetValue(id, out var entry) &&
        entry.Kind == FileGraphCaptureContext.ImmutableLayerKind;

    internal Inode ResolveSharedFutexInode(int id)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (id < 0 || id >= _anonymousFiles.Count || _anonymousFiles[id] is { Memfd: null, DmaHeapBacking: null } ||
            !_anonymousInodes.TryGetValue(id, out var inode))
            throw new InvalidDataException("A shared futex refers to an unknown restored backing inode.");
        return inode;
    }

    private Inode[]? _sharedFutexResolved;
    internal Inode ResolveSharedFutexFile(int id)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_sharedFutexResolved == null)
        {
            var groups = _sharedFutexFiles;
#if FIBER_NATIVE_KERNEL
            if (!_nativeGraph.FutexBegin(groups.Count)) throw new InvalidDataException("Too many shared futex identities.");
#else
            if (groups.Count > 65536) throw new InvalidDataException("Too many shared futex identities.");
#endif
            var resolved = new Inode[groups.Count];
#if !FIBER_NATIVE_KERNEL
            var descriptions = new HashSet<int>();
            var inodes = new HashSet<Inode>(ReferenceEqualityComparer.Instance);
#endif
            for (var index = 0; index < groups.Count; index++)
            {
                var group = groups[index];
                if (group == null ||
#if FIBER_NATIVE_KERNEL
                    !_nativeGraph.FutexGroup(index, group.Count))
#else
                    group.Count == 0 || group.Count > 65536)
#endif
                    throw new InvalidDataException("Invalid shared futex identity group.");
                Inode? expected = null;
                foreach (var description in group)
                {
                    if (
#if !FIBER_NATIVE_KERNEL
                        !descriptions.Add(description) ||
#endif
                        !_entries.TryGetValue(description, out var entry) ||
                        entry.Kind is not (FileGraphCaptureContext.MountedTmpfsKind or FileGraphCaptureContext.OverlayUpperKind or
                            FileGraphCaptureContext.OverlayPinnedKind or FileGraphCaptureContext.OverlayHistoricalPinnedKind))
                        throw new InvalidDataException("Invalid shared futex file description.");
                    using var file = GetOwnedReference(description);
                    var inode = file.OpenedInode;
                    if (inode?.Type != InodeType.File ||
#if FIBER_NATIVE_KERNEL
                        !_nativeGraph.FutexItem(index, description, inode))
#else
                        (expected != null && !ReferenceEquals(expected, inode)))
#endif
                        throw new InvalidDataException("Shared futex aliases restored as different inodes.");
                    expected = inode;
                }
                if (expected == null
#if !FIBER_NATIVE_KERNEL
                    || !inodes.Add(expected)
#endif
                    )
                    throw new InvalidDataException("Distinct shared futex identities restored as one inode.");
                resolved[index] = expected;
            }
            if (groups.Count != 0)
                foreach (var entry in _entries.Values.Where(entry => entry.Kind is
                    FileGraphCaptureContext.MountedTmpfsKind or FileGraphCaptureContext.OverlayUpperKind or
                    FileGraphCaptureContext.OverlayPinnedKind or FileGraphCaptureContext.OverlayHistoricalPinnedKind))
                {
                    using var file = GetOwnedReference(entry.Id);
                    if (file.OpenedInode?.Type == InodeType.File &&
#if FIBER_NATIVE_KERNEL
                        !_nativeGraph.FutexCovered(entry.Id))
#else
                        !descriptions.Contains(entry.Id))
#endif
                        throw new InvalidDataException("Shared futex file identity partition is incomplete.");
                }
            _sharedFutexResolved = resolved;
        }
        if ((uint)id >= (uint)_sharedFutexResolved.Length)
            throw new InvalidDataException("Unknown shared futex file identity.");
        return _sharedFutexResolved[id];
    }

    internal NetstackSocketInode[] PrepareAggregateNativeSockets()
    {
        // A strict listener restore requires the pristine namespace, so create it
        // before recreating any UDP bindings or external TCP reservations.
        var kinds = new[] { FileGraphCaptureContext.FreshPrivateListenerKind,
            FileGraphCaptureContext.LostExternalStreamKind, FileGraphCaptureContext.LostPendingStreamKind, FileGraphCaptureContext.LostExternalDatagramKind,
            FileGraphCaptureContext.HostlessDatagramKind };
        foreach (var kind in kinds)
            foreach (var entry in _entries.Values.Where(entry => entry.Kind == kind).OrderBy(entry => entry.Id))
                using (GetOwnedReference(entry.Id)) { }
        return _files.Where(pair => kinds.Contains(_entries[pair.Key].Kind))
            .Select(pair => (NetstackSocketInode)pair.Value.OpenedInode!).ToArray();
    }

    internal void RestoreFileState()
    {
        foreach (var entry in _entries.Values.Where(entry => entry.Kind == ProcStatCheckpoint.Kind))
            ProcStatCheckpoint.Bind(_files[entry.Id], _scheduler!);
        RestoreBinderState();
        RestoreFileLocks();
        var mountFiles = _entries.Values.Where(entry => entry.Kind == ProcMountsCheckpoint.Kind)
            .Select(entry => _files[entry.Id]).ToArray();
        foreach (var file in mountFiles) ProcMountsCheckpoint.Bind(file, _scheduler!);
        foreach (var (id, state) in _inotify)
            ((InotifyInode)_files[id].OpenedInode!).RestoreCheckpointWatchesResolved(state, ResolveInotifyWatch);
        // Nested epoll sources must have their readiness restored before their watchers subscribe.
        foreach (var id in _epollRestoreOrder)
            ((EpollInode)_files[id].OpenedInode!).RestoreCheckpoint(_epolls[id], description => _files[description],
                tid => _scheduler!.GetTask(tid));
        foreach (var file in mountFiles) ProcMountsCheckpoint.Finish(file);
    }

    private void RestoreFileLocks()
    {
        var seen = new HashSet<FileLockState>(ReferenceEqualityComparer.Instance);
        foreach (var (id, record) in _locks)
        {
            var inode = _files[id].OpenedInode ?? throw new InvalidDataException("Missing file lock inode.");
            var locks = inode.GetOrCreateFileLockState();
            if (!seen.Add(locks)) throw new InvalidDataException("Duplicate file lock domain.");
            locks.RestoreCheckpoint(record, pid =>
            {
                var process = _scheduler!.GetProcess(pid);
                return process != null && FileGraphCaptureContext.ProcessHasLockDomain(process, locks) ? process : null;
            }, ownerId => _files.TryGetValue(ownerId, out var file) &&
                ReferenceEquals(file.OpenedInode?.GetCheckpointFileLocks(), locks) ? file : null);
        }
    }

    private void RestoreBinderState()
    {
        var descriptions = _entries.Values.Where(entry => FileGraphCaptureContext.IsBinderKind(entry.Kind))
            .ToDictionary(entry => entry.Id, entry => _files[entry.Id]);
        if (_binderDevices.Count == 0 && descriptions.Count == 0) return;
        if (_syscalls == null || _scheduler == null)
            throw new InvalidDataException("Binder checkpoint requires a destination runtime and scheduler.");
        var tasks = _scheduler.GetProcessesSnapshot().SelectMany(process => process.Threads).ToDictionary(task => task.TID);
        _syscalls.RestoreBinderCheckpoint(_binderDevices, descriptions, tasks, id =>
        {
            if (!_entries.TryGetValue(id, out var entry) || entry.AnonymousId is not int anonymousId ||
                _anonymousFiles[anonymousId].BinderArena == null || !_files.TryGetValue(id, out var file))
                throw new InvalidDataException("Missing staged Binder arena file.");
            return file;
        }, id => _files.TryGetValue(id, out var file) ? file : throw new InvalidDataException("Missing staged Binder parcel file."));
    }

    private LinuxFile OpenEpoll(FileDescriptionSnapshot entry)
    {
        var superBlock = _syscalls!.MemfdSuperBlock;
        var inode = new EpollInode(0, superBlock, _scheduler!);
        var dentry = new Dentry(FsName.FromString("[eventpoll]"), inode, null, superBlock);
        return new LinuxFile(dentry, entry.Flags, _syscalls.AnonMount) { Position = entry.Position };
    }

    private Inode ResolveUnixPathInode(int id)
    {
        if (_socketPaths.TryGetValue(id, out var mounted)) return ResolveMountedInode(mounted);
        if (_overlaySocketPaths.TryGetValue(id, out var overlay) && _rootOverlay != null && _syscalls != null)
            return _rootOverlay.ResolveSocketBinding(overlay, _syscalls);
        throw new InvalidDataException("Missing Unix socket pathname identity.");
    }

    private LinuxFile OpenUnixSocket(FileDescriptionSnapshot entry)
    {
        var superBlock = _syscalls!.MemfdSuperBlock;
        _restoredSockets ??= UnixSocketInode.RestoreGraph(_unixSockets, superBlock, _scheduler!, _syscalls,
            ResolveUnixPathInode);
        var inode = _restoredSockets[_socketDescriptions[entry.Id]];
        var dentry = new Dentry($"socket:[{inode.Ino}]", inode, null, superBlock);
        return new LinuxFile(dentry, entry.Flags, _syscalls.AnonMount) { Position = entry.Position };
    }

    private LinuxFile OpenDmaBuffer(FileDescriptionSnapshot entry)
    {
        var state = _dmaBuffers[entry.Id];
        using var backing = GetOwnedReference(state.BackingFileId);
        var inode = DmaHeapCheckpoint.Restore(state, _ => backing);
        var dentry = new Dentry("dmabuf:system", inode, null, inode.SuperBlock);
        return new LinuxFile(dentry, entry.Flags, _syscalls!.AnonMount) { Position = entry.Position };
    }

    private LinuxFile OpenInotify(FileDescriptionSnapshot entry)
    {
        var superBlock = _syscalls!.MemfdSuperBlock;
        var inode = InotifyInode.CreateCheckpoint(superBlock, _inotify[entry.Id]);
        var dentry = new Dentry("anon_inode:[inotify]", inode, null, superBlock);
        return new LinuxFile(dentry, entry.Flags, _syscalls.AnonMount) { Position = entry.Position };
    }

    private LinuxFile OpenNetlinkSocket(FileDescriptionSnapshot entry)
    {
        var state = _netlinkSockets[entry.Id];
        var superBlock = _syscalls!.MemfdSuperBlock;
        var network = state.Protocol == LinuxConstants.NETLINK_ROUTE ? _syscalls.GuestNetworkState : null;
        var managedNat = _capturedManagedNat && network?.SourceNamespace != null &&
            ReferenceEquals(network.SourceNamespace, _syscalls.TryGetPrivateNetNamespace());
        var inode = NetlinkSocketInode.RestoreCheckpoint(state, superBlock, _scheduler!, network, managedNat);
        var dentry = new Dentry($"socket:[{inode.Ino}]", inode, null, superBlock);
        return new LinuxFile(dentry, entry.Flags, _syscalls.AnonMount) { Position = entry.Position };
    }

    private LinuxFile OpenIdlePrivateSocket(FileDescriptionSnapshot entry)
    {
        var state = _idlePrivateSockets[entry.Id];
        var syscalls = _syscalls!;
        var network = syscalls.TryGetPrivateNetNamespace() ?? throw new InvalidDataException("Missing private network namespace.");
        var routes = state.Transport == Fiberish.Core.Net.NetworkNamespaceTransport.Tunnel ? syscalls.GuestNetworkState : null;
        var superBlock = syscalls.MemfdSuperBlock;
        var inode = NetstackSocketInode.RestoreIdleCheckpoint(superBlock, network, state, routes);
        var dentry = new Dentry($"socket:[{inode.Ino}]", inode, null, superBlock);
        return new LinuxFile(dentry, entry.Flags, syscalls.AnonMount) { Position = entry.Position };
    }

    private LinuxFile OpenFreshPrivateListener(FileDescriptionSnapshot entry)
    {
        var syscalls = _syscalls!;
        var network = syscalls.TryGetPrivateNetNamespace() ?? throw new InvalidDataException("Missing private network namespace.");
        var superBlock = syscalls.MemfdSuperBlock;
        var inode = NetstackSocketInode.RestoreFreshListenerCheckpoint(superBlock, network,
            _freshPrivateListeners[entry.Id], externalProducersExcluded: true);
        var dentry = new Dentry($"socket:[{inode.Ino}]", inode, null, superBlock);
        return new LinuxFile(dentry, entry.Flags, syscalls.AnonMount) { Position = entry.Position };
    }

    private LinuxFile OpenLostExternalStream(FileDescriptionSnapshot entry)
    {
        var syscalls = _syscalls!;
        var network = syscalls.TryGetPrivateNetNamespace() ?? throw new InvalidDataException("Missing private network namespace.");
        var superBlock = syscalls.MemfdSuperBlock;
        var inode = NetstackSocketInode.RestoreLostExternalStreamCheckpoint(superBlock, network,
            _lostExternalStreams[entry.Id], acceptExternalLoss: true);
        var dentry = new Dentry($"socket:[{inode.Ino}]", inode, null, superBlock);
        return new LinuxFile(dentry, entry.Flags, syscalls.AnonMount) { Position = entry.Position };
    }

    private LinuxFile OpenPrivateDatagram(FileDescriptionSnapshot entry)
    {
        var syscalls = _syscalls!;
        var network = syscalls.TryGetPrivateNetNamespace() ?? throw new InvalidDataException("Missing private network namespace.");
        var superBlock = syscalls.MemfdSuperBlock;
        var state = _privateDatagrams[entry.Id];
        var inode = NetstackSocketInode.RestoreLostExternalDatagramCheckpoint(superBlock, network, state,
            acceptExternalLoss: state.HostTrafficLost, nativeProducersExcluded: true);
        var dentry = new Dentry($"socket:[{inode.Ino}]", inode, null, superBlock);
        return new LinuxFile(dentry, entry.Flags, syscalls.AnonMount) { Position = entry.Position };
    }

    private LinuxFile OpenProcMounts(FileDescriptionSnapshot entry)
    {
        var file = ProcMountsCheckpoint.OpenStaged(_syscalls!.PathWalk("/proc"), entry.Flags, entry.PrivateData!);
        file.Position = entry.Position;
        return file;
    }

    private LinuxFile OpenProcStat(FileDescriptionSnapshot entry)
    {
        var file = ProcStatCheckpoint.OpenStaged(_syscalls!.PathWalk("/proc"), entry.Flags, entry.PrivateData!);
        file.Position = entry.Position;
        return file;
    }

    internal LinuxFile OpenDirectory(CheckpointDirectoryIdentity identity, FileFlags flags)
    {
        if (_syscalls == null || (identity.Layer == null) == (identity.Overlay == null) ||
            (identity.Overlay != null && _rootOverlay == null))
            throw new InvalidDataException("Missing checkpoint directory identity or runtime.");
        var path = identity.Layer?.GuestPath ?? identity.Overlay?.GuestPath;
        if (path is not { Length: > 0 } || path[0] != (byte)'/' || path.AsSpan().IndexOf((byte)0) >= 0)
            throw new InvalidDataException("Invalid checkpoint directory path.");
        PathLocation Resolve(byte[] name) => _syscalls.PathWalker.PathWalk(name, name.Length);
        var location = Resolve(path);
        if (!location.IsValid || location.Dentry?.Inode?.Type != InodeType.Directory)
            throw new InvalidDataException("Checkpoint directory is missing.");
        var file = new LinuxFile(location, flags & ~(FileFlags.O_CREAT | FileFlags.O_EXCL | FileFlags.O_TRUNC));
        try
        {
            if (identity.Layer is { } layer)
                layer.Verify(file, Resolve, source => FileGraphCaptureContext.GetLayerDigest(source, _layerDigests));
            else
                _rootOverlay!.VerifyOpenDirectory(file, identity.Overlay!, Resolve);
            file.Flags = flags;
            return file;
        }
        catch
        {
            file.Close();
            throw;
        }
    }

    private LinuxFile OpenAnonymous(FileDescriptionSnapshot entry, int id)
    {
        var state = _anonymousFiles[id];
        if (!_anonymousInodes.TryGetValue(id, out var inode))
        {
            inode = state.Restore(_syscalls!, _scheduler!);
            _anonymousInodes.Add(id, inode);
            if (inode is TimerFdInode timerFd && (state.ArmedTimerFd ?? state.TimerFd) is { } timerState)
                _timerFds.Add((timerFd, timerState));
        }
        var superBlock = _syscalls!.MemfdSuperBlock;
        Dentry dentry;
        if (state.Shmem == null)
            dentry = new Dentry(state.FileName(entry.Flags), inode, null, superBlock);
        else if (!_detachedShmemDentries.TryGetValue(id, out dentry!))
        {
            dentry = new Dentry(state.FileName(entry.Flags), inode, superBlock.Root, superBlock);
            dentry.MarkUnlinkedFromNamespace();
            _detachedShmemDentries.Add(id, dentry);
        }
        return new LinuxFile(dentry, entry.Flags, _syscalls.AnonMount) { Position = entry.Position };
    }

    private readonly Dictionary<int, (Dentry Dentry, ulong UpperId, bool Unlinked)> _pinnedDentries = [];
    private readonly Dictionary<int, (Dentry Dentry, Inode Inode, bool Unlinked)> _historicalDirectories = [];

    private LinuxFile OpenPinnedOverlay(FileDescriptionSnapshot entry)
    {
        if (_syscalls?.RootMount is not { } mount || _rootOverlay == null || !ReferenceEquals(mount.SB, _rootOverlay.SuperBlock))
            throw new InvalidDataException("Pinned overlay requires the restored root mount.");
        var identity = entry.PinnedOverlay!;
        Dentry parentDentry;
        if (identity.HistoricalParents == null)
        {
            using var parent = OpenDirectory(new CheckpointDirectoryIdentity { Overlay = identity.Parent }, FileFlags.O_PATH);
            if (!ReferenceEquals(parent.Mount, mount)) throw new InvalidDataException("Pinned overlay parent is not on the root mount.");
            parentDentry = parent.Dentry;
        }
        else
        {
            if (identity.HistoricalParents.Count is 0 or > 256) throw new InvalidDataException("Invalid historical overlay ancestry.");
            parentDentry = mount.Root;
            foreach (var ancestor in identity.HistoricalParents)
            {
                if (ancestor == null || ancestor.DentryId < 0 || ancestor.Name == null || ancestor.Canonical == null)
                    throw new InvalidDataException("Invalid historical overlay directory.");
                OverlayCheckpoint.ValidateName(ancestor.Name);
                using var canonical = OpenDirectory(new CheckpointDirectoryIdentity { Overlay = ancestor.Canonical }, FileFlags.O_PATH);
                if (!ReferenceEquals(canonical.Mount, mount) || canonical.OpenedInode == null)
                    throw new InvalidDataException("Historical overlay directory is not on the root mount.");
                if (_historicalDirectories.TryGetValue(ancestor.DentryId, out var saved))
                {
                    if (saved.Inode is not OverlayInode savedInode ||
                        !OverlayCheckpoint.DirectoryBackingsMatch(ancestor.Canonical, _rootOverlay.SuperBlock, savedInode,
                            _rootOverlay.Upper.Inodes.Keys.ToHashSet(), _rootOverlay.Upper.Inodes) ||
                        !ReferenceEquals(saved.Dentry.Parent, parentDentry) || saved.Unlinked != ancestor.Unlinked ||
                        !saved.Dentry.Name.Bytes.SequenceEqual(ancestor.Name))
                        throw new InvalidDataException("Conflicting historical overlay directory identity.");
                    parentDentry = saved.Dentry;
                    continue;
                }
                Dentry restoredDirectory;
                if (ancestor.CanonicalDentry && ReferenceEquals(canonical.Dentry.Parent, parentDentry) &&
                    canonical.Dentry.Name.Bytes.SequenceEqual(ancestor.Name) && canonical.Dentry.IsUnlinkedFromNamespace == ancestor.Unlinked)
                    restoredDirectory = canonical.Dentry;
                else
                {
                    restoredDirectory = new Dentry(FsName.FromBytes(ancestor.Name), canonical.OpenedInode, parentDentry, mount.SB);
                    if (ancestor.Unlinked) restoredDirectory.MarkUnlinkedFromNamespace();
                }
                _historicalDirectories.Add(ancestor.DentryId, (restoredDirectory, canonical.OpenedInode, ancestor.Unlinked));
                parentDentry = restoredDirectory;
            }
            if (parentDentry.Inode is not OverlayInode parentInode ||
                !OverlayCheckpoint.DirectoryBackingsMatch(identity.Parent, _rootOverlay.SuperBlock, parentInode,
                    _rootOverlay.Upper.Inodes.Keys.ToHashSet(), _rootOverlay.Upper.Inodes))
                throw new InvalidDataException("Historical overlay parent backing does not match its identity.");
        }
        Dentry dentry;
        if (_pinnedDentries.TryGetValue(identity.DentryId, out var found))
        {
            if (found.UpperId != identity.Backing.UpperInodeId || found.Unlinked != identity.Unlinked || !ReferenceEquals(found.Dentry.Parent, parentDentry) ||
                !found.Dentry.Name.Bytes.SequenceEqual(identity.Name))
                throw new InvalidDataException("Pinned overlay dentry identity conflicts.");
            dentry = found.Dentry;
        }
        else
        {
            dentry = _rootOverlay.CreatePinnedUpperDentry(identity.Backing, FsName.FromBytes(identity.Name), parentDentry);
            if (identity.Unlinked) dentry.MarkUnlinkedFromNamespace();
            _pinnedDentries.Add(identity.DentryId, (dentry, identity.Backing.UpperInodeId, identity.Unlinked));
        }
        var file = new LinuxFile(new PathLocation(dentry, mount), entry.Flags & ~(FileFlags.O_CREAT | FileFlags.O_EXCL | FileFlags.O_TRUNC))
            { Flags = entry.Flags, Position = entry.Position };
        try
        {
            if (identity.HistoricalPath == null || identity.HistoricalPath.Length == 0 ||
                !OverlayCheckpoint.GetAbsoluteOpenPath(file).AsSpan().SequenceEqual(identity.HistoricalPath))
                throw new InvalidDataException("Historical overlay path does not match its recorded ancestry.");
            return file;
        }
        catch { file.Close(); throw; }
    }

    private LinuxFile OpenNamed(FileDescriptionSnapshot entry)
    {
        LinuxFile file;
        var location = _resolve(entry);
        if (location.Dentry == null) throw new InvalidDataException("Missing file namespace context.");
        if (entry.GhostId is { } ghostId)
            file = OpenGhost(entry, location, ghostId);
        else if (entry.Kind == FileGraphCaptureContext.HostKind)
            file = HostfsSnapshotCodec.Restore(entry.Hostfs!, location);
        else
        {
            var inode = location.Dentry.Inode;
            if (entry.Kind == FileGraphCaptureContext.ConsoleKind)
            {
                if (inode is not ConsoleInode console || console.IsSnapshotInput != (entry.PrivateData![0] == 1))
                    throw new InvalidDataException("Console endpoint mismatch.");
            }
            else if (entry.Kind == FileGraphCaptureContext.ControllingTtyKind)
            {
                if (inode?.GetType() != typeof(ControllingTtyInode) ||
                    (entry.PrivateData![0] == 1 && _syscalls?.Tty == null))
                    throw new InvalidDataException("Controlling terminal checkpoint mismatch.");
            }
            else if (entry.Kind == FileGraphCaptureContext.StatelessDeviceKind)
            {
                if (!LinuxFile.TryBuildGuestPath(location.Dentry, location.Mount, out var resolvedPath) ||
                    resolvedPath != entry.GuestPath ||
                    !FileGraphCaptureContext.TryStatelessDevice(inode, entry.GuestPath, out var kind) ||
                    kind != entry.PrivateData![0])
                    throw new InvalidDataException("Stateless device identity mismatch.");
            }
            else if (entry.Kind == FileGraphCaptureContext.ImmutableTmpfsKind)
            {
                if (inode is not TmpfsInode { Type: InodeType.File } || location.Mount?.IsReadOnly != true ||
                    (entry.Flags & FileFlags.O_ACCMODE) != FileFlags.O_RDONLY || (entry.Flags & FileFlags.O_PATH) != 0)
                    throw new InvalidDataException("Immutable tmpfs mount mismatch.");
            }
            else if (entry.Kind == FileGraphCaptureContext.ImmutableLayerKind)
            {
                if (inode is not (LayerInode or OverlayInode) || inode.Type != InodeType.File ||
                    (entry.Flags & (FileFlags.O_ACCMODE | FileFlags.O_PATH)) != FileFlags.O_RDONLY)
                    throw new InvalidDataException("Immutable layer file mismatch.");
            }
            else if (entry.Kind == FileGraphCaptureContext.MountedTmpfsKind)
            {
                if (!ReferenceEquals(inode, ResolveMountedInode(entry.MountedInode!)) ||
                    !ReferenceEquals(location.Mount, _mounts!.Mounts[entry.MountedInode!.MountId]))
                    throw new InvalidDataException("Mounted tmpfs path identity mismatch.");
            }
            else if (entry.Kind == FileGraphCaptureContext.OverlayUpperKind)
            {
                var resolved = _rootOverlay!.ResolveOpenFile(entry.OverlayFile!);
                if (!ReferenceEquals(location.Mount?.SB, _rootOverlay.SuperBlock) ||
                    location.Dentry.Inode is not OverlayInode actual || resolved.Inode is not OverlayInode expected ||
                    !ReferenceEquals(actual.UpperInode, expected.UpperInode) || (entry.Flags & FileFlags.O_PATH) != 0)
                    throw new InvalidDataException("Overlay upper path identity mismatch.");
            }
            else if (entry.Kind == FileGraphCaptureContext.RootDirectoryKind)
            {
                if (FileGraphCaptureContext.GetRootDirectoryKind(location, _syscalls) != entry.PrivateData![0])
                    throw new InvalidDataException("Root directory checkpoint identity mismatch.");
            }
            else if (FileGraphCaptureContext.IsBinderKind(entry.Kind))
            {
                if (inode is not BinderDeviceInode || entry.PrivateData!.Length != 0 || (entry.Flags & FileFlags.O_PATH) != 0)
                    throw new InvalidDataException("Binder file checkpoint identity mismatch.");
            }
            else if (entry.Kind == FileGraphCaptureContext.BinderPathKind)
            {
                if (!FileGraphCaptureContext.IsBinderDevicePath(entry.GuestPath, inode) ||
                    _syscalls == null || !ReferenceEquals(_syscalls.PathWalk(entry.GuestPath).Dentry, location.Dentry) ||
                    !ReferenceEquals(_syscalls.PathWalk(entry.GuestPath).Mount, location.Mount))
                    throw new InvalidDataException("Binder path-only device identity mismatch.");
            }
            else if (inode is not IFilePrivateSnapshot codec || codec.SnapshotKind != entry.Kind)
                throw new InvalidDataException("File-private codec mismatch.");
            var openFlags = entry.Flags & ~(FileFlags.O_CREAT | FileFlags.O_EXCL | FileFlags.O_TRUNC);
            file = new LinuxFile(location, openFlags);
            try
            {
                if (entry.Kind == FileGraphCaptureContext.ImmutableTmpfsKind &&
                    !CryptographicOperations.FixedTimeEquals(FileGraphCaptureContext.ComputeImmutableFileHash(file), entry.PrivateData!))
                    throw new InvalidDataException("Immutable tmpfs file content changed.");
                if (entry.Kind == FileGraphCaptureContext.ImmutableLayerKind &&
                    (!FileGraphCaptureContext.TryGetImmutableLayerIdentity(file, _layerDigests, out var identity) ||
                     !CryptographicOperations.FixedTimeEquals(identity, entry.PrivateData!)))
                    throw new InvalidDataException("Immutable layer or backing path changed.");
                if (entry.Kind == FileGraphCaptureContext.OverlayUpperKind)
                {
                    var overlayIdentity = entry.OverlayFile!;
                    if (overlayIdentity.GuestPath is { Length: > 0 })
                        _rootOverlay!.VerifyOpenFile(file, overlayIdentity,
                            path => _syscalls!.PathWalker.PathWalk(path, path.Length));
                    else _rootOverlay!.VerifyOpenFile(file, overlayIdentity);
                }
                if (entry.Kind == FileGraphCaptureContext.ControllingTtyKind && entry.PrivateData![0] == 1)
                    file.PrivateData = _syscalls!.Tty;
                if (inode is IFilePrivateSnapshot privateCodec)
                    privateCodec.RestoreFilePrivateSnapshot(file, entry.PrivateData!);
                file.Flags = entry.Flags;
                file.Position = entry.Position;
            }
            catch { file.Close(); throw; }
        }
        return file;
    }

    private Inode ResolveInotifyWatch(InotifyWatchCheckpoint watch)
    {
        if (watch.Target != null) return ResolveMountedInode(watch.Target);
        if (watch.OverlayDirectory == null || _rootOverlay == null || _syscalls == null)
            throw new InvalidDataException("Missing inotify overlay watch context.");
        return InotifyInode.ResolveOverlayDirectoryWatch(_rootOverlay, watch.OverlayDirectory,
            path => _syscalls.PathWalker.PathWalk(path, path.Length));
    }

    private Inode ResolveMountedInode(CheckpointMountedInode identity)
    {
        if (_mounts != null)
        {
            if (_mounts.FilesystemByMountId.TryGetValue(identity.MountId, out var filesystem) &&
                filesystem.Inodes.TryGetValue(identity.InodeId, out var inode)) return inode;
            if (_mounts.BootstrapInodes.TryGetValue(identity.MountId, out var inodes) &&
                inodes.TryGetValue(identity.InodeId, out var bootstrap)) return bootstrap;
        }
        throw new InvalidDataException("Missing mounted tmpfs inode.");
    }

    internal bool IsMountedInode(PathLocation location, CheckpointMountedInode identity) =>
        ReferenceEquals(location.Dentry?.Inode, ResolveMountedInode(identity)) &&
        ReferenceEquals(location.Mount, _mounts!.Mounts[identity.MountId]);

    private LinuxFile OpenGhost(FileDescriptionSnapshot entry, PathLocation location, int ghostId)
    {
        var state = entry.Hostfs!;
        var created = false;
        if (!_ghostDentries.TryGetValue(ghostId, out var dentry))
        {
            _ghostSuperBlock ??= new TmpfsSuperBlock(new FileSystemType { Name = "snapshot-ghost" },
                new DeviceNumberManager(), memoryContext: location.Dentry!.SuperBlock.MemoryContext);
            _ghostSuperBlock.Root ??= new Dentry(FsName.Empty, null, null, _ghostSuperBlock);
            var inode = new GhostSnapshotInode(state.Ino, _ghostSuperBlock, state)
            {
                Type = InodeType.File, Mode = state.Mode, Uid = state.Uid, Gid = state.Gid
            };
            dentry = new Dentry(FsName.FromString("ghost"), inode, _ghostSuperBlock.Root, _ghostSuperBlock);
            dentry.MarkUnlinkedFromNamespace();
            _ghostDentries.Add(ghostId, dentry);
            created = true;
        }
        var file = new LinuxFile(new PathLocation(dentry, location.Mount),
            entry.Flags & ~(FileFlags.O_CREAT | FileFlags.O_EXCL | FileFlags.O_TRUNC));
        try
        {
            if (created)
            {
                // Keep the open reference before marking this inode unlinked;
                // a linkless inode without an open holder finalizes immediately.
                dentry.Inode!.SetInitialLinkCount(0, "SnapshotGhost");
                var bytes = _ghosts[ghostId].Content;
                if (((TmpfsInode)dentry.Inode!).WriteFromHost(null, file, bytes, 0) != bytes.Length)
                    throw new IOException("Could not restore ghost file contents.");
            }
            file.Flags = entry.Flags;
            file.Position = entry.Position;
            return file;
        }
        catch
        {
            if (created) _ghostDentries.Remove(ghostId);
            file.Close();
            throw;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        // Socket reconstruction precedes materialization of all open descriptions.
        // Roll back bindings whose files were never opened if staging failed.
        if (_restoredSockets != null)
            foreach (var (description, socketId) in _socketDescriptions)
                if (!_files.ContainsKey(description))
                    _syscalls!.UnbindUnixSocket(_restoredSockets[socketId]);
        foreach (var file in _files.Values) file.Close();
        _files.Clear();
        foreach (var (id, inode) in _anonymousInodes)
            if (_anonymousFiles[id].Shmem != null)
                inode.ReleaseRef(InodeRefKind.KernelInternal, "TmpfsCheckpoint.restore");
        _anonymousInodes.Clear();
    }
}
