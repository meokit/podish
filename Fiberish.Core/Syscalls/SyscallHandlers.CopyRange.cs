using System.Buffers;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.VFS;

namespace Fiberish.Syscalls;

public partial class SyscallManager
{
    private const int SpliceFNonBlock = 0x2;
    private const int SpliceFMove = 0x1;
    private const int SpliceFMore = 0x4;
    private const int SpliceFGift = 0x8;
    private const int MaxVmspliceSegs = 1024;

#pragma warning disable CS1998 // Async method lacks await operators - syscall handlers require async signature

    /// <summary>
    ///     vmsplice(2): copy user pages into a pipe (or pipe data into user memory
    ///     for a pipe read end).
    /// </summary>
    private ValueTask<int> SysVmsplice(Engine engine, uint a1, ulong a2, uint a3, uint a4, uint a5,
        uint a6)
    {
        var task = engine.Owner as FiberTask;
        if (task == null) return ValueTask.FromResult(-(int)Errno.EPERM);

        var fd = (int)a1;
        var iovPtr = a2;
        var nrSegs = (long)(uint)a3;
        var flags = (int)a4;

#if FIBER_NATIVE_KERNEL
        var policyError = NativeFileState.VmspliceValidate((uint)nrSegs, (uint)flags);
        if (policyError != 0) return ValueTask.FromResult(policyError);
#else
        if (nrSegs < 0 || nrSegs > MaxVmspliceSegs)
            return ValueTask.FromResult(-(int)Errno.EINVAL);
        if ((flags & ~(SpliceFMove | SpliceFNonBlock | SpliceFMore | SpliceFGift)) != 0)
            return ValueTask.FromResult(-(int)Errno.EINVAL);
#endif

        if (!FileIoLease.TryAcquire(this, fd, out var file, out var lease))
            return ValueTask.FromResult(-(int)Errno.EBADF);
        try
        {
            if (file!.OpenedInode == null || file.IoInode is not PipeInode pipe)
                return ValueTask.FromResult(-(int)Errno.EBADF);
            if (nrSegs == 0) return ValueTask.FromResult(0);
            return lease.Complete(DoVmsplice(engine, task, file, pipe, iovPtr, nrSegs, flags), task);
        }
        finally { lease.Dispose(); }
    }

    private async ValueTask<int> DoVmsplice(Engine engine, FiberTask task, LinuxFile file, PipeInode pipe,
        ulong iovPtr, long nrSegs, int flags)
    {
        var (iovs, iovErr) = await ReadFileIovecsAsync(engine, iovPtr, (int)nrSegs);
        if (iovs == null) return iovErr;
        var rentedIovs = new TaskIoBuffer<Iovec>(iovs);

        try
        {
            var accessMode = file.Flags & FileFlags.O_ACCMODE;
            var writesToPipe = accessMode != FileFlags.O_RDONLY;
            var nonBlock = (flags & SpliceFNonBlock) != 0 || (file.Flags & FileFlags.O_NONBLOCK) != 0;

            if (!writesToPipe)
                return await rentedIovs.Track(ReadVmspliceToGuest(engine, task, file, pipe,
                    new ArraySegment<Iovec>(iovs, 0, (int)nrSegs), nonBlock), task);

            var buffer = ArrayPool<byte>.Shared.Rent(32 * 1024);
            var rented = new TaskIoBuffer<byte>(buffer);
            try
            {
                var total = 0;
                for (var i = 0; i < (int)nrSegs; i++)
                {
                    var iov = iovs[i];
                    if (iov.Len == 0) continue;
                    var remaining = (int)iov.Len;
                    var baseAddr = iov.BaseAddr;
                    while (remaining > 0)
                    {
                        var chunk = (int)Math.Min(remaining, buffer.Length);
                        var copy = engine.CopyUserIoAsync(baseAddr, buffer.AsMemory(0, chunk), write: false);
                        if (!copy.IsCompleted) rentedIovs.TrackPending(task);
                        var copyError = await rented.Track(copy, task);
                        if (copyError != 0) return total > 0 ? total : copyError;

                        var written = pipe.WriteFromHost(task, file, buffer.AsSpan(0, chunk), 0);
#if FIBER_NATIVE_KERNEL
                        var writeStep = NativeFileState.VmspliceStep(true, written, total, nonBlock);
                        if (writeStep == 1) return total;
                        if (writeStep == 2) return written;
                        if (writeStep == 4) { task.PostSignal((int)Signal.SIGPIPE); return written; }
                        if (writeStep == 3)
                        {
                            var minWritableBytes = chunk <= PipeInode.PipeBuf ? chunk : 1;
                            var operation = pipe.WaitForWrite(file, task, minWritableBytes);
                            if (!operation.IsCompleted) rentedIovs.TrackPending(task);
                            if (await rented.Track(operation, task) == AwaitResult.Interrupted)
                                return total > 0 ? total : -(int)Errno.ERESTARTSYS;
                            continue;
                        }
#else
                        if (written == -(int)Errno.EAGAIN)
                        {
                            if (total > 0) return total;
                            if (nonBlock) return -(int)Errno.EAGAIN;
                            var minWritableBytes = chunk <= PipeInode.PipeBuf ? chunk : 1;
                            var operation = pipe.WaitForWrite(file, task, minWritableBytes);
                            if (!operation.IsCompleted) rentedIovs.TrackPending(task);
                            var wait = await rented.Track(operation, task);
                            if (wait == AwaitResult.Interrupted)
                                return total > 0 ? total : -(int)Errno.ERESTARTSYS;
                            continue;
                        }

                        if (written == -(int)Errno.EPIPE)
                        {
                            if (total > 0) return total;
                            task.PostSignal((int)Signal.SIGPIPE);
                            return written;
                        }

                        if (written < 0) return total > 0 ? total : written;
#endif
                        total += written;
                        baseAddr += (uint)written;
                        remaining -= written;
                        if (written < chunk) return total;
                    }
                }

                return total;
            }
            finally
            {
                rented.Dispose();
            }
        }
        finally
        {
            rentedIovs.Dispose();
        }
    }

