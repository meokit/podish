using System.Globalization;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.VFS;

namespace Fiberish.Syscalls;

public partial class SyscallManager
{
    // Only these syscall paths perform synchronous FUSE queries before any
    // mutating work. The queries are memoized for this syscall attempt; remote
    // mutations are explicit asynchronous operations in their handlers.
    private static bool IsFuseQuerySyscall(uint operation) => operation is
        X86SyscallNumbers.open or X86SyscallNumbers.openat or X86SyscallNumbers.openat2 or
        X86SyscallNumbers.creat or X86SyscallNumbers.stat or X86SyscallNumbers.stat64 or
        X86SyscallNumbers.lstat or X86SyscallNumbers.lstat64 or X86SyscallNumbers.fstatat64 or
        X86SyscallNumbers.statx or X86SyscallNumbers.statfs or X86SyscallNumbers.statfs64 or
        X86SyscallNumbers.access or X86SyscallNumbers.faccessat or X86SyscallNumbers.faccessat2 or
        X86SyscallNumbers.readlink or X86SyscallNumbers.readlinkat or
        X86SyscallNumbers.chdir or
        X86SyscallNumbers.mkdir or X86SyscallNumbers.mkdirat or
        X86SyscallNumbers.mknod or X86SyscallNumbers.mknodat or
        X86SyscallNumbers.unlink or X86SyscallNumbers.unlinkat or X86SyscallNumbers.rmdir or
        X86SyscallNumbers.rename or X86SyscallNumbers.renameat or X86SyscallNumbers.renameat2 or
        X86SyscallNumbers.truncate or X86SyscallNumbers.truncate64 or
        X86SyscallNumbers.link or X86SyscallNumbers.linkat or X86SyscallNumbers.symlink or X86SyscallNumbers.symlinkat or
        X86SyscallNumbers.chmod or X86SyscallNumbers.chown or X86SyscallNumbers.lchown or
        X86SyscallNumbers.chown32 or X86SyscallNumbers.lchown32 or X86SyscallNumbers.fchmodat or
        X86SyscallNumbers.fchmodat2 or X86SyscallNumbers.fchownat or
        X86SyscallNumbers.utimensat or X86SyscallNumbers.utimensat_time64 or
        X86SyscallNumbers.setxattr or X86SyscallNumbers.lsetxattr or X86SyscallNumbers.getxattr or
        X86SyscallNumbers.lgetxattr or X86SyscallNumbers.listxattr or X86SyscallNumbers.llistxattr or
        X86SyscallNumbers.removexattr or X86SyscallNumbers.lremovexattr or
        X86SyscallNumbers.utimes or X86SyscallNumbers.chroot or
        X86SyscallNumbers.inotify_add_watch or
        X86SyscallNumbers.mount or
        X86SyscallNumbers.open_tree or X86SyscallNumbers.move_mount or X86SyscallNumbers.mount_setattr;

    private async ValueTask<int> DispatchFuseQuerySyscall(uint number, uint operation, Engine engine,
        ulong[] args, uint sizes, FiberTask task)
    {
        var scope = new FuseQueryScope(task);
        for (var i = 0; i < 1024; i++)
        {
            try
            {
                ValueTask<int> result;
                using (scope.Enter())
                {
                    CurrentSyscallEngine = engine;
                    var previous = engine.CurrentSyscallManager;
                    engine.CurrentSyscallManager = this;
                    try
                    {
                        if (engine.IsAArch64)
                        {
                            result = DispatchAArch64Syscall(number, operation, engine, args, sizes,
                                out _, out var wide, out var wideTask);
                            if (wide != null || wideTask != null)
                                throw new InvalidOperationException("FUSE query syscall unexpectedly returned a wide value.");
                        }
                        else
                            result = DispatchSyscall(operation, engine, (uint)args[0], (uint)args[1],
                                (uint)args[2], (uint)args[3], (uint)args[4], (uint)args[5], out _);
                    }
                    finally { engine.CurrentSyscallManager = previous; }
                }
                return await result;
            }
            catch (FuseDeferredQuery deferred)
            {
                // This exception comes only from synchronous read-only
                // lookup/readlink. An asynchronous remote mutation never
                // enters this retry path.
                await deferred.Pending;
                if (task.IsRetiring) return -(int)Errno.EINTR;
            }
        }
        return -(int)Errno.ELOOP;
    }

