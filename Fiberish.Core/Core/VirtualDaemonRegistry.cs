using Fiberish.Syscalls;
using Fiberish.VFS;
using System.Text.Json;

namespace Fiberish.Core;

public sealed record VirtualDaemonSocketCheckpoint(int FileId, int TaskId);

public sealed class VirtualDaemonCredentialCheckpoint
{
    public int Uid { get; set; } public int Euid { get; set; } public int Suid { get; set; } public int Fsuid { get; set; }
    public int Gid { get; set; } public int Egid { get; set; } public int Sgid { get; set; } public int Fsgid { get; set; }
    public int Umask { get; set; }
    public int[] Groups { get; set; } = [];
    public uint[] Effective { get; set; } = [];
    public uint[] Permitted { get; set; } = [];
    public uint[] Inheritable { get; set; } = [];
    public uint[] Bounding { get; set; } = [];
    public bool KeepCapabilities { get; set; }
    public bool LinuxCapabilityTransitions { get; set; }
    public bool StrictIdentityCapabilities { get; set; }
    public bool InheritIdentityConstraint { get; set; }
}

public sealed class VirtualDaemonCheckpoint
{
    public string Name { get; set; } = "";
    public string UnixPath { get; set; } = "";
    public int Pid { get; set; }
    public int ParentPid { get; set; }
    public int ListenFd { get; set; }
    public int ListenerFileId { get; set; }
    public List<FileDescriptorSnapshot> Descriptors { get; set; } = [];
    public List<int> TaskIds { get; set; } = [];
    public List<VirtualDaemonSocketCheckpoint> Sockets { get; set; } = [];
    public JsonElement State { get; set; }
    // Null fields are the legacy v6 representation, which inherited parent state.
    public VirtualDaemonCredentialCheckpoint? Credentials { get; set; }
    public int? UtsId { get; set; }
    public int? DetachedUtsId { get; set; }
    public UTSNamespace? DetachedUts { get; set; }
    internal bool HasExtendedIdentity => Credentials != null || UtsId != null || DetachedUtsId != null || DetachedUts != null;
}

public sealed class VirtualDaemonRegistry
{
    private readonly Dictionary<int, VirtualDaemonRuntime> _byPid = [];
    private readonly Dictionary<string, VirtualDaemonRuntime> _byUnixPath = new(StringComparer.Ordinal);
    private readonly KernelScheduler _scheduler;
    private readonly SyscallManager _templateSyscalls;

    public VirtualDaemonRegistry(SyscallManager templateSyscalls, KernelScheduler scheduler)
    {
        _templateSyscalls = templateSyscalls;
        _scheduler = scheduler;
    }

    public IReadOnlyCollection<VirtualDaemonRuntime> All => _byPid.Values;

