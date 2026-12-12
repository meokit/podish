using System.Buffers;
using Fiberish.Native;
using Fiberish.VFS;

namespace Fiberish.Syscalls;

/// <summary>
///     Inotify state belonging to one guest runtime (memory context): per-user quotas,
///     the per-inode watch registry and its fast-path counter. Keeping this off static
///     host fields prevents unrelated containers from sharing limits or locks.
/// </summary>
public sealed class InotifyRuntimeState
{
    private readonly Lock _limitsGate = new();
    private readonly Dictionary<int, int> _instances = [];
    private readonly Dictionary<int, int> _watches = [];
    private readonly Lock _registryGate = new();
    private readonly Dictionary<(SuperBlock Sb, ulong Ino), Dictionary<InotifyInode, int>> _registry = [];
    private int _activeTargetCount;

#if FIBER_AARCH64_SMP
    internal bool HasWatchesFor(Inode inode)
    {
        if (inode.Ino == 0 || Volatile.Read(ref _activeTargetCount) == 0) return false;
        lock (_registryGate)
            return _registry.ContainsKey((inode.SuperBlock, inode.Ino));
    }
#endif
    private readonly Lock _finalizationGate = new();
    private readonly Dictionary<Inode, FinalizationState> _deferredFinalizations = new(ReferenceEqualityComparer.Instance);

    public int MaxQueuedEvents { get; set; } = 16384;
    public int MaxUserInstances { get; set; } = 128;
    public int MaxUserWatches { get; set; } = 65536;

    internal bool TryAcquireInstance(int uid)
    {
        lock (_limitsGate)
        {
            _instances.TryGetValue(uid, out var count);
            if (count >= MaxUserInstances) return false;
            _instances[uid] = count + 1;
            return true;
        }
    }

    internal void ReleaseInstance(int uid)
    {
        lock (_limitsGate)
            Decrement(_instances, uid, 1);
    }

    internal bool TryAcquireWatch(int uid)
    {
        lock (_limitsGate)
        {
            _watches.TryGetValue(uid, out var count);
            if (count >= MaxUserWatches) return false;
            _watches[uid] = count + 1;
            return true;
        }
    }

    internal void ReleaseWatch(int uid)
    {
        lock (_limitsGate)
            Decrement(_watches, uid, 1);
    }

    internal void ReleaseWatches(int uid, int count)
    {
        if (count <= 0) return;
        lock (_limitsGate)
            Decrement(_watches, uid, count);
    }

    internal void Register(InotifyInode owner, InotifyInode.WatchState state)
    {
        if (state.WatchSb == null || state.WatchIno == 0)
            return;

        lock (_registryGate)
        {
            var key = (state.WatchSb, state.WatchIno);
            if (!_registry.TryGetValue(key, out var owners))
                _registry[key] = owners = [];
            if (owners.TryAdd(owner, state.WatchDescriptor))
                _activeTargetCount++;
        }
    }

    internal void Unregister(InotifyInode owner, InotifyInode.WatchState state)
    {
        if (state.WatchSb == null || state.WatchIno == 0)
            return;

        lock (_registryGate)
        {
            var key = (state.WatchSb, state.WatchIno);
            if (!_registry.TryGetValue(key, out var owners))
                return;
            if (owners.Remove(owner))
                _activeTargetCount--;
            if (owners.Count == 0)
                _registry.Remove(key);
        }
    }

    internal void Raise(Inode? inode, uint mask, ReadOnlySpan<byte> name, uint cookie = 0, Inode? subject = null)
    {
        if (inode == null || Volatile.Read(ref _activeTargetCount) == 0)
            return;

        var count = SnapshotTargets(inode, out var buffer);
        if (count == 0)
            return;

        try
        {
            DeliverTargets(buffer, count, AdjustSelfMask(inode, mask, name), name, cookie, subject ?? inode,
                false);
        }
        finally
        {
            ArrayPool<Target>.Shared.Return(buffer, clearArray: true);
        }
    }

    internal void RaiseChild(Dentry? dentry, Inode? inode, uint mask, bool childUnlinked)
    {
        if (inode == null)
            return;

        var isDir = inode.Type == InodeType.Directory;

        // Linux notifies the parent watch before the object's own watch. Only touch the
        // name when the parent actually has a watch: this runs on every read/write/close.
        var parent = dentry?.Parent?.Inode;
        if (parent != null && !ReferenceEquals(parent, inode))
        {
            var parentRuntime = parent.SuperBlock?.MemoryContext?.Inotify;
            if (parentRuntime != null)
                parentRuntime.RaiseTo(parent, isDir ? mask | LinuxConstants.IN_ISDIR : mask,
                    dentry!.Name.Bytes, 0, inode, childUnlinked);
        }

        RaiseTo(inode, AdjustSelfMask(inode, mask, ReadOnlySpan<byte>.Empty), ReadOnlySpan<byte>.Empty, 0, inode,
            false);
    }