    private static async ValueTask<int> ReadVmspliceToGuest(Engine engine, FiberTask task, LinuxFile file,
        PipeInode pipe, ArraySegment<Iovec> iovs, bool nonBlock)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(32 * 1024);
        var rented = new TaskIoBuffer<byte>(buffer);
        try
        {
            var total = 0;
            foreach (var iov in iovs)
            {
                var remaining = (int)iov.Len;
                var address = iov.BaseAddr;
                while (remaining > 0)
                {
                    var capacity = Math.Min(remaining, buffer.Length);
                    var count = pipe.PeekReadableLength(capacity);
#if FIBER_NATIVE_KERNEL
                    var readStep = NativeFileState.VmspliceStep(false, count, total, nonBlock);
                    if (readStep == 1) return total;
                    if (readStep == 2) return count;
                    if (readStep == 3)
                    {
                        if (await rented.Track(pipe.WaitForRead(file, task), task) == AwaitResult.Interrupted)
                            return -(int)Errno.ERESTARTSYS;
                        continue;
                    }
#else
                    if (count == -(int)Errno.EAGAIN)
                    {
                        if (total > 0 || nonBlock) return total > 0 ? total : count;
                        if (await rented.Track(pipe.WaitForRead(file, task), task) == AwaitResult.Interrupted)
                            return -(int)Errno.ERESTARTSYS;
                        continue;
                    }
                    if (count <= 0) return total > 0 ? total : count;

#endif

                    if (!engine.IsUserRange(address, (uint)count))
                        return total > 0 ? total : -(int)Errno.EFAULT;

                    // Recheck the pipe head and every destination page after a
                    // wait. Other readers can consume the head, and any guest
                    // mapping already checked can be replaced while we sleep.
                    var restart = false;
                    for (var checkedBytes = 0; checkedBytes < count;)
                    {
                        var at = address + (uint)checkedBytes;
                        var resolve = engine.ResolveUserIoPageAsync(at, write: true);
                        restart = !resolve.IsCompleted;
                        var (_, error) = await rented.Track(resolve, task);
                        if (error != 0) return total > 0 ? total : error;
                        if (restart) break;
                        checkedBytes += LinuxConstants.PageSize - (int)(at & LinuxConstants.PageOffsetMask);
                    }
                    if (restart) continue;

                    var read = pipe.ReadToPreparedUser(engine, address, buffer.AsSpan(0, count));
                    if (read == -(int)Errno.EAGAIN) continue;
                    if (read <= 0) return total > 0 ? total : read;
                    total += read;
                    address += (uint)read;
                    remaining -= read;
                    if (read < capacity) return total;
                }
            }
            return total;
        }
        finally
        {
            rented.Dispose();
        }
    }

    /// <summary>
    ///     copy_file_range(2): copy a byte range between two files without a trip
    ///     through user space.
    /// </summary>
    private ValueTask<int> SysCopyFileRange(Engine engine, uint a1, ulong a2, uint a3, ulong a4, uint a5,
        uint a6)
    {
        if (engine.Owner is not FiberTask task) return ValueTask.FromResult(-(int)Errno.EPERM);
        if (a6 != 0) return ValueTask.FromResult(-(int)Errno.EINVAL);
        if (!FileIoLease.TryAcquirePair(this, (int)a1, (int)a3, out var fileIn, out var fileOut, out var lease))
            return ValueTask.FromResult(-(int)Errno.EBADF);
        try
        {
            if (fileIn!.OpenedInode == null || fileOut!.OpenedInode == null)
                return ValueTask.FromResult(-(int)Errno.EBADF);
            return lease.Complete(CopyFileRangeAsync(engine, task, fileIn, fileOut, a2, a4, a5), task);
        }
        finally { lease.Dispose(); }
    }

    private static async ValueTask<int> CopyFileRangeAsync(Engine engine, FiberTask task, LinuxFile fileIn,
        LinuxFile fileOut, ulong offInPtr, ulong offOutPtr, uint len)
    {
#if FIBER_NATIVE_KERNEL
        var accessError = NativeFileState.CopyAccess(fileIn.IsPathOnly, fileOut.IsPathOnly, (uint)fileIn.Flags, (uint)fileOut.Flags);
        if (accessError != 0) return accessError;
#else
        if (fileIn.IsPathOnly || fileOut.IsPathOnly) return -(int)Errno.EBADF;

        if ((fileIn.Flags & FileFlags.O_ACCMODE) == FileFlags.O_WRONLY) return -(int)Errno.EBADF;
        if ((fileOut.Flags & FileFlags.O_ACCMODE) == FileFlags.O_RDONLY) return -(int)Errno.EBADF;
        if ((fileOut.Flags & FileFlags.O_APPEND) != 0) return -(int)Errno.EBADF;
#endif

        long readOffset;
        long writeOffset;
        if (offInPtr != 0)
        {
            var buf = new byte[8];
            if (!engine.CopyFromUser(offInPtr, buf)) return -(int)Errno.EFAULT;
            readOffset = BitConverter.ToInt64(buf);
        }
        else
        {
            readOffset = fileIn.Position;
        }

        if (offOutPtr != 0)
        {
            var buf = new byte[8];
            if (!engine.CopyFromUser(offOutPtr, buf)) return -(int)Errno.EFAULT;
            writeOffset = BitConverter.ToInt64(buf);
        }
        else
        {
            writeOffset = fileOut.Position;
        }

#if FIBER_NATIVE_KERNEL
        bool OffsetsAreValid() => NativeFileState.CopyOffsets(readOffset, writeOffset, len,
            ReferenceEquals(fileIn.OpenedInode, fileOut.OpenedInode)) == 0;
#else
        bool OffsetsAreValid() => readOffset >= 0 && writeOffset >= 0 &&
            (!ReferenceEquals(fileIn.OpenedInode, fileOut.OpenedInode) ||
             Math.Abs(readOffset - writeOffset) >= len);
#endif

        if (!OffsetsAreValid()) return -(int)Errno.EINVAL;

        if (len == 0) return 0;
        var prepare = await fileOut.IoInode!.PrepareWriteAsync(task, fileOut);
        if (prepare < 0) return prepare;
        if (offInPtr == 0) readOffset = fileIn.Position;
        if (offOutPtr == 0) writeOffset = fileOut.Position;
        if (!OffsetsAreValid()) return -(int)Errno.EINVAL;

        const int bufferSize = 32 * 1024;
        var asyncRead = fileIn.IoInode!.SupportsAsyncRead;
        var buffer = asyncRead ? new byte[bufferSize] : ArrayPool<byte>.Shared.Rent(bufferSize);
        try
        {
            var total = 0;
            var remaining = (long)len;
            while (remaining > 0)
            {
                var chunk = (int)Math.Min(remaining, buffer.Length);
                var read = await fileIn.IoInode!.ReadToHostAsync(task, fileIn, buffer.AsMemory(0, chunk), readOffset);
#if FIBER_NATIVE_KERNEL
                var heldInput = offInPtr == 0 ? fileIn : null;
                var heldOutput = offOutPtr == 0 && !ReferenceEquals(heldInput, fileOut) ? fileOut : null;
                if (!TryBeginPositions(heldInput, heldOutput))
                {
                    if (!await WaitForPositions(heldInput, heldOutput, task))
                        return NativeFileState.PartialResult(total, -(int)Errno.ERESTARTSYS);
                    heldInput?.EndPosition();
                    heldOutput?.EndPosition();
                    continue; // the input and shared offsets may have changed
                }
                try
                {
                var readStep = NativeFileState.CopyRead(read, total,
                    (offInPtr == 0 && readOffset != fileIn.Position) ||
                    (offOutPtr == 0 && writeOffset != fileOut.Position));
                if (readStep == 1) break;
                if (readStep == 2) return read;
                if (readStep == 3)
                {
                    if (offInPtr == 0) readOffset = fileIn.Position;
                    if (offOutPtr == 0) writeOffset = fileOut.Position;
                    if (!OffsetsAreValid()) return -(int)Errno.EINVAL;
                    continue;
                }
#else
                if (read < 0)
                {
                    if (total == 0) return read;
                    break;
                }
                if ((offInPtr == 0 && readOffset != fileIn.Position) ||
                    (offOutPtr == 0 && writeOffset != fileOut.Position))
                {
                    if (total > 0) break;
                    if (offInPtr == 0) readOffset = fileIn.Position;
                    if (offOutPtr == 0) writeOffset = fileOut.Position;
                    if (!OffsetsAreValid()) return -(int)Errno.EINVAL;
                    continue;
                }
                if (read == 0) break;
#endif

                var written = fileOut.IoInode!.WriteFromHost(task, fileOut, buffer.AsSpan(0, read),
                    writeOffset);
#if FIBER_NATIVE_KERNEL
                var writeStep = NativeFileState.CopyWrite(written, total);
                if (writeStep == 1) break;
                if (writeStep == 2) return written;
#else
                if (written < 0)
                {
                    if (total == 0) return written;
                    break;
                }
                if (written == 0) break;
#endif

                total += written;
                readOffset += written;
                writeOffset += written;
                remaining -= written;
                if (offInPtr == 0) fileIn.Position = readOffset;
                if (offOutPtr == 0) fileOut.Position = writeOffset;
                if (written < read) break;
#if FIBER_NATIVE_KERNEL
                }
                finally { heldInput?.EndPosition(); heldOutput?.EndPosition(); }
#endif
            }

            if (offInPtr != 0)
                engine.CopyToUser(offInPtr, BitConverter.GetBytes(readOffset));
            if (offOutPtr != 0)
                engine.CopyToUser(offOutPtr, BitConverter.GetBytes(writeOffset));

            return total;
        }
        finally
        {
            if (!asyncRead) ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    ///     close_range(2): close (or mark close-on-exec) every descriptor in a range.
    /// </summary>
    private async ValueTask<int> SysCloseRange(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5,
        uint a6)
    {
        const uint CloseRangeUnshare = 0x2;
        const uint CloseRangeCloexec = 0x4;

        var first = a1;
        var last = a2;
        var flags = a3;

        if (first > last) return -(int)Errno.EINVAL;
        if ((flags & ~(CloseRangeUnshare | CloseRangeCloexec)) != 0) return -(int)Errno.EINVAL;

#if FIBER_AARCH64_SMP || FIBER_NATIVE_KERNEL
        var task = engine.Owner as FiberTask;
        if ((flags & CloseRangeUnshare) != 0) UnshareFdTable(task);
        var table = task != null ? GetTaskFdTable(task) : CurrentFdTable;
        var retired = table.ChangeRange(first, last, (flags & CloseRangeCloexec) != 0);
        CloseOwnedFiles(retired, task?.Process ?? CurrentProcess);
#else
        var targets = new List<int>();
        foreach (var fd in FDs.Keys)
        {
            var fdValue = (uint)fd;
            if (fdValue >= first && fdValue <= last)
                targets.Add(fd);
        }

        var markCloexec = (flags & CloseRangeCloexec) != 0;
        if ((flags & CloseRangeUnshare) != 0)
            UnshareFdTable(engine.Owner as FiberTask);

        foreach (var fd in targets)
        {
            if (markCloexec)
                SetFdCloseOnExec(fd, true);
            else
                FreeFD(fd);
        }
#endif

        return 0;
    }

#pragma warning restore CS1998
}
