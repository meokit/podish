using System.Text.Json;
using System.Text.Json.Serialization;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.Syscalls;

namespace Fiberish.VFS;

/// <summary>Serializable state of one Hostfs open file description. Descriptor aliases
/// must refer to the same restored LinuxFile, rather than independently restoring it.</summary>
public sealed record HostfsFileSnapshot(
    string HostPath, string HostRoot, string IdentityScheme, ulong IdentityValue0, ulong IdentityValue1,
    InodeType Type, int Mode, int Uid, int Gid, ulong Size, ulong Ino, uint Rdev, FileFlags Flags, long Position, bool IsStale = false, string? HostGeneration = null);

[JsonSerializable(typeof(HostfsFileSnapshot))]
internal partial class HostfsSnapshotJsonContext : JsonSerializerContext;

public static class HostfsSnapshotCodec
{
    public static void Write(Stream destination, HostfsFileSnapshot state) =>
        JsonSerializer.Serialize(destination, state, HostfsSnapshotJsonContext.Default.HostfsFileSnapshot);

    public static HostfsFileSnapshot Read(Stream source) =>
        JsonSerializer.Deserialize(source, HostfsSnapshotJsonContext.Default.HostfsFileSnapshot) ??
        throw new InvalidDataException("Empty Hostfs file snapshot.");

    public static HostfsFileSnapshot Capture(LinuxFile file)
    {
        if (file.OpenedInode is StaleSnapshotInode { Snapshot: { } stale })
            return stale with { Flags = file.Flags, Position = file.Position, IsStale = true };
        if (file.OpenedInode is not HostInode inode || inode.SuperBlock is not HostSuperBlock sb)
            throw new ArgumentException("The file is not backed by Hostfs.", nameof(file));
        var path = sb.TryGetPathForDentry(file.Dentry, out var visiblePath) ? visiblePath : inode.HostPath;
        var key = inode.Identity;
        string? generation = null;
        if (inode.Type == InodeType.File && !file.IsPathOnly && inode.TryGetOpenGeneration(file, out var token))
            generation = token;
        return new HostfsFileSnapshot(path, sb.HostRoot, key.Scheme, key.Value0, key.Value1,
            inode.Type, inode.Mode, inode.Uid, inode.Gid, inode.Size, inode.Ino, inode.Rdev, file.Flags, file.Position,
            HostGeneration: generation);
    }

