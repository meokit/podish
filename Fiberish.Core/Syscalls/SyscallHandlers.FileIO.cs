using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Fiberish.Auth.Permission;
using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.VFS;
using Microsoft.Extensions.Logging;

namespace Fiberish.Syscalls;

public partial class SyscallManager
{
#pragma warning disable CS1998 // Async method lacks await operators
    internal async ValueTask<int> SysSendfile(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
        // ssize_t sendfile(int out_fd, int in_fd, off_t *offset, size_t count);

        var outFd = (int)a1;
        var inFd = (int)a2;
        var offsetPtr = a3;
        var count = (int)a4;

        long? offset = null;
        if (offsetPtr != 0)
        {
            var offsetBytes = new byte[4];
            if (!engine.CopyFromUser(offsetPtr, offsetBytes)) return -(int)Errno.EFAULT;
            offset = BitConverter.ToInt32(offsetBytes);
        }

        var (result, newOffset) = await DoSendfile(this, engine, outFd, inFd, offset, count);

        if (result >= 0 && offsetPtr != 0 && newOffset.HasValue)
            if (!engine.CopyToUser(offsetPtr, BitConverter.GetBytes((uint)newOffset.Value)))
                return -(int)Errno.EFAULT;

        return result;
    }

    internal async ValueTask<int> SysSendfile64(Engine engine, uint a1, uint a2, ulong a3, uint a4, uint a5,
        uint a6)
    {
        // ssize_t sendfile64(int out_fd, int in_fd, off64_t *offset, size_t count);

        var outFd = (int)a1;
        var inFd = (int)a2;
        var offsetPtr = a3;
        var count = (int)a4;

        long? offset = null;
        if (offsetPtr != 0)
        {
            var offsetBytes = new byte[8];
            if (!engine.CopyFromUser(offsetPtr, offsetBytes)) return -(int)Errno.EFAULT;
            offset = BitConverter.ToInt64(offsetBytes);
        }

        var (result, newOffset) = await DoSendfile(this, engine, outFd, inFd, offset, count);

        if (result >= 0 && offsetPtr != 0 && newOffset.HasValue)
            if (!engine.CopyToUser(offsetPtr, BitConverter.GetBytes(newOffset.Value)))
                return -(int)Errno.EFAULT;

        return result;
    }

    private static ValueTask<(int, long?)> DoSendfile(SyscallManager sm, Engine engine, int outFd, int inFd,
        long? offset, int count)
    {
        if (!FileIoLease.TryAcquirePair(sm, inFd, outFd, out var inFile, out var outFile, out var lease))
            return ValueTask.FromResult<(int, long?)>((-(int)Errno.EBADF, null));
        try { return lease.Complete(DoSendfileCore(engine, inFile!, outFile!, offset, count), engine.Owner as FiberTask); }
        finally { lease.Dispose(); }
    }

