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
        X86SyscallNumbers.unlink or X86SyscallNumbers.unlinkat or X86SyscallNumbers.rmdir or
        X86SyscallNumbers.rename or X86SyscallNumbers.renameat or X86SyscallNumbers.renameat2 or
        X86SyscallNumbers.truncate or X86SyscallNumbers.truncate64;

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
                case "default_permissions":
                case "max_read":
                case "blksize":
                case "subtype":
                    break;
                default: return -(int)Errno.EINVAL;
            }
        }

        if (GetFD(fd) is not { OpenedInode: FuseDeviceInode, PrivateData: FuseConnection connection })
            return -(int)Errno.EINVAL;
        if (!connection.Mount(task)) return -(int)Errno.EBUSY;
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
            position += (24 + (int)nameLength + 7) & ~7;
        }
        return written;
    }
}
