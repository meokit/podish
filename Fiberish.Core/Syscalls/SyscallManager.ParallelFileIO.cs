#if FIBER_AARCH64_SMP
using System.Buffers;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.VFS;

namespace Fiberish.Syscalls;

public partial class SyscallManager
{
    private const int ParallelFileIoLimit = 64 * 1024;

    private bool TryDispatchParallelFileSyscall(Engine engine, uint operation, ReadOnlySpan<ulong> args,
        out long result)
    {
        result = 0;
        const uint dupFd = 0, getFdFlags = 1, setFdFlags = 2, getStatus = 3, setStatus = 4, dupFdCloexec = 1030;
        var command = (uint)args[1];
        if (operation == X86SyscallNumbers.fcntl)
        {
            if (command is > setStatus and not dupFdCloexec) return false;
        }
        else if (operation is not (X86SyscallNumbers.dup or X86SyscallNumbers.close or
                     X86SyscallNumbers.lseek or X86SyscallNumbers.read or X86SyscallNumbers.write or
                     X86SyscallNumbers.pread or X86SyscallNumbers.pwrite))
            return false;

        // Task registration and table ownership changes run with worker syscalls
        // quiescent. Descriptor lookup and CLOEXEC use the table's published snapshot.
        if (engine.Owner is not FiberTask task || !_taskFdTables.TryGetValue(task, out var table)) return false;
        var fd = unchecked((int)args[0]);
        if (operation == X86SyscallNumbers.close)
        {
            if (!table.TryCloseDuplicate(fd)) return false;
            ParallelSyscallDispatching?.Invoke(engine, operation);
            return true;
        }
        if (operation == X86SyscallNumbers.dup ||
            (operation == X86SyscallNumbers.fcntl && command is dupFd or dupFdCloexec))
        {
            var fcntl = operation == X86SyscallNumbers.fcntl;
            ParallelSyscallDispatching?.Invoke(engine, operation);
            result = table.Duplicate(fd, fcntl ? unchecked((int)args[2]) : 0, GetNoFileLimit(task.Process),
                fcntl && command == dupFdCloexec);
            return true;
        }
        if (operation == X86SyscallNumbers.fcntl)
        {
            if (command == getFdFlags)
            {
                ParallelSyscallDispatching?.Invoke(engine, operation);
                result = table.GetFlags(fd);
                return true;
            }
            if (command == setFdFlags)
            {
                ParallelSyscallDispatching?.Invoke(engine, operation);
                result = table.SetCloseOnExec(fd, (args[2] & 1) != 0) ? 0 : -(int)Errno.EBADF;
                return true;
            }
        }

        if (!table.TryPinFileForParallelSyscall(fd, out var file)) return false;
        if (file == null)
        {
            result = -(int)Errno.EBADF;
            return true;
        }

        try
        {
            if (operation == X86SyscallNumbers.fcntl && command == getStatus)
            {
                ParallelSyscallDispatching?.Invoke(engine, operation);
                result = GetStatusFlags(file, aarch64: true);
                return true;
            }

            if (file.IsPathOnly)
            {
                result = -(int)Errno.EBADF;
                return true;
            }

            if (operation == X86SyscallNumbers.lseek)
            {
                if (file.OpenedInode is not { Type: InodeType.File } seekInode) return false;
                // Only SEEK_END reads backend size. Other modes use the open description alone.
                var whence = unchecked((int)args[2]);
                if (whence == 2 && seekInode is not (TmpfsInode or LayerInode)) return false;
                ParallelSyscallDispatching?.Invoke(engine, operation);
                lock (file.PositionGate)
                {
#if FIBER_NATIVE_KERNEL
                    if (!file.TryBeginPosition()) return false;
                    try
                    {
#endif
                        if (whence == 2)
                            lock (seekInode.Lock) result = SeekFile(file, seekInode, (long)args[1], whence);
                        else
                            result = SeekFile(file, seekInode, (long)args[1], whence);
#if FIBER_NATIVE_KERNEL
                    }
                    finally { file.EndPosition(); }
#endif
                }
                return true;
            }

            if (operation == X86SyscallNumbers.fcntl)
            {
                if (file.IoInode is PipeInode) return false;
                ParallelSyscallDispatching?.Invoke(engine, operation);
                lock (file.PositionGate) UpdateStatusFlags(file, (uint)args[2], aarch64: true);
                return true;
            }

            var positioned = operation is X86SyscallNumbers.pread or X86SyscallNumbers.pwrite;
            var offset = positioned ? unchecked((long)args[3]) : -1;
            var write = operation is X86SyscallNumbers.write or X86SyscallNumbers.pwrite;
            var count = unchecked((uint)args[2]);
            if ((positioned && offset < 0) || count == 0 || count > ParallelFileIoLimit)
                return false;

            var openedInode = file.IoInode;
            if (!write && openedInode != null && (file.Flags & FileFlags.O_ACCMODE) == FileFlags.O_RDONLY &&
                (openedInode is OverlayInode overlay ? overlay.ResolveMmapSource(file) : openedInode)
                    is LayerInode { Type: InodeType.File } layer && !HasFileIoWatches(file, openedInode))
            {
                if (!TryParallelLayerRead(engine, file, layer, args[1], (int)count, offset, out result)) return false;
                ParallelSyscallDispatching?.Invoke(engine, operation);
                return true;
            }

            // Virtual descriptors also subclass TmpfsInode and may affect scheduler state.
            if (openedInode is not TmpfsInode { Type: InodeType.File } inode ||
                inode.GetType() != typeof(TmpfsInode))
                return false;

            // Mapping and watch registration use the owner. Keep page-cache
            // access separate from user mappings and scheduler notifications.
            if (inode.SnapshotMappedAddressSpaces().Length != 0 || HasFileIoWatches(file, inode))
                return false;
            if (write && ((inode.Mode & 0xC00) != 0 ||
                         (task.Process.TryGetResourceLimit(LinuxConstants.RLIMIT_FSIZE, out var limit) &&
                          limit.Soft != ulong.MaxValue)))
                return false;

            if (!TryParallelTmpfsIo(engine, task, file, inode, args[1], (int)count, offset, write, out result))
                return false;
            ParallelSyscallDispatching?.Invoke(engine, operation);
            return true;
        }
        finally
        {
            // Worker closes always leave a sibling descriptor in the table.
            file.Close();
        }
    }