    private int MountFuse(FiberTask? task, string source, string fsType, uint flags, string? options,
        PathLocation target)
    {
        if (task == null || !task.Process.HasEffectiveCapabilityOrRoot(Process.CapabilitySysAdmin))
            return -(int)Errno.EPERM;
        if (target.Dentry?.Inode?.Type != InodeType.Directory) return -(int)Errno.ENOTDIR;
        if ((flags & (LinuxConstants.MS_REMOUNT | LinuxConstants.MS_BIND)) != 0)
            return -(int)Errno.EINVAL;
        var uid = task.Process.FSUID;
        var gid = task.Process.FSGID;
        var fd = -1;
        var mode = 0x1ed;
        var allowOther = false;
        var maxRead = FuseConnection.MaxIo;
        foreach (var option in (options ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var equal = option.IndexOf('=');
            var key = equal < 0 ? option : option[..equal];
            var value = equal < 0 ? "" : option[(equal + 1)..];
            switch (key)
            {
                case "fd":
                    if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out fd)) return -(int)Errno.EINVAL;
                    break;
                case "user_id":
                    if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out uid)) return -(int)Errno.EINVAL;
                    break;
                case "group_id":
                    if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out gid)) return -(int)Errno.EINVAL;
                    break;
                case "rootmode":
                    try
                    {
                        var parsed = Convert.ToInt32(value, 8);
                        if ((parsed & 0xf000) != (int)InodeType.Directory) return -(int)Errno.EINVAL;
                        mode = parsed & 0xfff;
                        if (mode == 0) mode = 0x1ed;
                    }
                    catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentException)
                    { return -(int)Errno.EINVAL; }
                    break;
                case "allow_other":
                    allowOther = true;
                    break;
                case "max_read":
                    if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out maxRead) || maxRead <= 0)
                        return -(int)Errno.EINVAL;
                    break;
                case "default_permissions":
                case "blksize":
                case "subtype":
                    break;
                default: return -(int)Errno.EINVAL;
            }
        }

        if (GetFD(fd) is not { OpenedInode: FuseDeviceInode, PrivateData: FuseConnection connection })
            return -(int)Errno.EINVAL;
        if (!connection.Mount(task, maxRead)) return -(int)Errno.EBUSY;
        var sb = new FuseSuperBlock(DeviceNumbers, MemoryContext, connection, uid, gid, mode, allowOther);
        var mount = CreateDetachedMount(sb, string.IsNullOrEmpty(source) ? "fuse" : source, fsType,
            (flags & MountFlagMask) | LinuxConstants.MS_NODEV | LinuxConstants.MS_NOSUID,
            options);
        var rc = AttachDetachedMount(mount, target);
        if (rc != 0) connection.Disconnect();
        return rc;
    }

    private async ValueTask<int> OpenFuseFileAsync(FuseInode inode, FiberTask task, Dentry dentry,
        Mount mount, FileFlags flags, bool create, int mode = 0)
    {
#if FIBER_NATIVE_KERNEL
        using var nameReservation = create && dentry.Parent != null
            ? NativeNameReservations.Reserve(dentry.Parent, dentry.Name, task) : null;
        if (create && nameReservation == null) return -(int)Errno.EBUSY;
#endif
        var (error, file) = create
            ? await inode.CreateAsync(task, dentry, mount, flags, mode)
            : await inode.OpenAsync(task, dentry, mount, flags);
        if (error != 0 || file == null) return error != 0 ? error : -(int)Errno.EIO;
        return AllocFD(file);
    }

    private async ValueTask<int> FuseGetdents64(Engine engine, LinuxFile file, FuseInode inode,
        FiberTask task, ulong address, int count)
    {
        if (count < 0) return -(int)Errno.EINVAL;
        var (error, data) = await inode.ReaddirAsync(task, file);
        if (error != 0) return error;
        int position = 0, written = 0;
        while (position < data.Length)
        {
#if FIBER_NATIVE_KERNEL
            var parse = NativeDirectory.FuseParse(data, position, count - written, out var parsed);
            if (parse < 0) return written != 0 ? written : -(int)Errno.EIO;
            if (parse == 0) return written == 0 ? -(int)Errno.EINVAL : written;
            var ino = parsed.Ino;
            var next = parsed.Next;
            var kind = parsed.Kind;
            var name = data.AsSpan(checked((int)parsed.NameOffset), checked((int)parsed.NameLength));
            var reclen = parsed.RecordLength;
#else
            if (data.Length - position < 24) return written != 0 ? written : -(int)Errno.EIO;
            var ino = FuseConnection.R64(data, position);
            var next = FuseConnection.R64(data, position + 8);
            var nameLength = FuseConnection.R32(data, position + 16);
            var kind = FuseConnection.R32(data, position + 20);
            if (nameLength is 0 or > 255 || nameLength > data.Length - position - 24 || next > long.MaxValue)
                return written != 0 ? written : -(int)Errno.EIO;
            var name = data.AsSpan(position + 24, (int)nameLength);
            if (name.Contains((byte)0) || name.Contains((byte)'/')) return written != 0 ? written : -(int)Errno.EIO;
            var reclen = (19 + (int)nameLength + 1 + 7) & ~7;
            if (reclen > count - written) return written == 0 ? -(int)Errno.EINVAL : written;
#endif
            var entry = new DirectoryEntry
            {
                Name = FsName.FromBytes(name), Ino = ino,
                Type = kind switch
                {
                    1 => InodeType.Fifo, 2 => InodeType.CharDev, 4 => InodeType.Directory, 6 => InodeType.BlockDev,
                    8 => InodeType.File, 10 => InodeType.Symlink, 12 => InodeType.Socket, _ => InodeType.Unknown,
                }
            };
            if (!WriteDirentRecord(engine, address + (uint)written, entry, reclen, (long)next))
                return written != 0 ? written : -(int)Errno.EFAULT;
            written += reclen;
            file.Position = (long)next;
#if FIBER_NATIVE_KERNEL
            position += checked((int)parsed.Advance);
#else
            position += (24 + (int)nameLength + 7) & ~7;
#endif
        }
        return written;
    }
    private static async ValueTask<int> FuseStatfs(Engine engine, ulong address, FuseInode inode, FiberTask task, int abi)
    {
        if (!inode.Allows(task)) return -(int)Errno.EACCES;
        var reply = await inode.StatfsAsync(task);
        if (reply.Error != 0) return reply.Error;
        if (reply.Data.Length < 80) return -(int)Errno.EIO;
        var data = reply.Data;
        var size = FuseConnection.R32(data, 40);
        var nameLen = FuseConnection.R32(data, 44);
        var fragment = FuseConnection.R32(data, 48);
        if (size == 0 || fragment == 0) return -(int)Errno.EIO;
        Span<byte> output = stackalloc byte[abi == 64 ? 120 : abi == 84 ? 84 : 64];
        output.Clear();
        const uint magic = 0x65735546; // FUSE_SUPER_MAGIC
        if (abi == 64)
        {
            FuseConnection.U64(output, 0, magic); FuseConnection.U64(output, 8, size);
            for (int index = 0; index < 5; index++)
                FuseConnection.U64(output, 16 + index * 8, FuseConnection.R64(data, index * 8));
            FuseConnection.U64(output, 64, nameLen); FuseConnection.U64(output, 72, fragment);
        }
        else
        {
            FuseConnection.U32(output, 0, magic); FuseConnection.U32(output, 4, size);
            for (int index = 0; index < 5; index++)
            {
                var value = FuseConnection.R64(data, index * 8);
                if (abi == 84) FuseConnection.U64(output, 8 + index * 8, value);
                else
                {
                    if (value > uint.MaxValue) return -(int)Errno.EOVERFLOW;
                    FuseConnection.U32(output, 8 + index * 4, (uint)value);
                }
            }
            FuseConnection.U32(output, abi == 84 ? 56 : 36, nameLen);
            FuseConnection.U32(output, abi == 84 ? 60 : 40, fragment);
        }
        return engine.CopyToUser(address, output) ? 0 : -(int)Errno.EFAULT;
    }
}