    private void RaiseTo(Inode inode, uint mask, ReadOnlySpan<byte> name, uint cookie, Inode subject,
        bool subjectUnlinked)
    {
        if (Volatile.Read(ref _activeTargetCount) == 0)
            return;

        var count = SnapshotTargets(inode, out var buffer);
        if (count == 0)
            return;

        try
        {
            DeliverTargets(buffer, count, mask, name, cookie, subject, subjectUnlinked);
        }
        finally
        {
            ArrayPool<Target>.Shared.Return(buffer, clearArray: true);
        }
    }

    private int SnapshotTargets(Inode inode, out Target[] buffer)
    {
        buffer = [];
        if (inode.SuperBlock == null || inode.Ino == 0)
            return 0;

        lock (_registryGate)
        {
            if (!_registry.TryGetValue((inode.SuperBlock, inode.Ino), out var owners) || owners.Count == 0)
                return 0;

            buffer = ArrayPool<Target>.Shared.Rent(owners.Count);
            var index = 0;
            foreach (var pair in owners)
                buffer[index++] = new Target(pair.Key, pair.Value);
            return owners.Count;
        }
    }

    private static uint AdjustSelfMask(Inode inode, uint mask, ReadOnlySpan<byte> name)
    {
        return inode.Type == InodeType.Directory && name.IsEmpty &&
               (mask & (LinuxConstants.IN_ATTRIB | LinuxConstants.IN_ACCESS | LinuxConstants.IN_OPEN |
                        LinuxConstants.IN_CLOSE_WRITE | LinuxConstants.IN_CLOSE_NOWRITE)) != 0
            ? mask | LinuxConstants.IN_ISDIR
            : mask;
    }

    private static void DeliverTargets(Target[] targets, int count, uint mask, ReadOnlySpan<byte> name,
        uint cookie, Inode subject, bool subjectUnlinked)
    {
        for (var i = 0; i < count; i++)
            targets[i].Owner.DeliverEvent(targets[i].Wd, mask, name, cookie, subject, subjectUnlinked);
    }

    /// <summary>
    ///     Defer DELETE_SELF/IN_IGNORED for this inode until its mutation's other events
    ///     have been sent. Unrelated inodes are never suppressed, even in the same runtime.
    /// </summary>
    internal FinalizationSuspendScope SuspendFinalization(Inode inode)
    {
        // Unlink/rmdir/rename run on the scheduler thread; without any watch there is
        // nothing to defer, so keep the common no-inotify path allocation- and lock-free.
        if (Volatile.Read(ref _activeTargetCount) == 0)
            return default;

        lock (_finalizationGate)
        {
            _deferredFinalizations.TryGetValue(inode, out var state);
            _deferredFinalizations[inode] = state with { Depth = state.Depth + 1 };
        }
        return new FinalizationSuspendScope(this, inode);
    }

    internal void NotifyInodeFinalized(Inode inode)
    {
        if (Volatile.Read(ref _activeTargetCount) == 0)
            return;

        lock (_finalizationGate)
        {
            if (_deferredFinalizations.TryGetValue(inode, out var state))
            {
                _deferredFinalizations[inode] = state with { Pending = true };
                return;
            }
        }

        // The inode lost its last link and its last runtime reference. Direct watches
        // now receive DELETE_SELF followed by IN_IGNORED, exactly once.
        Raise(inode, LinuxConstants.IN_DELETE_SELF, ReadOnlySpan<byte>.Empty, 0, inode);
    }

    private void ResumeFinalization(Inode inode)
    {
        bool notify;
        lock (_finalizationGate)
        {
            if (!_deferredFinalizations.TryGetValue(inode, out var state))
                return;
            if (state.Depth > 1)
            {
                _deferredFinalizations[inode] = state with { Depth = state.Depth - 1 };
                return;
            }
            _deferredFinalizations.Remove(inode);
            notify = state.Pending;
        }
        // Delivery can invoke callbacks; do not hold the finalization lock across it.
        if (notify)
            NotifyInodeFinalized(inode);
    }

    private readonly record struct FinalizationState(int Depth, bool Pending);