    /// <summary>Restore from a namespace lookup result. If lookup failed, location may
    /// contain the mount root; the resulting isolated placeholder is never inserted into
    /// the namespace. An identity that cannot be verified is treated as unavailable.</summary>
    public static LinuxFile Restore(HostfsFileSnapshot state, PathLocation location)
    {
        var dentry = location.Dentry ?? throw new ArgumentException("A mount context is required.", nameof(location));
        var expected = new HostInodeKey(state.IdentityScheme, state.IdentityValue0, state.IdentityValue1, null);
        if (!state.IsStale && dentry.SuperBlock is HostSuperBlock searchSb && HostRootsEqual(state.HostRoot, searchSb.HostRoot) &&
            state.IdentityScheme != "path" &&
            (dentry.Inode is not HostInode candidateInode || candidateInode.Identity != expected ||
             !searchSb.TryGetPathForDentry(dentry, out var currentPath) ||
             !HostInodeIdentityResolver.TryProbe(currentPath, out var current) || current.Identity != expected) &&
            TryFindAlias(searchSb, expected, out var alias))
        {
            dentry = alias;
            location = new PathLocation(alias, location.Mount);
        }
        if (!state.IsStale && state.IdentityScheme != "path" && dentry.Inode is HostInode host &&
            host.SuperBlock is HostSuperBlock sb && HostRootsEqual(state.HostRoot, sb.HostRoot) &&
            host.Identity == expected && host.Type == state.Type &&
            sb.TryGetPathForDentry(dentry, out var candidatePath) &&
            HostInodeIdentityResolver.TryProbe(candidatePath, out var candidate) && candidate.Identity == expected)
        {
            LinuxFile? restored = null;
            try
            {
                // Creation and truncation are actions of the original open, never of restore.
                var reopenFlags = state.Flags & ~(FileFlags.O_CREAT | FileFlags.O_EXCL | FileFlags.O_TRUNC);
                restored = new LinuxFile(location, reopenFlags);
                // Validate the handle, not just the path: a rename or replacement can race open.
                if ((state.Type != InodeType.File || restored.IsPathOnly ||
                     host.TryGetOpenIdentity(restored, out var opened) && opened == expected) &&
                    (state.HostGeneration == null || host.TryGetOpenGeneration(restored, out var generation) &&
                     generation == state.HostGeneration) &&
                    HostInodeIdentityResolver.TryProbe(candidatePath, out var after) && after.Identity == expected)
                {
                    restored.Flags = state.Flags;
                    restored.Position = state.Position;
                    return restored;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                // Missing or inaccessible backing is represented by a live stale description.
            }
            restored?.Close();
        }

        var stale = new StaleSnapshotInode
        {
            Snapshot = state,
            SuperBlock = dentry.SuperBlock, Type = state.Type, Mode = state.Mode, Uid = state.Uid,
            Gid = state.Gid, Size = state.Size, Ino = state.Ino, Rdev = state.Rdev
        };
        var name = Path.GetFileName(state.HostPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var detached = new Dentry(FsName.FromConstructorString(name), stale, dentry, dentry.SuperBlock);
        detached.MarkUnlinkedFromNamespace();
        return new LinuxFile(new PathLocation(detached, location.Mount), state.Flags) { Position = state.Position };
    }

    // Search only real directories under the mount root; never traverse symlinks.
    // The limit bounds restore work on very large host trees.
    private static bool TryFindAlias(HostSuperBlock sb, HostInodeKey expected, out Dentry alias)
    {
        alias = null!;
        var pending = new Stack<(string Path, Dentry Parent)>();
        pending.Push((sb.HostRoot, sb.Root));
        var visited = 0;
        while (pending.Count != 0 && visited < 50000)
        {
            var (directory, parent) = pending.Pop();
            try
            {
                foreach (var path in Directory.EnumerateFileSystemEntries(directory))
                {
                    if (++visited > 50000) break;
                    var attrs = File.GetAttributes(path);
                    if ((attrs & FileAttributes.ReparsePoint) != 0) continue;
                    if (!HostInodeIdentityResolver.TryProbe(path, out var node)) continue;
                    var isDirectory = node.RawType == InodeType.Directory;
                    if (!isDirectory && node.Identity != expected) continue;
                    var child = sb.GetDentry(path, FsName.FromString(Path.GetFileName(path)), parent);
                    if (child?.Inode is not HostInode inode) continue;
                    if (node.Identity == expected && inode.Identity == expected)
                    {
                        alias = child;
                        return true;
                    }
                    if (isDirectory) pending.Push((path, child));
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                // Other subtrees may still contain a surviving hard link.
            }
        }
        return false;
    }

    private static bool HostRootsEqual(string a, string b) => string.Equals(Path.GetFullPath(a), Path.GetFullPath(b),
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}

/// <summary>An open description whose original backing no longer exists or cannot be verified.</summary>
public sealed class StaleSnapshotInode : MappingBackedInode
{
    internal HostfsFileSnapshot? Snapshot { get; init; }
    public override bool SupportsMmap => true;
    public override int Truncate(long length) => -(int)Errno.EIO;
    protected internal override int FlushWritebackToDurable(LinuxFile? file) => -(int)Errno.EIO;
    public override short Poll(LinuxFile file, short events) => 0x0008; // POLLERR
    public override int ReadToHost(FiberTask? task, LinuxFile file, Span<byte> buffer, long offset = -1) => -(int)Errno.EIO;
    public override int WriteFromHost(FiberTask? task, LinuxFile file, ReadOnlySpan<byte> buffer, long offset = -1) => -(int)Errno.EIO;
    public override ValueTask<int> ReadV(Engine engine, LinuxFile file, FiberTask? task, ArraySegment<Iovec> iovs,
        long offset, int flags) => ValueTask.FromResult(-(int)Errno.EIO);
    public override ValueTask<int> WriteV(Engine engine, LinuxFile file, FiberTask? task, ArraySegment<Iovec> iovs,
        long offset, int flags) => ValueTask.FromResult(-(int)Errno.EIO);
}