    private static async ValueTask<(int, long?)> DoSendfileCore(Engine engine, LinuxFile inFile, LinuxFile outFile,
        long? offset, int count)
    {
        if (inFile.IsPathOnly || outFile.IsPathOnly) return (-(int)Errno.EBADF, null);
        var task = engine.Owner as FiberTask;

        // Verify modes
        const int O_ACCMODE = 3;
        if (((int)inFile.Flags & O_ACCMODE) == (int)FileFlags.O_WRONLY) return (-(int)Errno.EBADF, null);
        if (((int)outFile.Flags & O_ACCMODE) == (int)FileFlags.O_RDONLY) return (-(int)Errno.EBADF, null);
        if (inFile.IoInode is PipeInode)
        {
            if (offset.HasValue) return (-(int)Errno.ESPIPE, null);
            if (outFile.IoInode is not PipeInode || ReferenceEquals(inFile.IoInode, outFile.IoInode))
                return (-(int)Errno.EINVAL, null);
        }
        if (count == 0) return (0, offset);
        var prepare = await outFile.IoInode!.PrepareWriteAsync(task, outFile);
        if (prepare < 0) return (prepare, null);

        // Use a buffer
        var bufLen = Math.Min(count, 32768);
        var asyncRead = inFile.IoInode!.SupportsAsyncRead;
        var buffer = asyncRead ? new byte[bufLen] : ArrayPool<byte>.Shared.Rent(bufLen);
        var rented = asyncRead ? default : new TaskIoBuffer<byte>(buffer);
        var totalWritten = 0;

        try
        {
            var remaining = count;
            var readOffset = offset ?? inFile.Position;

            while (remaining > 0)
            {
                var toRead = Math.Min(remaining, bufLen);
#if FIBER_NATIVE_KERNEL
                ulong pipeToken = 0;
                var bytesRead = inFile.IoInode is PipeInode inputPipe
                    ? inputPipe.ReserveSpliced(buffer.AsSpan(0, toRead), out pipeToken)
                    : await inFile.IoInode!.ReadToHostAsync(task, inFile, buffer.AsMemory(0, toRead), readOffset);
#else
                var bytesRead = inFile.IoInode is PipeInode inputPipe
                    ? inputPipe.Peek(buffer.AsSpan(0, toRead))
                    : await inFile.IoInode!.ReadToHostAsync(task, inFile, buffer.AsMemory(0, toRead), readOffset);
#endif

                if (asyncRead && !offset.HasValue && inFile.Position != readOffset && bytesRead >= 0)
                {
                    if (totalWritten > 0) break;
                    readOffset = inFile.Position;
                    continue;
                }

#if FIBER_NATIVE_KERNEL
                var readStep = NativeFileState.SendfileStep(false, bytesRead, totalWritten,
                    (inFile.Flags & FileFlags.O_NONBLOCK) != 0, task != null);
                if (readStep == 1) break;
                if (readStep == 2) return (bytesRead, null);
                if (readStep == 3)
                {
                    rented.TrackPending(task);
                    if (await new IOAwaitable(inFile, true, task!) == AwaitResult.Interrupted)
                        return (-(int)Errno.ERESTARTSYS, null);
                    continue;
                }
#else
                if (bytesRead <= 0)
                {
                    if (bytesRead == 0) // EOF
                        break;
                    if (bytesRead == -(int)Errno.EAGAIN)
                    {
                        if (totalWritten > 0) break;
                        if ((inFile.Flags & FileFlags.O_NONBLOCK) != 0) return (-(int)Errno.EAGAIN, null);
                        if (task == null) return (-(int)Errno.EAGAIN, null);
                        rented.TrackPending(task);
                        if (await new IOAwaitable(inFile, true, task) == AwaitResult.Interrupted)
                            return (-(int)Errno.ERESTARTSYS, null);
                        continue;
                    }

                    if (totalWritten > 0)
                        break;
                    return (bytesRead, null); // Return error code
                }

#endif

                // Claim shared offsets only for the synchronous write and commit.
#if FIBER_NATIVE_KERNEL
                var heldInput = !offset.HasValue && inFile.IoInode is not PipeInode ? inFile : null;
                var heldOutput = outFile.IoInode is not PipeInode && !ReferenceEquals(heldInput, outFile) ? outFile : null;
                if (!TryBeginPositions(heldInput, heldOutput))
                {
                    if (pipeToken != 0) ((PipeInode)inFile.IoInode!).FinishSpliced(pipeToken, 0);
                    if (!await WaitForPositions(heldInput, heldOutput, task))
                        return totalWritten > 0 ? (totalWritten, offset.HasValue ? readOffset : null) : (-(int)Errno.ERESTARTSYS, null);
                    heldInput?.EndPosition();
                    heldOutput?.EndPosition();
                    continue;
                }
                int bytesWritten;
                try
                {
                    if (heldInput != null && inFile.Position != readOffset)
                    {
                        if (totalWritten > 0) break;
                        readOffset = inFile.Position;
                        continue;
                    }
                    var toWrite = outFile.IoInode is PipeInode outputPipe
                        ? Math.Min(bytesRead, Math.Max(1, outputPipe.GetWritableBytes())) : bytesRead;
                    bytesWritten = outFile.IoInode!.WriteFromHost(task, outFile, buffer.AsSpan(0, toWrite), outFile.Position);
                    if (bytesWritten > 0)
                    {
                        if (pipeToken != 0)
                        {
                            ((PipeInode)inFile.IoInode!).FinishSpliced(pipeToken, bytesWritten);
                            pipeToken = 0;
                        }
                        else if (!offset.HasValue) inFile.Position += bytesWritten;
                        if (outFile.IoInode is not PipeInode) outFile.Position += bytesWritten;
                    }
                }
                finally
                {
                    if (pipeToken != 0) ((PipeInode)inFile.IoInode!).FinishSpliced(pipeToken, 0);
                    heldInput?.EndPosition(); heldOutput?.EndPosition();
                }
#else
                // Write to out_fd
                var toWrite = outFile.IoInode is PipeInode outputPipe
                    ? Math.Min(bytesRead, Math.Max(1, outputPipe.GetWritableBytes())) : bytesRead;
                var bytesWritten =
                    outFile.IoInode!.WriteFromHost(task, outFile, buffer.AsSpan(0, toWrite), outFile.Position);
#endif

#if FIBER_NATIVE_KERNEL
                var writeStep = NativeFileState.SendfileStep(true, bytesWritten, totalWritten,
                    (outFile.Flags & FileFlags.O_NONBLOCK) != 0, task != null);
                if (bytesWritten == -(int)Errno.EPIPE) task?.PostSignal((int)Signal.SIGPIPE);
                if (writeStep == 1) break;
                if (writeStep == 2) return (bytesWritten, null);
                if (writeStep == 3)
                {
                    rented.TrackPending(task);
                    if (await new IOAwaitable(outFile, false, task!) == AwaitResult.Interrupted)
                        return (-(int)Errno.ERESTARTSYS, null);
                    continue;
                }
#else
                if (bytesWritten < 0)
                {
                    if (bytesWritten == -(int)Errno.EAGAIN)
                    {
                        if (totalWritten > 0) break;
                        if ((outFile.Flags & FileFlags.O_NONBLOCK) != 0) return (-(int)Errno.EAGAIN, null);
                        if (task != null)
                        {
                            rented.TrackPending(task);
                            if (await new IOAwaitable(outFile, false, task) == AwaitResult.Interrupted)
                                return (-(int)Errno.ERESTARTSYS, null);

                            // Re-read/peek after suspension: input was not consumed,
                            // and another task may have changed a shared source.
                            continue;
                        }
                    }

                    if (bytesWritten == -(int)Errno.EPIPE) task?.PostSignal((int)Signal.SIGPIPE);
                    if (totalWritten > 0) break;

                    return (bytesWritten, null);
                }

#endif

#if !FIBER_NATIVE_KERNEL
                if (bytesWritten > 0)
                {
                    if (inFile.IoInode is PipeInode source)
                        source.ConsumeSpliced(bytesWritten);
                    else if (!offset.HasValue)
                        inFile.Position += bytesWritten;
                    if (outFile.IoInode is not PipeInode) outFile.Position += bytesWritten;
                }
#endif

                totalWritten += bytesWritten;
                readOffset += bytesWritten;
                remaining -= bytesWritten;

                if (bytesWritten < bytesRead) break;
            }

            if (offset.HasValue)
                offset = readOffset;

            return (totalWritten, offset);
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "SysSendfile64 failed");
            return (-(int)Errno.EIO, null);
        }
        finally
        {
            rented.Dispose();
        }
    }

    private async ValueTask<int> SysPipe(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
        var fdsAddr = a1;
        int? rFd = null;
        int? wFd = null;

        try
        {
            var pipe = new PipeInode(((FiberTask)engine.Owner!).CommonKernel);
            pipe.SuperBlock = MemfdSuperBlock;

            // Reader
            var rDentry = new Dentry(FsName.FromString("pipe:[read]"), pipe, null, MemfdSuperBlock);
            var rFile = new LinuxFile(rDentry, FileFlags.O_RDONLY, AnonMount);
            var allocatedReadFd = AllocFD(rFile);
            if (allocatedReadFd < 0)
                return allocatedReadFd;
            rFd = allocatedReadFd;
            // pipe.AddReader(); // Handled by File ctor -> Inode.Open

            // Writer
            var wDentry = new Dentry(FsName.FromString("pipe:[write]"), pipe, null, MemfdSuperBlock);
            var wFile = new LinuxFile(wDentry, FileFlags.O_WRONLY, AnonMount);
            var allocatedWriteFd = AllocFD(wFile);
            if (allocatedWriteFd < 0)
            {
                FreeFD(rFd.Value);
                return allocatedWriteFd;
            }
            wFd = allocatedWriteFd;
            // pipe.AddWriter(); // Handled by File ctor -> Inode.Open

            // Write FDs to user memory
            var fds = new[] { rFd.Value, wFd.Value };
            if (!engine.CopyToUser(fdsAddr, MemoryMarshal.AsBytes(fds.AsSpan())))
            {
                if (rFd.HasValue) FreeFD(rFd.Value);
                if (wFd.HasValue) FreeFD(wFd.Value);
                return -(int)Errno.EFAULT;
            }

            return 0;
        }
        catch (OutOfMemoryException)
        {
            if (rFd.HasValue) FreeFD(rFd.Value);
            if (wFd.HasValue) FreeFD(wFd.Value);
            return -(int)Errno.ENOMEM;
        }
        catch (PipeQuotaExceededException)
        {
            if (rFd.HasValue) FreeFD(rFd.Value);
            if (wFd.HasValue) FreeFD(wFd.Value);
            return -(int)Errno.ENFILE;
        }
        catch (Exception ex)
        {
            if (rFd.HasValue) FreeFD(rFd.Value);
            if (wFd.HasValue) FreeFD(wFd.Value);
            Logger.LogError(ex, "SysPipe failed");
            return -(int)Errno.ENFILE;
        }
    }

    private async ValueTask<int> SysPipe2(Engine engine, ulong a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
        var fdsAddr = a1;
        var flags = (FileFlags)(engine.IsAArch64 ? TranslateAArch64OpenFlags(a2) : a2);

        const FileFlags SupportedFlags = FileFlags.O_CLOEXEC | FileFlags.O_NONBLOCK | FileFlags.O_DIRECT;
        if ((flags & ~SupportedFlags) != 0)
            return -(int)Errno.EINVAL;

        int? rFd = null;
        int? wFd = null;

        try
        {
            var pipe = new PipeInode(((FiberTask)engine.Owner!).CommonKernel,
                packetMode: (flags & FileFlags.O_DIRECT) != 0);
            pipe.SuperBlock = MemfdSuperBlock;

            // Build file flags for reader and writer
            // O_NONBLOCK is stored in LinuxFile.Flags and checked by read/write syscalls
            var baseFlags = flags & SupportedFlags;

            // Reader
            var rFlags = FileFlags.O_RDONLY | (baseFlags & ~FileFlags.O_DIRECT);
            var rDentry = new Dentry(FsName.FromString("pipe:[read]"), pipe, null, MemfdSuperBlock);
            var rFile = new LinuxFile(rDentry, rFlags, AnonMount);
            var allocatedReadFd = AllocFD(rFile);
            if (allocatedReadFd < 0)
                return allocatedReadFd;
            rFd = allocatedReadFd;

            // Writer
            var wFlags = FileFlags.O_WRONLY | baseFlags;
            var wDentry = new Dentry(FsName.FromString("pipe:[write]"), pipe, null, MemfdSuperBlock);
            var wFile = new LinuxFile(wDentry, wFlags, AnonMount);
            var allocatedWriteFd = AllocFD(wFile);
            if (allocatedWriteFd < 0)
            {
                FreeFD(rFd.Value);
                return allocatedWriteFd;
            }
            wFd = allocatedWriteFd;

            // Write FDs to user memory
            var fds = new[] { rFd.Value, wFd.Value };
            if (!engine.CopyToUser(fdsAddr, MemoryMarshal.AsBytes(fds.AsSpan())))
            {
                // Rollback on EFAULT
                FreeFD(rFd.Value);
                FreeFD(wFd.Value);
                return -(int)Errno.EFAULT;
            }

            return 0;
        }
        catch (OutOfMemoryException)
        {
            // Rollback on OOM
            if (rFd.HasValue) FreeFD(rFd.Value);
            if (wFd.HasValue) FreeFD(wFd.Value);
            return -(int)Errno.ENOMEM;
        }
        catch (PipeQuotaExceededException)
        {
            if (rFd.HasValue) FreeFD(rFd.Value);
            if (wFd.HasValue) FreeFD(wFd.Value);
            return -(int)Errno.ENFILE;
        }
        catch (Exception ex)
        {
            // Rollback on any other error
            if (rFd.HasValue) FreeFD(rFd.Value);
            if (wFd.HasValue) FreeFD(wFd.Value);
            Logger.LogError(ex, "SysPipe2 failed");
            return -(int)Errno.ENFILE;
        }
    }

    private async ValueTask<int> SysCreat(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
        // creat(path, mode) is open(path, O_CREAT|O_WRONLY|O_TRUNC, mode)
        return await SysOpen(engine, a1, (uint)(FileFlags.O_CREAT | FileFlags.O_WRONLY | FileFlags.O_TRUNC), a2, a4, a5,
            a6);
    }

    private async ValueTask<int> SysMemfdCreate(Engine engine, ulong a1, uint a2, uint a3, uint a4, uint a5,
        uint a6)
    {
        const uint MFD_CLOEXEC = 0x0001;
        const uint MFD_ALLOW_SEALING = 0x0002;
        const uint MFD_NOEXEC_SEAL = 0x0008;
        const uint MFD_EXEC = 0x0010;


        var flags = a2;
        var knownFlags = MFD_CLOEXEC | MFD_ALLOW_SEALING | MFD_NOEXEC_SEAL | MFD_EXEC;
        if ((flags & ~knownFlags) != 0) return -(int)Errno.EINVAL;
        if ((flags & MFD_EXEC) != 0 && (flags & MFD_NOEXEC_SEAL) != 0) return -(int)Errno.EINVAL;

        if (a1 == 0) return -(int)Errno.EFAULT;
        // memfd names are byte strings of at most NAME_MAX - strlen("memfd:")
        // bytes. Read only through the terminator, including across page edges.
        var nameBytes = new byte[250];
        var nameLength = -1;
        for (var consumed = 0; consumed < nameBytes.Length;)
        {
            var address = a1 + (uint)consumed;
            var chunk = Math.Min(nameBytes.Length - consumed,
                LinuxConstants.PageSize - (int)(address & LinuxConstants.PageOffsetMask));
            var span = nameBytes.AsSpan(consumed, chunk);
            if (!engine.CopyFromUser(address, span)) return -(int)Errno.EFAULT;
            var terminator = span.IndexOf((byte)0);
            if (terminator >= 0)
            {
                nameLength = consumed + terminator;
                break;
            }
            consumed += chunk;
        }
        if (nameLength < 0) return -(int)Errno.EINVAL;
        var name = FsEncoding.DecodeUtf8Lossy(nameBytes.AsSpan(0, nameLength));

        try
        {
            var t = engine.Owner as FiberTask;
            var uid = t?.Process.EUID ?? 0;
            var gid = t?.Process.EGID ?? 0;

            var display = string.IsNullOrEmpty(name) ? "anon" : name;

            var fdFlags = FileFlags.O_RDWR;
            if ((flags & MFD_CLOEXEC) != 0) fdFlags |= FileFlags.O_CLOEXEC;
            var mode = (flags & MFD_EXEC) != 0 ? 0x1C0 : 0x180; // 0700 vs 0600
            var file = MemoryContext.CreateMemfdFile(display, fdFlags, mode, uid, gid,
                (flags & MFD_ALLOW_SEALING) != 0,
                (flags & MFD_EXEC) != 0,
                (flags & MFD_NOEXEC_SEAL) != 0,
                AnonMount);
            return AllocFD(file);
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "SysMemfdCreate failed");
            return MapSyscallExceptionToErrno(ex);
        }
    }

    private static ValueTask<int> ImplOpen(SyscallManager sm, RentedUserBytes path, uint flags, uint mode,
        PathLocation startLoc = default, LookupFlags extraLookup = LookupFlags.None)
    {
        return ImplOpen(sm, path.UnsafeBuffer, path.Length, flags, mode, startLoc, extraLookup);
    }

    private static ValueTask<int> ImplOpen(SyscallManager sm, string path, uint flags, uint mode, PathLocation startLoc = default)
    {
        var pathBytes = FsEncoding.EncodeUtf8(path);
        return ImplOpen(sm, pathBytes, pathBytes.Length, flags, mode, startLoc);
    }

    private static ValueTask<int> ImplOpen(SyscallManager sm, byte[] pathBytes, int pathLength, uint flags, uint mode,
        PathLocation startLoc = default, LookupFlags extraLookup = LookupFlags.None)
    {
        var rc = ImplOpenCore(sm, pathBytes, pathLength, flags, mode, startLoc, extraLookup, out var pending);
        return pending ?? ValueTask.FromResult(rc);
    }

    private static int ImplOpenCore(SyscallManager sm, byte[] pathBytes, int pathLength, uint flags, uint mode,
        PathLocation startLoc, LookupFlags extraLookup, out ValueTask<int>? pending)
    {
        pending = null;
        Logger.LogTraceDeferred("[Open] Path='{Path}' Flags={Flags} Mode={Mode}",
            $"{FsEncoding.DecodeUtf8Lossy(pathBytes.AsSpan(0, pathLength))}{flags}{mode}");
        const uint O_TMPFILE_MASK = 0x400000;
#if FIBER_NATIVE_KERNEL
        var openPlan = NativeNameiPolicy.Open(flags);
        flags = openPlan.Flags;
        var isPathOnly = openPlan.PathOnly;
        var wantDirectory = openPlan.Directory;
        var wantCreate = openPlan.Create;
        var wantExcl = openPlan.Exclusive;
        var wantTrunc = openPlan.Truncate;
        var noFollow = openPlan.NoFollow;
#else
        var isPathOnly = ((FileFlags)flags & FileFlags.O_PATH) != 0;
        if (isPathOnly)
            flags &= (uint)(FileFlags.O_PATH | FileFlags.O_DIRECTORY | FileFlags.O_NOFOLLOW | FileFlags.O_CLOEXEC);
        var wantDirectory = ((FileFlags)flags & FileFlags.O_DIRECTORY) != 0;
        var wantCreate = !isPathOnly && ((FileFlags)flags & FileFlags.O_CREAT) != 0;
        var wantExcl = !isPathOnly && ((FileFlags)flags & FileFlags.O_EXCL) != 0;
        var wantTrunc = !isPathOnly && ((FileFlags)flags & FileFlags.O_TRUNC) != 0;
        var noFollow = ((FileFlags)flags & FileFlags.O_NOFOLLOW) != 0;
#endif
        var createdHere = false;
        var accessMode = flags & 3u;
        var task = sm.CurrentTask;

        var lookupFlags = (noFollow ? LookupFlags.NoFollow : LookupFlags.FollowSymlink) | extraLookup;
#if FIBER_NATIVE_KERNEL
        if (wantCreate)
        {
            // The native walk preserves its link budget across dangling final links
            // and returns the actual parent/name for creation.
            lookupFlags |= NativePathParts.OpenCreate;
            if (wantExcl && (pathLength == 0 || pathBytes[pathLength - 1] != (byte)'/'))
                lookupFlags = (lookupFlags & ~LookupFlags.FollowSymlink) | LookupFlags.NoFollow;
        }
#endif
        var lookupData =
            sm.PathWalker.PathWalkState(pathBytes, pathLength, startLoc.IsValid ? startLoc : null, lookupFlags);
        if (lookupData.HasError && lookupData.ErrorCode != -(int)Errno.ENOENT)
            return lookupData.ErrorCode;

        Dentry? dentry;
        Mount? mount;
        if (lookupData.HasError
#if FIBER_NATIVE_KERNEL
            || lookupData.MissingFinal
#endif
           )
        {
            dentry = null;
            mount = null;
        }
        else
        {
            dentry = lookupData.Path.Dentry;
            mount = lookupData.Path.Mount;
        }

#if FIBER_NATIVE_KERNEL
        var targetError = NativeNameiPolicy.OpenTarget(flags, dentry != null, dentry?.Inode?.Type ?? InodeType.Unknown);
        if (targetError != 0) return targetError;
        if (wantCreate && lookupData.HasError) return lookupData.ErrorCode;
#endif
        if ((flags & O_TMPFILE_MASK) != 0)
        {
#if !FIBER_NATIVE_KERNEL
            if (dentry == null || dentry.Inode == null || dentry.Inode.Type != InodeType.Directory)
                return -(int)Errno.ENOTDIR;
#endif

            if (mount != null && mount.IsReadOnly) return -(int)Errno.EROFS;

            var tmpDirectory = dentry!;
            var tmpInode = tmpDirectory.Inode!;
            var tmpName = $".tmpfile.{Guid.NewGuid():N}";
            var anonDentry = new Dentry(FsName.FromString(tmpName), null, tmpDirectory, tmpDirectory.SuperBlock);
#if FIBER_NATIVE_KERNEL
            using var tmpReservation = NativeNameReservations.Reserve(tmpDirectory, anonDentry.Name);
            if (tmpReservation == null) return -(int)Errno.EBUSY;
#endif
            var create = DacPolicy.ComputeCreationMetadata(sm.CurrentTask?.Process, tmpInode, (int)mode, false);
            var createRc = tmpInode.Create(anonDentry, create.Mode, create.Uid, create.Gid);
            if (createRc < 0)
                return createRc;

            var openFlags = flags & ~O_TMPFILE_MASK;
            var f = new LinuxFile(anonDentry, (FileFlags)openFlags, mount ?? sm.RootMount!)
            {
                IsTmpFile = true
            };
            return sm.AllocFD(f);
        }

#if !FIBER_NATIVE_KERNEL
        if (wantDirectory && wantCreate)
            return -(int)Errno.EINVAL;
#endif

        if (dentry == null)
        {
            if (wantCreate)
            {
#if FIBER_NATIVE_KERNEL
                var parentLoc = lookupData.Path;
                var name = lookupData.LastName ?? FsName.Empty;
                if (!lookupData.MissingFinal || !parentLoc.IsValid || name.IsEmpty)
                    return -(int)Errno.ENOENT;
                if (parentLoc.Dentry?.Inode?.Type != InodeType.Directory)
                    return -(int)Errno.ENOTDIR;
                if (task != null)
                {
                    if (parentLoc.Dentry.Inode is HostInode hostInode)
                        hostInode.RefreshProjectedMetadata(task.Process.EUID, task.Process.EGID);
                    var accessRc = DacPolicy.CheckPathAccess(task.Process, parentLoc.Dentry.Inode,
                        AccessMode.MayWrite | AccessMode.MayExec, true);
                    if (accessRc != 0) return accessRc;
                }
#else
                var noFollowData =
                    sm.PathWalker.PathWalkState(pathBytes, pathLength, startLoc.IsValid ? startLoc : null,
                        LookupFlags.NoFollow | extraLookup);
                if (noFollowData.HasError && noFollowData.ErrorCode != -(int)Errno.ENOENT)
                    return noFollowData.ErrorCode;

                if (noFollowData.Path.Dentry?.Inode?.Type == InodeType.Symlink)
                {
                    if (wantExcl)
                        return -(int)Errno.EEXIST;
#if FIBER_NATIVE_KERNEL
                    if ((extraLookup & LookupFlags.NoSymlinks) != 0 ||
                        ((extraLookup & LookupFlags.NoMagiclinks) != 0 && noFollowData.Path.Dentry.Inode is IMagicSymlinkInode))
                        return -(int)Errno.ELOOP;
#endif
                    byte[]? targetBytes;
                    if (noFollowData.Path.Dentry.Inode.Readlink(out targetBytes) == 0 && targetBytes is { Length: > 0 })
                    {
                        byte[] createPath;
                        if (targetBytes[0] == (byte)'/')
                        {
                            createPath = targetBytes;
                        }
                        else
                        {
                            var symlinkLastSlash = Array.LastIndexOf(pathBytes, (byte)'/', pathLength - 1, pathLength);
                            var symlinkParentLength = symlinkLastSlash switch
                            {
                                < 0 => 0,
                                0 => 1,
                                _ => symlinkLastSlash
                            };
                            if (symlinkParentLength == 0)
                            {
                                createPath = targetBytes;
                            }
                            else
                            {
                                var trimmedParentLength = symlinkParentLength;
                                while (trimmedParentLength > 1 &&
                                       pathBytes[trimmedParentLength - 1] == (byte)'/')
                                    trimmedParentLength--;
                                createPath = new byte[trimmedParentLength + 1 + targetBytes.Length];
                                Array.Copy(pathBytes, 0, createPath, 0, trimmedParentLength);
                                createPath[trimmedParentLength] = (byte)'/';
                                Array.Copy(targetBytes, 0, createPath, trimmedParentLength + 1, targetBytes.Length);
                            }
                        }

                        if (!pathBytes.AsSpan(0, pathLength).SequenceEqual(createPath))
                        {
                            pending = ImplOpen(sm, createPath, createPath.Length, flags, mode, startLoc, extraLookup);
                            return 0;
                        }
                    }
                }

                var (parentLoc, name, createErr) =
                    sm.PathWalker.PathWalkForCreate(pathBytes, pathLength, startLoc.IsValid ? startLoc : null, extraLookup);
                if (createErr != 0)
                    return createErr;
#endif

                var parentDentry = parentLoc.Dentry;
                var parentMount = parentLoc.Mount;
                if (parentDentry == null || parentDentry.Inode == null)
                    return -(int)Errno.ENOENT;

                // Check if parent mount is read-only (for create operation)
                if (parentMount != null && parentMount.IsReadOnly) return -(int)Errno.EROFS;

                dentry = new Dentry(name, null, parentDentry, parentDentry.SuperBlock);
                var create = DacPolicy.ComputeCreationMetadata(sm.CurrentTask?.Process, parentDentry.Inode,
                    (int)mode, false);
                if (parentDentry.Inode is FuseInode fuseParent && task != null && parentMount != null)
                {
                    pending = sm.OpenFuseFileAsync(fuseParent, task, dentry, parentMount,
                        (FileFlags)flags, true, create.Mode);
                    return 0;
                }
#if FIBER_NATIVE_KERNEL
                using var nameReservation = NativeNameReservations.Reserve(parentDentry, name);
                if (nameReservation == null) return -(int)Errno.EBUSY;
#endif
                var createRc2 = parentDentry.Inode.Create(dentry, create.Mode, create.Uid, create.Gid);
                if (createRc2 < 0)
                    return createRc2;
                if (!dentry.IsHashed)
                    parentDentry.CacheChild(dentry, "SysOpen.create");
                createdHere = true;
                mount = parentMount;
            }
            else
            {
                return -(int)Errno.ENOENT;
            }
        }
        else
        {
#if !FIBER_NATIVE_KERNEL
            if (noFollow && !isPathOnly && dentry.Inode?.Type == InodeType.Symlink)
                return -(int)Errno.ELOOP;

            if (wantDirectory && dentry.Inode?.Type != InodeType.Directory)
                return -(int)Errno.ENOTDIR;

            // File exists - check for O_EXCL
            if (wantCreate && wantExcl)
                return -(int)Errno.EEXIST;

#endif
            if (!isPathOnly)
            {
#if !FIBER_NATIVE_KERNEL
                if (dentry.Inode?.Type == InodeType.Directory && (accessMode != 0 || wantTrunc || wantCreate))
                    return -(int)Errno.EISDIR;
                if (dentry.Inode?.Type == InodeType.Socket)
                    return -(int)Errno.ENXIO;
#endif

                // open(2): O_NOATIME requires ownership or CAP_FOWNER.
#if FIBER_NATIVE_KERNEL
                var process = task?.Process;
                var noAtimeError = NativeNameiPolicy.NoAtime(flags, dentry.Inode != null, process != null,
                    process?.EUID ?? 0, process?.FSUID ?? 0, dentry.Inode?.Uid ?? 0);
                if (noAtimeError != 0) return noAtimeError;
#else
                var noAtime = ((FileFlags)flags & FileFlags.O_NOATIME) != 0;
                if (noAtime && dentry.Inode != null)
                {
                    var process = task?.Process;
                    if (process == null || (process.EUID != 0 && process.FSUID != dentry.Inode.Uid))
                        return -(int)Errno.EPERM;
                }
#endif

                if (task?.Process != null && dentry.Inode != null)
                {
#if FIBER_NATIVE_KERNEL
                    var requested = (AccessMode)openPlan.Access;
#else
                    var requested = AccessMode.None;
                    if (accessMode == 0)
                        requested |= AccessMode.MayRead;
                    else if (accessMode == 1)
                        requested |= AccessMode.MayWrite;
                    else if (accessMode == 2)
                        requested |= AccessMode.MayRead | AccessMode.MayWrite;
                    if (wantTrunc)
                        requested |= AccessMode.MayWrite;
#endif

                    var accessRc = DacPolicy.CheckPathAccess(task.Process, dentry.Inode, requested, true);
                    if (accessRc < 0)
                        return accessRc;
                }

                // Check mount read-only for write operations on existing file
#if FIBER_NATIVE_KERNEL
                var readOnlyError = NativeNameiPolicy.OpenReadOnly(flags, dentry.Inode?.Type ?? InodeType.Unknown, mount?.IsReadOnly == true);
                if (readOnlyError != 0) return readOnlyError;
#else
                if (accessMode != 0 || wantTrunc) // O_WRONLY or O_RDWR or O_TRUNC
                    if (mount != null && mount.IsReadOnly && dentry.Inode?.Type != InodeType.Fifo)
                        return -(int)Errno.EROFS;
#endif
            }
        }

        if (dentry?.Inode is FuseInode fuse && mount != null && task != null)
        {
            pending = sm.OpenFuseFileAsync(fuse, task, dentry, mount, (FileFlags)flags, false);
            return 0;
        }

        try
        {
            if (!isPathOnly && !createdHere &&
                (flags & (uint)FileFlags.O_TRUNC) != 0 &&
                dentry?.Inode?.Type == InodeType.File)
            {
                var truncateRc = dentry.Inode.Truncate(0, sm.CreateFileMutationContext(sm.CurrentSyscallEngine));
                if (truncateRc < 0) return truncateRc;
                flags &= ~(uint)FileFlags.O_TRUNC;
            }

            // If we already created the inode above, opening with O_CREAT|O_EXCL can
            // retrigger create semantics in backend Open() and fail spuriously.
            var openFlags = createdHere
                ? flags & ~(uint)(FileFlags.O_CREAT | FileFlags.O_EXCL | FileFlags.O_TRUNC)
                : flags;
            if (dentry == null) return -(int)Errno.ENOENT;
            if (!isPathOnly && dentry.Inode is MappingBackedInode { Type: InodeType.Fifo } && task != null)
            {
                pending = sm.OpenNamedFifo(dentry, (FileFlags)openFlags, mount ?? sm.RootMount!, task);
                return 0;
            }
            var f = new LinuxFile(dentry, (FileFlags)openFlags, mount ?? sm.RootMount!);
            if (!f.IsPathOnly && task != null && f.OpenedInode is ITaskContextBoundInode taskBoundInode)
                taskBoundInode.BindTaskContext(f, task);
            if (createdHere && dentry.Parent?.Inode != null)
                InotifyEvents.Raise(dentry.Parent.Inode, LinuxConstants.IN_CREATE, dentry.Name.Bytes);
            InotifyEvents.RaiseChild(dentry, f.OpenedInode, LinuxConstants.IN_OPEN);
            return sm.AllocFD(f);
        }
        catch (Exception ex)
        {
            Logger.LogInformationDeferred(ex, "[Open] final open failed path='{Path}' flags={Flags} mode={Mode}",
                $"{FsEncoding.DecodeUtf8Lossy(pathBytes.AsSpan(0, pathLength))}{flags}{mode}");
            return MapSyscallExceptionToErrno(ex);
        }
    }

    private ValueTask<int> SysOpen(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
        var pathErr = ReadPathArgumentBytes(a1, out var path);
        if (pathErr != 0) return ValueTask.FromResult(pathErr);
        using var _ = path;

        return ImplOpen(this, path, a2, a3);
    }

    private ValueTask<int> SysOpenAt(Engine engine, uint a1, ulong a2, uint a3, uint a4, uint a5, uint a6)
    {
        var dfd = (int)a1;
        var pathErr = ReadPathArgumentBytes(a2, out var path);
        if (pathErr != 0) return ValueTask.FromResult(pathErr);
        using var _ = path;

        var startLoc = PathLocation.None;
        if (dfd == -100) // AT_FDCWD
        {
            startLoc = CurrentWorkingDirectory;
        }
        else
        {
            var f = GetFD(dfd);
#if FIBER_NATIVE_KERNEL
            var fdPolicy = NativeNameiPolicy.DirFd(dfd, path.IsAbsolute, f != null,
                f?.OpenedInode?.Type == InodeType.Directory, true, absoluteBypassesFd: false);
            if (fdPolicy < 0) return ValueTask.FromResult(fdPolicy);
#else
            if (f == null) return ValueTask.FromResult(-(int)Errno.EBADF);
            if (!path.IsAbsolute && f.OpenedInode?.Type != InodeType.Directory)
                return ValueTask.FromResult(-(int)Errno.ENOTDIR);
#endif
            startLoc = f!.LivePath;
        }

        var flags = engine.IsAArch64 ? TranslateAArch64OpenFlags(a3) : a3;
        return ImplOpen(this, path, flags, a4, startLoc);
    }

    private ValueTask<int> SysOpenAt2(Engine engine, uint a1, ulong a2, ulong a3, uint a4, uint a5, uint a6)
    {
        var dirfd = (int)a1;
        var pathErr = ReadPathArgumentBytes(a2, out var path);
        if (pathErr != 0) return ValueTask.FromResult(pathErr);
        using var _ = path;

        var howPtr = a3;
        var howSize = a4;

#if FIBER_NATIVE_KERNEL
        var sizeError = NativeNameiPolicy.OpenAt2Size(howSize);
        if (sizeError != 0) return ValueTask.FromResult(sizeError);
#else
        if (howSize < 24) return ValueTask.FromResult(-(int)Errno.EINVAL);
#endif

        Span<byte> howBuf = stackalloc byte[24];
        if (!engine.CopyFromUser(howPtr, howBuf)) return ValueTask.FromResult(-(int)Errno.EFAULT);
#if FIBER_NATIVE_KERNEL
        if (howSize > 24)
        {
            var extra = new byte[howSize - 24];
            if (!engine.CopyFromUser(howPtr + 24, extra)) return ValueTask.FromResult(-(int)Errno.EFAULT);
            if (extra.Any(static value => value != 0)) return ValueTask.FromResult(-(int)Errno.E2BIG);
        }
#endif

        var flags = BinaryPrimitives.ReadUInt64LittleEndian(howBuf[..8]);
        var mode = BinaryPrimitives.ReadUInt64LittleEndian(howBuf.Slice(8, 8));
#if FIBER_NATIVE_KERNEL
        var resolve = BinaryPrimitives.ReadUInt64LittleEndian(howBuf.Slice(16, 8));
        var howError = NativeNameiPolicy.OpenAt2(flags, mode, resolve, out var extraLookup);
        if (howError != 0) return ValueTask.FromResult(howError);
#endif

        PathLocation startAt = default;
        if (dirfd != -100 && !path.IsAbsolute)
        {
            var fdir = GetFD(dirfd);
#if FIBER_NATIVE_KERNEL
            var fdPolicy = NativeNameiPolicy.DirFd(dirfd, path.IsAbsolute, fdir != null,
                fdir?.OpenedInode?.Type == InodeType.Directory, true);
            if (fdPolicy < 0) return ValueTask.FromResult(fdPolicy);
#else
            if (fdir == null) return ValueTask.FromResult(-(int)Errno.EBADF);
            if (fdir.OpenedInode?.Type != InodeType.Directory)
                return ValueTask.FromResult(-(int)Errno.ENOTDIR);
#endif
            startAt = fdir!.LivePath;
        }

        if (engine.IsAArch64)
        {
            if (flags > uint.MaxValue || mode > uint.MaxValue) return ValueTask.FromResult(-(int)Errno.EINVAL);
            flags = TranslateAArch64OpenFlags((uint)flags);
        }
#if FIBER_NATIVE_KERNEL
        return ImplOpen(this, path, (uint)flags, (uint)mode, startAt, extraLookup);
#else
        return ImplOpen(this, path, (uint)flags, (uint)mode, startAt);
#endif
    }

    private async ValueTask<int> SysDup(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
        return DupFD((int)a1);
    }

    private async ValueTask<int> SysDup2(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
#if FIBER_AARCH64_SMP || FIBER_NATIVE_KERNEL
        return DuplicateTo(engine, (int)a1, (int)a2, closeOnExec: false);
#else
        var oldfd = (int)a1;
        var newfd = (int)a2;

        if (oldfd == newfd)
        {
            if (GetFD(oldfd) == null) return -(int)Errno.EBADF;
            return newfd;
        }

        if (newfd < 0 || (engine.Owner is FiberTask owner &&
                         owner.Process.TryGetResourceLimit(LinuxConstants.RLIMIT_NOFILE, out var limit) &&
                         (ulong)newfd >= limit.Soft))
            return -(int)Errno.EBADF;

        var f = GetFD(oldfd);
        if (f == null) return -(int)Errno.EBADF;

        if (CurrentFdTable.IsReserved(newfd)) return -(int)Errno.EBUSY;
        FreeFD(newfd);
        FDs[newfd] = f;
        f.Get();
        SetFdCloseOnExec(newfd, false);
        return newfd;
#endif
    }

    private async ValueTask<int> SysDup3(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
        var oldfd = (int)a1;
        var newfd = (int)a2;
        var flags = (int)a3;
        const int O_CLOEXEC = (int)FileFlags.O_CLOEXEC;

#if FIBER_NATIVE_KERNEL
        var dupPolicy = NativeFdPolicy.Dup3(oldfd, newfd, (uint)flags);
        if (dupPolicy != 0) return dupPolicy;
#else
        if ((flags & ~O_CLOEXEC) != 0) return -(int)Errno.EINVAL;
        if (oldfd == newfd) return -(int)Errno.EINVAL;
#endif

#if FIBER_AARCH64_SMP || FIBER_NATIVE_KERNEL
        return DuplicateTo(engine, oldfd, newfd, (flags & O_CLOEXEC) != 0);
#else
        var rc = await SysDup2(engine, a1, a2, 0, 0, 0, 0);
        if (rc < 0) return rc;
        SetFdCloseOnExec(newfd, (flags & O_CLOEXEC) != 0);
        return rc;
#endif
    }

