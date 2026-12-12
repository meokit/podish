using Fiberish.Core;
using Fiberish.Syscalls;

namespace Fiberish.VFS;

// Deliberately limited to /proc/mounts and /proc/<pid>/{mounts,mountinfo}.
// File position belongs to LinuxFile and is captured by the file graph.
internal static class ProcMountsCheckpoint
{
    internal const string Kind = "fiberish.proc.mounts.v1";
    internal static bool Supports(Inode? inode) => inode is ProcMountsFileInode { SupportsGraphCheckpoint: true };
    internal static LinuxFile OpenStaged(PathLocation procRoot, FileFlags flags, ReadOnlySpan<byte> record)
    {
        if (procRoot.Mount?.SB is not ProcSuperBlock sb || !ReferenceEquals(procRoot.Dentry, procRoot.Mount.Root) ||
            !ReferenceEquals(procRoot.Dentry?.Inode, sb.Root.Inode))
            throw new InvalidDataException("Missing proc root for mounts checkpoint.");
        var root = procRoot.Dentry!;
        if (!root.TryGetCachedChild("mounts"u8, out var entry))
        {
            entry = new Dentry(FsName.FromString("mounts"), new ProcMountsFileInode(sb, null, false), root, sb);
            root.CacheChild(entry, "ProcMountsCheckpoint.OpenStaged");
        }
        if (!Supports(entry.Inode)) throw new InvalidDataException("Invalid proc mounts inode.");
        var file = new LinuxFile(new PathLocation(entry, procRoot.Mount), flags);
        try { Stage(file, record); return file; }
        catch { file.Close(); throw; }
    }
    internal static byte[] Capture(LinuxFile file) =>
        (file.OpenedInode as ProcMountsFileInode ?? throw new NotSupportedException("Not a proc mounts file."))
            .CaptureCheckpoint(file);
    internal static void Stage(LinuxFile file, ReadOnlySpan<byte> record) =>
        (file.OpenedInode as ProcMountsFileInode ?? throw new InvalidDataException("Proc mounts inode mismatch."))
            .StageCheckpoint(file, record);
    internal static void Bind(LinuxFile file, KernelScheduler scheduler) =>
        (file.OpenedInode as ProcMountsFileInode ?? throw new InvalidDataException("Proc mounts inode mismatch."))
            .BindCheckpoint(file, scheduler);
    internal static void Finish(LinuxFile file) =>
        (file.OpenedInode as ProcMountsFileInode ?? throw new InvalidDataException("Proc mounts inode mismatch."))
            .FinishCheckpointRestore(file);
}
