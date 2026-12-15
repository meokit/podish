#if FIBER_AARCH64_SMP && !FIBER_NATIVE_KERNEL
using Fiberish.Syscalls;
using Fiberish.VFS;

namespace Fiberish.Core;

// The file table keeps the open description alive through join. From join to
// the end of this slice these references are only identity checks. The normal
// pread lease must independently acquire the same file before any I/O starts.
internal readonly record struct BrowserReadTicket(
    HostIoQueue Queue, int Id, LinuxFile File, SilkInode Inode, long Version);

public partial class FiberTask
{
    internal BrowserReadTicket BrowserRead;

    internal void DiscardBrowserRead()
    {
        var request = BrowserRead;
        if (request.Id == 0) return;
        BrowserRead = default;
        request.Queue.Discard(request.Id);
    }
}

public partial class KernelScheduler
{
    internal long BrowserIoAdopted;
    internal long BrowserIoSubmitted;
}

internal sealed partial class HostIoQueue
{
    internal void GrantRead(NativeDescriptors.TableHandle table, int root, SilkInode inode)
    {
        lock (_gate)
        {
            if (!_queue.IsClosed)
                NativeDescriptors.fk_fd_browser_io(table, root, _queue, (long)inode.Ino, inode.Size);
        }
    }

    internal void Discard(int id)
    {
        lock (_gate) Retire(id);
    }

    // Called with the volume gate held after the normal task cancellation
    // registration. There is no dispatchable request until adoption succeeds.
    private int AdoptRead(FiberTask task, LinuxFile file, long ino, long offset, int length)
    {
        var request = task.BrowserRead;
        if (request.Id == 0 || request.Queue != this || !ReferenceEquals(request.File, file) ||
            !ReferenceEquals(request.Inode, file.IoInode) || request.Version != request.Inode.MappingReadVersion)
            return 0;

        var id = NativeIoQueue.Adopt(_queue, request.Id, ino, offset, length);
        if (id <= 0) return 0;
        task.BrowserRead = default;
        ++task.CommonKernel.BrowserIoAdopted;
        return id;
    }
}
#endif
