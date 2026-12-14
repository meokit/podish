using System.Text.Json;
using System.Text.Json.Serialization;
using Fiberish.VFS;

namespace Fiberish.Syscalls;

/// <summary>Stable CWD path and original Hostfs directory identity.</summary>
public sealed class CheckpointCwdSnapshot
{
    public string GuestPath { get; set; } = "";
    public HostfsFileSnapshot? Hostfs { get; set; }
    public CheckpointMountedInode? MountedInode { get; set; }
    public CheckpointDirectoryIdentity? Directory { get; set; }
}

/// <summary>A quiescent single FD table, independent of process and scheduler state.</summary>
public sealed class FileTableSnapshot
{
    public int Version { get; set; } = 1;
    public List<FileDescriptionSnapshot> Descriptions { get; set; } = [];
    public List<FileDescriptorSnapshot> Descriptors { get; set; } = [];

    public void Write(Stream destination) => JsonSerializer.Serialize(destination, this, FileTableSnapshotJsonContext.Default.FileTableSnapshot);
    public static FileTableSnapshot Read(Stream source) =>
        JsonSerializer.Deserialize(source, FileTableSnapshotJsonContext.Default.FileTableSnapshot) ??
        throw new InvalidDataException("Empty file table snapshot.");
}

public sealed class FileDescriptorSnapshot
{
    public int Number { get; set; }
    public int DescriptionId { get; set; }
    public bool CloseOnExec { get; set; }
}

public sealed class FileDescriptionSnapshot
{
    public int Id { get; set; }
    public string GuestPath { get; set; } = "";
    public string Kind { get; set; } = "";
    public FileFlags Flags { get; set; }
    public long Position { get; set; }
    public HostfsFileSnapshot? Hostfs { get; set; }
    public byte[]? PrivateData { get; set; }
    public int? GhostId { get; set; }
    public int? AnonymousId { get; set; }
    public CheckpointMountedInode? MountedInode { get; set; }
    public OverlayCheckpointFileIdentity? OverlayFile { get; set; }
    public OverlayPinnedGraphIdentity? PinnedOverlay { get; set; }
    public CheckpointDirectoryIdentity? Directory { get; set; }
}

public sealed record CheckpointMountedInode(int MountId, ulong InodeId);

public sealed class CheckpointDirectoryIdentity
{
    public LayerDirectoryCheckpoint? Layer { get; set; }
    public OverlayCheckpointDirectoryIdentity? Overlay { get; set; }
}

[JsonSerializable(typeof(FileTableSnapshot))]
internal partial class FileTableSnapshotJsonContext : JsonSerializerContext;

public partial class SyscallManager
{
    public CheckpointCwdSnapshot CaptureCheckpointCwd() => CaptureCheckpointCwd(null);

    internal CheckpointCwdSnapshot CaptureCheckpointCwd(FileGraphCaptureContext? graph)
    {
        var cwd = CurrentWorkingDirectory;
        if (!cwd.IsValid || cwd.Dentry?.Inode?.Type != InodeType.Directory ||
            !LinuxFile.TryBuildGuestPath(cwd.Dentry, cwd.Mount, out var path))
            throw new NotSupportedException("The current working directory cannot be named.");
        if (cwd.Dentry.Inode is not HostInode)
        {
            if (ReferenceEquals(cwd.Dentry, ProcessRoot.Dentry) && ReferenceEquals(cwd.Mount, ProcessRoot.Mount))
                return new CheckpointCwdSnapshot { GuestPath = "/" };
            if (graph?.TryCaptureMountedDirectory(cwd, out var identity) == true)
                return new CheckpointCwdSnapshot { GuestPath = path, MountedInode = identity };
            if (graph != null)
            {
                using var opened = new LinuxFile(cwd, FileFlags.O_PATH);
                if (graph.TryCaptureDirectory(opened, out var directory))
                    return new CheckpointCwdSnapshot { GuestPath = path, Directory = directory };
            }
            throw new NotSupportedException("Working directory has no captured filesystem identity.");
        }
        using var file = new LinuxFile(cwd, FileFlags.O_PATH);
        return new CheckpointCwdSnapshot { GuestPath = path, Hostfs = HostfsSnapshotCodec.Capture(file) };
    }

