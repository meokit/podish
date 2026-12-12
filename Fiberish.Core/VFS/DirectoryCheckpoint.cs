using System.Security.Cryptography;
using Fiberish.Syscalls;

namespace Fiberish.VFS;

public sealed class OverlayCheckpointDirectoryIdentity
{
    public byte[] GuestPath { get; set; } = [];
    public List<byte[]> OverlayPath { get; set; } = [];
    public ulong? UpperInodeId { get; set; }
    public List<CheckpointLayerDirectoryIdentity> Lowers { get; set; } = [];
}

public sealed class CheckpointLayerDirectoryIdentity
{
    public int LayerIndex { get; set; }
    public string Path { get; set; } = "";
}

public sealed class LayerDirectoryCheckpoint
{
    public byte[] GuestPath { get; set; } = [];
    public string LayerPath { get; set; } = "";
    public byte[] LayerDigest { get; set; } = [];

    public static LayerDirectoryCheckpoint Capture(LinuxFile file, byte[] guestPath,
        Func<byte[], PathLocation> resolve, Func<LayerSuperBlock, byte[]> digest)
    {
        DirectoryCheckpointValidation.CheckOpen(file, guestPath, resolve);
        if (file.OpenedInode is not LayerInode { Type: InodeType.Directory, SuperBlock: LayerSuperBlock layer } inode ||
            !ReferenceEquals(file.Mount?.SB, layer) || !ReferenceEquals(file.Dentry.Inode, inode))
            throw new NotSupportedException("Layer directory identity is unsupported.");
        var location = resolve(guestPath);
        if (location.Dentry?.Inode is not LayerInode actual || !ReferenceEquals(actual.SuperBlock, layer) || actual.CheckpointPath != inode.CheckpointPath)
            throw new NotSupportedException("Layer directory path does not identify the opened inode.");
        var hash = digest(layer);
        if (hash?.Length != 32) throw new NotSupportedException("Invalid layer digest.");
        return new LayerDirectoryCheckpoint { GuestPath = guestPath.ToArray(), LayerPath = inode.CheckpointPath, LayerDigest = hash.ToArray() };
    }

    public void Verify(LinuxFile file, Func<byte[], PathLocation> resolve, Func<LayerSuperBlock, byte[]> digest)
    {
        try { DirectoryCheckpointValidation.CheckOpen(file, GuestPath, resolve); }
        catch (NotSupportedException ex) { throw new InvalidDataException("Invalid restored layer directory.", ex); }
        if (file.OpenedInode is not LayerInode { Type: InodeType.Directory, SuperBlock: LayerSuperBlock layer } inode ||
            !ReferenceEquals(file.Mount?.SB, layer) || !ReferenceEquals(file.Dentry.Inode, inode) ||
            string.IsNullOrEmpty(LayerPath) || LayerPath != inode.CheckpointPath || LayerDigest?.Length != 32 ||
            !CryptographicOperations.FixedTimeEquals(LayerDigest, digest(layer)))
            throw new InvalidDataException("Restored layer directory identity changed.");
        var location = resolve(GuestPath);
        if (location.Dentry?.Inode is not LayerInode actual || !ReferenceEquals(actual.SuperBlock, layer) || actual.CheckpointPath != LayerPath)
            throw new InvalidDataException("Restored layer directory path changed.");
    }
}

internal static class DirectoryCheckpointValidation
{
    internal static void CheckOpen(LinuxFile file, byte[]? guestPath, Func<byte[], PathLocation> resolve)
    {
        ArgumentNullException.ThrowIfNull(file); ArgumentNullException.ThrowIfNull(resolve);
        if (guestPath == null || guestPath.Length == 0 || guestPath[0] != (byte)'/' || guestPath.AsSpan().IndexOf((byte)0) >= 0 ||
            file.Position != 0 || (!file.IsPathOnly && (file.Flags & FileFlags.O_ACCMODE) != FileFlags.O_RDONLY) ||
            file.OpenedInode?.Type != InodeType.Directory || file.Mount == null ||
            !ReferenceEquals(file.OpenedInode, file.Dentry.Inode))
            throw new NotSupportedException("Unsupported open directory or cursor.");
        var visible = resolve(guestPath);
        if (!visible.IsValid || !ReferenceEquals(visible.Mount, file.Mount) || visible.Dentry?.Inode?.Type != InodeType.Directory)
            throw new NotSupportedException("Open directory path is no longer visible at its mount.");
    }
}
