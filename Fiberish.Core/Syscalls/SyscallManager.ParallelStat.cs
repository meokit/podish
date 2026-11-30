#if FIBER_AARCH64_SMP
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.VFS;

namespace Fiberish.Syscalls;

public partial class SyscallManager
{
    private bool TryDispatchParallelFstatAt(Engine engine, FiberTask task, ReadOnlySpan<ulong> args)
    {
        var flags = (uint)args[3];
        if ((flags & ~LinuxConstants.AT_SYMLINK_NOFOLLOW) != LinuxConstants.AT_EMPTY_PATH || args[1] == 0)
            return false;

        Span<byte> first = stackalloc byte[1];
        if (!engine.TryCopyFromParallelGuest(args[1], first) || first[0] != 0) return false;
        if (!_taskFdTables.TryGetValue(task, out var table) ||
            !table.TryPinFileForParallelSyscall((int)(uint)args[0], out var file) || file == null)
            return false;

        try
        {
            // The owner handles namespace/metadata changes and overlay copy-up
            // only after the workers join. The descriptor must still name a
            // linked, unmodified layer file, even when an overlay forwards stat.
            var inode = file.OpenedInode;
            if (!file.Dentry.IsHashed || file.Dentry.IsUnlinkedFromNamespace ||
                inode == null || !ReferenceEquals(inode, file.Dentry.Inode))
                return false;
            var layer = inode is OverlayInode { UpperDentry: null } overlay && inode.GetType() == typeof(OverlayInode)
                ? overlay.LowerInode
                : inode;
            if (layer is not { Type: InodeType.File } || layer.GetType() != typeof(LayerInode)) return false;

            // WriteAArch64Stat uses the round's no-fault CopyToUser, which
            // preflights the entire struct before writing any guest bytes.
            return WriteAArch64Stat(engine, args[2], inode);
        }
        finally
        {
            file.Close();
        }
    }
}
#endif