    public List<VirtualDaemonCheckpoint> CaptureCheckpoint(Func<LinuxFile, int> captureFile, Action<LinuxFile, FiberTask> approveSocket,
        Func<UTSNamespace, int?>? identifyUts = null)
    {
        ArgumentNullException.ThrowIfNull(captureFile); ArgumentNullException.ThrowIfNull(approveSocket);
        _scheduler.AssertSchedulerThread();
        var records = new List<VirtualDaemonCheckpoint>();
        var detachedUts = new Dictionary<UTSNamespace, int>(ReferenceEqualityComparer.Instance);
        foreach (var daemon in _byPid.Values)
        {
            var process = daemon.Process;
            var tasks = process.Threads.ToArray();
            var parent = _scheduler.GetProcess(process.PPID);
            var failures = new List<string>();
            if (process.Kind != ProcessKind.VirtualDaemon) failures.Add("process kind");
            if (process.State != ProcessState.Running) failures.Add("process lifecycle");
            if (parent == null) failures.Add("missing parent");
            else
            {
                if (process.IdentityCapabilityConstraint != null &&
                    !ReferenceEquals(process.IdentityCapabilityConstraint, parent.IdentityCapabilityConstraint))
                    failures.Add("independent identity capability constraint");
            }
            if (process.PGID != process.TGID || process.SID != process.TGID) failures.Add("process group/session");
            if (process.Children.Count != 0) failures.Add("children");
            if (tasks.Length == 0 || !tasks.Contains(daemon.Task)) failures.Add("leader task");
            if (tasks.Any(task => task.ExecutionMode != TaskExecutionMode.HostService || task.Exited ||
                                  !ReferenceEquals(_scheduler.GetTask(task.TID), task))) failures.Add("host task registration");
            var listener = daemon.ListenFile;
            if (listener == null) failures.Add("listener");
            if (failures.Count != 0)
                throw new NotSupportedException($"Virtual daemon {daemon.Daemon.Name} pid={process.TGID} has unsupported state: {string.Join(", ", failures)}.");
            int fileId = captureFile(listener!);
            var sockets = new List<VirtualDaemonSocketCheckpoint>();
            void Approve(LinuxFile file, FiberTask task)
            {
                approveSocket(file, task);
                sockets.Add(new VirtualDaemonSocketCheckpoint(captureFile(file), task.TID));
            }
            var state = daemon.CaptureCheckpoint(captureFile, Approve);
            if (sockets.Count != tasks.Length || sockets.Select(socket => socket.FileId).Distinct().Count() != sockets.Count ||
                sockets.Select(socket => socket.TaskId).Distinct().Count() != sockets.Count)
                throw new NotSupportedException("Virtual daemon socket ownership is ambiguous.");
            int? utsId = !ReferenceEquals(process.UTS, parent!.UTS) ? identifyUts?.Invoke(process.UTS) : null;
            int? detachedId = null;
            if (utsId == null && !ReferenceEquals(process.UTS, parent!.UTS))
            {
                if (!detachedUts.TryGetValue(process.UTS, out int id))
                    detachedUts.Add(process.UTS, id = detachedUts.Count);
                detachedId = id;
            }
            records.Add(new VirtualDaemonCheckpoint { Name = daemon.Daemon.Name, UnixPath = daemon.Daemon.UnixPath,
                Pid = process.TGID, ParentPid = process.PPID, ListenFd = daemon.ListenFd, ListenerFileId = fileId,
                Credentials = SameCredentials(process, parent!) ? null : CaptureCredentials(process), UtsId = utsId, DetachedUtsId = detachedId,
                DetachedUts = detachedId != null ? process.UTS.Clone() : null,
                Sockets = sockets,
                Descriptors = daemon.Syscalls.FDs.Select(pair => new FileDescriptorSnapshot { Number = pair.Key,
                    DescriptionId = captureFile(pair.Value), CloseOnExec = daemon.Syscalls.IsFdCloseOnExec(pair.Key) }).ToList(),
                TaskIds = tasks.Select(task => task.TID).Order().ToList(), State = state });
        }
        return records;
    }

    internal static VirtualDaemonCredentialCheckpoint CaptureCredentials(Process p) => new()
    {
        Uid = p.UID, Euid = p.EUID, Suid = p.SUID, Fsuid = p.FSUID,
        Gid = p.GID, Egid = p.EGID, Sgid = p.SGID, Fsgid = p.FSGID, Umask = p.Umask,
        Groups = [.. p.SupplementaryGroups], Effective = [.. p.CapEffective], Permitted = [.. p.CapPermitted],
        Inheritable = [.. p.CapInheritable], Bounding = [.. p.CapBounding], KeepCapabilities = p.KeepCapabilities,
        LinuxCapabilityTransitions = p.UseLinuxCapabilityTransitions, StrictIdentityCapabilities = p.StrictIdentityCapabilities,
        InheritIdentityConstraint = p.IdentityCapabilityConstraint != null
    };

    private static bool SameCredentials(Process a, Process b) =>
        a.UID == b.UID && a.EUID == b.EUID && a.SUID == b.SUID && a.FSUID == b.FSUID &&
        a.GID == b.GID && a.EGID == b.EGID && a.SGID == b.SGID && a.FSGID == b.FSGID && a.Umask == b.Umask &&
        a.KeepCapabilities == b.KeepCapabilities && a.UseLinuxCapabilityTransitions == b.UseLinuxCapabilityTransitions &&
        a.StrictIdentityCapabilities == b.StrictIdentityCapabilities && ReferenceEquals(a.IdentityCapabilityConstraint, b.IdentityCapabilityConstraint) &&
        a.SupplementaryGroups.SequenceEqual(b.SupplementaryGroups) && a.CapEffective.SequenceEqual(b.CapEffective) &&
        a.CapPermitted.SequenceEqual(b.CapPermitted) && a.CapInheritable.SequenceEqual(b.CapInheritable) &&
        a.CapBounding.SequenceEqual(b.CapBounding);