    public void RestoreCheckpointCwd(CheckpointCwdSnapshot cwd) => RestoreCheckpointCwd(cwd, null);

    internal void RestoreCheckpointCwd(CheckpointCwdSnapshot cwd, FileGraphRestoreContext? graph)
    {
        ArgumentNullException.ThrowIfNull(cwd);
        if (string.IsNullOrEmpty(cwd.GuestPath) || cwd.GuestPath[0] != '/')
            throw new InvalidDataException("Invalid working directory path.");
        if (cwd.Directory != null)
        {
            if (cwd.Hostfs != null || cwd.MountedInode != null || graph == null)
                throw new InvalidDataException("Invalid working directory checkpoint.");
            using var file = graph.OpenDirectory(cwd.Directory, FileFlags.O_PATH);
            UpdateCurrentWorkingDirectory(file.LivePath, "RestoreCheckpointCwd");
            return;
        }
        var loc = PathWalk(cwd.GuestPath);
        if (!loc.IsValid || loc.Dentry?.Inode?.Type != InodeType.Directory)
            throw new InvalidDataException("Working directory no longer exists.");
        if (cwd.MountedInode is { } directory)
        {
            if (cwd.Hostfs != null || graph?.IsMountedInode(loc, directory) != true)
                throw new InvalidDataException("Working directory mount or inode identity changed.");
        }
        else if (cwd.Hostfs == null)
        {
            if (cwd.GuestPath != "/" || !ReferenceEquals(loc.Dentry, ProcessRoot.Dentry) ||
                !ReferenceEquals(loc.Mount, ProcessRoot.Mount))
                throw new InvalidDataException("Working directory identity is unavailable.");
        }
        else
        {
            if (!IsValidHostfsSnapshot(cwd.Hostfs) || cwd.Hostfs.Type != InodeType.Directory ||
                cwd.Hostfs.IsStale || loc.Dentry.Inode is not HostInode)
                throw new InvalidDataException("Invalid Hostfs working directory.");
            using var reopened = HostfsSnapshotCodec.Restore(cwd.Hostfs, loc);
            if (reopened.OpenedInode is not HostInode || !ReferenceEquals(reopened.Dentry, loc.Dentry))
                throw new InvalidDataException("Working directory identity changed.");
        }
        UpdateCurrentWorkingDirectory(loc, "RestoreCheckpointCwd");
    }