#if FIBER_AARCH64_SMP || FIBER_NATIVE_KERNEL
    private int DuplicateTo(Engine engine, int oldfd, int newfd, bool closeOnExec)
    {
        var table = CurrentFdTable;
        var process = (engine.Owner as FiberTask)?.Process;
#if FIBER_NATIVE_KERNEL
        ulong limitValue = 0;
        var hasLimit = false;
        if (process != null && process.TryGetResourceLimit(LinuxConstants.RLIMIT_NOFILE, out var resourceLimit))
        {
            hasLimit = true;
            limitValue = resourceLimit.Soft;
        }
        var dupPolicy = NativeFdPolicy.DupTarget(oldfd, newfd, hasLimit, limitValue);
        if (dupPolicy != 0) return dupPolicy;
#else
        if (oldfd != newfd && (newfd < 0 || (process != null &&
            process.TryGetResourceLimit(LinuxConstants.RLIMIT_NOFILE, out var limit) && (ulong)newfd >= limit.Soft)))
            return -(int)Errno.EBADF;
#endif
        var result = table.DuplicateTo(oldfd, newfd, closeOnExec, out var retired);
        if (retired != null) CloseOwnedFile(retired, process ?? CurrentProcess);
        return result;
    }
#endif
    private static ValueTask<int> DoReadV(SyscallManager sm, Engine engine, int fd, Iovec[] iovs, int iovCnt,
        long offset, int flags, bool validatePositioned = false)
    {
        if (!FileIoLease.TryAcquire(sm, fd, out var file, out var lease))
            return ValueTask.FromResult(-(int)Errno.EBADF);
        try
        {
            if (validatePositioned)
            {
                var error = ValidatePositionedIo(file, offset);
                if (error != 0) return ValueTask.FromResult(error);
            }
            return lease.Complete(DoReadVCore(engine, file!, iovs, iovCnt, offset, flags), engine.Owner as FiberTask);
        }
        finally { lease.Dispose(); }
    }

    private static ValueTask<int> DoReadVCore(Engine engine, LinuxFile f, Iovec[] iovs, int iovCnt, long offset, int flags)
    {
#if FIBER_NATIVE_KERNEL
        return RunReadWithPosition(engine, f, iovs, iovCnt, offset, flags);
#else
        return DoReadVUncoordinated(engine, f, iovs, iovCnt, offset, flags);
#endif
    }

    private static async ValueTask<int> DoReadVUncoordinated(Engine engine, LinuxFile f, Iovec[] iovs, int iovCnt,
        long offset, int flags)
    {
        if (f.IsPathOnly) return -(int)Errno.EBADF;
        var task = engine.Owner as FiberTask;
        const int O_ACCMODE = 3;
        if (((int)f.Flags & O_ACCMODE) == (int)FileFlags.O_WRONLY)
            return -(int)Errno.EBADF;

        if (f.OpenedInode == null)
            return -(int)Errno.EINVAL;
        if (f.OpenedInode.Type == InodeType.Directory)
            return -(int)Errno.EISDIR;

        var readRc = await f.IoInode!.ReadV(engine, f, task, new ArraySegment<Iovec>(iovs, 0, iovCnt), offset,
            flags);
        if (readRc > 0)
            InotifyEvents.RaiseChild(f.Dentry, f.OpenedInode, LinuxConstants.IN_ACCESS);
        return readRc;
    }

    private static ValueTask<int> DoWriteV(SyscallManager sm, Engine engine, int fd, Iovec[] iovs, int iovCnt,
        long offset, int flags, bool validatePositioned = false)
    {
        if (!FileIoLease.TryAcquire(sm, fd, out var file, out var lease))
            return ValueTask.FromResult(-(int)Errno.EBADF);
        try
        {
            if (validatePositioned)
            {
                var error = ValidatePositionedIo(file, offset);
                if (error != 0) return ValueTask.FromResult(error);
            }
            return lease.Complete(DoWriteVCore(sm, engine, file!, iovs, iovCnt, offset, flags), engine.Owner as FiberTask);
        }
        finally { lease.Dispose(); }
    }

    private static ValueTask<int> DoWriteVCore(SyscallManager sm, Engine engine, LinuxFile f, Iovec[] iovs,
        int iovCnt, long offset, int flags)
    {
#if FIBER_NATIVE_KERNEL
        return RunWriteWithPosition(sm, engine, f, iovs, iovCnt, offset, flags);
#else
        return DoWriteVUncoordinated(sm, engine, f, iovs, iovCnt, offset, flags);
#endif
    }

    private static async ValueTask<int> DoWriteVUncoordinated(SyscallManager sm, Engine engine, LinuxFile f, Iovec[] iovs, int iovCnt,
        long offset, int flags)
    {
        var task = engine.Owner as FiberTask;

        // Check mount read-only status (like Linux mnt_want_write)
        var wantWrite = f.WantWrite();
        if (wantWrite < 0) return wantWrite;

        if (f.OpenedInode == null)
            return -(int)Errno.EINVAL;

        if (new ArraySegment<Iovec>(iovs, 0, iovCnt).Any(iov => iov.Len != 0))
        {
            var prepare = await f.IoInode!.PrepareWriteAsync(task, f, noWait: (flags & RwfNowait) != 0);
            if (prepare < 0) return prepare;
        }

#if FIBER_NATIVE_KERNEL
        var writeStartOffset = f.IoOffset(offset, offset == -1, true, (long)f.OpenedInode.Size);
#else
        var writeStartOffset = offset == -1
            ? (f.Flags & FileFlags.O_APPEND) != 0 ? (long)f.OpenedInode.Size : f.Position
            : offset;
#endif
        var sizeBeforeWrite = (long)f.OpenedInode.Size;
        var rc = await f.IoInode!.WriteV(engine, f, task, new ArraySegment<Iovec>(iovs, 0, iovCnt), offset, flags);

        if (rc > 0 && f.OpenedInode is Inode inode)
        {
            InotifyEvents.RaiseChild(f.Dentry, inode, LinuxConstants.IN_MODIFY);
            var actualWriteOffset = offset == -1 && f.Position >= rc ? f.Position - rc : writeStartOffset;
            ProcessAddressSpaceSync.NotifyFileContentChanged(sm.Mem, engine, inode, actualWriteOffset, rc);

            var sizeAfterWrite = (long)inode.Size;
            if (sizeAfterWrite < sizeBeforeWrite)
                ProcessAddressSpaceSync.NotifyInodeTruncated(inode, sizeAfterWrite,
                    sm.CreateFileMutationContext(engine));
        }

        return rc;
    }

    private static int ValidatePositionedIo(LinuxFile? file, long offset, bool allowCurrentPosition = false)
    {
#if FIBER_NATIVE_KERNEL
        if (file?.OpenedInode == null) return -(int)Errno.EBADF;
        return file.ValidatePositionedIo(offset, allowCurrentPosition, file.OpenedInode.Type is InodeType.Fifo or InodeType.Socket);
#else
        if (file?.OpenedInode == null || file.IsPathOnly) return -(int)Errno.EBADF;
        if (offset < 0 && !(allowCurrentPosition && offset == -1)) return -(int)Errno.EINVAL;
        if (offset != -1 && file.OpenedInode.Type is InodeType.Fifo or InodeType.Socket)
            return -(int)Errno.ESPIPE;
        return 0;
#endif
    }

    private static async ValueTask<(Iovec[]? Iovs, int Error)> ReadFileIovecsAsync(Engine engine, ulong iovAddr,
        int iovCnt, bool validateVectorAddresses = true)
    {
#if FIBER_NATIVE_KERNEL
        var countError = NativeFileState.IovCount(iovCnt);
        if (countError != 0) return (null, countError);
#else
        if (iovCnt < 0 || iovCnt > 1024) return (null, -(int)Errno.EINVAL);
#endif

        var wordSize = GuestWordSize(engine);
        var byteCount = iovCnt * 2 * wordSize;
        var iovecBytes = ArrayPool<byte>.Shared.Rent(byteCount);
        var rented = new TaskIoBuffer<byte>(iovecBytes);
        try
        {
            var error = await rented.Track(
                engine.CopyUserIoAsync(iovAddr, iovecBytes.AsMemory(0, byteCount), write: false),
                engine.Owner as FiberTask);
            if (error != 0) return (null, error);
            return ParseFileIovecs(iovecBytes, iovCnt, wordSize, engine.UserAddressLimit, validateVectorAddresses);
        }
        finally
        {
            rented.Dispose();
        }
    }

    private static (Iovec[]? Iovs, int Error) ParseFileIovecs(byte[] iovecBytes, int iovCnt, int wordSize,
        ulong addressLimit, bool validateVectorAddresses = true)
    {
        var iovs = ArrayPool<Iovec>.Shared.Rent(iovCnt);
#if !FIBER_NATIVE_KERNEL
        const uint MaxRwCount = 0x7FFFF000; // Linux's INT_MAX rounded down to a guest page.
#endif
        uint total = 0;
        for (var i = 0; i < iovCnt; i++)
        {
            var entry = iovecBytes.AsSpan(i * 2 * wordSize, 2 * wordSize);
            var address = ReadGuestWord(entry, wordSize);
            var length = ReadGuestWord(entry[wordSize..], wordSize);
#if FIBER_NATIVE_KERNEL
            var error = NativeFileState.Iovec(length, wordSize, total, address, addressLimit, validateVectorAddresses, out var count);
            if (error != 0)
            {
                ArrayPool<Iovec>.Shared.Return(iovs);
                return (null, error);
            }
#else
            if (length > (wordSize == 8 ? (ulong)long.MaxValue : int.MaxValue))
            {
                ArrayPool<Iovec>.Shared.Return(iovs);
                return (null, -(int)Errno.EINVAL);
            }

            var count = (uint)Math.Min(length, MaxRwCount - total);
            if (validateVectorAddresses && (address >= addressLimit || count > addressLimit - address))
            {
                ArrayPool<Iovec>.Shared.Return(iovs);
                return (null, -(int)Errno.EFAULT);
            }

#endif
            iovs[i] = new Iovec { BaseAddr = address, Len = count };
            total += iovs[i].Len;
        }
        return (iovs, 0);
    }

    internal ValueTask<int> SysRead(Engine engine, uint a1, ulong a2, uint a3, uint a4, uint a5, uint a6)
    {
        if (TryBeginCheckpointUnixRead(engine, (int)a1, a2, a3, out var unixRead)) return unixRead;
#if FIBER_NATIVE_KERNEL
        if (engine.Owner is FiberTask task && a3 > 0 &&
            FileIoLease.TryAcquire(this, (int)a1, out var pinned, out var lease, task))
        {
            try
            {
                if (!pinned!.IsPathOnly && (pinned.Flags & FileFlags.O_ACCMODE) != FileFlags.O_WRONLY &&
                    (pinned.Flags & FileFlags.O_NONBLOCK) == 0)
                {
                    ICheckpointDeferredFileWait? wait = pinned.IoInode switch
                    {
                        InotifyInode inotify when inotify.CanStartCheckpointRead =>
                            new CheckpointInotifyRead(task, pinned, inotify, (int)a1, a2, a3),
                        PipeInode pipe when pipe.CanStartCheckpointRead && engine.GetPhysicalAddressSafe(a2, true) != IntPtr.Zero =>
                            new CheckpointPipeRead(task, pinned, pipe, (int)a1, a2, a3),
                        _ => null
                    };
                    if (wait != null)
                    {
                        _ = lease.DetachFirst();
                        try { if (task.TryWaitFile(wait, out var pending)) return pending; }
                        catch { ((IDisposable)wait).Dispose(); throw; }
                        ((IDisposable)wait).Dispose();
                    }
                }
            }
            finally { lease.Dispose(); }
        }
#else
        if (engine.Owner is FiberTask inotifyTask && a3 > 0 &&
            GetFD((int)a1, inotifyTask) is { } inotifyFile && !inotifyFile.IsPathOnly &&
            (inotifyFile.Flags & FileFlags.O_ACCMODE) != FileFlags.O_WRONLY &&
            (inotifyFile.Flags & FileFlags.O_NONBLOCK) == 0 &&
            inotifyFile.IoInode is InotifyInode inotify && inotify.CanStartCheckpointRead)
        {
            var wait = new CheckpointInotifyRead(inotifyTask, inotifyFile, inotify, (int)a1, a2, a3);
            try { if (inotifyTask.TryWaitFile(wait, out var pending)) return pending; }
            catch { wait.Dispose(); throw; }
            wait.Dispose();
        }
        if (engine.Owner is FiberTask task && a3 > 0 &&
            GetFD((int)a1, task) is { } file && !file.IsPathOnly &&
            (file.Flags & FileFlags.O_ACCMODE) != FileFlags.O_WRONLY && (file.Flags & FileFlags.O_NONBLOCK) == 0 &&
            file.IoInode is PipeInode pipe && pipe.CanStartCheckpointRead &&
            engine.GetPhysicalAddressSafe(a2, true) != IntPtr.Zero)
        {
            var wait = new CheckpointPipeRead(task, file, pipe, (int)a1, a2, a3);
            try
            {
                if (task.TryWaitFile(wait, out var pending)) return pending;
            }
            catch { wait.Dispose(); throw; }
            wait.Dispose();
        }
#endif
        return SysReadLegacy(engine, a1, a2, a3);
    }

    private async ValueTask<int> SysReadLegacy(Engine engine, uint a1, ulong a2, uint a3)
    {
        var iovs = ArrayPool<Iovec>.Shared.Rent(1);
        var rented = new TaskIoBuffer<Iovec>(iovs);
        iovs[0] = new Iovec { BaseAddr = a2, Len = a3 };
        try { return await rented.Track(DoReadV(this, engine, (int)a1, iovs, 1, -1, 0), engine.Owner as FiberTask); }
        finally { rented.Dispose(); }
    }

    internal async ValueTask<int> SysWrite(Engine engine, uint a1, ulong a2, uint a3, uint a4, uint a5, uint a6)
    {
        var iovs = ArrayPool<Iovec>.Shared.Rent(1);
        var rented = new TaskIoBuffer<Iovec>(iovs);
        iovs[0] = new Iovec { BaseAddr = a2, Len = a3 };
        try
        {
            return await rented.Track(DoWriteV(this, engine, (int)a1, iovs, 1, -1, 0), engine.Owner as FiberTask);
        }
        finally
        {
            rented.Dispose();
        }
    }

    private async ValueTask<int> SysPRead(Engine engine, uint a1, ulong a2, uint a3, uint a4, uint a5, uint a6)
    {
        var offset = a4 | ((long)a5 << 32);
        var iovs = ArrayPool<Iovec>.Shared.Rent(1);
        var rented = new TaskIoBuffer<Iovec>(iovs);
        iovs[0] = new Iovec { BaseAddr = a2, Len = a3 };
        try
        {
            return await rented.Track(DoReadV(this, engine, (int)a1, iovs, 1, offset, 0, validatePositioned: true), engine.Owner as FiberTask);
        }
        finally
        {
            rented.Dispose();
        }
    }

    private async ValueTask<int> SysPWrite(Engine engine, uint a1, ulong a2, uint a3, uint a4, uint a5, uint a6)
    {
        var offset = a4 | ((long)a5 << 32);
        var iovs = ArrayPool<Iovec>.Shared.Rent(1);
        var rented = new TaskIoBuffer<Iovec>(iovs);
        iovs[0] = new Iovec { BaseAddr = a2, Len = a3 };
        try
        {
            return await rented.Track(DoWriteV(this, engine, (int)a1, iovs, 1, offset, 0, validatePositioned: true), engine.Owner as FiberTask);
        }
        finally
        {
            rented.Dispose();
        }
    }

    private ValueTask<int> DoFileVectorIo(Engine engine, int fd, ulong iovAddr, int iovCount, long? offset,
        int flags, bool write, bool allowCurrentPosition = false)
    {
        if (!FileIoLease.TryAcquire(this, fd, out var file, out var lease))
            return ValueTask.FromResult(-(int)Errno.EBADF);
        try
        {
            if (offset is { } position)
            {
                var error = ValidatePositionedIo(file, position, allowCurrentPosition);
                if (error != 0) return ValueTask.FromResult(error);
            }
            // Keep the description pinned while user iovecs may fault in.
            return lease.Complete(DoFileVectorIoAsync(engine, file!, iovAddr, iovCount, offset ?? -1, flags, write),
                engine.Owner as FiberTask);
        }
        finally
        {
            lease.Dispose();
        }
    }

    private async ValueTask<int> DoFileVectorIoAsync(Engine engine, LinuxFile file, ulong iovAddr, int iovCount,
        long offset, int flags, bool write)
    {
        var (iovs, error) = await ReadFileIovecsAsync(engine, iovAddr, iovCount);
        if (iovs == null) return error;
        var rented = new TaskIoBuffer<Iovec>(iovs);
        try
        {
            var operation = write
                ? DoWriteVCore(this, engine, file, iovs, iovCount, offset, flags)
                : DoReadVCore(engine, file, iovs, iovCount, offset, flags);
            return await rented.Track(operation, engine.Owner as FiberTask);
        }
        finally
        {
            rented.Dispose();
        }
    }

    private ValueTask<int> SysReadV(Engine engine, uint a1, ulong a2, uint a3, uint a4, uint a5, uint a6)
        => DoFileVectorIo(engine, (int)a1, a2, (int)a3, null, 0, write: false);

    private ValueTask<int> SysWriteV(Engine engine, uint a1, ulong a2, uint a3, uint a4, uint a5, uint a6)
        => DoFileVectorIo(engine, (int)a1, a2, (int)a3, null, 0, write: true);

    private ValueTask<int> SysPReadV(Engine engine, uint a1, ulong a2, uint a3, uint a4, uint a5, uint a6)
        => DoFileVectorIo(engine, (int)a1, a2, (int)a3, a4 | ((long)a5 << 32), 0, write: false);

    private ValueTask<int> SysPWriteV(Engine engine, uint a1, ulong a2, uint a3, uint a4, uint a5, uint a6)
        => DoFileVectorIo(engine, (int)a1, a2, (int)a3, a4 | ((long)a5 << 32), 0, write: true);