    internal static void RestoreCredentials(Process p, Process? parent, VirtualDaemonCredentialCheckpoint c)
    {
        if (c.Groups == null || c.Groups.Length > 65536 || c.Effective?.Length != 2 || c.Permitted?.Length != 2 ||
            c.Inheritable?.Length != 2 || c.Bounding?.Length != 2 || c.Umask is < 0 or > 511 ||
            (c.InheritIdentityConstraint && (parent?.IdentityCapabilityConstraint == null || !c.StrictIdentityCapabilities)))
            throw new InvalidDataException("Invalid virtual daemon credentials.");
        p.UID = c.Uid; p.EUID = c.Euid; p.SUID = c.Suid; p.FSUID = c.Fsuid;
        p.GID = c.Gid; p.EGID = c.Egid; p.SGID = c.Sgid; p.FSGID = c.Fsgid; p.Umask = c.Umask;
        p.SupplementaryGroups.Clear(); p.SupplementaryGroups.AddRange(c.Groups);
        c.Effective.CopyTo(p.CapEffective, 0); c.Permitted.CopyTo(p.CapPermitted, 0);
        c.Inheritable.CopyTo(p.CapInheritable, 0); c.Bounding.CopyTo(p.CapBounding, 0);
        p.KeepCapabilities = c.KeepCapabilities; p.UseLinuxCapabilityTransitions = c.LinuxCapabilityTransitions;
        p.StrictIdentityCapabilities = c.StrictIdentityCapabilities;
        p.IdentityCapabilityConstraint = c.InheritIdentityConstraint ? parent!.IdentityCapabilityConstraint : null;
    }

    /// <summary>Restore after the file graph is installed, before running the scheduler.
    /// The resolver returns an owned file reference, transferred to the daemon.</summary>
    public void RestoreCheckpoint(IReadOnlyList<VirtualDaemonCheckpoint> records,
        Func<string, string, int, ICheckpointVirtualDaemon> factory, Func<int, LinuxFile> resolveFile,
        Func<int, UTSNamespace?>? resolveUts = null)
    {
        ArgumentNullException.ThrowIfNull(records); ArgumentNullException.ThrowIfNull(factory); ArgumentNullException.ThrowIfNull(resolveFile);
        _scheduler.AssertSchedulerThread();
        if (_byPid.Count != 0 || _byUnixPath.Count != 0) throw new InvalidOperationException("Virtual daemon registry is not empty.");
        var ids = new HashSet<int>();
        var detachedUts = new Dictionary<int, UTSNamespace>();
        foreach (var record in records)
        {
            if (record == null || string.IsNullOrEmpty(record.Name) || string.IsNullOrEmpty(record.UnixPath) ||
                record.UnixPath[0] != '/' || record.Pid <= 0 || record.ParentPid < 0 || record.ListenFd < 0 ||
                record.ListenerFileId < 0 || record.TaskIds == null || record.TaskIds.Count == 0 ||
                record.Descriptors == null || record.Descriptors.Any(slot => slot == null || slot.Number < 0 || slot.DescriptionId < 0) ||
                record.Sockets == null || record.Sockets.Count != record.TaskIds.Count ||
                record.Sockets.Any(socket => socket == null || socket.FileId < 0 || !record.TaskIds.Contains(socket.TaskId)) ||
                record.Sockets.Select(socket => socket.FileId).Distinct().Count() != record.Sockets.Count ||
                record.Sockets.Select(socket => socket.TaskId).Distinct().Count() != record.Sockets.Count ||
                !record.Sockets.Any(socket => socket.TaskId == record.Pid && socket.FileId == record.ListenerFileId) ||
                record.Descriptors.Select(slot => slot.Number).Distinct().Count() != record.Descriptors.Count ||
                !record.Descriptors.Any(slot => slot.Number == record.ListenFd && slot.DescriptionId == record.ListenerFileId) ||
                !record.TaskIds.Contains(record.Pid) || record.TaskIds.Any(id => id <= 0 || !ids.Add(id)) ||
                record.State.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null || _byUnixPath.ContainsKey(record.UnixPath))
                throw new InvalidDataException("Invalid virtual daemon checkpoint.");
            var daemon = factory(record.Name, record.UnixPath, record.ParentPid) ?? throw new InvalidDataException("Unknown virtual daemon.");
            if (daemon.Name != record.Name || daemon.UnixPath != record.UnixPath)
                throw new InvalidDataException("Virtual daemon identity mismatch.");
            var parent = _scheduler.GetProcess(record.ParentPid);
            if (parent == null || (record.UtsId != null && (record.DetachedUtsId != null || record.DetachedUts != null)) ||
                (record.DetachedUtsId.HasValue != (record.DetachedUts != null)) || record.UtsId < 0 || record.DetachedUtsId < 0)
                throw new InvalidDataException("Invalid virtual daemon UTS reference.");
            UTSNamespace? daemonUts = parent.UTS;
            if (record.UtsId is int utsId)
                daemonUts = resolveUts?.Invoke(utsId) ?? throw new InvalidDataException("Unknown virtual daemon UTS namespace.");
            else if (record.DetachedUtsId is int detachedId)
            {
                var saved = record.DetachedUts!;
                if (!ValidUts(saved)) throw new InvalidDataException("Invalid virtual daemon UTS namespace.");
                if (detachedUts.TryGetValue(detachedId, out var existing))
                {
                    if (!SameUts(existing, saved)) throw new InvalidDataException("Inconsistent virtual daemon UTS namespace.");
                    daemonUts = existing;
                }
                else detachedUts.Add(detachedId, daemonUts = saved.Clone());
            }
            var task = ProcessFactory.CreateVirtualDaemonProcess(_templateSyscalls, _scheduler, daemon.Name,
                daemonUts, record.ParentPid, record.Pid);
            if (record.Credentials != null) RestoreCredentials(task.Process, parent, record.Credentials);
            var runtime = new VirtualDaemonRuntime(_scheduler, task, daemon);
            _byPid.Add(record.Pid, runtime);
            _byUnixPath.Add(record.UnixPath, runtime);
            foreach (int fd in runtime.Syscalls.FDs.Keys.ToArray()) runtime.Syscalls.TryFreeFD(fd);
            foreach (var slot in record.Descriptors.OrderBy(slot => slot.Number))
            {
                int fd = runtime.Syscalls.AllocFD(resolveFile(slot.DescriptionId), slot.Number, slot.CloseOnExec);
                if (fd != slot.Number) throw new InvalidDataException("Could not restore virtual daemon descriptor.");
            }
            var expectedSockets = new Dictionary<int, LinuxFile>();
            try
            {
                foreach (var socket in record.Sockets) expectedSockets.Add(socket.TaskId, resolveFile(socket.FileId));
                runtime.ResumeCheckpoint(record.ListenFd, record.State, resolveFile, expectedSockets);
            }
            finally { foreach (var file in expectedSockets.Values) file.Close(); }
            if (!runtime.Process.Threads.Select(t => t.TID).Order().SequenceEqual(record.TaskIds.Order()))
                throw new InvalidDataException("Virtual daemon did not restore its exact task set.");
        }
    }