    private static bool HasFileIoWatches(LinuxFile file, Inode inode) =>
        inode.SuperBlock.MemoryContext.Inotify.HasWatchesFor(inode) ||
        (file.Dentry.Parent?.Inode is { } parent &&
         parent.SuperBlock.MemoryContext.Inotify.HasWatchesFor(parent));

    private static bool TryParallelLayerRead(Engine engine, LinuxFile file, LayerInode layer,
        ulong buffer, int count, long offset, out long result)
    {
        result = 0;
        if (!engine.CanCopyToParallelGuest(buffer, count)) return false;

        var rented = ArrayPool<byte>.Shared.Rent(count);
        try
        {
            var data = rented.AsSpan(0, count);
            if (offset >= 0)
                return TryCopyResidentLayerRead(engine, layer, buffer, data, offset, out result);

#if FIBER_NATIVE_KERNEL
            lock (file.PositionGate)
            {
                if (!file.TryBeginPosition()) return false;
                try
                {
                    if (!TryCopyResidentLayerRead(engine, layer, buffer, data, file.Position, out result)) return false;
                    if (result > 0) file.Position += result;
                    return true;
                }
                finally { file.EndPosition(); }
            }
#else
            lock (file.PositionGate)
            {
                if (!TryCopyResidentLayerRead(engine, layer, buffer, data, file.Position, out result))
                    return false;
                if (result > 0) file.Position += result;
                return true;
            }
#endif
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static bool TryCopyResidentLayerRead(Engine engine, LayerInode layer, ulong buffer,
        Span<byte> data, long position, out long result)
    {
        result = 0;
        if (!layer.TryReadResident(position, data, out var count)) return false;
        result = count > 0 && !engine.TryCopyToParallelGuest(buffer, data[..count]) ? -(int)Errno.EFAULT : count;
        return true;
    }

    private static bool TryParallelTmpfsIo(Engine engine, FiberTask task, LinuxFile file, TmpfsInode inode,
        ulong buffer, int count, long offset, bool write, out long result)
    {
        result = 0;
        if (write)
        {
            var access = file.WantWrite();
            if (access < 0)
            {
                result = access;
                return true;
            }
            if (!engine.CanCopyFromParallelGuest(buffer, count)) return false;
        }
        else
        {
            if ((file.Flags & FileFlags.O_ACCMODE) == FileFlags.O_WRONLY)
            {
                result = -(int)Errno.EBADF;
                return true;
            }
            if (!engine.CanCopyToParallelGuest(buffer, count)) return false;
        }

        var rented = ArrayPool<byte>.Shared.Rent(count);
        try
        {
            var data = rented.AsSpan(0, count);
            if (write && !engine.TryCopyFromParallelGuest(buffer, data)) return false;
            // Serialize changes to a shared description's current offset. The
            // inode gate also covers append through independent opens, quota,
            // and storage changes. Positioned I/O only needs the inode gate.
            if (offset >= 0)
                return TryRunParallelTmpfsIo(engine, task, file, inode, buffer, data, offset, write, out result);

#if FIBER_NATIVE_KERNEL
            lock (file.PositionGate)
            {
                if (!file.TryBeginPosition()) return false;
                try { return TryRunParallelTmpfsIo(engine, task, file, inode, buffer, data, offset, write, out result); }
                finally { file.EndPosition(); }
            }
#else
            lock (file.PositionGate)
                return TryRunParallelTmpfsIo(engine, task, file, inode, buffer, data, offset, write, out result);
#endif
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static bool TryRunParallelTmpfsIo(Engine engine, FiberTask task, LinuxFile file, TmpfsInode inode,
        ulong buffer, Span<byte> data, long offset, bool write, out long result)
    {
        lock (inode.Lock)
        {
            result = 0;
            var position = offset >= 0 ? offset :
                write && (file.Flags & FileFlags.O_APPEND) != 0 ? (long)inode.Size : file.Position;
            // The page cache uses a uint page index.
            if (position < 0 || (write && position > ((long)uint.MaxValue + 1) * LinuxConstants.PageSize - data.Length))
                return false;
            // The owner handles growth seals over its entire write batch and
            // applies the backend's size accounting for writes that extend EOF.
            if (write && (inode.HasGrowSeal || inode.HasSizeLimit) && position + data.Length > (long)inode.Size)
                return false;
            // Strict page allocation may reclaim other processes' pages. When
            // the runtime has a memory quota, only the owner may allocate new pages.
            if (write && inode.SuperBlock.MemoryContext.MemoryQuotaBytes > 0 &&
                !AreTmpfsWritePagesResident(inode, position, data.Length))
                return false;

            var count = write
                ? WriteParallelTmpfsChunks(task, file, inode, buffer, data, position)
                : inode.ReadToHost(task, file, data, position);
            if (!write && count > 0 && !engine.TryCopyToParallelGuest(buffer, data[..count]))
                count = -(int)Errno.EFAULT;
            if (offset < 0 && count > 0) file.Position = position + count;
            result = count;
            return true;
        }
    }

    private static bool AreTmpfsWritePagesResident(TmpfsInode inode, long position, int count)
    {
        var pages = inode.Mapping;
        if (pages == null) return false;
        var lastPageIndex = (position + count - 1) / LinuxConstants.PageSize;
        for (var pageIndex = position / LinuxConstants.PageSize; pageIndex <= lastPageIndex; pageIndex++)
            if (pages.PeekPage((uint)pageIndex) == IntPtr.Zero) return false;
        return true;
    }

    private static int WriteParallelTmpfsChunks(FiberTask task, LinuxFile file, TmpfsInode inode,
        ulong buffer, ReadOnlySpan<byte> data, long position)
    {
        var total = 0;
        // Preserve short writes when a later portion reaches a quota or seal.
        while (total < data.Length)
        {
            var guestPageRemaining = LinuxConstants.PageSize -
                (int)((buffer + (uint)total) & LinuxConstants.PageOffsetMask);
            var chunk = Math.Min(data.Length - total, guestPageRemaining);
            var written = inode.WriteFromHost(task, file, data.Slice(total, chunk), position + total);
            if (written <= 0) return total > 0 ? total : written;
            total += written;
            if (written < chunk) break;
        }
        return total;
    }
}
#endif