    /// <summary>Resolve an already captured description in a freshly initialized mount namespace.</summary>
    public PathLocation ResolveFileSnapshotPath(FileDescriptionSnapshot entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.Kind == FileGraphCaptureContext.ConsoleKind)
        {
            var name = entry.GuestPath[(entry.GuestPath.LastIndexOf('/') + 1)..];
            var endpoint = FDs.Values.FirstOrDefault(f => f.OpenedInode is ConsoleInode &&
                f.Dentry.Name.ToString() == name);
            return endpoint?.LivePath ?? PathLocation.None;
        }
        var candidate = PathWalk(entry.GuestPath);
        if (!candidate.IsNull) return candidate;
        if (entry.Hostfs is { } host)
        {
            var mount = Mounts.FirstOrDefault(m => m.SB is HostSuperBlock sb &&
                string.Equals(Path.GetFullPath(sb.HostRoot), Path.GetFullPath(host.HostRoot),
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
            if (mount != null) return new PathLocation(mount.Root, mount);
        }
        return PathLocation.None;
    }

    private const string HostfsFileSnapshotKind = "fiberish.hostfs.v1";
    private const int MaxSnapshotDescriptors = 65536;
    private const int MaxPrivateSnapshotBytes = 16 * 1024 * 1024;

    /// <summary>Capture the current table. The caller must quiesce all users of
    /// the table and each open description. getGuestPath must identify the path
    /// that a restore resolver can use to locate the corresponding inode.</summary>
    public FileTableSnapshot CaptureFileTable(Func<LinuxFile, string> getGuestPath)
    {
        ArgumentNullException.ThrowIfNull(getGuestPath);
        if (CurrentFdTable.IsShared)
            throw new NotSupportedException("File tables shared with other tasks cannot be captured independently.");
        if (FDs.Count > MaxSnapshotDescriptors) throw new NotSupportedException("Too many file descriptors.");
        var snapshot = new FileTableSnapshot();
        var ids = new Dictionary<LinuxFile, int>(ReferenceEqualityComparer.Instance);
        foreach (var (fd, file) in FDs.OrderBy(pair => pair.Key))
        {
            if (!ids.TryGetValue(file, out var id))
            {
                if (file.GetType() != typeof(LinuxFile) || file.NamedPipe != null || file.IsTmpFile ||
                    file.OpenedInode?.HasSnapshotUnsupportedLocks() == true ||
                    file.Kind != LinuxFile.ReferenceKind.Normal || file.AsyncOwnerType != 0 ||
                    file.AsyncOwnerId != 0 || file.AsyncSignal != 0 || file.DnotifyMask != 0 ||
                    file.DnotifyFd != -1 || file.DnotifyPid != 0 || file.DnotifyScheduler != null)
                    throw new NotSupportedException($"File description for fd {fd} has unsupported state.");
                var path = getGuestPath(file);
                if (string.IsNullOrEmpty(path) || path[0] != '/')
                    throw new NotSupportedException($"File description for fd {fd} has no absolute guest path.");
                var description = new FileDescriptionSnapshot
                {
                    Id = ids.Count, GuestPath = path, Flags = file.Flags, Position = file.Position
                };
                if (file.OpenedInode is HostInode or StaleSnapshotInode)
                {
                    description.Kind = HostfsFileSnapshotKind;
                    description.Hostfs = HostfsSnapshotCodec.Capture(file);
                }
                else if (file.OpenedInode is IFilePrivateSnapshot codec)
                {
                    if (string.IsNullOrEmpty(codec.SnapshotKind) || codec.SnapshotKind == HostfsFileSnapshotKind)
                        throw new NotSupportedException("Invalid file-private snapshot kind.");
                    description.Kind = codec.SnapshotKind;
                    description.PrivateData = codec.CaptureFilePrivateSnapshot(file) ?? throw new InvalidDataException("Null private snapshot.");
                    if (description.PrivateData.Length > MaxPrivateSnapshotBytes)
                        throw new NotSupportedException("File-private snapshot is too large.");
                }
                else throw new NotSupportedException($"File description for fd {fd} is not snapshot-capable.");
                id = description.Id;
                ids.Add(file, id);
                snapshot.Descriptions.Add(description);
            }
            snapshot.Descriptors.Add(new FileDescriptorSnapshot { Number = fd, DescriptionId = id, CloseOnExec = IsFdCloseOnExec(fd) });
        }
        return snapshot;
    }

    /// <summary>Capture descriptor slots using the same graph as mapped files.</summary>
    public List<FileDescriptorSnapshot> CaptureFileDescriptors(FileGraphCaptureContext graph) => CaptureFileDescriptors(graph, false);

    internal List<FileDescriptorSnapshot> CaptureFileDescriptors(FileGraphCaptureContext graph, bool validatedSharedTable)
    {
        ArgumentNullException.ThrowIfNull(graph);
        if (CurrentFdTable.IsShared && !validatedSharedTable) throw new NotSupportedException("Shared FD tables are not supported.");
        if (FDs.Count > MaxSnapshotDescriptors) throw new NotSupportedException("Too many descriptors.");
        var descriptors = new List<FileDescriptorSnapshot>(FDs.Count);
        foreach (var (number, file) in FDs.OrderBy(pair => pair.Key))
        {
            try
            {
                descriptors.Add(new FileDescriptorSnapshot
                {
                    Number = number, DescriptionId = graph.Capture(file), CloseOnExec = IsFdCloseOnExec(number)
                });
            }
            catch (NotSupportedException ex)
            {
                var path = file.TryGetGuestPath(out var guestPath) && guestPath != "/" ? $" {guestPath}" : "";
                throw new NotSupportedException($"FD {number} ({file.OpenedInode?.GetType().Name ?? "unknown"}){path}: {ex.Message}", ex);
            }
        }
        return descriptors;
    }

    /// <summary>Restore slots into an empty table; the graph retains its own references.</summary>
    public void RestoreFileDescriptors(FileGraphRestoreContext graph, IReadOnlyList<FileDescriptorSnapshot> slots)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(slots);
        if (CurrentFdTable.IsShared || FDs.Count != 0) throw new InvalidOperationException("An unshared empty FD table is required.");
#if FIBER_NATIVE_KERNEL
        using var nativePlan = new NativeRestoreFiles();
        if (slots.Count > MaxSnapshotDescriptors) throw new InvalidDataException("Invalid FD slots.");
        for (var i = 0; i < slots.Count; i++)
            if (slots[i] == null || !nativePlan.Slot(slots[i].Number, slots[i].DescriptionId, i, false))
                throw new InvalidDataException("Invalid FD slots.");
#else
        if (slots.Count > MaxSnapshotDescriptors || slots.Any(x => x == null || x.Number < 0) ||
            slots.Select(x => x.Number).Distinct().Count() != slots.Count)
            throw new InvalidDataException("Invalid FD slots.");
#endif
        var installed = new List<int>();
        try
        {
#if FIBER_NATIVE_KERNEL
            foreach (var slot in nativePlan.Ordered(slots))
#else
            foreach (var slot in slots.OrderBy(x => x.Number))
#endif
            {
                var file = graph.GetOwnedReference(slot.DescriptionId);
                var fd = AllocFD(file, slot.Number, slot.CloseOnExec);
                if (fd >= 0) installed.Add(fd);
                if (fd != slot.Number) throw new InvalidDataException("Cannot restore descriptor number.");
            }
        }
        catch
        {
            foreach (var fd in installed) try { TryFreeFD(fd); } catch { }
            throw;
        }
    }

