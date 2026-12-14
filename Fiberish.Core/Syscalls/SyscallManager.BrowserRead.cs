#if FIBER_AARCH64_SMP
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.VFS;

namespace Fiberish.Syscalls;

public partial class SyscallManager
{
    internal const int BrowserReadPageLimit = 4;

    // Only the owner can write, truncate, map or install a watch. Callers
    // supply empty pin slots and release every acquired pin after the join.
    internal static bool TryBorrowBrowserReadPages(LinuxFile file, Span<HostPageRef> pins,
        Span<ulong> pages, out ulong bytes)
    {
        bytes = 0;
        pages.Clear();
        if (pins.Length != BrowserReadPageLimit || pages.Length != BrowserReadPageLimit ||
            file.GetType() != typeof(LinuxFile) || file.IsPathOnly ||
            (file.Flags & FileFlags.O_ACCMODE) == FileFlags.O_WRONLY ||
            file.IoInode is not TmpfsInode { Type: InodeType.File, IsMemfd: true, IsDmaHeapBacking: false } inode ||
            inode.GetType() != typeof(TmpfsInode) || HasFileIoWatches(file, inode) ||
            inode.SnapshotMappedAddressSpaces().Length != 0)
            return false;

        lock (inode.Lock)
        {
            var size = inode.Size;
            if (size is 0 or > int.MaxValue || inode.Mapping is not { } mapping)
                return false;

            // Preserve holes. A read touching any ungranted page must defer
            // before storing even the resident prefix into the guest.
            for (var i = 0; i < BrowserReadPageLimit && (ulong)i * LinuxConstants.PageSize < size; ++i)
            {
                if (mapping.PeekVmPage((uint)i) is not { } record || record.Ptr == 0)
                    continue;
                var host = record.HostPage;
                if (host.Kind != HostPageKind.PageCache || host.MapCount != 0 ||
                    !host.IsPooledWithoutWriterAliasesWhileResident() || !host.TryPin())
                    continue;

                pins[i] = host;
                pages[i] = (ulong)(nuint)record.Ptr;
                bytes = size;
            }
            return bytes != 0;
        }
    }
}
#endif
