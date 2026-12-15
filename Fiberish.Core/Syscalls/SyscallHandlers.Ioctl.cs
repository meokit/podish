using System.Buffers.Binary;
using Fiberish.Core;
using Fiberish.Diagnostics;
using Fiberish.Native;
using Fiberish.VFS;
using Microsoft.Extensions.Logging;

namespace Fiberish.Syscalls;

public partial class SyscallManager
{
    private static readonly ILogger IoctlLogger = Logging.CreateLogger<SyscallManager>();

#pragma warning disable CS1998 // Async method lacks await operators - syscall handlers require async signature
    private ValueTask<int> SysIoctl(Engine engine, uint fd, uint request, ulong arg, uint a4, uint a5,
        uint a6)
    {
        return DispatchIoctl(engine.Owner as FiberTask, fd, request, arg, out var result, out var pending)
            ? ValueTask.FromResult(result) : pending;
    }

    // True means an immediate result; false means the ioctl has already been
    // dispatched and pending must be consumed. Never retry a dispatched ioctl.
    private bool DispatchIoctl(FiberTask? task, uint fd, uint request, ulong arg,
        out int result, out ValueTask<int> pending)
    {
        pending = default;
        if (!FDs.TryGetValue((int)fd, out var file) || file.IsPathOnly)
        {
            result = -(int)Errno.EBADF;
            return true;
        }
        if (file.IoInode is not { } inode)
        {
            result = -(int)Errno.ENOTTY;
            return true;
        }
        IoctlLogger.LogTraceDeferred("[IoctlDispatch] fd={Fd} req=0x{Request:X} arg=0x{Arg:X} inode={InodeType}",
            $"{fd}{request}{arg}{inode.GetType().Name}");
        if (task == null)
        {
            result = -(int)Errno.EPERM;
            return true;
        }

#if PODISH_BROWSER_SYNC && FIBER_AARCH64_SMP
        task.CommonKernel.BrowserServices?.MarkDriver(task);
#endif
        // Ordinary async device drivers enter the session host-service FIFO
        // while a running SMP task dispatches. Checkpointable Binder waits stay
        // on their dedicated path, and solo/nonrunning calls keep the direct
        // synchronous dispatch below.
        if (inode is not BinderDeviceInode && inode is IAsyncIoctl &&
            task.CommonKernel.ShouldQueueHostDriver(task))
        {
            if (task.CommonKernel.QueueHostDriverIoctl(task, file, inode, fd, request, arg,
                    out result, out pending))
                return false;
            LogIoctlResult(fd, request, inode, result);
            return true;
        }

        if (inode is ICooperativeHostIoctl hostIoctl)
            return DispatchCooperativeHostIoctl(task, file, hostIoctl, fd, request, arg, inode,
                out result, out pending);

        if (inode is BinderDeviceInode checkpointBinder &&
            checkpointBinder.TryCheckpointableRead(file, task, fd, request, arg, out pending))
        {
            if (pending.IsCompletedSuccessfully)
            {
                result = pending.Result;
                pending = default;
                return true;
            }
            result = 0;
            return false;
        }
        if (inode is BinderDeviceInode || inode is IAsyncIoctl)
        {
            var operation = inode is BinderDeviceInode binder ? binder.IoctlAsync(file, task, request, arg) :
                ((IAsyncIoctl)inode).IoctlAsync(file, task, request, arg);
            if (!operation.IsCompletedSuccessfully)
            {
                pending = AwaitIoctl(operation, fd, request, inode);
                result = 0;
                return false;
            }
            result = operation.Result;
        }
        else
            result = inode.Ioctl(file, task, request, arg);
        LogIoctlResult(fd, request, inode, result);
        return true;
    }

