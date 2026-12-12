using System.Security.Cryptography;
using Fiberish.VFS;

namespace Fiberish.Syscalls;

/// <summary>Runtime-local baseline; not a serialized mount namespace.</summary>
public sealed class CheckpointMountBaseline
{
    internal SyscallManager Owner { get; init; } = null!;
    internal MountState[] Mounts { get; init; } = [];
    internal sealed record MountState(Mount Mount, Mount? Parent, Dentry? MountPoint, Dentry Root,
        SuperBlock SuperBlock, uint Flags, string Source, string FsType, string Options,
        byte[]? ContentDigest, byte[]? PortableContentDigest, Inode[] ContentInodes, BootstrapTmpfsBaseline? Bootstrap);
}

public partial class SyscallManager
{
    /// <summary>Record launch mounts after frontend setup and before guest execution.
    /// The caller must quiesce mount and filesystem mutations.</summary>
    public CheckpointMountBaseline CaptureCheckpointMountBaseline() => new()
    {
        Owner = this,
        Mounts = CaptureMountStates(prepareBootstrapDeltas: true)
    };

    /// <summary>Reject namespace or bootstrap tmpfs changes that this checkpoint
    /// format does not serialize. Must run under the same quiescence as capture.</summary>
    public void ValidateCheckpointMountBaseline(CheckpointMountBaseline baseline)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        if (!ReferenceEquals(baseline.Owner, this))
            throw new InvalidOperationException("Mount baseline belongs to a different runtime.");
        var current = CaptureMountStates();
        if (current.Length != baseline.Mounts.Length)
            throw new NotSupportedException("Checkpoint does not support changed mount topology.");
        for (var i = 0; i < current.Length; i++)
        {
            var a = baseline.Mounts[i];
            var b = current[i];
            if (!ReferenceEquals(a.Mount, b.Mount) || !ReferenceEquals(a.Parent, b.Parent) ||
                !ReferenceEquals(a.MountPoint, b.MountPoint) || !ReferenceEquals(a.Root, b.Root) ||
                !ReferenceEquals(a.SuperBlock, b.SuperBlock) || a.Flags != b.Flags ||
                a.Source != b.Source || a.FsType != b.FsType || a.Options != b.Options)
                throw new NotSupportedException("Checkpoint does not support changed mount topology or flags.");
            if (a.ContentDigest == null ? b.ContentDigest != null : b.ContentDigest == null ||
                !CryptographicOperations.FixedTimeEquals(a.ContentDigest, b.ContentDigest))
                throw new NotSupportedException("Checkpoint does not support modified bootstrap tmpfs or devpts state.");
            if (a.ContentInodes.Length != b.ContentInodes.Length)
                throw new NotSupportedException("Checkpoint does not support changed bootstrap filesystem objects.");
            for (var n = 0; n < a.ContentInodes.Length; n++)
                if (!ReferenceEquals(a.ContentInodes[n], b.ContentInodes[n]))
                    throw new NotSupportedException("Checkpoint does not support replaced bootstrap filesystem objects.");
        }
    }

    private CheckpointMountBaseline.MountState[] CaptureMountStates(bool prepareBootstrapDeltas = false,
        bool allowUsedPtyAllocator = false)
    {
        if (!allowUsedPtyAllocator && !PtyManager.SupportsPristineCheckpoint)
            throw new NotSupportedException("Checkpoint does not support PTYs or a used PTY allocator.");
        var result = new List<CheckpointMountBaseline.MountState>();
        long bytes = 0;
        int nodes = 0;
        foreach (var mount in Mounts.OrderBy(m => m.Id))
        {
            if (mount.SB is not (HostSuperBlock or TmpfsSuperBlock or ProcSuperBlock or DevPtsSuperBlock or LayerSuperBlock) &&
                !(ReferenceEquals(mount.SB, RootMount?.SB) && mount.SB is OverlaySuperBlock { UpperSB: TmpfsSuperBlock } overlay &&
                  overlay.LowerSBs.All(lower => lower is LayerSuperBlock)))
                throw new NotSupportedException($"Checkpoint does not support launch filesystem {mount.FsType}.");
            byte[]? digest = null;
            byte[]? portableDigest = null;
            Inode[] inodes = [];
            BootstrapTmpfsBaseline? bootstrap = null;
            if (mount.SB is TmpfsSuperBlock tmpfs)
            {
                (digest, inodes) = DigestTmpfs(mount.Root, ref bytes, ref nodes, portable: false);
                long portableBytes = 0;
                int portableNodes = 0;
                (portableDigest, _) = DigestTmpfs(mount.Root, ref portableBytes, ref portableNodes, portable: true);
                if (prepareBootstrapDeltas && mount.FsType == "devtmpfs" && ReferenceEquals(mount.Root, tmpfs.Root))
                    bootstrap = BootstrapTmpfsDelta.CaptureBaseline(tmpfs);
            }
            result.Add(new CheckpointMountBaseline.MountState(mount, mount.Parent, mount.MountPoint, mount.Root,
                mount.SB, mount.Flags, mount.Source, mount.FsType, mount.Options, digest, portableDigest, inodes, bootstrap));
        }
        return result.ToArray();
    }

    /// <summary>A portable hash of supported mount paths/configuration and baseline tmpfs data.
    /// Compare source and freshly recreated runtime baselines before restoring a guest.</summary>
    public byte[] GetPortableCheckpointMountDigest(CheckpointMountBaseline baseline)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        if (!ReferenceEquals(baseline.Owner, this)) throw new InvalidOperationException("Mount baseline belongs to a different runtime.");
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        var items = baseline.Mounts.Select(m =>
        {
            if (!LinuxFile.TryBuildGuestPath(m.Root, m.Mount, out var path))
                throw new NotSupportedException("Mount path cannot be represented.");
            return (Path: path, State: m);
        }).OrderBy(x => x.Path, StringComparer.Ordinal).ThenBy(x => x.State.FsType, StringComparer.Ordinal).ToArray();
        writer.Write(items.Length);
        foreach (var (path, mount) in items)
        {
            writer.Write(path);
            writer.Write(mount.FsType);
            writer.Write(mount.Source);
            writer.Write(mount.Options);
            writer.Write(mount.Flags);
            writer.Write(mount.PortableContentDigest?.Length ?? 0);
            if (mount.PortableContentDigest != null) writer.Write(mount.PortableContentDigest);
        }
        writer.Flush();
        return SHA256.HashData(stream.GetBuffer().AsSpan(0, checked((int)stream.Length)));
    }

    private static (byte[] Digest, Inode[] Inodes) DigestTmpfs(Dentry root, ref long bytes, ref int nodes, bool portable)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var metadata = new MemoryStream();
        using var writer = new BinaryWriter(metadata);
        var identities = new List<Inode>();
        var stableIds = new Dictionary<Inode, int>(ReferenceEqualityComparer.Instance);
        var stack = new Stack<(Dentry Entry, int Depth)>();
        stack.Push((root, 0));
        while (stack.Count != 0)
        {
            var (dentry, depth) = stack.Pop();
            if (++nodes > 100000 || depth > 256) throw new NotSupportedException("Bootstrap tmpfs tree exceeds checkpoint limits.");
            var inode = dentry.Inode ?? throw new NotSupportedException("Bootstrap tmpfs contains an unresolved inode.");
            identities.Add(inode);
            var name = dentry.Name.Bytes;
            writer.Write(name.Length);
            writer.Write(name);
            writer.Write((int)inode.Type);
            if (portable)
            {
                if (!stableIds.TryGetValue(inode, out var stableId)) stableIds.Add(inode, stableId = stableIds.Count);
                writer.Write(stableId);
            }
            else writer.Write(inode.Ino);
            writer.Write(inode.Mode);
            writer.Write(inode.Uid);
            writer.Write(inode.Gid);
            writer.Write(inode.Rdev);
            var versionedDevice = inode as IFilePrivateSnapshot;
            if (versionedDevice != null)
            {
                if (string.IsNullOrEmpty(versionedDevice.SnapshotKind))
                    throw new NotSupportedException("Invalid bootstrap device codec kind.");
                // Versioned virtual devices have dynamic status, not persistent tmpfs contents.
                writer.Write(true);
                writer.Write(versionedDevice.SnapshotKind);
                writer.Write(inode.GetLinkCountForStat());
            }
            else
            {
                writer.Write(false);
                writer.Write(inode.Size);
                writer.Write(inode.GetLinkCountForStat());
                if (!portable)
                {
                    writer.Write(inode.MTime.ToBinary());
                    writer.Write(inode.CTime.ToBinary());
                }
            }
            if (metadata.Length > 64L * 1024 * 1024)
                throw new NotSupportedException("Bootstrap tmpfs metadata exceeds checkpoint limits.");
            if (versionedDevice != null)
            {
                // Device state is handled by its file-private codec.
            }
            else if (inode is TmpfsInode tmp)
            {
                WriteTmpfsXattrs(writer, tmp);
                if (inode.Type == InodeType.File)
                {
                    if (inode.Size > 256UL * 1024 * 1024 || bytes > 512L * 1024 * 1024 - (long)inode.Size)
                        throw new NotSupportedException("Bootstrap tmpfs contents exceed checkpoint limits.");
                    bytes += (long)inode.Size;
                    using var contentHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    var buffer = new byte[65536];
                    long offset = 0;
                    while ((ulong)offset < inode.Size)
                    {
                        var count = (int)Math.Min((ulong)buffer.Length, inode.Size - (ulong)offset);
                        if (inode.ReadToHost(null, null!, buffer.AsSpan(0, count), offset) != count)
                            throw new IOException("Cannot inspect bootstrap tmpfs contents.");
                        contentHash.AppendData(buffer, 0, count);
                        offset += count;
                    }
                    writer.Write(contentHash.GetHashAndReset());
                }
                else if (inode.Type == InodeType.Symlink)
                {
                    if (inode.Readlink(out byte[]? target) < 0 || target == null)
                        throw new NotSupportedException("Cannot inspect bootstrap tmpfs symlink.");
                    writer.Write(target.Length);
                    writer.Write(target);
                }
            }
            else if (inode.Type is InodeType.File or InodeType.Directory or InodeType.Symlink)
                throw new NotSupportedException("Unsupported inode in bootstrap tmpfs.");

            if (inode.Type != InodeType.Directory) continue;
            var entries = inode.GetEntries().Where(x => !x.Name.IsDotOrDotDot)
                .OrderBy(x => x.Name, FsName.BytewiseComparer).ToArray();
            writer.Write(entries.Length);
            for (var i = entries.Length - 1; i >= 0; i--)
            {
                var child = inode.Lookup(entries[i].Name) ??
                    throw new NotSupportedException("Cannot inspect bootstrap tmpfs directory.");
                stack.Push((child, depth + 1));
            }
        }
        writer.Flush();
        hash.AppendData(metadata.GetBuffer().AsSpan(0, checked((int)metadata.Length)));
        return (hash.GetHashAndReset(), identities.ToArray());
    }

    private static void WriteTmpfsXattrs(BinaryWriter writer, TmpfsInode inode)
    {
        var length = inode.ListXAttr(Span<byte>.Empty);
        if (length < 0 || length > 1024 * 1024) throw new NotSupportedException("Cannot inspect tmpfs xattrs.");
        var names = new byte[length];
        if (length != 0 && inode.ListXAttr(names) != length) throw new IOException("Cannot read tmpfs xattrs.");
        writer.Write(length);
        writer.Write(names);
        var start = 0;
        while (start < names.Length)
        {
            var end = Array.IndexOf(names, (byte)0, start);
            if (end < start) throw new InvalidDataException("Invalid tmpfs xattr list.");
            var key = names.AsSpan(start, end - start);
            var size = inode.GetXAttr(key, Span<byte>.Empty);
            if (size < 0 || size > 1024 * 1024) throw new NotSupportedException("Cannot inspect tmpfs xattr value.");
            var value = new byte[size];
            if (size != 0 && inode.GetXAttr(key, value) != size) throw new IOException("Cannot read tmpfs xattr.");
            writer.Write(size);
            writer.Write(value);
            if (writer.BaseStream.Length > 64L * 1024 * 1024)
                throw new NotSupportedException("Bootstrap tmpfs metadata exceeds checkpoint limits.");
            start = end + 1;
        }
    }
}