    internal static bool IsValidHostfsSnapshot(HostfsFileSnapshot state)
    {
        if (string.IsNullOrEmpty(state.HostPath) || string.IsNullOrEmpty(state.HostRoot) ||
            state.IdentityScheme is not ("unix" or "windows" or "path") ||
            !Enum.IsDefined(state.Type) || state.Type == InodeType.Unknown || state.Position < 0 ||
            !Path.IsPathFullyQualified(state.HostPath) || !Path.IsPathFullyQualified(state.HostRoot))
            return false;
        try
        {
            _ = Path.GetFullPath(state.HostPath);
            _ = Path.GetFullPath(state.HostRoot);
            return true;
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>Restore into an empty current table. resolvePath supplies the
    /// restored namespace location for each description. For missing Hostfs
    /// paths it may return that mount's root as a stale-description context.
    /// All users must remain quiescent throughout this operation.</summary>
    public void RestoreFileTable(FileTableSnapshot snapshot, Func<FileDescriptionSnapshot, PathLocation> resolvePath)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(resolvePath);
        if (CurrentFdTable.IsShared) throw new InvalidOperationException("The destination file table must not be shared.");
        if (FDs.Count != 0) throw new InvalidOperationException("The destination file table must be empty.");
#if FIBER_NATIVE_KERNEL
        if (snapshot.Descriptions == null || snapshot.Descriptors == null ||
            !NativeRestoreFiles.TableHeader(snapshot.Version, snapshot.Descriptions.Count, snapshot.Descriptors.Count))
#else
        if (snapshot.Version != 1 || snapshot.Descriptions == null || snapshot.Descriptors == null ||
            snapshot.Descriptions.Count > MaxSnapshotDescriptors || snapshot.Descriptors.Count > MaxSnapshotDescriptors)
#endif
            throw new InvalidDataException("Invalid file table snapshot.");
#if FIBER_NATIVE_KERNEL
        using var nativePlan = new NativeRestoreFiles();
#endif
        var descriptions = new Dictionary<int, FileDescriptionSnapshot>();
        foreach (var entry in snapshot.Descriptions)
        {
            if (entry == null ||
#if FIBER_NATIVE_KERNEL
                !NativeRestoreFiles.DescriptionFields(entry.Id, !string.IsNullOrEmpty(entry.GuestPath) && entry.GuestPath[0] == '/',
                    !string.IsNullOrEmpty(entry.Kind), entry.Position, (uint)entry.Flags) || entry.GhostId != null ||
#else
                entry.Id < 0 || string.IsNullOrEmpty(entry.GuestPath) || entry.GuestPath[0] != '/' ||
                string.IsNullOrEmpty(entry.Kind) || entry.Position < 0 || entry.GhostId != null ||
                (entry.Flags & FileFlags.O_ACCMODE) == FileFlags.O_ACCMODE ||
#endif
#if FIBER_NATIVE_KERNEL
                !nativePlan.Description(entry.Id) ||
#else
                !descriptions.TryAdd(entry.Id, entry) ||
#endif
                (entry.Kind == HostfsFileSnapshotKind
                    ? entry.Hostfs == null || entry.PrivateData != null || !IsValidHostfsSnapshot(entry.Hostfs) || entry.Hostfs.Flags != entry.Flags || entry.Hostfs.Position != entry.Position
                    : entry.Hostfs != null || entry.PrivateData == null ||
#if FIBER_NATIVE_KERNEL
                      !NativeRestoreFiles.PrivateSize(entry.PrivateData.Length)))
#else
                      entry.PrivateData.Length > MaxPrivateSnapshotBytes))
#endif
                throw new InvalidDataException("Invalid file description snapshot.");
#if FIBER_NATIVE_KERNEL
            descriptions.Add(entry.Id, entry);
#endif
        }
#if FIBER_NATIVE_KERNEL
        for (var i = 0; i < snapshot.Descriptors.Count; i++)
        {
            var descriptor = snapshot.Descriptors[i];
            if (descriptor == null || !nativePlan.Slot(descriptor.Number, descriptor.DescriptionId, i, true))
                throw new InvalidDataException("Invalid file descriptor snapshot.");
        }
        if (!nativePlan.AllDescriptionsUsed) throw new InvalidDataException("Unreferenced file description.");
#else
        var used = new HashSet<int>();
        var numbers = new HashSet<int>();
        foreach (var descriptor in snapshot.Descriptors)
        {
            if (descriptor == null || descriptor.Number < 0 || !numbers.Add(descriptor.Number) ||
                !descriptions.ContainsKey(descriptor.DescriptionId))
                throw new InvalidDataException("Invalid file descriptor snapshot.");
            used.Add(descriptor.DescriptionId);
        }
        if (used.Count != descriptions.Count) throw new InvalidDataException("Unreferenced file description.");
#endif