#if !FIBER_NATIVE_KERNEL
    private const uint KnownRwfFlags = 0x1 | 0x2 | 0x4 | 0x8 | 0x10 | 0x20;
#endif
    private const int RwfNowait = 0x8;

    private ValueTask<int> SysPReadV2(Engine engine, uint a1, ulong a2, uint a3, uint a4, uint a5, uint a6)
#if FIBER_NATIVE_KERNEL
        => NativeFileState.RwfFlags(a6) != 0
#else
        => (a6 & ~KnownRwfFlags) != 0
#endif
            ? ValueTask.FromResult(-(int)Errno.EOPNOTSUPP)
            : DoFileVectorIo(engine, (int)a1, a2, (int)a3, a4 | ((long)a5 << 32), (int)a6, write: false,
                allowCurrentPosition: true);

    private ValueTask<int> SysPWriteV2(Engine engine, uint a1, ulong a2, uint a3, uint a4, uint a5, uint a6)
#if FIBER_NATIVE_KERNEL
        => NativeFileState.RwfFlags(a6) != 0
#else
        => (a6 & ~KnownRwfFlags) != 0
#endif
            ? ValueTask.FromResult(-(int)Errno.EOPNOTSUPP)
            : DoFileVectorIo(engine, (int)a1, a2, (int)a3, a4 | ((long)a5 << 32), (int)a6, write: true,
                allowCurrentPosition: true);