    internal readonly struct FinalizationSuspendScope : IDisposable
    {
        private readonly InotifyRuntimeState _owner;
        private readonly Inode _inode;

        public FinalizationSuspendScope(InotifyRuntimeState owner, Inode inode)
        {
            _owner = owner;
            _inode = inode;
        }

        public void Dispose()
        {
            if (_owner == null) return;
            _owner.ResumeFinalization(_inode);
        }
    }

    internal void Clear()
    {
        lock (_finalizationGate)
            _deferredFinalizations.Clear();
        lock (_limitsGate)
        {
            _instances.Clear();
            _watches.Clear();
        }

        lock (_registryGate)
        {
            _registry.Clear();
            _activeTargetCount = 0;
        }
    }

    private static void Decrement(Dictionary<int, int> map, int uid, int count)
    {
        if (!map.TryGetValue(uid, out var current)) return;
        var next = current - count;
        if (next > 0) map[uid] = next;
        else map.Remove(uid);
    }

    private readonly record struct Target(InotifyInode Owner, int Wd);
}

/// <summary>
///     Per-guest-network sysctl values backing /proc/sys/net/ipv4. Values are stored per
///     memory context so unrelated guests never share network tuning.
/// </summary>
public sealed class NetworkSysctlCheckpoint
{
    public int Version { get; set; }
    public int FwmarkReflect { get; set; }
    public int TcpFwmarkAccept { get; set; }
    public int IpForward { get; set; }
    public int TcpDefaultInitRwnd { get; set; }
    public int PingGroupMin { get; set; }
    public int PingGroupMax { get; set; }
    public List<NetworkScopedSysctlCheckpoint> Scoped { get; set; } = [];
}

public sealed class NetworkScopedSysctlCheckpoint
{
    public string Scope { get; set; } = "";
    public string Interface { get; set; } = "";
    public string Knob { get; set; } = "";
    public int Value { get; set; }
}

public sealed class NetworkSysctlState
{
    public const string TagKnob = "tag";
    public const string ScopeIpv4Conf = "ipv4/conf";
    public const string ScopeIpv4Neigh = "ipv4/neigh";
    public const string ScopeIpv6Conf = "ipv6/conf";
    public const string ScopeIpv6Neigh = "ipv6/neigh";

    public static readonly IReadOnlyList<string> ConfInterfaces = ["all", "default", "lo", "eth0"];
    public static readonly IReadOnlyList<string> ConfKnobs =
        ["accept_redirects", "send_redirects", "rp_filter", "forwarding", TagKnob];
    public static readonly IReadOnlyList<string> Ipv6ConfKnobs =
    [
        "accept_ra", "accept_ra_rt_info_min_plen", "accept_ra_rt_info_max_plen", "accept_ra_rt_table",
        "accept_redirects", "addr_gen_mode", "accept_dad", "dad_transmits", "disable_ipv6",
        "forwarding", "optimistic_dad", "use_optimistic", "use_oif_addrs_only", "use_tempaddr"
    ];
    public static readonly IReadOnlyList<string> NeighKnobs =
        ["base_reachable_time_ms", "retrans_time_ms", "ucast_solicit", "mcast_resolicit"];

    private readonly Lock _gate = new();
    private readonly Dictionary<(string Scope, string Iface, string Knob), int> _scoped = new();
    private int _fwmarkReflect;
    private int _tcpFwmarkAccept;
    private int _ipForward;
    private int _tcpDefaultInitRwnd = 60;
    private int _pingGroupMin;
    private int _pingGroupMax = 2147483647;

    public NetworkSysctlCheckpoint CaptureCheckpoint()
    {
        lock (_gate)
        {
            var (min, max) = PingGroupRange;
            var state = new NetworkSysctlCheckpoint { Version = 1, FwmarkReflect = FwmarkReflect,
                TcpFwmarkAccept = TcpFwmarkAccept, IpForward = IpForward, TcpDefaultInitRwnd = TcpDefaultInitRwnd,
                PingGroupMin = min, PingGroupMax = max,
                Scoped = _scoped.Select(pair => new NetworkScopedSysctlCheckpoint { Scope = pair.Key.Scope,
                    Interface = pair.Key.Iface, Knob = pair.Key.Knob, Value = pair.Value }).ToList() };
            ValidateCheckpoint(state);
            return state;
        }
    }