    private static bool SameUts(UTSNamespace a, UTSNamespace b) => a.SysName == b.SysName && a.NodeName == b.NodeName &&
        a.Release == b.Release && a.Version == b.Version && a.Machine == b.Machine && a.DomainName == b.DomainName;

    private static bool ValidUts(UTSNamespace uts) => new[]
        { uts.SysName, uts.NodeName, uts.Release, uts.Version, uts.Machine, uts.DomainName }
        .All(value => value != null && value.Length <= 4096);

    public VirtualDaemonRuntime Spawn(IVirtualDaemon daemon, int backlog = 16, int parentPid = 0,
        UTSNamespace? uts = null)
    {
        _scheduler.AssertSchedulerThread();

        if (_byUnixPath.ContainsKey(daemon.UnixPath))
            throw new InvalidOperationException($"Virtual daemon path already registered: {daemon.UnixPath}");

        var actualParentPid = parentPid > 0 ? parentPid : _scheduler.InitPid;
        var task = ProcessFactory.CreateVirtualDaemonProcess(_templateSyscalls, _scheduler, daemon.Name, uts,
            actualParentPid);
        var runtime = new VirtualDaemonRuntime(_scheduler, task, daemon);
        runtime.Start(backlog);

        _byPid[runtime.Process.TGID] = runtime;
        _byUnixPath[daemon.UnixPath] = runtime;
        return runtime;
    }

    public VirtualDaemonRuntime? LookupByPid(int pid)
    {
        _scheduler.AssertSchedulerThread();
        return _byPid.GetValueOrDefault(pid);
    }

    public VirtualDaemonRuntime? LookupByUnixPath(string unixPath)
    {
        _scheduler.AssertSchedulerThread();
        return _byUnixPath.GetValueOrDefault(unixPath);
    }
}