        var opened = new Dictionary<int, LinuxFile>();
        var installed = new List<int>();
        try
        {
            foreach (var entry in snapshot.Descriptions)
            {
                var location = resolvePath(entry);
                if (location.Dentry == null) throw new InvalidDataException("The resolver returned no mount context.");
                LinuxFile file;
                if (entry.Kind == HostfsFileSnapshotKind)
                    file = HostfsSnapshotCodec.Restore(entry.Hostfs!, location);
                else
                {
                    if (location.Dentry.Inode is not IFilePrivateSnapshot codec || codec.SnapshotKind != entry.Kind)
                        throw new InvalidDataException("Resolved inode does not match the file-private snapshot kind.");
                    var openFlags = entry.Flags & ~(FileFlags.O_CREAT | FileFlags.O_EXCL | FileFlags.O_TRUNC);
                    file = new LinuxFile(location, openFlags);
                    try
                    {
                        codec.RestoreFilePrivateSnapshot(file, entry.PrivateData!);
                        file.Flags = entry.Flags;
                        file.Position = entry.Position;
                    }
                    catch { file.Close(); throw; }
                }
                opened.Add(entry.Id, file);
            }
#if FIBER_NATIVE_KERNEL
            foreach (var entry in nativePlan.Ordered(snapshot.Descriptors))
#else
            foreach (var entry in snapshot.Descriptors.OrderBy(x => x.Number))
#endif
            {
                var file = opened[entry.DescriptionId];
                file.Get(); // AllocFD consumes this reference on success and failure.
                var fd = AllocFD(file, entry.Number, entry.CloseOnExec);
                if (fd >= 0) installed.Add(fd);
                if (fd != entry.Number) throw new InvalidDataException("Cannot restore the requested descriptor number.");
            }
        }
        catch
        {
            foreach (var fd in installed)
            {
                try { TryFreeFD(fd); }
                catch { /* Continue releasing the remaining descriptors. */ }
            }
            throw;
        }
        finally
        {
            foreach (var file in opened.Values)
            {
                try { file.Close(); }
                catch { /* Every owned reference must still be released. */ }
            }
        }
    }
}