    private static bool DispatchCooperativeHostIoctl(FiberTask task, LinuxFile file,
        ICooperativeHostIoctl hostIoctl, uint fd, uint request, ulong arg, Inode inode,
        out int result, out ValueTask<int> pending)
    {
        pending = default;
        var scheduler = task.CommonKernel;
        if (!scheduler.OwnsBrowserHostOperations)
        {
            result = -(int)Errno.EOPNOTSUPP;
            return true;
        }

        // A late host result must be consumable even after close, signal or
        // task retirement. Ordinary task continuations may be dropped there.
        scheduler.BeginCooperativeHostOperation();
        file.Get();
        var previousContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(scheduler.AsyncSyscallCompletionContext);
        bool transferred = false;
        try
        {
            var operation = hostIoctl.IoctlAsync(file, task, request, arg);
            if (!operation.IsCompletedSuccessfully)
            {
                transferred = true;
                pending = AwaitCooperativeHostIoctl(operation, scheduler, file, fd, request, inode);
                result = 0;
                return false;
            }

            result = operation.Result;
            LogIoctlResult(fd, request, inode, result);
            return true;
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previousContext);
            if (!transferred)
                EndCooperativeHostIoctl(scheduler, file);
        }
    }

    private static async ValueTask<int> AwaitCooperativeHostIoctl(ValueTask<int> operation,
        KernelScheduler scheduler, LinuxFile file, uint fd, uint request, Inode inode)
    {
        try
        {
            return await AwaitIoctl(operation, fd, request, inode);
        }
        finally
        {
            EndCooperativeHostIoctl(scheduler, file);
        }
    }

    private static void EndCooperativeHostIoctl(KernelScheduler scheduler, LinuxFile file)
    {
        try { file.Close(); }
        finally { scheduler.EndCooperativeHostOperation(); }
    }

    private static async ValueTask<int> AwaitIoctl(ValueTask<int> operation, uint fd, uint request, Inode inode)
    {
        var result = await operation;
        LogIoctlResult(fd, request, inode, result);
        return result;
    }

    private static void LogIoctlResult(uint fd, uint request, Inode inode, int result) =>
        IoctlLogger.LogTraceDeferred("[IoctlDispatch] fd={Fd} req=0x{Request:X} inode={InodeType} ret={Ret}",
            $"{fd}{request}{inode.GetType().Name}{result}");

    private ValueTask<int> SysFcntl64(Engine engine, uint fd, uint cmd, ulong arg, uint a4, uint a5, uint a6)
    {
        var targetFd = (int)fd;
#if FIBER_NATIVE_KERNEL
        if (cmd == 1) return ValueTask.FromResult(CurrentFdTable.GetFlags(targetFd));
        if (cmd == 2) return ValueTask.FromResult(CurrentFdTable.SetCloseOnExec(targetFd, (arg & 1) != 0)
            ? 0 : -(int)Errno.EBADF);
#endif
        if (!FileIoLease.TryAcquire(this, targetFd, out var file, out var lease))
            return ValueTask.FromResult(-(int)Errno.EBADF);
        try { return lease.Complete(FcntlCore(engine, targetFd, file!, cmd, arg), engine.Owner as FiberTask); }
        finally { lease.Dispose(); }
    }

    private async ValueTask<int> FcntlCore(Engine engine, int targetFd, LinuxFile file, uint cmd, ulong arg)
    {
        const uint F_DUPFD = 0;
        const uint F_GETFD = 1;
        const uint F_SETFD = 2;
        const uint F_GETFL = 3;
        const uint F_SETFL = 4;
        const uint F_GETLK = 5;
        const uint F_SETLK = 6;
        const uint F_SETLKW = 7;
        const uint F_SETOWN = 8;
        const uint F_GETOWN = 9;
        const uint F_SETSIG = 10;
        const uint F_GETSIG = 11;
        const uint F_GETLK64 = 12;
        const uint F_SETLK64 = 13;
        const uint F_SETLKW64 = 14;
        const uint F_SETOWN_EX = 15;
        const uint F_GETOWN_EX = 16;
        const uint F_OFD_GETLK = 36;
        const uint F_OFD_SETLK = 37;
        const uint F_OFD_SETLKW = 38;
        const uint F_GETLEASE = 1025;
        const uint F_SETLEASE = 1024;
        const uint F_NOTIFY = 1026;
        const uint F_DUPFD_CLOEXEC = 1030;
        const uint F_SETPIPE_SZ = 1031;
        const uint F_GETPIPE_SZ = 1032;
        const uint F_ADD_SEALS = 1033;
        const uint F_GET_SEALS = 1034;

#if FIBER_NATIVE_KERNEL
        var commandError = NativeFdPolicy.FcntlAccess(file.IsPathOnly, cmd);
        if (commandError != 0) return commandError;
#else
        if (file.IsPathOnly && cmd is not (F_DUPFD or F_DUPFD_CLOEXEC or F_GETFD or F_SETFD or F_GETFL))
            return -(int)Errno.EBADF;
#endif

        const uint FD_CLOEXEC = 1;
        switch (cmd)
        {
            case F_DUPFD:
#if FIBER_NATIVE_KERNEL
                return CurrentFdTable.DuplicatePinned(file, (int)arg, GetNoFileLimit(CurrentProcess), false);
#else
                return DupFD(targetFd, (int)arg);
#endif
            case F_GETFD:
                return IsFdCloseOnExec(targetFd) ? (int)FD_CLOEXEC : 0;
            case F_SETFD:
                return SetFdFlags(this, targetFd, (uint)arg);
            case F_GETFL:
                return GetStatusFlags(file, engine.IsAArch64);
            case F_SETFL:
                UpdateStatusFlags(file, (uint)arg, engine.IsAArch64);
                if (file.IoInode is PipeInode pipe) pipe.RefreshAsyncReader(file);
                return 0;
            case F_SETOWN:
                return SetOwn(file, unchecked((int)arg));
            case F_GETOWN:
                return GetOwn(file);
            case F_SETSIG:
                return SetSig(file, unchecked((int)arg));
            case F_GETSIG:
                return file.AsyncSignal;
            case F_SETOWN_EX:
                return SetOwnEx(engine, file, arg);
            case F_GETOWN_EX:
                return GetOwnEx(engine, file, arg);
            case F_GETLK:
            case F_SETLK:
            case F_SETLKW:
            case F_GETLK64:
            case F_SETLK64:
            case F_SETLKW64:
            case F_OFD_GETLK:
            case F_OFD_SETLK:
            case F_OFD_SETLKW:
                return await HandleRecordLockAsync(engine, file, cmd, arg);
            case F_GETLEASE:
                return file.OpenedInode?.GetLease() ?? -(int)Errno.EBADF;
            case F_SETLEASE:
            {
                if (file.OpenedInode == null) return -(int)Errno.EBADF;
                var task = engine.Owner as FiberTask;
                return file.OpenedInode.GetLockTargetInode()
                    .TrySetLease(file, task?.Process ?? CurrentProcess, unchecked((int)arg));
            }
            case F_DUPFD_CLOEXEC:
#if FIBER_NATIVE_KERNEL
                return CurrentFdTable.DuplicatePinned(file, (int)arg, GetNoFileLimit(CurrentProcess), true);
#else
                return DupFD(targetFd, (int)arg, true);
#endif
            case F_NOTIFY:
            {
                var inode = file.OpenedInode;
                if (inode == null) return -(int)Errno.EBADF;
                if (inode.Type != InodeType.Directory) return -(int)Errno.ENOTDIR;

                var mask = unchecked((int)arg);
                const int ValidDnMask = 0x3F; // DN_ACCESS..DN_ATTRIB
                const int DnMultishot = unchecked((int)0x80000000);
                if ((mask & ~(ValidDnMask | DnMultishot)) != 0)
                    return -(int)Errno.EINVAL;
                if ((file.Flags & FileFlags.O_ACCMODE) == FileFlags.O_WRONLY)
                    return -(int)Errno.EINVAL;

                var ownerTask = engine.Owner as FiberTask;
                file.DnotifyMask = mask;
                file.DnotifyFd = targetFd;
                file.DnotifyPid = ownerTask?.Process.TGID ?? CurrentProcess?.TGID ?? 0;
                file.DnotifyScheduler = ownerTask?.CommonKernel ?? CurrentTask?.CommonKernel;
                if (mask == 0)
                    inode.RemoveDnotifyWatcher(file);
                else
                    inode.AddDnotifyWatcher(file);
                return 0;
            }
            case F_GETPIPE_SZ:
                return file.IoInode is PipeInode getPipe
                    ? getPipe.GetPipeSize()
                    : -(int)Errno.EBADF;
            case F_SETPIPE_SZ:
            {
                if (file.IoInode is not PipeInode setPipe)
                    return -(int)Errno.EBADF;
                var task = engine.Owner as FiberTask;
                var isPrivileged = task?.Process == null || task.Process.HasEffectiveCapability(Process.CapabilitySysResource);
                return setPipe.SetPipeSize(unchecked((int)arg), isPrivileged);
            }
            case F_ADD_SEALS:
                return AddSeals(file, (uint)arg);
            case F_GET_SEALS:
                return GetSeals(file);
            default:
                return -(int)Errno.EINVAL;
        }

        static int SetFdFlags(SyscallManager sm, int fd, uint arg)
        {
            sm.SetFdCloseOnExec(fd, (arg & FD_CLOEXEC) != 0);
            return 0;
        }

        static int SetOwn(LinuxFile file, int pid)
        {
#if FIBER_NATIVE_KERNEL
            var error = NativeFdPolicy.OwnerFromPid(pid, out var kind, out var id);
            if (error != 0) return error;
            file.AsyncOwnerType = kind;
            file.AsyncOwnerId = id;
#else
            if (pid < 0)
            {
                if (pid == int.MinValue)
                    return -(int)Errno.EINVAL;
                file.AsyncOwnerType = 2; // F_OWNER_PGRP
                file.AsyncOwnerId = -pid;
            }
            else
            {
                file.AsyncOwnerType = 1; // F_OWNER_PID
                file.AsyncOwnerId = pid;
            }
#endif
            return 0;
        }

        static int GetOwn(LinuxFile file)
        {
#if FIBER_NATIVE_KERNEL
            return NativeFdPolicy.OwnerToPid(file.AsyncOwnerType, file.AsyncOwnerId);
#else
            return file.AsyncOwnerType == 2 ? -file.AsyncOwnerId : file.AsyncOwnerId;
#endif
        }

        static int SetSig(LinuxFile file, int sig)
        {
#if FIBER_NATIVE_KERNEL
            var signalError = NativeFdPolicy.Signal(sig);
            if (signalError != 0) return signalError;
#else
            if (sig < 0 || sig > 64)
                return -(int)Errno.EINVAL;
#endif
            file.AsyncSignal = sig;
            return 0;
        }

        static int SetOwnEx(Engine engine, LinuxFile file, ulong arg)
        {
            if (arg == 0) return -(int)Errno.EFAULT;
            Span<byte> buf = stackalloc byte[8];
            if (!engine.CopyFromUser(arg, buf))
                return -(int)Errno.EFAULT;

            var type = BinaryPrimitives.ReadInt32LittleEndian(buf.Slice(0, 4));
            var pid = BinaryPrimitives.ReadInt32LittleEndian(buf.Slice(4, 4));
#if FIBER_NATIVE_KERNEL
            var ownerError = NativeFdPolicy.Owner(type, pid);
            if (ownerError != 0) return ownerError;
#else
            if (type is < 0 or > 2 || pid < 0)
                return -(int)Errno.EINVAL;
#endif

            file.AsyncOwnerType = type;
            file.AsyncOwnerId = pid;
            return 0;
        }

        static int GetOwnEx(Engine engine, LinuxFile file, ulong arg)
        {
            if (arg == 0) return -(int)Errno.EFAULT;
            Span<byte> buf = stackalloc byte[8];
            BinaryPrimitives.WriteInt32LittleEndian(buf.Slice(0, 4), file.AsyncOwnerType);
            BinaryPrimitives.WriteInt32LittleEndian(buf.Slice(4, 4), file.AsyncOwnerId);
            return engine.CopyToUser(arg, buf) ? 0 : -(int)Errno.EFAULT;
        }

        async ValueTask<int> HandleRecordLockAsync(Engine eng, LinuxFile targetFile, uint lockCmd, ulong lockArg)
        {
            if (lockArg == 0)
                return -(int)Errno.EFAULT;
            if (targetFile.OpenedInode == null)
                return -(int)Errno.EBADF;

            var isAArch64 = eng.IsAArch64;
#if FIBER_NATIVE_KERNEL
            var lockPlan = NativeFdPolicy.LockPlan(lockCmd, isAArch64);
            var isOfd = (lockPlan & 1) != 0;
            var is64 = (lockPlan & 2) != 0;
            var isGet = (lockPlan & 4) != 0;
            var isBlocking = (lockPlan & 8) != 0;
#else
            var isOfd = lockCmd is F_OFD_GETLK or F_OFD_SETLK or F_OFD_SETLKW;
            var is64 = isAArch64 || isOfd || lockCmd is F_GETLK64 or F_SETLK64 or F_SETLKW64;
            var isGet = lockCmd is F_GETLK or F_GETLK64 or F_OFD_GETLK;
            var isBlocking = lockCmd is F_SETLKW or F_SETLKW64 or F_OFD_SETLKW;
#endif

            var longStart = isAArch64 ? 8 : 4;
            Span<byte> raw = stackalloc byte[isAArch64 ? 32 : is64 ? 24 : 16];
            if (!eng.CopyFromUser(lockArg, raw))
                return -(int)Errno.EFAULT;

            var lType = BinaryPrimitives.ReadInt16LittleEndian(raw.Slice(0, 2));
            var lWhence = BinaryPrimitives.ReadInt16LittleEndian(raw.Slice(2, 2));
            long lStart;
            long lLen;
            int lPid;
            if (is64)
            {
                lStart = BinaryPrimitives.ReadInt64LittleEndian(raw.Slice(longStart, 8));
                lLen = BinaryPrimitives.ReadInt64LittleEndian(raw.Slice(longStart + 8, 8));
                lPid = BinaryPrimitives.ReadInt32LittleEndian(raw.Slice(longStart + 16, 4));
            }
            else
            {
                lStart = BinaryPrimitives.ReadInt32LittleEndian(raw.Slice(4, 4));
                lLen = BinaryPrimitives.ReadInt32LittleEndian(raw.Slice(8, 4));
                lPid = BinaryPrimitives.ReadInt32LittleEndian(raw.Slice(12, 4));
            }

#if FIBER_NATIVE_KERNEL
            var rangeError = NativeFdPolicy.LockRange(lType, lWhence, lStart, lLen, lPid, isGet, isOfd, is64,
                targetFile.Position, targetFile.OpenedInode.Size, out var rangeStart, out var rangeEnd);
            if (rangeError != 0) return rangeError;
#else
            if (lType is < FileLockState.F_RDLCK or > FileLockState.F_UNLCK)
                return -(int)Errno.EINVAL;
            if (isGet && lType == FileLockState.F_UNLCK)
                return -(int)Errno.EINVAL;
            if (isOfd && lPid != 0)
                return -(int)Errno.EINVAL;

            long baseOffset;
            switch (lWhence)
            {
                case 0: // SEEK_SET
                    baseOffset = 0;
                    break;
                case 1: // SEEK_CUR
                    baseOffset = targetFile.Position;
                    break;
                case 2: // SEEK_END
                    baseOffset = (long)targetFile.OpenedInode.Size;
                    break;
                default:
                    return -(int)Errno.EINVAL;
            }

            long startPos;
            try
            {
                startPos = checked(baseOffset + lStart);
            }
            catch (OverflowException)
            {
                return -(int)Errno.EOVERFLOW;
            }

            long rangeStart;
            long rangeEnd;
            if (lLen > 0)
            {
                rangeStart = startPos;
                try
                {
                    rangeEnd = checked(startPos + lLen - 1);
                }
                catch (OverflowException)
                {
                    return -(int)Errno.EOVERFLOW;
                }
            }
            else if (lLen == 0)
            {
                rangeStart = startPos;
                rangeEnd = long.MaxValue;
            }
            else
            {
                try
                {
                    rangeStart = checked(startPos + lLen);
                    rangeEnd = checked(startPos - 1);
                }
                catch (OverflowException)
                {
                    return -(int)Errno.EOVERFLOW;
                }
            }

            if (rangeStart < 0)
                return -(int)Errno.EINVAL;
            if (!is64 && (rangeStart > int.MaxValue || (rangeEnd != long.MaxValue && rangeEnd > int.MaxValue)))
                return -(int)Errno.EOVERFLOW;

#endif
            var task = eng.Owner as FiberTask;
            var process = task?.Process ?? CurrentProcess;
            object ownerKey = isOfd ? targetFile : (object?)process ?? targetFile;
            var ownerPid = isOfd ? -1 : process?.TGID ?? 0;
            var lockState = targetFile.OpenedInode.GetLockTargetInode().GetOrCreateFileLockState();

            if (isGet)
            {
                var query = lockState.GetLock(ownerKey, lType, rangeStart, rangeEnd);
                if (!query.HasConflict)
                {
                    BinaryPrimitives.WriteInt16LittleEndian(raw.Slice(0, 2), FileLockState.F_UNLCK);
                }
                else
                {
                    BinaryPrimitives.WriteInt16LittleEndian(raw.Slice(0, 2), query.Type);
                    BinaryPrimitives.WriteInt16LittleEndian(raw.Slice(2, 2), 0); // SEEK_SET
                    if (is64)
                    {
                        BinaryPrimitives.WriteInt64LittleEndian(raw.Slice(longStart, 8), query.Start);
                        BinaryPrimitives.WriteInt64LittleEndian(raw.Slice(longStart + 8, 8), query.Length);
                        BinaryPrimitives.WriteInt32LittleEndian(raw.Slice(longStart + 16, 4), query.Pid);
                    }
                    else
                    {
                        if (query.Start > int.MaxValue || query.Length > int.MaxValue)
                            return -(int)Errno.EOVERFLOW;
                        BinaryPrimitives.WriteInt32LittleEndian(raw.Slice(4, 4), (int)query.Start);
                        BinaryPrimitives.WriteInt32LittleEndian(raw.Slice(8, 4), (int)query.Length);
                        BinaryPrimitives.WriteInt32LittleEndian(raw.Slice(12, 4), query.Pid);
                    }
                }

                return eng.CopyToUser(lockArg, raw) ? 0 : -(int)Errno.EFAULT;
            }

#if FIBER_NATIVE_KERNEL
            var lockAccessError = NativeFdPolicy.LockAccess(lType, (uint)targetFile.Flags);
            if (lockAccessError != 0) return lockAccessError;
#else
            var accessMode = targetFile.Flags & FileFlags.O_ACCMODE;
            if (lType == FileLockState.F_RDLCK && accessMode == FileFlags.O_WRONLY)
                return -(int)Errno.EBADF;
            if (lType == FileLockState.F_WRLCK && accessMode == FileFlags.O_RDONLY)
                return -(int)Errno.EBADF;
#endif

            return await lockState.SetLockAsync(ownerKey, ownerPid, lType, rangeStart, rangeEnd, isBlocking, task);
        }

        static int AddSeals(LinuxFile file, uint arg)
        {
            if ((file.Flags & FileFlags.O_RDWR) == 0) return -(int)Errno.EPERM;
            return file.OpenedInode is TmpfsInode tmpfsInode
                ? tmpfsInode.AddSeals(arg)
                : -(int)Errno.EINVAL;
        }

        static int GetSeals(LinuxFile file)
        {
            return file.OpenedInode is TmpfsInode tmpfsInode
                ? tmpfsInode.GetSeals()
                : -(int)Errno.EINVAL;
        }
    }

    private static int GetStatusFlags(LinuxFile file, bool aarch64)
    {
#if FIBER_NATIVE_KERNEL
        return (int)NativeFdPolicy.GetStatus((uint)file.Flags, aarch64);
#else
        var flags = (uint)(file.Flags & ~FileFlags.O_CLOEXEC);
        return (int)(aarch64 ? TranslateAArch64OpenFlags(flags) : flags);
#endif
    }

    private static void UpdateStatusFlags(LinuxFile file, uint arg, bool aarch64)
    {
#if FIBER_NATIVE_KERNEL
        file.Flags = (FileFlags)NativeFdPolicy.SetStatus((uint)file.Flags, arg, aarch64);
#else
        const FileFlags settableMask = FileFlags.O_APPEND | FileFlags.O_NONBLOCK | (FileFlags)0x2000; // O_ASYNC
        var flags = aarch64 ? TranslateAArch64OpenFlags(arg) : arg;
        file.Flags = (file.Flags & ~settableMask) | ((FileFlags)flags & settableMask);
#endif
    }
}
