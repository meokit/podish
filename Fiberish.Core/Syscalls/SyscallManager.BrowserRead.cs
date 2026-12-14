#if FIBER_AARCH64_SMP
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.VFS;

namespace Fiberish.Syscalls;

public partial class SyscallManager
{
    // The scheduler is quiescent when issuing grants. Keep all writes,
    // mapping edits, watch changes and size changes on the owner until join.
    internal static bool TryBorrowBrowserReadPage(LinuxFile file, out HostPageRef pin,
        out ulong page, out uint bytes)
    {
        pin = default;
        page = bytes = 0;
        if (file.GetType() != typeof(LinuxFile) || file.IsPathOnly ||
            (file.Flags & FileFlags.O_ACCMODE) == FileFlags.O_WRONLY ||
            file.IoInode is not TmpfsInode { Type: InodeType.File, IsMemfd: true, IsDmaHeapBacking: false } inode ||
            inode.GetType() != typeof(TmpfsInode) || HasFileIoWatches(file, inode) ||
            inode.SnapshotMappedAddressSpaces().Length != 0)
            return false;

        lock (inode.Lock)
        {
            var size = inode.Size;
            if (size is 0 or > LinuxConstants.PageSize ||
                inode.Mapping?.PeekVmPage(0) is not { } record || record.Ptr == 0)
                return false;
            var host = record.HostPage;
            if (host.Kind != HostPageKind.PageCache || host.MapCount != 0 ||
                !host.IsPooledWithoutWriterAliasesWhileResident() || !host.TryPin())
                return false;

            pin = host;
            page = (ulong)(nuint)record.Ptr;
            bytes = (uint)size;
            return true;
        }
    }
}
#endif
