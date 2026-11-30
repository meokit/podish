#if FIBER_AARCH64_SMP
using System.Buffers;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.VFS;

namespace Fiberish.Syscalls;

public partial class SyscallManager
{
    private bool TryDispatchParallelReadlinkAt(Engine engine, FiberTask task, ReadOnlySpan<ulong> args,
        out long result)
    {
        result = -(int)Errno.EINVAL;
        var size = unchecked((int)args[3]);
        if (size <= 0) return true;
        if (args[1] == 0 || !Fiberish.Syscalls.PathWalker.IsStableCachedPathInode(ProcessRoot.Dentry?.Inode))
            return false;

        const int probeBytes = 64;
        var path = ArrayPool<byte>.Shared.Rent(probeBytes);
        try
        {
            // The shared pathname reader stops in the page containing NUL.
            // Its worker context prevents missing input pages from faulting in.
            if (!ReadNullTerminatedUserBytes(args[1], path.AsSpan(0, probeBytes), out var length,
                    out var terminated) || !terminated || length == 0)
                return false;

            var start = CurrentWorkingDirectory;
            var dirfd = unchecked((int)args[0]);
            if (path[0] != '/' && dirfd != unchecked((int)LinuxConstants.AT_FDCWD))
            {
                // Descriptor lifetime changes run after this round. Borrow the
                // published slot; GetTaskFdTable could create a missing table.
                if (!_taskFdTables.TryGetValue(task, out var table)) return false;
                var directory = table.GetFile(dirfd);
                if (directory == null)
                {
                    result = -(int)Errno.EBADF;
                    return true;
                }
                var opened = directory.OpenedInode;
                if (opened != null && !Fiberish.Syscalls.PathWalker.IsStableCachedPathInode(opened)) return false;
                if (opened?.Type != InodeType.Directory)
                {
                    result = -(int)Errno.ENOTDIR;
                    return true;
                }
                start = directory.LivePath;
            }

            var lookup = PathWalker.WalkCachedReadlink(path, length, start);
            if (lookup.NeedsOwner) return false;
            if (lookup.HasError)
            {
                result = lookup.ErrorCode;
                return true;
            }

            var inode = lookup.Dentry?.Inode;
            if (inode == null) return false;
            if (inode.Type != InodeType.Symlink) return true;

            var error = inode.Readlink(out byte[]? target);
            if (error < 0 || target == null)
            {
                result = error < 0 ? error : -(int)Errno.ENOENT;
                return true;
            }

            var count = Math.Min(target.Length, size);
            if (!engine.TryCopyToParallelGuest(args[2], target.AsSpan(0, count))) return false;
            result = count;
            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(path);
        }
    }
}
#endif