#if FIBER_NATIVE_KERNEL
    private async ValueTask<int> SysLseek(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
        => (int)await SeekFileAsync(engine, (int)a1, (int)a2, (int)a3);

    private async ValueTask<int> SysLlseek(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
        var position = await SeekFileAsync(engine, (int)a1, ((long)a2 << 32) | a3, (int)a5);
        if (position < 0) return (int)position;
        return engine.CopyToUser(a4, BitConverter.GetBytes(position)) ? 0 : -(int)Errno.EFAULT;
    }

    private ValueTask<long> SeekFileAsync(Engine engine, int fd, long offset, int whence)
    {
        var task = engine.Owner as FiberTask;
        if (!FileIoLease.TryAcquire(this, fd, out var file, out var lease, task))
            return ValueTask.FromResult((long)-(int)Errno.EBADF);
        try
        {
            if (file!.IsPathOnly || file.OpenedInode is not { } inode)
                return ValueTask.FromResult((long)-(int)Errno.EBADF);
            if (file.TryBeginPosition())
            {
                try { return ValueTask.FromResult(SeekFile(file, inode, offset, whence)); }
                finally { file.EndPosition(); }
            }
            return lease.Complete(WaitThenSeek(file, inode, offset, whence, task), task);
        }
        finally { lease.Dispose(); }
    }

    private static async ValueTask<long> WaitThenSeek(LinuxFile file, Inode inode, long offset, int whence, FiberTask? task)
    {
        if (!await WaitForPosition(file, task)) return -(int)Errno.ERESTARTSYS;
        try { return SeekFile(file, inode, offset, whence); }
        finally { file.EndPosition(); }
    }
#else
    private ValueTask<int> SysLseek(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
        => ValueTask.FromResult((int)SeekFile((int)a1, (int)a2, (int)a3));

    private ValueTask<int> SysLlseek(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
        var position = SeekFile((int)a1, ((long)a2 << 32) | a3, (int)a5);
        if (position < 0) return ValueTask.FromResult((int)position);
        return ValueTask.FromResult(engine.CopyToUser(a4, BitConverter.GetBytes(position)) ? 0 : -(int)Errno.EFAULT);
    }

#endif

    private long SeekFile(int fd, long offset, int whence)
    {
#if FIBER_NATIVE_KERNEL
        if (!FileIoLease.TryAcquire(this, fd, out var file, out var lease)) return -(int)Errno.EBADF;
        try
        {
            if (file!.IsPathOnly || file.OpenedInode is not { } inode) return -(int)Errno.EBADF;
            return SeekFile(file, inode, offset, whence);
        }
        finally { lease.Dispose(); }
#else
        var file = GetIoFD(fd);
        if (file?.OpenedInode is not { } inode) return -(int)Errno.EBADF;
        return SeekFile(file, inode, offset, whence);
#endif
    }

    private static long SeekFile(LinuxFile file, Inode inode, long offset, int whence)
    {
#if FIBER_NATIVE_KERNEL
        return file.Seek(offset, whence, inode.Size, inode.Type is InodeType.Fifo or InodeType.Socket);
#else
        if (inode.Type is InodeType.Fifo or InodeType.Socket) return -(int)Errno.ESPIPE;

        long position;
        try
        {
            position = whence switch
            {
                0 => offset,
                1 => checked(file.Position + offset),
                2 => checked((long)inode.Size + offset),
                _ => -1
            };
        }
        catch (OverflowException)
        {
            return -(int)Errno.EINVAL;
        }

        if (position < 0) return -(int)Errno.EINVAL;
        file.Position = position;
        return position;
#endif
    }

    private async ValueTask<int> SysClose(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
        // IN_CLOSE happens when the last reference to the open file description goes
        // away, which LinuxFile.Close reports; closing one dup'd descriptor must not.
        var task = engine.Owner as FiberTask;
#if FIBER_NATIVE_KERNEL
        if (task != null)
        {
            if (!FileIoLease.TryAcquire(this, (int)a1, out var file, out var lease, task)) return -(int)Errno.EBADF;
            try
            {
                // Do not remove a replacement published after this description was pinned.
                if (!TryFreeMatchingFD((int)a1, file!, task)) return -(int)Errno.EBADF;
                if (file!.OpenedInode is FuseInode inode)
                    return await lease.Complete(inode.FlushAsync(task, file), task);
                return 0;
            }
            finally { lease.Dispose(); }
        }
#else
        if (task != null && GetFD((int)a1, task) is { OpenedInode: FuseInode inode } file)
        {
            using var lease = new FileIoLease(file);
            if (!TryFreeFD((int)a1, task)) return -(int)Errno.EBADF;
            return await lease.Complete(inode.FlushAsync(task, file), task);
        }
#endif
        if (!TryFreeFD((int)a1)) return -(int)Errno.EBADF;
        return 0;
    }


    // --- IO Awaiter ---
    public readonly struct IOAwaitable
    {
        private readonly LinuxFile _file;
        private readonly bool _forRead;
        private readonly FiberTask _task;

        public IOAwaitable(LinuxFile file, bool forRead, FiberTask task)
        {
            _file = file;
            _forRead = forRead;
            _task = task;
        }

        public IOAwaiter GetAwaiter()
        {
            return new IOAwaiter(_file, _forRead, _task);
        }
    }

    public readonly struct IOAwaiter : INotifyCompletion
    {
        private readonly LinuxFile _file;
        private readonly bool _forRead;
        private readonly FiberTask _task;
        private readonly FiberTask.WaitToken _token;

        public IOAwaiter(LinuxFile file, bool forRead, FiberTask task)
        {
            _file = file;
            _forRead = forRead;
            _task = task;
            _token = task.BeginWaitToken();
        }

        public bool IsCompleted => false;

        public void OnCompleted(Action continuation)
        {
            var file = _file;
            var forRead = _forRead;
            var task = _task;
            var token = _token;
            Logger.LogTraceDeferred("[IOAwaiter] OnCompleted fd wait start forRead={ForRead} flags=0x{Flags:X}", $"{forRead}{(int)file.Flags}");

            if (!task.TryEnterAsyncOperation(token, out var operation) || operation == null)
                return;

            var wakeHandler = new IoWaitOperation(task, token, continuation, operation, forRead);
            var inode = file.IoInode!;
            var registration = inode is ITaskWaitSource taskWaitSource
                ? taskWaitSource.RegisterWaitHandle(file, task, wakeHandler.OnIoReady,
                    (short)(forRead ? 0x0001 : 0x0004))
                : inode.RegisterWaitHandle(file, wakeHandler.OnIoReady, (short)(forRead ? 0x0001 : 0x0004));

            if (!wakeHandler.TryRegister(registration))
            {
                Logger.LogTrace("[IOAwaiter] RegisterWait returned false; invoking continuation now");
                wakeHandler.OnIoReady();
                return;
            }

            // ArmSignalSafetyNet: registers the continuation AND atomically re-checks for
            // signals that arrived before BeginWaitToken was called (TOCTOU-safe).
            Logger.LogTraceDeferred("[IOAwaiter] RegisterWait armed forRead={ForRead}, arming safety net", $"{forRead}");
            task.ArmInterruptingSignalSafetyNet(token, wakeHandler.OnSignal);
        }

        public AwaitResult GetResult()
        {
            var reason = _task.CompleteWaitToken(_token);
            if (reason != WakeReason.IO && reason != WakeReason.None) return AwaitResult.Interrupted;
            Logger.LogTrace("[IOAwaiter] Wait completed as IO");
            return AwaitResult.Completed;
        }

        private sealed class IoWaitOperation
        {
            private readonly bool _forRead;
            private readonly TaskAsyncOperationHandle _operation;

            public IoWaitOperation(FiberTask task, FiberTask.WaitToken token, Action continuation,
                TaskAsyncOperationHandle operation, bool forRead)
            {
                _operation = operation;
                _forRead = forRead;
                _operation.TryInitialize(continuation);
            }

            public bool TryRegister(IDisposable? registration)
            {
                return _operation.TryAddRegistration(TaskAsyncRegistration.From(registration));
            }

            public void OnIoReady()
            {
                Logger.LogTraceDeferred("[IOAwaiter] RegisterWait callback fired forRead={ForRead}", $"{_forRead}");
                _operation.TryComplete(WakeReason.IO);
            }

            public void OnSignal()
            {
                _operation.TryComplete(WakeReason.Signal);
            }
        }
    }

    private async ValueTask<int> SysReadahead(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
        return 0; // Success (hint)
    }

    private async ValueTask<int> SysFadvise64(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
        return 0; // Success (hint)
    }
}