    public static void ValidateCheckpoint(NetworkSysctlCheckpoint? state)
    {
        if (state == null || state.Version != 1 || state.FwmarkReflect is < 0 or > 1 ||
            state.TcpFwmarkAccept is < 0 or > 1 || state.IpForward is < 0 or > 1 ||
            state.TcpDefaultInitRwnd is < 1 or > 65535 || state.PingGroupMin < 0 ||
            state.PingGroupMax < state.PingGroupMin || state.Scoped == null || state.Scoped.Count > 1024)
            throw new InvalidDataException("Invalid network sysctl checkpoint.");
        var keys = new HashSet<(string, string, string)>();
        foreach (var item in state.Scoped)
        {
            if (item == null) throw new InvalidDataException("Invalid network sysctl entry.");
            var knobs = item.Scope switch { ScopeIpv4Conf => ConfKnobs, ScopeIpv6Conf => Ipv6ConfKnobs,
                ScopeIpv4Neigh or ScopeIpv6Neigh => NeighKnobs, _ => null };
            if (knobs == null || !ConfInterfaces.Contains(item.Interface, StringComparer.Ordinal) ||
                !knobs.Contains(item.Knob, StringComparer.Ordinal) ||
                (item.Knob != "accept_ra_rt_table" && item.Value < 0) ||
                !keys.Add((item.Scope, item.Interface, item.Knob)))
                throw new InvalidDataException("Invalid or duplicate network scoped sysctl.");
        }
    }

    public void RestoreCheckpoint(NetworkSysctlCheckpoint state)
    {
        ValidateCheckpoint(state);
        lock (_gate)
        {
            _scoped.Clear();
            foreach (var item in state.Scoped) _scoped.Add((item.Scope, item.Interface, item.Knob), item.Value);
            FwmarkReflect = state.FwmarkReflect; TcpFwmarkAccept = state.TcpFwmarkAccept;
            IpForward = state.IpForward; TcpDefaultInitRwnd = state.TcpDefaultInitRwnd;
            PingGroupRange = (state.PingGroupMin, state.PingGroupMax);
        }
    }

    public int GetTag(ProcSysNetworkInterface iface)
    {
        return GetConfValue(InterfaceName(iface), TagKnob);
    }

    public void SetTag(ProcSysNetworkInterface iface, int value)
    {
        SetConfValue(InterfaceName(iface), TagKnob, value);
    }

    public int GetConfValue(string iface, string knob)
    {
        return GetScopedValue(ScopeIpv4Conf, iface, knob);
    }

    public void SetConfValue(string iface, string knob, int value)
    {
        SetScopedValue(ScopeIpv4Conf, iface, knob, value);
    }

    public int GetScopedValue(string scope, string iface, string knob)
    {
        lock (_gate)
        {
            if (_scoped.TryGetValue((scope, iface, knob), out var value))
                return value;
        }

        return DefaultFor(scope, knob);
    }

    public void SetScopedValue(string scope, string iface, string knob, int value)
    {
        lock (_gate)
        {
            _scoped[(scope, iface, knob)] = value;
        }
    }

    public int FwmarkReflect
    {
        get => Volatile.Read(ref _fwmarkReflect);
        set => Volatile.Write(ref _fwmarkReflect, value);
    }

    public int TcpFwmarkAccept
    {
        get => Volatile.Read(ref _tcpFwmarkAccept);
        set => Volatile.Write(ref _tcpFwmarkAccept, value);
    }

    public int IpForward
    {
        get => Volatile.Read(ref _ipForward);
        set => Volatile.Write(ref _ipForward, value);
    }

    public int TcpDefaultInitRwnd
    {
        get => Volatile.Read(ref _tcpDefaultInitRwnd);
        set => Volatile.Write(ref _tcpDefaultInitRwnd, value);
    }

    public (int Min, int Max) PingGroupRange
    {
        get => (Volatile.Read(ref _pingGroupMin), Volatile.Read(ref _pingGroupMax));
        set
        {
            Volatile.Write(ref _pingGroupMin, value.Min);
            Volatile.Write(ref _pingGroupMax, value.Max);
        }
    }

    private static int DefaultFor(string scope, string knob)
    {
        if (scope == ScopeIpv4Neigh || scope == ScopeIpv6Neigh)
            return knob switch
            {
                "base_reachable_time_ms" => 30000,
                "retrans_time_ms" => 1000,
                "ucast_solicit" => 3,
                _ => 0
            };

        return knob switch
        {
            "accept_redirects" => 1,
            "send_redirects" => 1,
            "rp_filter" => 1,
            "accept_ra" => 1,
            "accept_dad" => 1,
            "dad_transmits" => 1,
            _ => 0
        };
    }

    private static string InterfaceName(ProcSysNetworkInterface iface)
    {
        return iface switch
        {
            ProcSysNetworkInterface.Lo => "lo",
            ProcSysNetworkInterface.Default => "default",
            _ => "all"
        };
    }
}

public enum ProcSysNetworkInterface
{
    Lo,
    Default,
    All
}
