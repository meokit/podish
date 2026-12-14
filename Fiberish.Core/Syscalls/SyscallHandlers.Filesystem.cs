using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using Fiberish.Auth.Permission;
using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.SilkFS;
using Fiberish.VFS;
using Microsoft.Extensions.Logging;

namespace Fiberish.Syscalls;

public partial class SyscallManager
{
    private const int StackDirentBufferLimit = 512;

    private static bool IsDotPath(ReadOnlySpan<byte> path)
    {
#if FIBER_NATIVE_KERNEL
        return NativeNameiPolicy.SpecialPath(path, false) && path.Length == 1;
#else
        return path.Length == 1 && path[0] == (byte)'.';
#endif
    }

    private static bool EndsWithSlashDot(ReadOnlySpan<byte> path)
    {
#if FIBER_NATIVE_KERNEL
        return NativeNameiPolicy.SpecialPath(path, false) && path.Length >= 2;
#else
        return path.Length >= 2 && path[^2] == (byte)'/' && path[^1] == (byte)'.';
#endif
    }

#pragma warning disable CS1998 // Async method lacks await operators - syscall handlers require async signature
    private async ValueTask<int> SysLink(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
        var oldPathErr = ReadPathArgumentBytes(a1, out var oldPath);
        if (oldPathErr != 0) return oldPathErr;
        using var oldPathLease = oldPath;
        var newPathErr = ReadPathArgumentBytes(a2, out var newPath);
        if (newPathErr != 0) return newPathErr;
        using var newPathLease = newPath;

        var oldLookup = PathWalker.PathWalkState(oldPath.UnsafeBuffer, oldPath.Length, null, LookupFlags.None);
        if (oldLookup.HasError) return oldLookup.ErrorCode;
        var oldLoc = oldLookup.Path;
        if (!oldLoc.IsValid) return -(int)Errno.ENOENT;

        var (dirLoc, name, err) = PathWalker.PathWalkForCreate(newPath.UnsafeBuffer, newPath.Length);
        if (err != 0) return err;
        if (!dirLoc.IsValid || dirLoc.Dentry!.Inode!.Type != InodeType.Directory) return -(int)Errno.ENOTDIR;

        if (oldLoc.Dentry!.Inode!.Type == InodeType.Directory)
        {
            var newLookup = PathWalker.PathWalkState(newPath.UnsafeBuffer, newPath.Length, null, LookupFlags.None);
#if FIBER_NATIVE_KERNEL
            return NativeNameiPolicy.Link(true, !newLookup.HasError && newLookup.Path.IsValid, true, false);
#else
            if (!newLookup.HasError && newLookup.Path.IsValid)
                return -(int)Errno.EEXIST;
            return -(int)Errno.EPERM;
#endif
        }

#if FIBER_NATIVE_KERNEL
        var linkPolicy = NativeNameiPolicy.Link(false, false, ReferenceEquals(oldLoc.Mount, dirLoc.Mount),
            dirLoc.Mount?.IsReadOnly == true);
        if (linkPolicy != 0) return linkPolicy;
#else
        if (!ReferenceEquals(oldLoc.Mount, dirLoc.Mount)) return -(int)Errno.EXDEV;
        if (dirLoc.Mount != null && dirLoc.Mount.IsReadOnly) return -(int)Errno.EROFS;
#endif

#if FIBER_NATIVE_KERNEL
        using var nameReservation = NativeNameReservations.Reserve(dirLoc.Dentry, name,
            dirLoc.Dentry.Inode is FuseInode ? engine.Owner as FiberTask : null);
        if (nameReservation == null) return -(int)Errno.EBUSY;
#endif
        var newDentry = new Dentry(name, null, dirLoc.Dentry, dirLoc.Dentry.SuperBlock);
        if (dirLoc.Dentry.Inode is FuseInode fuseDir && oldLoc.Dentry.Inode is FuseInode fuseTarget &&
            engine.Owner is FiberTask fuseTask)
        {
            return await fuseDir.LinkAsync(fuseTask, newDentry, fuseTarget);
        }
        return dirLoc.Dentry.Inode.Link(newDentry, oldLoc.Dentry.Inode);
    }

    private async ValueTask<int> SysLinkat(Engine engine, uint a1, ulong a2, uint a3, ulong a4, uint a5, uint a6)
    {
        var olddirfd = (int)a1;
        var oldPathErr = ReadPathArgumentBytes(a2, out var oldpath);
        if (oldPathErr != 0) return oldPathErr;
        using var oldPathLease = oldpath;
        var newdirfd = (int)a3;
        var newPathErr = ReadPathArgumentBytes(a4, out var newpath);
        if (newPathErr != 0) return newPathErr;
        using var newPathLease = newpath;
        var flags = (int)a5;
#if FIBER_NATIVE_KERNEL
        var flagPolicy = NativeNameiPolicy.Flags((uint)flags, LinuxConstants.AT_SYMLINK_FOLLOW);
        if (flagPolicy != 0) return flagPolicy;
#else
        if ((flags & ~LinuxConstants.AT_SYMLINK_FOLLOW) != 0) return -(int)Errno.EINVAL;
#endif

        PathLocation oldStartLoc = default;
        if (olddirfd != unchecked((int)LinuxConstants.AT_FDCWD) && !oldpath.IsAbsolute)
        {
            var fdir = GetFD(olddirfd);
#if FIBER_NATIVE_KERNEL
            var fdPolicy = NativeNameiPolicy.DirFd(olddirfd, oldpath.IsAbsolute, fdir != null,
                fdir?.OpenedInode?.Type == InodeType.Directory, true);
            if (fdPolicy < 0) return fdPolicy;
#else
            if (fdir == null) return -(int)Errno.EBADF;
            if (fdir.OpenedInode?.Type != InodeType.Directory) return -(int)Errno.ENOTDIR;
#endif
            oldStartLoc = fdir!.LivePath;
        }

        PathLocation newStartLoc = default;
        if (newdirfd != unchecked((int)LinuxConstants.AT_FDCWD) && !newpath.IsAbsolute)
        {
            var fdir = GetFD(newdirfd);
#if FIBER_NATIVE_KERNEL
            var fdPolicy = NativeNameiPolicy.DirFd(newdirfd, newpath.IsAbsolute, fdir != null,
                fdir?.OpenedInode?.Type == InodeType.Directory, true);
            if (fdPolicy < 0) return fdPolicy;
#else
            if (fdir == null) return -(int)Errno.EBADF;
            if (fdir.OpenedInode?.Type != InodeType.Directory) return -(int)Errno.ENOTDIR;
#endif
            newStartLoc = fdir!.LivePath;
        }

        var followLink = (flags & LinuxConstants.AT_SYMLINK_FOLLOW) != 0;
        var oldLookup = PathWalker.PathWalkState(oldpath.UnsafeBuffer, oldpath.Length,
            oldStartLoc.IsValid ? oldStartLoc : CurrentWorkingDirectory,
            followLink ? LookupFlags.FollowSymlink : LookupFlags.None);
        if (oldLookup.HasError) return oldLookup.ErrorCode;
        var oldLoc = oldLookup.Path;
        if (!oldLoc.IsValid) return -(int)Errno.ENOENT;

        var (dirLoc, name, err) =
            PathWalker.PathWalkForCreate(newpath.UnsafeBuffer, newpath.Length, newStartLoc.IsValid ? newStartLoc : null);
        if (err != 0) return err;
        if (!dirLoc.IsValid || dirLoc.Dentry!.Inode!.Type != InodeType.Directory) return -(int)Errno.ENOTDIR;

        if (oldLoc.Dentry!.Inode!.Type == InodeType.Directory)
        {
            var newLookup = PathWalker.PathWalkState(newpath.UnsafeBuffer, newpath.Length,
                newStartLoc.IsValid ? newStartLoc : CurrentWorkingDirectory, LookupFlags.None);
#if FIBER_NATIVE_KERNEL
            return NativeNameiPolicy.Link(true, !newLookup.HasError && newLookup.Path.IsValid, true, false);
#else
            if (!newLookup.HasError && newLookup.Path.IsValid)
                return -(int)Errno.EEXIST;
            return -(int)Errno.EPERM;
#endif
        }

#if FIBER_NATIVE_KERNEL
        var linkPolicy = NativeNameiPolicy.Link(false, false, ReferenceEquals(oldLoc.Mount, dirLoc.Mount),
            dirLoc.Mount?.IsReadOnly == true);
        if (linkPolicy != 0) return linkPolicy;
#else
        if (!ReferenceEquals(oldLoc.Mount, dirLoc.Mount)) return -(int)Errno.EXDEV;
        if (dirLoc.Mount != null && dirLoc.Mount.IsReadOnly) return -(int)Errno.EROFS;
#endif

#if FIBER_NATIVE_KERNEL
        using var nameReservation = NativeNameReservations.Reserve(dirLoc.Dentry, name,
            dirLoc.Dentry.Inode is FuseInode ? engine.Owner as FiberTask : null);
        if (nameReservation == null) return -(int)Errno.EBUSY;
#endif
        var newDentry = new Dentry(name, null, dirLoc.Dentry, dirLoc.Dentry.SuperBlock);
        if (dirLoc.Dentry.Inode is FuseInode fuseDir && oldLoc.Dentry.Inode is FuseInode fuseTarget &&
            engine.Owner is FiberTask fuseTask)
        {
            return await fuseDir.LinkAsync(fuseTask, newDentry, fuseTarget);
        }
        return dirLoc.Dentry.Inode.Link(newDentry, oldLoc.Dentry.Inode);
    }

    private async ValueTask<int> SysChdir(Engine engine, ulong a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
        var pathErr = ReadPathArgumentBytes(a1, out var path);
        if (pathErr != 0) return pathErr;
        using var pathLease = path;
        var lookup = PathWalker.PathWalkState(path.UnsafeBuffer, path.Length, null, LookupFlags.FollowSymlink);
        if (lookup.HasError) return lookup.ErrorCode;
        var loc = lookup.Path;
        if (!loc.IsValid || loc.Dentry!.Inode == null) return -(int)Errno.ENOENT;
        if (loc.Dentry.Inode.Type != InodeType.Directory) return -(int)Errno.ENOTDIR;

        UpdateCurrentWorkingDirectory(loc, "SysChdir");
        return 0;
    }

#if FIBER_NATIVE_KERNEL
    private ValueTask<int> SysFchdir(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
        if (!FileIoLease.TryAcquire(this, (int)a1, out var file, out var lease, engine.Owner as FiberTask))
            return ValueTask.FromResult(-(int)Errno.EBADF);
        try { return lease.Complete(FchdirPinned(engine, file!), engine.Owner as FiberTask); }
        finally { lease.Dispose(); }
    }

    private async ValueTask<int> FchdirPinned(Engine engine, LinuxFile f)
#else
    private async ValueTask<int> SysFchdir(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
#endif
    {
#if !FIBER_NATIVE_KERNEL
        var f = GetFD((int)a1);
#endif
        if (f == null || f.OpenedInode == null) return -(int)Errno.EBADF;
        if (f.OpenedInode.Type != InodeType.Directory) return -(int)Errno.ENOTDIR;

        var task = engine.Owner as FiberTask;
        if (task?.Process != null)
        {
            if (f.OpenedInode is FuseInode fuse)
            {
                var rc = await fuse.Refresh(task, f);
                if (rc != 0) return rc;
            }

            RefreshHostfsProjectionForCaller(this, f.OpenedInode);
            var accessRc = DacPolicy.CheckPathAccess(task.Process, f.OpenedInode, AccessMode.MayExec, true);
            if (accessRc < 0) return accessRc;
        }

        UpdateCurrentWorkingDirectory(f.LivePath, "SysFchdir");
        return 0;
    }

    private async ValueTask<int> SysMkdir(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
        var pathErr = ReadPathArgumentBytes(a1, out var path);
        if (pathErr != 0) return pathErr;
        using var pathLease = path;
        if (IsRootOnlyPath(path.UnsafeBuffer, path.Length))
            return -(int)Errno.EEXIST;
        var mode = a2;

        var (parentLoc, name, err) = PathWalker.PathWalkForCreate(path.UnsafeBuffer, path.Length);
        if (err != 0) return err;
        if (parentLoc.Mount?.IsReadOnly == true)
        {
            var existing = PathWalker.PathWalkState(path.UnsafeBuffer, path.Length, null, LookupFlags.NoFollow);
#if FIBER_NATIVE_KERNEL
            return NativeNameiPolicy.ReadOnly(true, existing.Path.IsValid && !existing.HasError, true);
#else
            return existing.Path.IsValid && !existing.HasError ? -(int)Errno.EEXIST : -(int)Errno.EROFS;
#endif
        }

#if FIBER_NATIVE_KERNEL
        using var nameReservation = NativeNameReservations.Reserve(parentLoc.Dentry!, name,
            parentLoc.Dentry!.Inode is FuseInode ? engine.Owner as FiberTask : null);
        if (nameReservation == null) return -(int)Errno.EBUSY;
#endif
        var dentry = new Dentry(name, null, parentLoc.Dentry, parentLoc.Dentry!.SuperBlock);
        var create = DacPolicy.ComputeCreationMetadata((engine.Owner as FiberTask)?.Process, parentLoc.Dentry.Inode!,
            (int)mode, true);
        if (parentLoc.Dentry.Inode is FuseInode fuseDir && engine.Owner is FiberTask fuseTask)
        {
            return await fuseDir.MkdirAsync(fuseTask, dentry, create.Mode);
        }
        var mkdirRc = parentLoc.Dentry.Inode!.Mkdir(dentry, create.Mode, create.Uid, create.Gid);
        if (mkdirRc == 0)
            InotifyEvents.Raise(parentLoc.Dentry.Inode, LinuxConstants.IN_CREATE | LinuxConstants.IN_ISDIR,
                dentry.Name.Bytes);
        return mkdirRc;
    }

    private async ValueTask<int> SysTruncate(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
        return await DoTruncate(this, engine, a1, (int)a2);
    }

    private async ValueTask<int> SysTruncate64(Engine engine, ulong a1, uint a2, uint a3, uint a4, uint a5,
        uint a6)
    {
        // 32-bit truncate64 has padding if we use 64-bit length. a2 and a3 are the split 64 bit integer
        var length = (long)(((ulong)a3 << 32) | a2);
        return await DoTruncate(this, engine, a1, length);
    }

    private static ValueTask<int> DoTruncate(SyscallManager sm, Engine engine, ulong pathPtr, long length)
    {
        if (length < 0) return new ValueTask<int>(-(int)Errno.EINVAL);
        var pathErr = sm.ReadPathArgumentBytes(pathPtr, out var path);
        if (pathErr != 0)
            return new ValueTask<int>(pathErr);
        using var pathLease = path;

        var lookup = sm.PathWalker.PathWalkState(path.UnsafeBuffer, path.Length, null, LookupFlags.FollowSymlink);
        if (lookup.HasError)
            return new ValueTask<int>(lookup.ErrorCode);

        var loc = lookup.Path;
        if (!loc.IsValid || loc.Dentry!.Inode == null)
            return new ValueTask<int>(-(int)Errno.ENOENT);

        if (sm.CurrentTask?.Process != null)
        {
            var accessRc =
                DacPolicy.CheckPathAccess(sm.CurrentTask.Process, loc.Dentry.Inode, AccessMode.MayWrite, true);
            if (accessRc < 0)
                return new ValueTask<int>(accessRc);
        }

        // Check mount read-only
        if (loc.Mount!.IsReadOnly) return new ValueTask<int>(-(int)Errno.EROFS);

        // TODO: Permission Check

        var inode = loc.Dentry.Inode;
        if (inode is FuseInode fuse && engine.Owner is FiberTask task)
            return fuse.ResizeAsync(task, length);
        if (length != 0 && inode is OverlayInode { SupportsAsyncRead: true } && engine.Owner is FiberTask)
        {
            using var file = new LinuxFile(loc, FileFlags.O_RDONLY);
            return sm.TruncateOpenFile(engine, file, inode, length, false);
        }
        return new ValueTask<int>(inode.Truncate(length, sm.CreateFileMutationContext(engine)));
    }

    private ValueTask<int> SysFtruncate(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
        => Ftruncate(engine, (int)a1, (int)a2);

    private ValueTask<int> SysFtruncate64(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5,
        uint a6)
        => Ftruncate(engine, (int)a1, (long)(((ulong)a3 << 32) | a2));

    private ValueTask<int> Ftruncate(Engine engine, int fd, long length)
    {
        if (length < 0) return ValueTask.FromResult(-(int)Errno.EINVAL);

        if (!FileIoLease.TryAcquire(this, fd, out var file, out var lease))
            return ValueTask.FromResult(-(int)Errno.EBADF);
        try
        {
            if (file!.IsPathOnly || file.OpenedInode is not { } inode) return ValueTask.FromResult(-(int)Errno.EBADF);
            if (inode.Type != InodeType.File || (file.Flags & FileFlags.O_ACCMODE) == FileFlags.O_RDONLY)
                return ValueTask.FromResult(-(int)Errno.EINVAL);
            var task = engine.Owner as FiberTask;
            var operation = inode is FuseInode fuse && task != null
                ? fuse.ResizeAsync(task, length, file)
                : TruncateOpenFile(engine, file, inode, length, false);
            return lease.Complete(operation, task);
        }
        finally { lease.Dispose(); }
    }

    private ValueTask<int> TruncateOpenFile(Engine engine, LinuxFile file, Inode inode, long length, bool onlyExtend)
    {
        var task = engine.Owner as FiberTask;
        var context = CreateFileMutationContext(engine);
        var lease = new FileIoLease(file);
        try { return lease.Complete(TruncateAsync(), task); }
        finally { lease.Dispose(); }

        async ValueTask<int> TruncateAsync()
        {
            if (length != 0)
            {
                var prepare = await inode.PrepareWriteAsync(task, file);
                if (prepare < 0) return prepare;
            }
            if (onlyExtend && (ulong)length <= inode.Size) return 0;
            return inode.Truncate(length, context);
        }
    }

    private async ValueTask<int> SysFallocate(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
#if !FIBER_NATIVE_KERNEL
        const int FallocFlKeepSize = 0x01;
        const int FallocFlPunchHole = 0x02;
        const int supportedFlags = FallocFlKeepSize | FallocFlPunchHole;
#endif

        var fd = (int)a1;
        var mode = unchecked((int)a2);
        var offset = (long)(((ulong)a4 << 32) | a3);
        var length = (long)(((ulong)a6 << 32) | a5);

#if FIBER_NATIVE_KERNEL
        var argumentError = NativeNameiPolicy.FallocateArgs(mode, offset, length);
        if (argumentError != 0) return argumentError;
        var file = GetIoFD(fd);
        var inode = file?.OpenedInode;
        var action = NativeNameiPolicy.Fallocate(mode, offset, length, inode != null,
            inode?.Type == InodeType.Directory,
            file != null && (file.Flags & (FileFlags.O_WRONLY | FileFlags.O_RDWR)) != 0,
            inode is TmpfsInode { BlocksNewWrites: true }, inode?.Size ?? 0);
        if (action <= 0) return action;
        if (action == 1) return inode!.PunchHole(offset, length, CreateFileMutationContext(engine));
        return await TruncateOpenFile(engine, file!, inode!, offset + length, true);
#else
        if (mode < 0 || (mode & ~supportedFlags) != 0)
            return -(int)Errno.EOPNOTSUPP;
        if (offset < 0 || length <= 0)
            return -(int)Errno.EINVAL;

        var file = GetIoFD(fd);
        if (file?.OpenedInode == null)
            return -(int)Errno.EBADF;
        if (file.OpenedInode.Type == InodeType.Directory)
            return -(int)Errno.EISDIR;

        long endOffset;
        try
        {
            endOffset = checked(offset + length);
        }
        catch (OverflowException)
        {
            return -(int)Errno.EFBIG;
        }

        var isPunchHole = (mode & FallocFlPunchHole) != 0;
        if (isPunchHole)
        {
            if ((mode & FallocFlKeepSize) == 0)
                return -(int)Errno.EINVAL;

            if ((file.Flags & (FileFlags.O_WRONLY | FileFlags.O_RDWR)) == 0)
                return -(int)Errno.EBADF;

            if (file.OpenedInode is TmpfsInode { BlocksNewWrites: true })
                return -(int)Errno.EPERM;

            return file.OpenedInode.PunchHole(offset, length, CreateFileMutationContext(engine));
        }

        if ((mode & FallocFlKeepSize) != 0)
            return 0;

        if (endOffset <= (long)file.OpenedInode.Size)
            return 0;

        return await TruncateOpenFile(engine, file, file.OpenedInode, endOffset, true);
#endif
    }

    private async ValueTask<int> SysRmdir(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
        var pathErr = ReadPathArgumentBytes(a1, out var path);
        if (pathErr != 0) return pathErr;
        using var pathLease = path;
        if (IsDotPath(path.Span) || EndsWithSlashDot(path.Span)) return -(int)Errno.EINVAL;

        var (parentLoc, name, err) = PathWalker.PathWalkForCreate(path.UnsafeBuffer, path.Length);
        if (err != 0) return err;

        // Check if directory exists and is empty
        var targetLookup = PathWalker.PathWalkState(path.UnsafeBuffer, path.Length, null, LookupFlags.None);
        if (targetLookup.HasError) return targetLookup.ErrorCode;
        var targetLoc = targetLookup.Path;
        if (!targetLoc.IsValid || targetLoc.Dentry!.Inode == null) return -(int)Errno.ENOENT;
#if FIBER_NATIVE_KERNEL
        var removalPolicy = NativeNameiPolicy.Remove(true, targetLoc.Dentry.Inode.Type == InodeType.Directory,
            ReferenceEquals(parentLoc.Mount, targetLoc.Mount), parentLoc.Mount?.IsReadOnly == true, false);
        if (removalPolicy != 0) return removalPolicy;
#else
        if (targetLoc.Dentry.Inode.Type != InodeType.Directory) return -(int)Errno.ENOTDIR;
        if (!ReferenceEquals(parentLoc.Mount, targetLoc.Mount)) return -(int)Errno.EBUSY;
        if (parentLoc.Mount != null && parentLoc.Mount.IsReadOnly) return -(int)Errno.EROFS;
#endif

        // Capture the inode identity before the backend unbinds the dentry.
        var removedInode = targetLoc.Dentry!.Inode;

        // Check if empty (only . and .. entries)
        var task = engine.Owner as FiberTask;
        if (parentLoc.Dentry!.Inode is FuseInode fuseDir && task != null)
            return await fuseDir.RemoveAsync(task, name, true);
        var entries = task != null && targetLoc.Dentry.Inode is IContextualDirectoryInode contextualDirectory
            ? contextualDirectory.GetEntries(task)
            : targetLoc.Dentry.Inode.GetEntries();
        if (entries.Count > 2) return -(int)Errno.ENOTEMPTY; // Has more than . and ..
        if (task?.Process != null)
        {
            var stickyRc =
                DacPolicy.CanRemoveOrRenameEntry(task.Process, parentLoc.Dentry!.Inode!, targetLoc.Dentry.Inode);
            if (stickyRc != 0) return stickyRc;
        }

        var runtime = removedInode.SuperBlock?.MemoryContext?.Inotify;
        using var suppress = runtime?.SuspendFinalization(removedInode) ?? default;
        var rmdirRc = parentLoc.Dentry!.Inode!.Rmdir(name);
        if (rmdirRc < 0)
            return rmdirRc;
        targetLoc.Dentry.MarkUnlinkedFromNamespace();
        InotifyEvents.Raise(parentLoc.Dentry.Inode, LinuxConstants.IN_DELETE | LinuxConstants.IN_ISDIR,
            name.Bytes);
        // Rmdir unbinds the dentry, so Dentry.Inode is already null here.
        InotifyEvents.MarkUnlinked(removedInode);
        _ = parentLoc.Dentry.TryUncacheChild(name, "SysRmdir", out _);
        return 0;
    }

    private async ValueTask<int> SysMkdirAt(Engine engine, uint a1, ulong a2, uint a3, uint a4, uint a5, uint a6)
    {
        var dirfd = (int)a1;
        var pathErr = ReadPathArgumentBytes(a2, out var path);
        if (pathErr != 0) return pathErr;
        using var pathLease = path;
        if (IsRootOnlyPath(path.UnsafeBuffer, path.Length))
            return -(int)Errno.EEXIST;
        var mode = a3;

        PathLocation startLoc = default;
        if (dirfd != -100 && !path.IsAbsolute)
        {
            var fdir = GetFD(dirfd);
#if FIBER_NATIVE_KERNEL
            var fdPolicy = NativeNameiPolicy.DirFd(dirfd, path.IsAbsolute, fdir != null,
                fdir?.OpenedInode?.Type == InodeType.Directory, true);
            if (fdPolicy < 0) return fdPolicy;
#else
            if (fdir == null) return -(int)Errno.EBADF;
            if (fdir.OpenedInode?.Type != InodeType.Directory) return -(int)Errno.ENOTDIR;
#endif
            startLoc = fdir!.LivePath;
        }

        var (parentLoc, name, err) =
            PathWalker.PathWalkForCreate(path.UnsafeBuffer, path.Length, startLoc.IsValid ? startLoc : null);
        if (err != 0) return err;
        if (parentLoc.Mount?.IsReadOnly == true)
        {
            var existing = PathWalker.PathWalkState(path.UnsafeBuffer, path.Length, startLoc.IsValid ? startLoc : null, LookupFlags.NoFollow);
#if FIBER_NATIVE_KERNEL
            return NativeNameiPolicy.ReadOnly(true, existing.Path.IsValid && !existing.HasError, true);
#else
            return existing.Path.IsValid && !existing.HasError ? -(int)Errno.EEXIST : -(int)Errno.EROFS;
#endif
        }

#if FIBER_NATIVE_KERNEL
        using var nameReservation = NativeNameReservations.Reserve(parentLoc.Dentry!, name,
            parentLoc.Dentry!.Inode is FuseInode ? engine.Owner as FiberTask : null);
        if (nameReservation == null) return -(int)Errno.EBUSY;
#endif
        var dentry = new Dentry(name, null, parentLoc.Dentry, parentLoc.Dentry!.SuperBlock);
        var create = DacPolicy.ComputeCreationMetadata((engine.Owner as FiberTask)?.Process, parentLoc.Dentry.Inode!,
            (int)mode, true);
        if (parentLoc.Dentry.Inode is FuseInode fuseDir && engine.Owner is FiberTask fuseTask)
        {
            return await fuseDir.MkdirAsync(fuseTask, dentry, create.Mode);
        }
        return parentLoc.Dentry.Inode!.Mkdir(dentry, create.Mode, create.Uid, create.Gid);
    }

    private static bool IsRootOnlyPath(byte[] pathBytes, int pathLength)
    {
#if FIBER_NATIVE_KERNEL
        return NativeNameiPolicy.SpecialPath(pathBytes.AsSpan(0, pathLength), true);
#else
        if (pathLength <= 0)
            return false;

        for (var i = 0; i < pathLength; i++)
            if (pathBytes[i] != (byte)'/')
                return false;

        return true;
#endif
    }

    private async ValueTask<int> SysMknod(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
        return await SysMknodat(engine, LinuxConstants.AT_FDCWD, a1, a2, a3, 0, 0);
    }

    private async ValueTask<int> SysMknodat(Engine engine, uint a1, ulong a2, uint a3, uint a4, uint a5, uint a6)
    {
        var dirfd = (int)a1;
        var pathErr = ReadPathArgumentBytes(a2, out var path);
        if (pathErr != 0) return pathErr;
        using var pathLease = path;
        var mode = (int)a3;
        var dev = a4;

        var startAtErr = ResolveStartAt(this, dirfd, path, out var startAt);
        if (startAtErr != 0) return startAtErr;

        var (parentLoc, name, err) = PathWalker.PathWalkForCreate(path.UnsafeBuffer, path.Length, startAt);
        if (err != 0) return err;
        if (parentLoc.Mount != null && parentLoc.Mount.IsReadOnly) return -(int)Errno.EROFS;

        const int S_IFMT = 0xF000;
        const int S_IFIFO = 0x1000;
        const int S_IFCHR = 0x2000;
        const int S_IFBLK = 0x6000;
        const int S_IFREG = 0x8000;
        const int S_IFSOCK = 0xC000;

        var fileType = mode & S_IFMT;
        var dentry = new Dentry(name, null, parentLoc.Dentry, parentLoc.Dentry!.SuperBlock);
        var create = DacPolicy.ComputeCreationMetadata((engine.Owner as FiberTask)?.Process, parentLoc.Dentry.Inode!,
            mode & 0x0FFF, false);

        if (parentLoc.Dentry.Inode is FuseInode fuseDir && engine.Owner is FiberTask fuseTask)
        {
#if FIBER_NATIVE_KERNEL
            if (fileType is not (0 or S_IFREG)) return -(int)Errno.EOPNOTSUPP;
            using var nameReservation = NativeNameReservations.Reserve(parentLoc.Dentry, name, fuseTask);
            if (nameReservation == null) return -(int)Errno.EBUSY;
            return await fuseDir.MknodAsync(fuseTask, dentry, create.Mode);
#else
            return fileType is 0 or S_IFREG
                ? await fuseDir.MknodAsync(fuseTask, dentry, create.Mode)
                : -(int)Errno.EOPNOTSUPP;
#endif
        }

#if FIBER_NATIVE_KERNEL
        if (fileType is not (S_IFREG or S_IFIFO or S_IFCHR or S_IFBLK or S_IFSOCK)) return -(int)Errno.EINVAL;
        using var localNameReservation = NativeNameReservations.Reserve(parentLoc.Dentry!, name);
        if (localNameReservation == null) return -(int)Errno.EBUSY;
#endif
        switch (fileType)
        {
            case S_IFREG:
                return parentLoc.Dentry.Inode!.Create(dentry, create.Mode, create.Uid, create.Gid);
            case S_IFIFO:
                return parentLoc.Dentry.Inode!.Mknod(dentry, create.Mode, create.Uid, create.Gid, InodeType.Fifo, 0);
            case S_IFCHR:
                return parentLoc.Dentry.Inode!.Mknod(dentry, create.Mode, create.Uid, create.Gid, InodeType.CharDev,
                    dev);
            case S_IFBLK:
                return parentLoc.Dentry.Inode!.Mknod(dentry, create.Mode, create.Uid, create.Gid, InodeType.BlockDev,
                    dev);
            case S_IFSOCK:
                return parentLoc.Dentry.Inode!.Mknod(dentry, create.Mode, create.Uid, create.Gid, InodeType.Socket,
                    0);
            default:
                return -(int)Errno.EINVAL;
        }
    }

    private async ValueTask<int> SysSetXAttr(Engine engine, ulong a1, ulong a2, ulong a3, uint a4, uint a5, uint a6)
    {
        return await SetXAttrPath(this, a1, a2, a3, a4, a5, LookupFlags.FollowSymlink);
    }

    private async ValueTask<int> SysLSetXAttr(Engine engine, ulong a1, ulong a2, ulong a3, uint a4, uint a5, uint a6)
    {
        return await SetXAttrPath(this, a1, a2, a3, a4, a5, LookupFlags.None);
    }

    private async ValueTask<int> SysFSetXAttr(Engine engine, uint a1, ulong a2, ulong a3, uint a4, uint a5, uint a6)
    {
        var fd = (int)a1;
        var nameErr = ReadPathArgumentBytes(a2, out var name, allowEmpty: true);
        if (nameErr != 0) return nameErr;
        using var nameLease = name;
        if (name.IsEmpty) return -(int)Errno.EINVAL;
        if (a4 > int.MaxValue) return -(int)Errno.EINVAL;

        var f = GetIoFD(fd);
        if (f == null || f.OpenedInode == null) return -(int)Errno.EBADF;

        var readErr = ReadUserBuffer(engine, a3, (int)a4, out var valueBytes);
        if (readErr != 0) return readErr;
        if (f.OpenedInode is FuseInode fuse && engine.Owner is FiberTask task)
        {
            if (f.Mount?.IsReadOnly == true) return -(int)Errno.EROFS;
            return await fuse.SetXAttrAsync(task, name.ToArray(), valueBytes, (int)a5);
        }
        return f.OpenedInode.SetXAttr(name.Span, valueBytes, (int)a5);
    }

    private async ValueTask<int> SysGetXAttr(Engine engine, ulong a1, ulong a2, ulong a3, uint a4, uint a5, uint a6)
    {
        return await GetXAttrPath(this, a1, a2, a3, a4, LookupFlags.FollowSymlink);
    }

    private async ValueTask<int> SysLGetXAttr(Engine engine, ulong a1, ulong a2, ulong a3, uint a4, uint a5, uint a6)
    {
        return await GetXAttrPath(this, a1, a2, a3, a4, LookupFlags.None);
    }

    private async ValueTask<int> SysFGetXAttr(Engine engine, uint a1, ulong a2, ulong a3, uint a4, uint a5, uint a6)
    {
        var fd = (int)a1;
        var nameErr = ReadPathArgumentBytes(a2, out var name, allowEmpty: true);
        if (nameErr != 0) return nameErr;
        using var nameLease = name;
        var valueAddr = a3;
        if (a4 > int.MaxValue) return -(int)Errno.EINVAL;
        var size = (int)a4;
        if (name.IsEmpty) return -(int)Errno.EINVAL;

        var f = GetIoFD(fd);
        if (f == null || f.OpenedInode == null) return -(int)Errno.EBADF;
        if (f.OpenedInode is FuseInode fuse && engine.Owner is FiberTask task)
            return await fuse.GetXAttrAsync(task, engine, name.ToArray(), valueAddr, size);
        return CopyXAttrToUser(engine, f.OpenedInode, name.Span, valueAddr, size);
    }

    private async ValueTask<int> SysListXAttr(Engine engine, ulong a1, ulong a2, uint a3, uint a4, uint a5, uint a6)
    {
        return await ListXAttrPath(this, a1, a2, a3, LookupFlags.FollowSymlink);
    }

    private async ValueTask<int> SysLListXAttr(Engine engine, ulong a1, ulong a2, uint a3, uint a4, uint a5,
        uint a6)
    {
        return await ListXAttrPath(this, a1, a2, a3, LookupFlags.None);
    }

    private async ValueTask<int> SysFListXAttr(Engine engine, uint a1, ulong a2, uint a3, uint a4, uint a5,
        uint a6)
    {
        var fd = (int)a1;
        var listAddr = a2;
        if (a3 > int.MaxValue) return -(int)Errno.EINVAL;
        var size = (int)a3;

        var f = GetIoFD(fd);
        if (f == null || f.OpenedInode == null) return -(int)Errno.EBADF;
        if (f.OpenedInode is FuseInode fuse && engine.Owner is FiberTask task)
            return await fuse.GetXAttrAsync(task, engine, null, listAddr, size);
        return CopyXAttrListToUser(engine, f.OpenedInode, listAddr, size);
    }

    private async ValueTask<int> SysRemoveXAttr(Engine engine, ulong a1, ulong a2, uint a3, uint a4, uint a5,
        uint a6)
    {
        return await RemoveXAttrPath(this, a1, a2, LookupFlags.FollowSymlink);
    }

    private async ValueTask<int> SysLRemoveXAttr(Engine engine, ulong a1, ulong a2, uint a3, uint a4, uint a5,
        uint a6)
    {
        return await RemoveXAttrPath(this, a1, a2, LookupFlags.None);
    }

    private async ValueTask<int> SysFRemoveXAttr(Engine engine, uint a1, ulong a2, uint a3, uint a4, uint a5,
        uint a6)
    {
        var fd = (int)a1;
        var nameErr = ReadPathArgumentBytes(a2, out var name, allowEmpty: true);
        if (nameErr != 0) return nameErr;
        using var nameLease = name;
        if (name.IsEmpty) return -(int)Errno.EINVAL;

        var f = GetIoFD(fd);
        if (f == null || f.OpenedInode == null) return -(int)Errno.EBADF;
        if (f.OpenedInode is FuseInode fuse && engine.Owner is FiberTask task)
        {
            if (f.Mount?.IsReadOnly == true) return -(int)Errno.EROFS;
            return await fuse.RemoveXAttrAsync(task, name.ToArray());
        }
        return f.OpenedInode.RemoveXAttr(name.Span);
    }

    private static ValueTask<int> SetXAttrPath(SyscallManager sm, ulong pathPtr, ulong namePtr, ulong valuePtr,
        uint sizeRaw,
        uint flags, LookupFlags lookupFlags)
    {
        var pathErr = sm.ReadPathArgumentBytes(pathPtr, out var path);
        if (pathErr != 0) return new ValueTask<int>(pathErr);
        using var pathLease = path;
        var nameErr = sm.ReadPathArgumentBytes(namePtr, out var name, allowEmpty: true);
        if (nameErr != 0) return new ValueTask<int>(nameErr);
        using var nameLease = name;
        if (name.IsEmpty) return new ValueTask<int>(-(int)Errno.EINVAL);
        if (sizeRaw > int.MaxValue) return new ValueTask<int>(-(int)Errno.EINVAL);

        var loc = sm.PathWalker.PathWalk(path.UnsafeBuffer, path.Length, lookupFlags);
        if (!loc.IsValid || loc.Dentry?.Inode == null) return new ValueTask<int>(-(int)Errno.ENOENT);
        if (loc.Mount != null && loc.Mount.IsReadOnly) return new ValueTask<int>(-(int)Errno.EROFS);

        var readErr = ReadUserBuffer(sm.CurrentSyscallEngine, valuePtr, (int)sizeRaw, out var valueBytes);
        if (readErr != 0) return new ValueTask<int>(readErr);
        if (loc.Dentry.Inode is FuseInode fuse && sm.CurrentTask is FiberTask task)
            return fuse.SetXAttrAsync(task, name.ToArray(), valueBytes, (int)flags);
        return new ValueTask<int>(loc.Dentry.Inode.SetXAttr(name.Span, valueBytes, (int)flags));
    }

    private static ValueTask<int> GetXAttrPath(SyscallManager sm, ulong pathPtr, ulong namePtr, ulong valuePtr,
        uint sizeRaw,
        LookupFlags lookupFlags)
    {
        var pathErr = sm.ReadPathArgumentBytes(pathPtr, out var path);
        if (pathErr != 0) return new ValueTask<int>(pathErr);
        using var pathLease = path;
        var nameErr = sm.ReadPathArgumentBytes(namePtr, out var name, allowEmpty: true);
        if (nameErr != 0) return new ValueTask<int>(nameErr);
        using var nameLease = name;
        if (name.IsEmpty) return new ValueTask<int>(-(int)Errno.EINVAL);
        if (sizeRaw > int.MaxValue) return new ValueTask<int>(-(int)Errno.EINVAL);

        var loc = sm.PathWalker.PathWalk(path.UnsafeBuffer, path.Length, lookupFlags);
        if (!loc.IsValid || loc.Dentry?.Inode == null) return new ValueTask<int>(-(int)Errno.ENOENT);
        if (loc.Dentry.Inode is FuseInode fuse && sm.CurrentTask is FiberTask task)
            return fuse.GetXAttrAsync(task, sm.CurrentSyscallEngine, name.ToArray(), valuePtr, (int)sizeRaw);
        return new ValueTask<int>(CopyXAttrToUser(sm.CurrentSyscallEngine, loc.Dentry.Inode, name.Span, valuePtr,
            (int)sizeRaw));
    }

    private static ValueTask<int> ListXAttrPath(SyscallManager sm, ulong pathPtr, ulong listPtr, uint sizeRaw,
        LookupFlags lookupFlags)
    {
        var pathErr = sm.ReadPathArgumentBytes(pathPtr, out var path);
        if (pathErr != 0) return new ValueTask<int>(pathErr);
        using var pathLease = path;
        if (sizeRaw > int.MaxValue) return new ValueTask<int>(-(int)Errno.EINVAL);

        var loc = sm.PathWalker.PathWalk(path.UnsafeBuffer, path.Length, lookupFlags);
        if (!loc.IsValid || loc.Dentry?.Inode == null) return new ValueTask<int>(-(int)Errno.ENOENT);
        if (loc.Dentry.Inode is FuseInode fuse && sm.CurrentTask is FiberTask task)
            return fuse.GetXAttrAsync(task, sm.CurrentSyscallEngine, null, listPtr, (int)sizeRaw);
        return new ValueTask<int>(CopyXAttrListToUser(sm.CurrentSyscallEngine, loc.Dentry.Inode, listPtr,
            (int)sizeRaw));
    }

    private static ValueTask<int> RemoveXAttrPath(SyscallManager sm, ulong pathPtr, ulong namePtr,
        LookupFlags lookupFlags)
    {
        var pathErr = sm.ReadPathArgumentBytes(pathPtr, out var path);
        if (pathErr != 0) return new ValueTask<int>(pathErr);
        using var pathLease = path;
        var nameErr = sm.ReadPathArgumentBytes(namePtr, out var name, allowEmpty: true);
        if (nameErr != 0) return new ValueTask<int>(nameErr);
        using var nameLease = name;
        if (name.IsEmpty) return new ValueTask<int>(-(int)Errno.EINVAL);

        var loc = sm.PathWalker.PathWalk(path.UnsafeBuffer, path.Length, lookupFlags);
        if (!loc.IsValid || loc.Dentry?.Inode == null) return new ValueTask<int>(-(int)Errno.ENOENT);
        if (loc.Mount != null && loc.Mount.IsReadOnly) return new ValueTask<int>(-(int)Errno.EROFS);
        if (loc.Dentry.Inode is FuseInode fuse && sm.CurrentTask is FiberTask task)
            return fuse.RemoveXAttrAsync(task, name.ToArray());
        return new ValueTask<int>(loc.Dentry.Inode.RemoveXAttr(name.Span));
    }

    private static int CopyXAttrToUser(Engine engine, Inode inode, ReadOnlySpan<byte> name, ulong valueAddr, int size)
    {
        Span<byte> probe = stackalloc byte[0];
        var needed = inode.GetXAttr(name, probe);
        if (needed < 0) return needed;
        if (size == 0) return needed;
        if (valueAddr == 0) return -(int)Errno.EFAULT;

        var buf = new byte[size];
        var rc = inode.GetXAttr(name, buf);
        if (rc < 0) return rc;
        if (rc > size) return -(int)Errno.ERANGE;
        if (!engine.CopyToUser(valueAddr, buf.AsSpan(0, rc))) return -(int)Errno.EFAULT;
        return rc;
    }

    private static int CopyXAttrListToUser(Engine engine, Inode inode, ulong listAddr, int size)
    {
        Span<byte> probe = stackalloc byte[0];
        var needed = inode.ListXAttr(probe);
        if (needed < 0) return needed;
        if (size == 0) return needed;
        if (listAddr == 0) return -(int)Errno.EFAULT;

        var buf = new byte[size];
        var rc = inode.ListXAttr(buf);
        if (rc < 0) return rc;
        if (rc > size) return -(int)Errno.ERANGE;
        if (!engine.CopyToUser(listAddr, buf.AsSpan(0, rc))) return -(int)Errno.EFAULT;
        return rc;
    }

    private static int ResolveStartAt(SyscallManager sm, int dirfd, RentedUserBytes path, out PathLocation? startAt)
    {
        startAt = null;
        if (path.IsAbsolute) return 0;
        if (dirfd == unchecked((int)LinuxConstants.AT_FDCWD)) return 0;

        var fdir = sm.GetFD(dirfd);
        if (fdir == null) return -(int)Errno.EBADF;
        startAt = fdir.LivePath;
        return 0;
    }

    private static int ReadUserBuffer(Engine engine, ulong addr, int size, out byte[] valueBytes)
    {
        valueBytes = [];
        if (size < 0) return -(int)Errno.EINVAL;
        if (size == 0) return 0;
        if (addr == 0) return -(int)Errno.EFAULT;

        valueBytes = new byte[size];
        if (!engine.CopyFromUser(addr, valueBytes)) return -(int)Errno.EFAULT;
        return 0;
    }

    private async ValueTask<int> SysUnlinkAt(Engine engine, uint a1, ulong a2, uint a3, uint a4, uint a5, uint a6)
    {
        var dirfd = (int)a1;
        var pathErr = ReadPathArgumentBytes(a2, out var path);
        if (pathErr != 0) return pathErr;
        using var pathLease = path;
        var flags = a3;
#if FIBER_NATIVE_KERNEL
        var flagPolicy = NativeNameiPolicy.UnlinkAt(flags);
        if (flagPolicy < 0) return flagPolicy;
#else
        if ((flags & ~LinuxConstants.AT_REMOVEDIR) != 0) return -(int)Errno.EINVAL;
#endif

        PathLocation startLoc = default;
        if (dirfd != -100 && !path.IsAbsolute)
        {
            var fdir = GetFD(dirfd);
#if FIBER_NATIVE_KERNEL
            var fdPolicy = NativeNameiPolicy.DirFd(dirfd, path.IsAbsolute, fdir != null,
                fdir?.OpenedInode?.Type == InodeType.Directory, true);
            if (fdPolicy < 0) return fdPolicy;
#else
            if (fdir == null) return -(int)Errno.EBADF;
            if (fdir.OpenedInode?.Type != InodeType.Directory) return -(int)Errno.ENOTDIR;
#endif
            startLoc = fdir!.LivePath;
        }

        var (parentLoc, name, err) =
            PathWalker.PathWalkForCreate(path.UnsafeBuffer, path.Length, startLoc.IsValid ? startLoc : null);
        if (err != 0) return err;

        var targetLookup = PathWalker.PathWalkState(path.UnsafeBuffer, path.Length,
            startLoc.IsValid ? startLoc : CurrentWorkingDirectory, LookupFlags.None);
        if (targetLookup.HasError) return targetLookup.ErrorCode;
        var targetLoc = targetLookup.Path;
        if (!targetLoc.IsValid || targetLoc.Dentry!.Inode == null) return -(int)Errno.ENOENT;

#if FIBER_NATIVE_KERNEL
        if (flagPolicy == 1)
#else
        if ((flags & LinuxConstants.AT_REMOVEDIR) != 0)
#endif
        {
#if FIBER_NATIVE_KERNEL
            var directoryRemovalPolicy = NativeNameiPolicy.Remove(true, targetLoc.Dentry.Inode.Type == InodeType.Directory,
                ReferenceEquals(parentLoc.Mount, targetLoc.Mount), parentLoc.Mount?.IsReadOnly == true,
                IsDotPath(path.Span) || EndsWithSlashDot(path.Span));
            if (directoryRemovalPolicy != 0) return directoryRemovalPolicy;
#else
            if (IsDotPath(path.Span) || EndsWithSlashDot(path.Span)) return -(int)Errno.EINVAL;
            if (targetLoc.Dentry.Inode.Type != InodeType.Directory) return -(int)Errno.ENOTDIR;
            if (!ReferenceEquals(parentLoc.Mount, targetLoc.Mount)) return -(int)Errno.EBUSY;
            if (parentLoc.Mount != null && parentLoc.Mount.IsReadOnly) return -(int)Errno.EROFS;
#endif

            // Rmdir unbinds the dentry, so keep the inode before the mutation.
            var removedDirInode = targetLoc.Dentry.Inode;
            var task = engine.Owner as FiberTask;
            if (parentLoc.Dentry!.Inode is FuseInode fuseDir && task != null)
                return await fuseDir.RemoveAsync(task, name, true);
            var entries = task != null && targetLoc.Dentry.Inode is IContextualDirectoryInode contextualDirectory
                ? contextualDirectory.GetEntries(task)
                : targetLoc.Dentry.Inode.GetEntries();
            if (entries.Count > 2) return -(int)Errno.ENOTEMPTY;
            if (task?.Process != null)
            {
                var stickyRc =
                    DacPolicy.CanRemoveOrRenameEntry(task.Process, parentLoc.Dentry!.Inode!, targetLoc.Dentry.Inode);
                if (stickyRc != 0) return stickyRc;
            }

            var runtime = removedDirInode.SuperBlock?.MemoryContext?.Inotify;
            using var suppress = runtime?.SuspendFinalization(removedDirInode) ?? default;
            var rmdirRc = parentLoc.Dentry!.Inode!.Rmdir(name);
            if (rmdirRc < 0)
                return rmdirRc;
            targetLoc.Dentry.MarkUnlinkedFromNamespace();
            InotifyEvents.Raise(parentLoc.Dentry.Inode, LinuxConstants.IN_DELETE | LinuxConstants.IN_ISDIR,
                name.Bytes);
            InotifyEvents.MarkUnlinked(removedDirInode);
            _ = parentLoc.Dentry.TryUncacheChild(name, "SysUnlinkAt.Rmdir", out _);
            return 0;
        }

#if FIBER_NATIVE_KERNEL
        var removalPolicy = NativeNameiPolicy.Remove(false, targetLoc.Dentry.Inode.Type == InodeType.Directory,
            ReferenceEquals(parentLoc.Mount, targetLoc.Mount), parentLoc.Mount?.IsReadOnly == true, false);
        if (removalPolicy != 0) return removalPolicy;
#else
        if (targetLoc.Dentry.Inode.Type == InodeType.Directory) return -(int)Errno.EISDIR;
        if (!ReferenceEquals(parentLoc.Mount, targetLoc.Mount)) return -(int)Errno.EBUSY;
        if (parentLoc.Mount != null && parentLoc.Mount.IsReadOnly) return -(int)Errno.EROFS;
#endif
        var removedFileInodeAt = targetLoc.Dentry.Inode;
        var taskForUnlinkAt = engine.Owner as FiberTask;
        if (taskForUnlinkAt?.Process != null)
        {
            var stickyRc =
                DacPolicy.CanRemoveOrRenameEntry(taskForUnlinkAt.Process, parentLoc.Dentry!.Inode!,
                    targetLoc.Dentry.Inode);
            if (stickyRc != 0) return stickyRc;
        }

        var unlinkRuntime = removedFileInodeAt.SuperBlock?.MemoryContext?.Inotify;
        using var unlinkSuppress = unlinkRuntime?.SuspendFinalization(removedFileInodeAt) ?? default;
        if (parentLoc.Dentry!.Inode is FuseInode fuseDir2 && taskForUnlinkAt != null)
            return await fuseDir2.RemoveAsync(taskForUnlinkAt, name, false);
        var unlinkRc = parentLoc.Dentry!.Inode!.Unlink(name);
        if (unlinkRc < 0)
            return unlinkRc;
        targetLoc.Dentry.MarkUnlinkedFromNamespace();
        InotifyEvents.Raise(parentLoc.Dentry.Inode, LinuxConstants.IN_DELETE, name.Bytes);
        if (removedFileInodeAt != null)
        {
            // Removing a link changes the inode attributes; the watch is only dropped
            // once the last hard link is gone and the last reference is released.
            InotifyEvents.Raise(removedFileInodeAt, LinuxConstants.IN_ATTRIB);
            if (removedFileInodeAt.GetLinkCountForStat() == 0)
                InotifyEvents.MarkUnlinked(removedFileInodeAt);
        }
        _ = parentLoc.Dentry.TryUncacheChild(name, "SysUnlinkAt.Unlink", out _);
        return 0;
    }

    private async ValueTask<int> SysGetdents(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
        var fd = (int)a1;
        var bufAddr = a2;
        var count = (int)a3;

        var f = GetIoFD(fd);
        if (f == null || f.OpenedInode == null) return -(int)Errno.EBADF;
        if (f.OpenedInode.Type != InodeType.Directory) return -(int)Errno.ENOTDIR;
        if (f.OpenedInode is StaleSnapshotInode) return -(int)Errno.EIO;

        try
        {
            var task = engine.Owner as FiberTask;
            var entries = task != null && f.OpenedInode is IContextualDirectoryInode contextualDirectory
                ? contextualDirectory.GetEntries(task)
                : f.OpenedInode.GetEntries();
            var startIdx = (int)f.Position;
            if (startIdx >= entries.Count) return 0;

            var writeOffset = 0;
            for (var i = startIdx; i < entries.Count; i++)
            {
                var entry = entries[i];
                var nameBytes = entry.Name.Bytes;
#if !FIBER_NATIVE_KERNEL
                var nameLen = nameBytes.Length + 1;
#endif
                // reclen: ino(4) + off(4) + reclen(2) + name + pad + type(1)
                // We align to 4 bytes for 32-bit
#if FIBER_NATIVE_KERNEL
                var reclen = NativeDirectory.Size(nameBytes.Length, false);
#else
                var reclen = (4 + 4 + 2 + nameLen + 1 + 3) & ~3;
#endif

                if (writeOffset + reclen > count) break;

                var baseAddr = bufAddr + (uint)writeOffset;
                var buf = new byte[reclen];

#if FIBER_NATIVE_KERNEL
                if (!NativeDirectory.Pack(false, entry.Ino, i + 1L, DirectoryEntryType(entry.Type), nameBytes, buf))
                    return -(int)Errno.EIO;
#else
                BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0), (uint)entry.Ino);
                BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4), (uint)(i + 1)); // d_off
                BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(8), (ushort)reclen);

                nameBytes.CopyTo(buf.AsSpan(10));
                buf[10 + nameBytes.Length] = 0; // null terminator

                buf[reclen - 1] = DirectoryEntryType(entry.Type);

#endif

                if (!engine.CopyToUser(baseAddr, buf))
                    return -(int)Errno.EFAULT;
                writeOffset += reclen;
                f.Position = i + 1;
            }

            return writeOffset;
        }
        catch
        {
            return -(int)Errno.EIO;
        }
    }

    private async ValueTask<int> SysNewFstatAt(Engine engine, uint a1, ulong a2, ulong a3, uint a4, uint a5,
        uint a6)
    {
        var dirfd = (int)a1;
        var pathErr = ReadPathArgumentBytes(a2, out var path, allowEmpty: true);
        if (pathErr != 0) return pathErr;
        using var pathLease = path;
        var statAddr = a3;
        var flags = a4;
        var knownFlags = LinuxConstants.AT_EMPTY_PATH | LinuxConstants.AT_SYMLINK_NOFOLLOW;
        if ((flags & ~knownFlags) != 0) return -(int)Errno.EINVAL;

        if (path.IsEmpty && (flags & 0x1000) != 0) // AT_EMPTY_PATH
            return await SysFstat64(engine, a1, a3, 0, 0, 0, 0);

        PathLocation startLoc = default;
        if (dirfd != -100 && !path.IsAbsolute)
        {
            var fdir = GetFD(dirfd);
            if (fdir == null) return -(int)Errno.EBADF;
            startLoc = fdir.LivePath;
        }

        var followLink = (flags & LinuxConstants.AT_SYMLINK_NOFOLLOW) == 0;
        var lookup = PathWalker.PathWalkState(
            path.UnsafeBuffer,
            path.Length,
            startLoc.IsValid ? startLoc : CurrentWorkingDirectory,
            followLink ? LookupFlags.FollowSymlink : LookupFlags.None);
        if (lookup.HasError) return lookup.ErrorCode;
        var loc = lookup.Path;
        if (!loc.IsValid || loc.Dentry!.Inode == null) return -(int)Errno.ENOENT;

        RefreshHostfsProjectionForCaller(this, loc.Dentry.Inode);
        if (engine.IsAArch64)
            return WriteAArch64Stat(engine, statAddr, loc.Dentry.Inode) ? 0 : -(int)Errno.EFAULT;
        WriteStat64(engine, statAddr, loc.Dentry.Inode);
        return 0;
    }

#if FIBER_NATIVE_KERNEL
    private ValueTask<int> SysUtimensAt(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
        var task = engine.Owner as FiberTask;
        if (!FileIoLease.TryAcquire(this, (int)a1, out var file, out var lease, task))
            return UtimensAtPinned(engine, a1, a2, a3, a4, a5, a6, null);
        try { return lease.Complete(UtimensAtPinned(engine, a1, a2, a3, a4, a5, a6, file), task); }
        finally { lease.Dispose(); }
    }
    private async ValueTask<int> UtimensAtPinned(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6, LinuxFile? pinnedFile)
#else
    private async ValueTask<int> SysUtimensAt(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
#endif
    {
        var dirfd = (int)a1;
        var timesAddr = a3;
        var flags = a4;
#if FIBER_NATIVE_KERNEL
        var preflight = NativeNameiPolicy.UtimensPreflight(flags, dirfd, a2 == 0);
        if (preflight != 0) return preflight;
#else
        var knownFlags = LinuxConstants.AT_EMPTY_PATH | LinuxConstants.AT_SYMLINK_NOFOLLOW;
        if ((flags & ~knownFlags) != 0) return -(int)Errno.EINVAL;
#endif

        PathLocation loc;
        if (a2 == 0)
        {
#if FIBER_NATIVE_KERNEL
            var route = NativeNameiPolicy.UtimensPath(flags, dirfd, true, true, false, pinnedFile != null);
            if (route < 0) return route;
            loc = pinnedFile!.LivePath;
#else
            if (dirfd == unchecked((int)LinuxConstants.AT_FDCWD))
                return -(int)Errno.EFAULT;
            if ((flags & LinuxConstants.AT_SYMLINK_NOFOLLOW) != 0)
                return -(int)Errno.EINVAL;
#if FIBER_NATIVE_KERNEL
            var file = pinnedFile;
#else
            var file = GetFD(dirfd);
#endif
            if (file == null) return -(int)Errno.EBADF;
            loc = file.LivePath;
#endif
        }
        else
        {
            var pathErr = ReadPathArgumentBytes(a2, out var path, allowEmpty: true);
            if (pathErr != 0) return pathErr;
            using var pathLease = path;
#if FIBER_NATIVE_KERNEL
            var route = NativeNameiPolicy.UtimensPath(flags, dirfd, false, path.IsEmpty, path.IsAbsolute, pinnedFile != null);
            if (route < 0) return route;
            if (route is 1 or 2)
            {
                loc = route == 1 ? CurrentWorkingDirectory : pinnedFile!.LivePath;
                goto LocResolvedUtimens32;
            }
            PathLocation startLoc = route == 3 ? pinnedFile!.LivePath : default;
#else
            if ((flags & LinuxConstants.AT_EMPTY_PATH) != 0 && path.IsEmpty)
            {
                if (dirfd == unchecked((int)LinuxConstants.AT_FDCWD))
                    loc = CurrentWorkingDirectory;
                else
                {
#if FIBER_NATIVE_KERNEL
                    var file = pinnedFile;
#else
                    var file = GetFD(dirfd);
#endif
                    if (file == null) return -(int)Errno.EBADF;
                    loc = file.LivePath;
                }
                goto LocResolvedUtimens32;
            }

            PathLocation startLoc = default;
            if (dirfd != -100 && !path.IsAbsolute)
            {
#if FIBER_NATIVE_KERNEL
                var fdir = pinnedFile;
#else
                var fdir = GetFD(dirfd);
#endif
                if (fdir == null) return -(int)Errno.EBADF;
                startLoc = fdir.LivePath;
            }
#endif

            var followLink = (flags & LinuxConstants.AT_SYMLINK_NOFOLLOW) == 0;
            var lookup = PathWalker.PathWalkState(
                path.UnsafeBuffer,
                path.Length,
                startLoc.IsValid ? startLoc : CurrentWorkingDirectory,
                followLink ? LookupFlags.FollowSymlink : LookupFlags.None);
            if (lookup.HasError) return lookup.ErrorCode;
            loc = lookup.Path;
        }

LocResolvedUtimens32:
        if (!loc.IsValid || loc.Dentry!.Inode == null) return -(int)Errno.ENOENT;
        if (loc.Mount != null && loc.Mount.IsReadOnly) return -(int)Errno.EROFS;

        if (timesAddr == 0)
        {
            var permissionRc = CheckUtimensPermissions(engine, loc, true);
            if (permissionRc < 0) return permissionRc;
            var resolved = ResolveRequestedTimes(loc.Dentry.Inode.ATime, loc.Dentry.Inode.MTime, true);
            if (loc.Dentry.Inode is FuseInode fuse && engine.Owner is FiberTask task)
                return await fuse.SetTimesAsync(task, resolved.Atime, resolved.Mtime,
#if FIBER_NATIVE_KERNEL
                    a2 == 0 ? pinnedFile : null);
#else
                    a2 == 0 ? GetFD(dirfd) : null);
#endif
            var rc = loc.Dentry.Inode.UpdateTimes(resolved.Atime, resolved.Mtime, resolved.Ctime);
            if (rc == 0) RaiseAttrib(loc);
            return rc;
        }

        var buf = new byte[16];
        if (!engine.CopyFromUser(timesAddr, buf)) return -(int)Errno.EFAULT;
        var atimeSec = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(0, 4));
        var atimeNsec = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(4, 4));
        if (!engine.CopyFromUser(timesAddr + 8, buf.AsSpan(0, 8))) return -(int)Errno.EFAULT;
        var mtimeSec = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(0, 4));
        var mtimeNsec = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(4, 4));

        return await DoUtimensAtResolveTimes(engine, loc, atimeSec, atimeNsec, mtimeSec, mtimeNsec,
#if FIBER_NATIVE_KERNEL
            a2 == 0 ? pinnedFile : null);
#else
            a2 == 0 ? GetFD(dirfd) : null);
#endif
    }

    /// <summary>
    ///     utimensat_time64 - same as utimensat but with 64-bit timespec
    ///     syscall 412
    /// </summary>
#if FIBER_NATIVE_KERNEL
    private ValueTask<int> SysUtimensAtTime64(Engine engine, uint a1, ulong a2, ulong a3, uint a4, uint a5, uint a6)
    {
        var task = engine.Owner as FiberTask;
        if (!FileIoLease.TryAcquire(this, (int)a1, out var file, out var lease, task))
            return UtimensAtTime64Pinned(engine, a1, a2, a3, a4, a5, a6, null);
        try { return lease.Complete(UtimensAtTime64Pinned(engine, a1, a2, a3, a4, a5, a6, file), task); }
        finally { lease.Dispose(); }
    }
    private async ValueTask<int> UtimensAtTime64Pinned(Engine engine, uint a1, ulong a2, ulong a3, uint a4, uint a5, uint a6, LinuxFile? pinnedFile)
#else
    private async ValueTask<int> SysUtimensAtTime64(Engine engine, uint a1, ulong a2, ulong a3, uint a4, uint a5, uint a6)
#endif
    {
        var dirfd = (int)a1;
        var timesAddr = a3;
        var flags = a4;
#if FIBER_NATIVE_KERNEL
        var preflight = NativeNameiPolicy.UtimensPreflight(flags, dirfd, a2 == 0);
        if (preflight != 0) return preflight;
#else
        var knownFlags = LinuxConstants.AT_EMPTY_PATH | LinuxConstants.AT_SYMLINK_NOFOLLOW;
        if ((flags & ~knownFlags) != 0) return -(int)Errno.EINVAL;
#endif

        PathLocation loc;
        if (a2 == 0)
        {
#if FIBER_NATIVE_KERNEL
            var route = NativeNameiPolicy.UtimensPath(flags, dirfd, true, true, false, pinnedFile != null);
            if (route < 0) return route;
            loc = pinnedFile!.LivePath;
#else
            if (dirfd == unchecked((int)LinuxConstants.AT_FDCWD))
                return -(int)Errno.EFAULT;
            if ((flags & LinuxConstants.AT_SYMLINK_NOFOLLOW) != 0)
                return -(int)Errno.EINVAL;
#if FIBER_NATIVE_KERNEL
            var file = pinnedFile;
#else
            var file = GetFD(dirfd);
#endif
            if (file == null) return -(int)Errno.EBADF;
            loc = file.LivePath;
#endif
        }
        else
        {
            var pathErr = ReadPathArgumentBytes(a2, out var path, allowEmpty: true);
            if (pathErr != 0) return pathErr;
            using var pathLease = path;
#if FIBER_NATIVE_KERNEL
            var route = NativeNameiPolicy.UtimensPath(flags, dirfd, false, path.IsEmpty, path.IsAbsolute, pinnedFile != null);
            if (route < 0) return route;
            if (route is 1 or 2)
            {
                loc = route == 1 ? CurrentWorkingDirectory : pinnedFile!.LivePath;
                goto LocResolvedUtimens64;
            }
            PathLocation startLoc = route == 3 ? pinnedFile!.LivePath : default;
#else
            if ((flags & LinuxConstants.AT_EMPTY_PATH) != 0 && path.IsEmpty)
            {
                if (dirfd == unchecked((int)LinuxConstants.AT_FDCWD))
                    loc = CurrentWorkingDirectory;
                else
                {
#if FIBER_NATIVE_KERNEL
                    var file = pinnedFile;
#else
                    var file = GetFD(dirfd);
#endif
                    if (file == null) return -(int)Errno.EBADF;
                    loc = file.LivePath;
                }
                goto LocResolvedUtimens64;
            }

            PathLocation startLoc = default;
            if (dirfd != -100 && !path.IsAbsolute)
            {
#if FIBER_NATIVE_KERNEL
                var fdir = pinnedFile;
#else
                var fdir = GetFD(dirfd);
#endif
                if (fdir == null) return -(int)Errno.EBADF;
                startLoc = fdir.LivePath;
            }
#endif

            var followLink = (flags & LinuxConstants.AT_SYMLINK_NOFOLLOW) == 0;
            var lookup = PathWalker.PathWalkState(
                path.UnsafeBuffer,
                path.Length,
                startLoc.IsValid ? startLoc : CurrentWorkingDirectory,
                followLink ? LookupFlags.FollowSymlink : LookupFlags.None);
            if (lookup.HasError) return lookup.ErrorCode;
            loc = lookup.Path;
        }

LocResolvedUtimens64:
        if (!loc.IsValid || loc.Dentry!.Inode == null) return -(int)Errno.ENOENT;
        if (loc.Mount != null && loc.Mount.IsReadOnly) return -(int)Errno.EROFS;

        if (timesAddr == 0)
        {
            var permissionRc = CheckUtimensPermissions(engine, loc, true);
            if (permissionRc < 0) return permissionRc;
            var resolved = ResolveRequestedTimes(loc.Dentry.Inode.ATime, loc.Dentry.Inode.MTime, true);
            if (loc.Dentry.Inode is FuseInode fuse && engine.Owner is FiberTask task)
                return await fuse.SetTimesAsync(task, resolved.Atime, resolved.Mtime,
#if FIBER_NATIVE_KERNEL
                    a2 == 0 ? pinnedFile : null);
#else
                    a2 == 0 ? GetFD(dirfd) : null);
#endif
            var rc = loc.Dentry.Inode.UpdateTimes(resolved.Atime, resolved.Mtime, resolved.Ctime);
            if (rc == 0) RaiseAttrib(loc);
            return rc;
        }

        // 64-bit timespec: 16 bytes per timespec (8-byte sec + 8-byte nsec)
        var buf = new byte[16];
        if (!engine.CopyFromUser(timesAddr, buf)) return -(int)Errno.EFAULT;
        var atimeSec = BinaryPrimitives.ReadInt64LittleEndian(buf.AsSpan(0, 8));
        var atimeNsec = BinaryPrimitives.ReadInt64LittleEndian(buf.AsSpan(8, 8));
        if (!engine.CopyFromUser(timesAddr + 16, buf)) return -(int)Errno.EFAULT;
        var mtimeSec = BinaryPrimitives.ReadInt64LittleEndian(buf.AsSpan(0, 8));
        var mtimeNsec = BinaryPrimitives.ReadInt64LittleEndian(buf.AsSpan(8, 8));

        return await DoUtimensAtResolveTimes(engine, loc, atimeSec, (int)atimeNsec, mtimeSec, (int)mtimeNsec,
#if FIBER_NATIVE_KERNEL
            a2 == 0 ? pinnedFile : null);
#else
            a2 == 0 ? GetFD(dirfd) : null);
#endif
    }

    private async ValueTask<int> DoUtimensAtResolveTimes(Engine engine, PathLocation loc, long atimeSec, int atimeNsec, long mtimeSec,
        int mtimeNsec, LinuxFile? file)
    {
        var permissionRc = CheckUtimensPermissions(
            engine,
            loc,
            false,
            atimeNsec,
            mtimeNsec);
        if (permissionRc < 0)
            return permissionRc;

        var inode = loc.Dentry!.Inode!;
        var requested = ResolveRequestedTimes(
            inode.ATime,
            inode.MTime,
            false,
            atimeSec,
            atimeNsec,
            mtimeSec,
            mtimeNsec);
        if (requested.Error.HasValue) return requested.Error.Value;
        if (inode is FuseInode fuse && engine.Owner is FiberTask task)
            return await fuse.SetTimesAsync(task, requested.Atime, requested.Mtime, file);
        var rc = inode.UpdateTimes(requested.Atime, requested.Mtime, requested.Ctime);
        if (rc == 0)
            RaiseAttrib(loc);
        return rc;
    }

    private static void RaiseAttrib(PathLocation loc)
    {
        var dentry = loc.Dentry;
        if (dentry?.Inode is { } inode)
            InotifyEvents.RaiseChild(dentry, inode, LinuxConstants.IN_ATTRIB);
    }

    private static void RaiseAttrib(LinuxFile file) => RaiseAttrib(file.LivePath);

    private int CheckUtimensPermissions(Engine engine, PathLocation loc, bool useCurrentTimeShortcut,
        int? atimeNsec = null,
        int? mtimeNsec = null)
    {
        var task = engine.Owner as FiberTask;
        var process = task?.Process;
#if FIBER_NATIVE_KERNEL
        var inode = loc.Dentry!.Inode!;
        var decision = NativeNameiPolicy.TimePermission(process != null,
            process != null && (process.FSUID == 0 || process.FSUID == inode.Uid),
            useCurrentTimeShortcut, atimeNsec ?? 0, mtimeNsec ?? 0);
        if (decision == 1)
            return DacPolicy.CheckPathAccess(process!, inode, AccessMode.MayWrite, true);
        return decision;
#else
        if (process == null)
            return 0;

        var inode = loc.Dentry!.Inode!;
        var isOwnerOrRoot = process.FSUID == 0 || process.FSUID == inode.Uid;
        if (isOwnerOrRoot)
            return 0;

        var isSetToCurrentTime = useCurrentTimeShortcut ||
                                 (atimeNsec == UtimeNow && mtimeNsec == UtimeNow);
        if (isSetToCurrentTime)
            return DacPolicy.CheckPathAccess(process, inode, AccessMode.MayWrite, true);

        return -(int)Errno.EPERM;
#endif
    }

    private async ValueTask<int> SysFchownAt(Engine engine, uint a1, ulong a2, uint a3, uint a4, uint a5, uint a6)
    {
        var dirfd = (int)a1;
        var pathErr = ReadPathArgumentBytes(a2, out var path);
        if (pathErr != 0) return pathErr;
        using var pathLease = path;
        var flags = a5;
        if ((flags & ~LinuxConstants.AT_SYMLINK_NOFOLLOW) != 0) return -(int)Errno.EINVAL;
        PathLocation startLoc = default;
        if (dirfd != -100 && !path.IsAbsolute)
        {
            var fdir = GetFD(dirfd);
            if (fdir == null) return -(int)Errno.EBADF;
            startLoc = fdir.LivePath;
        }

        var followLink = (flags & LinuxConstants.AT_SYMLINK_NOFOLLOW) == 0;
        var lookup = PathWalker.PathWalkState(
            path.UnsafeBuffer,
            path.Length,
            startLoc.IsValid ? startLoc : CurrentWorkingDirectory,
            followLink ? LookupFlags.FollowSymlink : LookupFlags.None);
        if (lookup.HasError) return lookup.ErrorCode;
        var loc = lookup.Path;
        if (!loc.IsValid || loc.Dentry!.Inode == null) return -(int)Errno.ENOENT;

        var uid = (int)a3;
        var gid = (int)a4;
        var task = engine.Owner as FiberTask;
        if (task == null) return -(int)Errno.EPERM;
        RefreshHostfsProjectionForCaller(this, loc.Dentry.Inode);
        var allowed = DacPolicy.CanChown(task.Process, loc.Dentry.Inode, uid, gid);
        if (allowed != 0) return allowed;
        if (loc.Dentry.Inode is FuseInode fuse)
        {
            if (loc.Mount?.IsReadOnly == true) return -(int)Errno.EROFS;
            return await fuse.SetOwnershipAsync(task, uid, gid);
        }
        var rc = ApplyOwnershipChange(loc.Dentry.Inode, uid, gid);
        if (rc == 0) RaiseAttrib(loc);
        return rc;
    }

    private async ValueTask<int> SysFchmodAt(Engine engine, uint a1, ulong a2, uint a3, uint a4, uint a5, uint a6)
    {
        var dirfd = (int)a1;
        var pathErr = ReadPathArgumentBytes(a2, out var path);
        if (pathErr != 0) return pathErr;
        using var pathLease = path;
        var flags = a4;
        if ((flags & ~LinuxConstants.AT_SYMLINK_NOFOLLOW) != 0) return -(int)Errno.EINVAL;
        PathLocation startLoc = default;
        if (dirfd != -100 && !path.IsAbsolute)
        {
            var fdir = GetFD(dirfd);
            if (fdir == null) return -(int)Errno.EBADF;
            startLoc = fdir.LivePath;
        }

        var followLink = (flags & LinuxConstants.AT_SYMLINK_NOFOLLOW) == 0;
        var lookup = PathWalker.PathWalkState(
            path.UnsafeBuffer,
            path.Length,
            startLoc.IsValid ? startLoc : CurrentWorkingDirectory,
            followLink ? LookupFlags.FollowSymlink : LookupFlags.None);
        if (lookup.HasError) return lookup.ErrorCode;
        var loc = lookup.Path;
        if (!loc.IsValid || loc.Dentry!.Inode == null) return -(int)Errno.ENOENT;

        var mode = a3;
        var task = engine.Owner as FiberTask;
        if (task == null) return -(int)Errno.EPERM;
        RefreshHostfsProjectionForCaller(this, loc.Dentry.Inode);
        var allowed = DacPolicy.CanChmod(task.Process, loc.Dentry.Inode);
        if (allowed != 0) return allowed;
        if (loc.Dentry.Inode is FuseInode fuse)
        {
            if (loc.Mount?.IsReadOnly == true) return -(int)Errno.EROFS;
            return await fuse.SetModeAsync(task, DacPolicy.NormalizeChmodMode(task.Process, fuse, (int)mode));
        }
        var rc = ApplyModeChange(loc.Dentry.Inode, (int)mode, task.Process);
        if (rc == 0) RaiseAttrib(loc);
        return rc;
    }

    private async ValueTask<int> SysFaccessAt(Engine engine, uint a1, ulong a2, uint a3, uint a4, uint a5, uint a6)
    {
        var dirfd = (int)a1;
        var pathErr = ReadPathArgumentBytes(a2, out var path);
        if (pathErr != 0) return pathErr;
        using var pathLease = path;
        PathLocation startLoc = default;
        if (dirfd != -100 && !path.IsAbsolute)
        {
            var fdir = GetFD(dirfd);
            if (fdir == null) return -(int)Errno.EBADF;
            startLoc = fdir.LivePath;
        }

        const uint AT_EACCESS = 0x200;
        var knownFlags = AT_EACCESS | LinuxConstants.AT_SYMLINK_NOFOLLOW;
        if ((a4 & ~knownFlags) != 0) return -(int)Errno.EINVAL;
        var followLink = (a4 & LinuxConstants.AT_SYMLINK_NOFOLLOW) == 0;
        var lookup = PathWalker.PathWalkState(
            path.UnsafeBuffer,
            path.Length,
            startLoc.IsValid ? startLoc : CurrentWorkingDirectory,
            followLink ? LookupFlags.FollowSymlink : LookupFlags.None);
        if (lookup.HasError) return lookup.ErrorCode;
        var loc = lookup.Path;
        if (!loc.IsValid || loc.Dentry!.Inode == null) return -(int)Errno.ENOENT;

        var mode = (int)a3;
        if ((mode & ~7) != 0) return -(int)Errno.EINVAL;
        if (mode == 0) return 0; // F_OK

        var task = engine.Owner as FiberTask;
        if (task == null) return -(int)Errno.EPERM;
        RefreshHostfsProjectionForCaller(this, loc.Dentry.Inode);

        var req = AccessMode.None;
        if ((mode & 4) != 0) req |= AccessMode.MayRead;
        if ((mode & 2) != 0) req |= AccessMode.MayWrite;
        if ((mode & 1) != 0) req |= AccessMode.MayExec;
        var useEffectiveIds = (a4 & AT_EACCESS) != 0;
        return DacPolicy.CheckPathAccess(task.Process, loc.Dentry.Inode, req, useEffectiveIds);
    }

    private async ValueTask<int> SysFaccessAt2(Engine engine, uint a1, ulong a2, uint a3, uint a4, uint a5,
        uint a6)
    {
        return await SysFaccessAt(engine, a1, a2, a3, a4, a5, a6);
    }

    private async ValueTask<int> SysFchmodAt2(Engine engine, uint a1, ulong a2, uint a3, uint a4, uint a5,
        uint a6)
    {
        // Support the Linux fchmodat2 flag subset currently exercised by tar.
        if ((a4 & ~LinuxConstants.AT_SYMLINK_NOFOLLOW) != 0) return -(int)Errno.EINVAL;
        return await SysFchmodAt(engine, a1, a2, a3, a4, a5, a6);
    }

    private async ValueTask<int> SysRename(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
        var oldPathErr = ReadPathArgumentBytes(a1, out var oldPath);
        if (oldPathErr != 0) return oldPathErr;
        using var oldPathLease = oldPath;
        var newPathErr = ReadPathArgumentBytes(a2, out var newPath);
        if (newPathErr != 0) return newPathErr;
        using var newPathLease = newPath;

        return await ImplRename(this, -100, oldPath, -100, newPath, 0);
    }

    private async ValueTask<int> SysRenameAt(Engine engine, uint a1, ulong a2, uint a3, ulong a4, uint a5, uint a6)
    {
        var oldPathErr = ReadPathArgumentBytes(a2, out var oldPath);
        if (oldPathErr != 0) return oldPathErr;
        using var oldPathLease = oldPath;
        var newPathErr = ReadPathArgumentBytes(a4, out var newPath);
        if (newPathErr != 0) return newPathErr;
        using var newPathLease = newPath;
        LogRenameAt(oldPath.Span, (int)a1, newPath.Span, (int)a3);
        return await ImplRename(this, (int)a1, oldPath, (int)a3, newPath, 0);
    }

    private async ValueTask<int> SysRenameAt2(Engine engine, uint a1, ulong a2, uint a3, ulong a4, uint a5, uint a6)
    {
        var oldPathErr = ReadPathArgumentBytes(a2, out var oldPath);
        if (oldPathErr != 0) return oldPathErr;
        using var oldPathLease = oldPath;
        var newPathErr = ReadPathArgumentBytes(a4, out var newPath);
        if (newPathErr != 0) return newPathErr;
        using var newPathLease = newPath;
        LogRenameAt2(oldPath.Span, (int)a1, newPath.Span, (int)a3, a5);
        return await ImplRename(this, (int)a1, oldPath, (int)a3, newPath, a5);
    }

    private static async ValueTask<int> ImplRename(SyscallManager sm, int oldDirFd, RentedUserBytes oldPath, int newDirFd,
        RentedUserBytes newPath,
        uint flags)
    {
        // TODO: add full renameat2 semantics for RENAME_EXCHANGE and RENAME_WHITEOUT.
#if FIBER_NATIVE_KERNEL
        var flagsError = NativeNameiPolicy.RenameFlags(flags);
        if (flagsError != 0) return flagsError;
#else
        var supportedFlags = LinuxConstants.RENAME_NOREPLACE | LinuxConstants.RENAME_EXCHANGE;
        if ((flags & ~supportedFlags) != 0)
            return -(int)Errno.EINVAL;
        if ((flags & LinuxConstants.RENAME_NOREPLACE) != 0 && (flags & LinuxConstants.RENAME_EXCHANGE) != 0)
            return -(int)Errno.EINVAL;
#endif

        PathLocation? oldStart = null;
        if (oldDirFd != -100 && !oldPath.IsAbsolute)
        {
            var f = sm.GetFD(oldDirFd);
#if FIBER_NATIVE_KERNEL
            var fdPolicy = NativeNameiPolicy.DirFd(oldDirFd, oldPath.IsAbsolute, f != null, true, false);
            if (fdPolicy < 0) return fdPolicy;
#else
            if (f == null) return -(int)Errno.EBADF;
#endif
            oldStart = f!.LivePath;
        }

        PathLocation? newStart = null;
        if (newDirFd != -100 && !newPath.IsAbsolute)
        {
            var f = sm.GetFD(newDirFd);
#if FIBER_NATIVE_KERNEL
            var fdPolicy = NativeNameiPolicy.DirFd(newDirFd, newPath.IsAbsolute, f != null, true, false);
            if (fdPolicy < 0) return fdPolicy;
#else
            if (f == null) return -(int)Errno.EBADF;
#endif
            newStart = f!.LivePath;
        }

        var (oldParentLoc, oldName, oldErr) = sm.PathWalker.PathWalkForCreate(oldPath.UnsafeBuffer, oldPath.Length, oldStart);
        if (oldErr != 0)
        {
            LogRenamePathWalkFailure("oldPath", oldErr);
            return oldErr;
        }

        var (newParentLoc, newName, newErr) = sm.PathWalker.PathWalkForCreate(newPath.UnsafeBuffer, newPath.Length, newStart);
        if (newErr != 0)
        {
            LogRenamePathWalkFailure("newPath", newErr);
            return newErr;
        }

        if (oldName.IsDotOrDotDot || newName.IsDotOrDotDot)
            return -(int)Errno.EINVAL;

        var oldLoc = oldStart.HasValue
            ? sm.PathWalker.PathWalk(oldPath.UnsafeBuffer, oldPath.Length, oldStart.Value, LookupFlags.None)
            : sm.PathWalker.PathWalk(oldPath.UnsafeBuffer, oldPath.Length, LookupFlags.None);
        if (!oldLoc.IsValid || oldLoc.Dentry?.Inode == null)
            return -(int)Errno.ENOENT;

#if FIBER_NATIVE_KERNEL
        var topologyError = NativeNameiPolicy.RenameTopology(ReferenceEquals(oldParentLoc.Mount, newParentLoc.Mount),
            oldParentLoc.Mount?.IsReadOnly == true || newParentLoc.Mount?.IsReadOnly == true,
            ReferenceEquals(oldParentLoc.Mount, oldLoc.Mount));
        if (topologyError != 0) return topologyError;
#else
        if (!ReferenceEquals(oldParentLoc.Mount, newParentLoc.Mount))
            return -(int)Errno.EXDEV;
        if ((oldParentLoc.Mount != null && oldParentLoc.Mount.IsReadOnly) ||
            (newParentLoc.Mount != null && newParentLoc.Mount.IsReadOnly))
            return -(int)Errno.EROFS;
        if (!ReferenceEquals(oldParentLoc.Mount, oldLoc.Mount))
            return -(int)Errno.EBUSY;
#endif

        var targetLoc = newStart.HasValue
            ? sm.PathWalker.PathWalk(newPath.UnsafeBuffer, newPath.Length, newStart.Value, LookupFlags.None)
            : sm.PathWalker.PathWalk(newPath.UnsafeBuffer, newPath.Length, LookupFlags.None);
        var targetExists = targetLoc.IsValid && targetLoc.Dentry?.Inode != null;
        var replacedTargetInode = targetExists ? targetLoc.Dentry!.Inode : null;
        var replacedTargetDentry = targetExists ? targetLoc.Dentry : null;
        var movedInode = oldLoc.Dentry!.Inode;
        var moveCookie = InotifyEvents.NextCookie();
#if FIBER_NATIVE_KERNEL
        var targetPolicy = NativeNameiPolicy.RenameTarget(targetExists, ReferenceEquals(newParentLoc.Mount, targetLoc.Mount),
            ReferenceEquals(oldLoc.Mount, targetLoc.Mount) &&
            (ReferenceEquals(oldLoc.Dentry, targetLoc.Dentry) || ReferenceEquals(oldLoc.Dentry!.Inode, targetLoc.Dentry?.Inode)));
        if (targetPolicy < 0) return targetPolicy;
        if (targetPolicy > 0) return 0;
#else
        if (targetExists && !ReferenceEquals(newParentLoc.Mount, targetLoc.Mount))
            return -(int)Errno.EBUSY;
        if (targetExists &&
            ReferenceEquals(oldLoc.Mount, targetLoc.Mount) &&
            (ReferenceEquals(oldLoc.Dentry, targetLoc.Dentry) ||
             ReferenceEquals(oldLoc.Dentry!.Inode, targetLoc.Dentry!.Inode)))
            return 0;
#endif

        var sourceInode = oldLoc.Dentry!.Inode!;
        var sourceIsDirectory = sourceInode.Type == InodeType.Directory;
        var movedAcrossParents = !ReferenceEquals(oldParentLoc.Dentry!.Inode, newParentLoc.Dentry!.Inode);
#if FIBER_NATIVE_KERNEL
        var descendantError = NativeNameiPolicy.RenameDescendant(sourceIsDirectory,
            sourceIsDirectory && IsRenameTargetWithinSource(sourceInode, newParentLoc.Dentry));
        if (descendantError != 0) return descendantError;
#else
        if (sourceIsDirectory && IsRenameTargetWithinSource(sourceInode, newParentLoc.Dentry))
            return -(int)Errno.EINVAL;
#endif

        if (sm.CurrentTask?.Process != null)
        {
            var stickyRc =
                DacPolicy.CanRemoveOrRenameEntry(sm.CurrentTask.Process, oldParentLoc.Dentry!.Inode!,
                    sourceInode);
            if (stickyRc != 0) return stickyRc;
            if (targetExists)
            {
                stickyRc = DacPolicy.CanRemoveOrRenameEntry(sm.CurrentTask.Process, newParentLoc.Dentry!.Inode!,
                    targetLoc.Dentry!.Inode!);
                if (stickyRc != 0) return stickyRc;
            }

            const int S_ISVTX = 0x200;
            if (sourceIsDirectory &&
                movedAcrossParents &&
                (oldParentLoc.Dentry.Inode!.Mode & S_ISVTX) != 0 &&
                sm.CurrentTask.Process.FSUID != 0 &&
                sm.CurrentTask.Process.FSUID != sourceInode.Uid)
                return -(int)Errno.EPERM;
        }

#if FIBER_NATIVE_KERNEL
        var replaceError = NativeNameiPolicy.RenameNoReplace(flags, targetExists);
        if (replaceError != 0) return replaceError;
#else
        if ((flags & LinuxConstants.RENAME_NOREPLACE) != 0)
            if (targetExists)
                return -(int)Errno.EEXIST;
#endif

#if FIBER_NATIVE_KERNEL
        var reservationTask = oldParentLoc.Dentry?.Inode is FuseInode ? sm.CurrentTask : null;
        using var rename = NativeNameReservations.Track(reservationTask, oldLoc.Dentry.TryReserveRename(replacedTargetDentry));
        if (rename == null) return -(int)Errno.EBUSY;
        using var destinationReservation = NativeNameReservations.Reserve(newParentLoc.Dentry!, newName, reservationTask);
        if (destinationReservation == null) return -(int)Errno.EBUSY;
#endif
        if (oldParentLoc.Dentry?.Inode is FuseInode fuseDir && sm.CurrentTask is FiberTask fuseTask)
        {
            if (newParentLoc.Dentry?.Inode is not FuseInode newFuse) return -(int)Errno.EXDEV;
            return await fuseDir.RenameAsync(fuseTask, oldName, newFuse, newName, flags);
        }

        if ((flags & LinuxConstants.RENAME_EXCHANGE) != 0)
        {
            if (!targetExists)
                return -(int)Errno.ENOENT;

            var tempName = FsName.FromString($".rename-exchange-{Guid.NewGuid():N}");

#if FIBER_NATIVE_KERNEL
            var rc = ExecuteNativeRenameExchange(oldParentLoc.Dentry!.Inode!, newParentLoc.Dentry!.Inode!, oldName, newName, tempName);
            if (rc < 0) return rc;
#else
            var rc = oldParentLoc.Dentry!.Inode!.Rename(oldName.Bytes, oldParentLoc.Dentry.Inode, tempName.Bytes);
            if (rc < 0)
                return rc;

            rc = newParentLoc.Dentry!.Inode!.Rename(newName.Bytes, oldParentLoc.Dentry.Inode!, oldName.Bytes);
            if (rc < 0)
            {
                _ = oldParentLoc.Dentry.Inode!.Rename(tempName.Bytes, oldParentLoc.Dentry.Inode, oldName.Bytes);
                return rc;
            }

            rc = oldParentLoc.Dentry.Inode!.Rename(tempName.Bytes, newParentLoc.Dentry.Inode!, newName.Bytes);
            if (rc < 0)
            {
                _ = oldParentLoc.Dentry.Inode!.Rename(oldName.Bytes, newParentLoc.Dentry.Inode!, newName.Bytes);
                _ = oldParentLoc.Dentry.Inode!.Rename(tempName.Bytes, oldParentLoc.Dentry.Inode, oldName.Bytes);
                return rc;
            }

#endif

            foreach (var pDentry in oldParentLoc.Dentry.Inode!.Dentries.ToList())
            {
                _ = pDentry.TryUncacheChild(oldName.Bytes, "SysRename.exchange.cleanup-old", out _);
                _ = pDentry.TryUncacheChild(tempName.Bytes, "SysRename.exchange.cleanup-temp", out _);
            }

            foreach (var pDentry in newParentLoc.Dentry!.Inode!.Dentries.ToList())
                _ = pDentry.TryUncacheChild(newName.Bytes, "SysRename.exchange.cleanup-new", out _);

            if (!ReferenceEquals(oldParentLoc.Dentry.Inode, newParentLoc.Dentry.Inode))
            {
                foreach (var pDentry in oldParentLoc.Dentry.Inode.Dentries.ToList())
                    _ = pDentry.TryUncacheChild(newName.Bytes, "SysRename.exchange.cleanup-old-new", out _);
                foreach (var pDentry in newParentLoc.Dentry.Inode.Dentries.ToList())
                    _ = pDentry.TryUncacheChild(oldName.Bytes, "SysRename.exchange.cleanup-new-old", out _);
            }

            // Both names exchange their inodes: two independent move pairs. The source
            // inode moves old-name -> new-name and the target inode new-name -> old-name.
            var sourceIsDir = sourceInode.Type == InodeType.Directory;
            var targetIsDir = replacedTargetInode!.Type == InodeType.Directory;
            var firstCookie = InotifyEvents.NextCookie();
            var secondCookie = InotifyEvents.NextCookie();
            var sourceMask = sourceIsDir ? LinuxConstants.IN_ISDIR : 0;
            var targetMask = targetIsDir ? LinuxConstants.IN_ISDIR : 0;

            InotifyEvents.Raise(oldParentLoc.Dentry.Inode, LinuxConstants.IN_MOVED_FROM | sourceMask,
                oldName.Bytes, firstCookie);
            InotifyEvents.Raise(newParentLoc.Dentry.Inode, LinuxConstants.IN_MOVED_TO | sourceMask,
                newName.Bytes, firstCookie);
            InotifyEvents.Raise(newParentLoc.Dentry.Inode, LinuxConstants.IN_MOVED_FROM | targetMask,
                newName.Bytes, secondCookie);
            InotifyEvents.Raise(oldParentLoc.Dentry.Inode, LinuxConstants.IN_MOVED_TO | targetMask,
                oldName.Bytes, secondCookie);

            InotifyEvents.Raise(sourceInode, LinuxConstants.IN_MOVE_SELF);
            InotifyEvents.Raise(replacedTargetInode, LinuxConstants.IN_MOVE_SELF);

            return 0;
        }

        var runtime = replacedTargetInode?.SuperBlock?.MemoryContext?.Inotify;
        using var suppress = replacedTargetInode != null && runtime != null
            ? runtime.SuspendFinalization(replacedTargetInode) : default;
        var renameRc = oldParentLoc.Dentry!.Inode!.Rename(oldName.Bytes, newParentLoc.Dentry!.Inode!, newName.Bytes);
        if (renameRc < 0)
            return renameRc;

        var movedMask = sourceIsDirectory ? LinuxConstants.IN_MOVED_FROM | LinuxConstants.IN_ISDIR
            : LinuxConstants.IN_MOVED_FROM;
        var movedToMask = sourceIsDirectory ? LinuxConstants.IN_MOVED_TO | LinuxConstants.IN_ISDIR
            : LinuxConstants.IN_MOVED_TO;
        InotifyEvents.Raise(oldParentLoc.Dentry.Inode, movedMask, oldName.Bytes, moveCookie);
        InotifyEvents.Raise(newParentLoc.Dentry.Inode, movedToMask, newName.Bytes, moveCookie);
        if (movedInode != null)
            InotifyEvents.Raise(movedInode, LinuxConstants.IN_MOVE_SELF);

        // Rename-overwrite drops one of the target's links. The replaced inode reports
        // IN_ATTRIB now; DELETE_SELF/IN_IGNORED waits for the last open/mmap reference.
        if (replacedTargetInode != null)
        {
            InotifyEvents.Raise(replacedTargetInode, LinuxConstants.IN_ATTRIB);
            if (replacedTargetInode.GetLinkCountForStat() == 0)
                InotifyEvents.MarkUnlinked(replacedTargetInode);
        }
        replacedTargetDentry?.MarkUnlinkedFromNamespace();

        // Update the VFS wrapper dentry cache across all views of the parent inodes.
        // This is critical because multiple Dentries might exist for the same Inode
        // (e.g., due to different path resolutions or OverlayFS wrapping).
        var oldParentInode = oldParentLoc.Dentry?.Inode;
        var newParentInode = newParentLoc.Dentry?.Inode;

        if (oldParentInode != null)
            foreach (var pDentry in oldParentInode.Dentries.ToList())
                _ = pDentry.TryUncacheChild(oldName.Bytes, "SysRename.cleanup-old", out _);

        if (newParentInode != null)
            foreach (var pDentry in newParentInode.Dentries.ToList())
                // Clean up only the pre-existing target dentry that got replaced.
                // Do not tear down the freshly moved source dentry.
                if (replacedTargetInode != null &&
                    pDentry.TryGetCachedChild(newName.Bytes, out var victimDentry) &&
                    ReferenceEquals(victimDentry.Inode, replacedTargetInode))
                {
                    if (victimDentry.Inode != null) victimDentry.UnbindInode("SysRename.cleanup-replaced-target");

                    _ = pDentry.TryUncacheChild(newName.Bytes, "SysRename.cleanup-replaced-target", out _);
                }

        // Note: We don't necessarily need to move the dentry object here; 
        // the next Lookup will create a fresh Dentry pointing to the correct Inode.
        // This ensures maximum correctness across all possible "views" of the FS.

        // dnotify: DN_RENAME applies only when old and new parents match.
        if (ReferenceEquals(oldParentInode, newParentInode))
            oldParentInode?.NotifyDnotifyWatchers(0x10); // DN_RENAME

        return 0;
    }

#if FIBER_NATIVE_KERNEL
    private static int ExecuteNativeRenameExchange(Inode oldParent, Inode newParent, FsName oldName, FsName newName, FsName temporary)
    {
        using var exchange = new NativeRenameExchange();
        var result = 0;
        while (true)
        {
            var action = exchange.Next(result);
            if (action <= 0) return action;
            result = action switch
            {
                1 => oldParent.Rename(oldName.Bytes, oldParent, temporary.Bytes),
                2 => newParent.Rename(newName.Bytes, oldParent, oldName.Bytes),
                3 => oldParent.Rename(temporary.Bytes, newParent, newName.Bytes),
                4 or 6 => oldParent.Rename(temporary.Bytes, oldParent, oldName.Bytes),
                5 => oldParent.Rename(oldName.Bytes, newParent, newName.Bytes),
                _ => -(int)Errno.EINVAL
            };
        }
    }
#endif

    private static bool IsRenameTargetWithinSource(Inode sourceInode, Dentry targetParent)
    {
        for (var current = targetParent; current != null; current = current.Parent)
        {
            if (ReferenceEquals(current.Inode, sourceInode))
                return true;
            if (ReferenceEquals(current.Parent, current))
                break;
        }

        return false;
    }

    private async ValueTask<int> SysStat(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
        var pathErr = ReadPathArgumentBytes(a1, out var path);
        if (pathErr != 0) return pathErr;
        using var pathLease = path;
        var lookup = PathWalker.PathWalkState(path.UnsafeBuffer, path.Length, null, LookupFlags.FollowSymlink);
        if (lookup.HasError) return lookup.ErrorCode;
        var loc = lookup.Path;
        if (!loc.IsValid || loc.Dentry!.Inode == null) return -(int)Errno.ENOENT;

        RefreshHostfsProjectionForCaller(this, loc.Dentry.Inode);
        WriteStat(engine, a2, loc.Dentry.Inode);
        return 0;
    }

    private async ValueTask<int> SysLstat(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
        var pathErr = ReadPathArgumentBytes(a1, out var path);
        if (pathErr != 0) return pathErr;
        using var pathLease = path;
        var lookup = PathWalker.PathWalkState(path.UnsafeBuffer, path.Length, null, LookupFlags.None);
        if (lookup.HasError) return lookup.ErrorCode;
        var loc = lookup.Path;
        if (!loc.IsValid || loc.Dentry!.Inode == null) return -(int)Errno.ENOENT;

        RefreshHostfsProjectionForCaller(this, loc.Dentry.Inode);
        WriteStat(engine, a2, loc.Dentry.Inode);
        return 0;
    }

    private async ValueTask<int> SysFstat(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
        var fd = (int)a1;
        var f = GetFD(fd);
        if (f == null || f.OpenedInode == null) return -(int)Errno.EBADF;

        if (f.OpenedInode is FuseInode fuse && engine.Owner is FiberTask task)
        {
            var rc = await fuse.Refresh(task, f);
            if (rc != 0) return rc;
        }

        RefreshHostfsProjectionForCaller(this, f.OpenedInode);
        WriteStat(engine, a2, f.OpenedInode);
        return 0;
    }

    private async ValueTask<int> StatxEmptyPathAsync(Engine engine, int dirfd, uint mask, ulong statxAddr)
    {
        if (dirfd == unchecked((int)LinuxConstants.AT_FDCWD))
        {
            var cwdInode = CurrentWorkingDirectory.Dentry!.Inode!;
            if (cwdInode is FuseInode cwdFuse && engine.Owner is FiberTask cwdTask)
            {
                var rc = await cwdFuse.Refresh(cwdTask);
                if (rc != 0) return rc;
            }

            RefreshHostfsProjectionForCaller(this, cwdInode);
            if (!WriteStatx(engine, statxAddr, cwdInode, mask, CurrentWorkingDirectory.Mount))
                return -(int)Errno.EFAULT;

            return 0;
        }

        var f = GetFD(dirfd);
        if (f == null || f.OpenedInode == null) return -(int)Errno.EBADF;
        if (f.OpenedInode is FuseInode fuse && engine.Owner is FiberTask task)
        {
            var rc = await fuse.Refresh(task, f);
            if (rc != 0) return rc;
        }

        RefreshHostfsProjectionForCaller(this, f.OpenedInode);
        if (!WriteStatx(engine, statxAddr, f.OpenedInode, mask, f.Mount))
            return -(int)Errno.EFAULT;

        return 0;
    }

    private async ValueTask<int> SysStatx(Engine engine, uint a1, ulong a2, uint a3, uint a4, ulong a5, uint a6)
    {
        var dirfd = (int)a1;
        var flags = a3;
        var mask = a4;
        var statxAddr = a5;

        var knownFlags = LinuxConstants.AT_EMPTY_PATH |
                         LinuxConstants.AT_SYMLINK_NOFOLLOW |
                         LinuxConstants.AT_NO_AUTOMOUNT |
                         LinuxConstants.AT_STATX_SYNC_TYPE;
        if ((flags & ~knownFlags) != 0) return -(int)Errno.EINVAL;
        if ((mask & 0x80000000u) != 0) return -(int)Errno.EINVAL;

        var syncFlags = flags & LinuxConstants.AT_STATX_SYNC_TYPE;
        if (syncFlags != LinuxConstants.AT_STATX_SYNC_AS_STAT &&
            syncFlags != LinuxConstants.AT_STATX_FORCE_SYNC &&
            syncFlags != LinuxConstants.AT_STATX_DONT_SYNC)
            return -(int)Errno.EINVAL;

        if (a2 == 0)
        {
            if ((flags & LinuxConstants.AT_EMPTY_PATH) == 0)
                return -(int)Errno.EFAULT;
            return await StatxEmptyPathAsync(engine, dirfd, mask, statxAddr);
        }

        var pathErr = ReadPathArgumentBytes(a2, out var path, allowEmpty: true);
        if (pathErr != 0) return pathErr;
        using var pathLease = path;

        if (path.IsEmpty && (flags & LinuxConstants.AT_EMPTY_PATH) != 0)
            return await StatxEmptyPathAsync(engine, dirfd, mask, statxAddr);

        if (path.IsEmpty)
            return -(int)Errno.ENOENT;

        PathLocation startLoc = default;
        if (dirfd != unchecked((int)LinuxConstants.AT_FDCWD) && !path.IsAbsolute)
        {
            var fdir = GetFD(dirfd);
            if (fdir == null) return -(int)Errno.EBADF;
            if (fdir.OpenedInode?.Type != InodeType.Directory)
                return -(int)Errno.ENOTDIR;
            startLoc = fdir.LivePath;
        }

        var followLink = (flags & LinuxConstants.AT_SYMLINK_NOFOLLOW) == 0;
        var lookup = PathWalker.PathWalkState(
            path.UnsafeBuffer,
            path.Length,
            startLoc.IsValid ? startLoc : CurrentWorkingDirectory,
            followLink ? LookupFlags.FollowSymlink : LookupFlags.None);
        if (lookup.HasError) return lookup.ErrorCode;
        var loc = lookup.Path;
        if (!loc.IsValid || loc.Dentry!.Inode == null) return -(int)Errno.ENOENT;

        RefreshHostfsProjectionForCaller(this, loc.Dentry.Inode);

        // We don't model automount transitions or remote-filesystem sync policy yet.
        // Linux treats these as lookup/stat hints, so accept them and use local cached state.

        if (!WriteStatx(engine, statxAddr, loc.Dentry.Inode, mask, loc.Mount))
            return -(int)Errno.EFAULT;

        return 0;
    }

    private async ValueTask<int> SysChmod(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
        var pathErr = ReadPathArgumentBytes(a1, out var path);
        if (pathErr != 0) return pathErr;
        using var pathLease = path;
        var mode = a2;

        var lookup = PathWalker.PathWalkState(path.UnsafeBuffer, path.Length, null, LookupFlags.FollowSymlink);
        if (lookup.HasError) return lookup.ErrorCode;
        var loc = lookup.Path;
        if (!loc.IsValid || loc.Dentry!.Inode == null) return -(int)Errno.ENOENT;

        RefreshHostfsProjectionForCaller(this, loc.Dentry.Inode);
        var t = engine.Owner as FiberTask;
        if (t == null) return -(int)Errno.EPERM;
        var allowed = DacPolicy.CanChmod(t.Process, loc.Dentry.Inode);
        if (allowed != 0) return allowed;

        if (loc.Dentry.Inode is FuseInode fuse)
        {
            if (loc.Mount?.IsReadOnly == true) return -(int)Errno.EROFS;
            return await fuse.SetModeAsync(t, DacPolicy.NormalizeChmodMode(t.Process, fuse, (int)mode));
        }
        var chmodRc = ApplyModeChange(loc.Dentry.Inode, (int)mode, t.Process);
        if (chmodRc == 0)
        {
            loc.Dentry.Inode.NotifyDnotifyWatchers(0x20); // DN_ATTRIB
            loc.Dentry.Parent?.Inode?.NotifyDnotifyWatchers(0x20);
            RaiseAttrib(loc);
        }
        return chmodRc;
    }

    private async ValueTask<int> SysFchmod(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
        var fd = (int)a1;
        var mode = a2;

        var f = GetIoFD(fd);
        if (f == null || f.OpenedInode == null) return -9; // EBADF

        RefreshHostfsProjectionForCaller(this, f.OpenedInode);
        var t = engine.Owner as FiberTask;
        if (t == null) return -(int)Errno.EPERM;
        var allowed = DacPolicy.CanChmod(t.Process, f.OpenedInode);
        if (allowed != 0) return allowed;

        if (f.OpenedInode is FuseInode fuse)
        {
            if (f.Mount?.IsReadOnly == true) return -(int)Errno.EROFS;
            return await fuse.SetModeAsync(t, DacPolicy.NormalizeChmodMode(t.Process, fuse, (int)mode), f);
        }
        var fchmodRc = ApplyModeChange(f.OpenedInode, (int)mode, t.Process);
        if (fchmodRc == 0)
        {
            f.OpenedInode.NotifyDnotifyWatchers(0x20); // DN_ATTRIB
            f.Dentry.Parent?.Inode?.NotifyDnotifyWatchers(0x20);
            RaiseAttrib(f);
        }
        return fchmodRc;
    }

    private async ValueTask<int> SysChown(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
        var pathErr = ReadPathArgumentBytes(a1, out var path);
        if (pathErr != 0) return pathErr;
        using var pathLease = path;
        var uid = (int)a2;
        var gid = (int)a3;

        var lookup = PathWalker.PathWalkState(path.UnsafeBuffer, path.Length, null, LookupFlags.FollowSymlink);
        if (lookup.HasError) return lookup.ErrorCode;
        var loc = lookup.Path;
        if (!loc.IsValid || loc.Dentry!.Inode == null) return -(int)Errno.ENOENT;

        RefreshHostfsProjectionForCaller(this, loc.Dentry.Inode);
        var t = engine.Owner as FiberTask;
        if (t == null) return -(int)Errno.EPERM;
        var allowed = DacPolicy.CanChown(t.Process, loc.Dentry.Inode, uid, gid);
        if (allowed != 0) return allowed;
        if (loc.Dentry.Inode is FuseInode fuse)
        {
            if (loc.Mount?.IsReadOnly == true) return -(int)Errno.EROFS;
            return await fuse.SetOwnershipAsync(t, uid, gid);
        }
        var rc = ApplyOwnershipChange(loc.Dentry.Inode, uid, gid);
        if (rc == 0) RaiseAttrib(loc);
        return rc;
    }

    private async ValueTask<int> SysFchown(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
        var fd = (int)a1;
        var uid = (int)a2;
        var gid = (int)a3;

        var f = GetIoFD(fd);
        if (f == null || f.OpenedInode == null) return -9; // EBADF

        RefreshHostfsProjectionForCaller(this, f.OpenedInode);
        var t = engine.Owner as FiberTask;
        if (t == null) return -(int)Errno.EPERM;
        var allowed = DacPolicy.CanChown(t.Process, f.OpenedInode, uid, gid);
        if (allowed != 0) return allowed;
        if (f.OpenedInode is FuseInode fuse)
        {
            if (f.Mount?.IsReadOnly == true) return -(int)Errno.EROFS;
            return await fuse.SetOwnershipAsync(t, uid, gid, f);
        }
        var rc = ApplyOwnershipChange(f.OpenedInode, uid, gid);
        if (rc == 0) RaiseAttrib(f);
        return rc;
    }

    private async ValueTask<int> SysLchown(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
        var pathErr = ReadPathArgumentBytes(a1, out var path);
        if (pathErr != 0) return pathErr;
        using var pathLease = path;
        var uid = (int)a2;
        var gid = (int)a3;

        var lookup = PathWalker.PathWalkState(path.UnsafeBuffer, path.Length, null, LookupFlags.None);
        if (lookup.HasError) return lookup.ErrorCode;
        var loc = lookup.Path;
        if (!loc.IsValid || loc.Dentry!.Inode == null) return -(int)Errno.ENOENT;

        RefreshHostfsProjectionForCaller(this, loc.Dentry.Inode);
        var t = engine.Owner as FiberTask;
        if (t == null) return -(int)Errno.EPERM;
        var allowed = DacPolicy.CanChown(t.Process, loc.Dentry.Inode, uid, gid);
        if (allowed != 0) return allowed;
        if (loc.Dentry.Inode is FuseInode fuse)
        {
            if (loc.Mount?.IsReadOnly == true) return -(int)Errno.EROFS;
            return await fuse.SetOwnershipAsync(t, uid, gid);
        }
        var rc = ApplyOwnershipChange(loc.Dentry.Inode, uid, gid);
        if (rc == 0) RaiseAttrib(loc);
        return rc;
    }

    private async ValueTask<int> SysGetCwd(Engine engine, ulong a1, ulong a2, uint a3, uint a4, uint a5, uint a6)
    {
        var bufAddr = a1;
        var size = a2;

        var cwd = GetAbsolutePathBytes(CurrentWorkingDirectory);
        if ((ulong)cwd.Length + 1 > size) return -(int)Errno.ERANGE;

        var buf = new byte[cwd.Length + 1];
        cwd.CopyTo(buf, 0);
        if (!engine.CopyToUser(bufAddr, buf)) return -(int)Errno.EFAULT;
        return buf.Length;
    }

    private async ValueTask<int> SysSync(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
        SyncContainerPageCache();
        return 0;
    }

    private ValueTask<int> SysFsync(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
        if (!FileIoLease.TryAcquire(this, (int)a1, out var file, out var lease))
            return ValueTask.FromResult(-(int)Errno.EBADF);
        try
        {
            if (file!.IsPathOnly || file.OpenedInode is not { } inode) return ValueTask.FromResult(-(int)Errno.EBADF);
            if (inode.Type is InodeType.Fifo or InodeType.Socket) return ValueTask.FromResult(-(int)Errno.EINVAL);
            var task = engine.Owner as FiberTask;
            return lease.Complete(FsyncAsync(engine, file, inode, (int)a1, task), task);
        }
        finally { lease.Dispose(); }
    }

    private async ValueTask<int> FsyncAsync(Engine engine, LinuxFile file, Inode inode, int fd, FiberTask? task)
    {
        BlockingHostOperationDebug.Trace(
            $"SysFsync begin fd={fd} inode={inode.Ino} tid={task?.TID} thread={Environment.CurrentManagedThreadId}");
        ProcessAddressSpaceSync.SyncMappedFile(Mem, engine, file);
        var writebackRc = inode.WritePages(file, new WritePagesRequest(0, long.MaxValue,
            PageWritebackMode.WritebackOnly));
        BlockingHostOperationDebug.Trace(
            $"SysFsync after-writeback fd={fd} inode={inode.Ino} tid={task?.TID} rc={writebackRc}");
        if (writebackRc < 0 && writebackRc != -(int)Errno.EOPNOTSUPP && writebackRc != -(int)Errno.EROFS)
            return writebackRc;
        var durableRc = await inode.FlushWritebackToDurableAsync(file, task);
        BlockingHostOperationDebug.Trace(
            $"SysFsync after-durable fd={fd} inode={inode.Ino} tid={task?.TID} rc={durableRc}");
        if (durableRc < 0 && durableRc != -(int)Errno.EOPNOTSUPP && durableRc != -(int)Errno.EROFS)
            return durableRc;
        return 0;
    }

    private async ValueTask<int> SysFdatasync(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
        return await SysFsync(engine, a1, a2, a3, a4, a5, a6);
    }

    private async ValueTask<int> SysUnlink(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
        var pathErr = ReadPathArgumentBytes(a1, out var path);
        if (pathErr != 0) return pathErr;
        using var pathLease = path;

        var (parentLoc, name, err) = PathWalker.PathWalkForCreate(path.UnsafeBuffer, path.Length);
        if (err != 0) return err;

        var targetLookup = PathWalker.PathWalkState(path.UnsafeBuffer, path.Length, null, LookupFlags.None);
        if (targetLookup.HasError) return targetLookup.ErrorCode;
        var targetLoc = targetLookup.Path;
        if (!targetLoc.IsValid || targetLoc.Dentry!.Inode == null) return -(int)Errno.ENOENT;
#if FIBER_NATIVE_KERNEL
        var removalPolicy = NativeNameiPolicy.Remove(false, targetLoc.Dentry.Inode.Type == InodeType.Directory,
            ReferenceEquals(parentLoc.Mount, targetLoc.Mount), parentLoc.Mount?.IsReadOnly == true, false);
        if (removalPolicy != 0) return removalPolicy;
#else
        if (targetLoc.Dentry.Inode.Type == InodeType.Directory) return -(int)Errno.EISDIR;
        if (!ReferenceEquals(parentLoc.Mount, targetLoc.Mount)) return -(int)Errno.EBUSY;
        if (parentLoc.Mount != null && parentLoc.Mount.IsReadOnly) return -(int)Errno.EROFS;
#endif
        var removedFileInode = targetLoc.Dentry.Inode;
        var task = engine.Owner as FiberTask;
        if (task?.Process != null)
        {
            var stickyRc =
                DacPolicy.CanRemoveOrRenameEntry(task.Process, parentLoc.Dentry!.Inode!, targetLoc.Dentry.Inode);
            if (stickyRc != 0) return stickyRc;
        }

        var runtime = removedFileInode.SuperBlock?.MemoryContext?.Inotify;
        using var suppress = runtime?.SuspendFinalization(removedFileInode) ?? default;
        if (parentLoc.Dentry!.Inode is FuseInode fuseDir && task != null)
            return await fuseDir.RemoveAsync(task, name, false);
        var unlinkRc2 = parentLoc.Dentry!.Inode!.Unlink(name);
        if (unlinkRc2 < 0)
            return unlinkRc2;
        targetLoc.Dentry.MarkUnlinkedFromNamespace();
        InotifyEvents.Raise(parentLoc.Dentry.Inode, LinuxConstants.IN_DELETE, name.Bytes);
        // Unlink decrements the link count; IN_DELETE_SELF only fires for the last link
        // and only after the last open/mmap reference is gone.
        if (removedFileInode != null)
        {
            InotifyEvents.Raise(removedFileInode, LinuxConstants.IN_ATTRIB);
            if (removedFileInode.GetLinkCountForStat() == 0)
                InotifyEvents.MarkUnlinked(removedFileInode);
        }
        _ = parentLoc.Dentry.TryUncacheChild(name, "SysUnlink", out _);
        return 0;
    }

    private async ValueTask<int> SysAccess(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
        var pathErr = ReadPathArgumentBytes(a1, out var path);
        if (pathErr != 0) return pathErr;
        using var pathLease = path;
        var mode = (int)a2;
        if ((mode & ~7) != 0) return -(int)Errno.EINVAL;
        var lookup = PathWalker.PathWalkState(path.UnsafeBuffer, path.Length, null, LookupFlags.FollowSymlink);
        if (lookup.HasError) return lookup.ErrorCode;
        var loc = lookup.Path;
        if (!loc.IsValid || loc.Dentry!.Inode == null) return -(int)Errno.ENOENT;
        if (mode == 0) return 0; // F_OK

        var task = engine.Owner as FiberTask;
        if (task == null) return -(int)Errno.EPERM;
        RefreshHostfsProjectionForCaller(this, loc.Dentry.Inode);

        var req = AccessMode.None;
        if ((mode & 4) != 0) req |= AccessMode.MayRead;
        if ((mode & 2) != 0) req |= AccessMode.MayWrite;
        if ((mode & 1) != 0) req |= AccessMode.MayExec;
        return DacPolicy.CheckPathAccess(task.Process, loc.Dentry.Inode, req, false);
    }

    private ValueTask<int> SysGetdents64(Engine engine, uint a1, ulong a2, uint a3, uint a4, uint a5,
        uint a6)
    {
        var fd = (int)a1;
        var bufAddr = a2;
        var count = (int)a3;

        var f = GetIoFD(fd);
        if (f == null || f.OpenedInode == null) return ValueTask.FromResult(-(int)Errno.EBADF);
        if (f.OpenedInode is StaleSnapshotInode) return ValueTask.FromResult(-(int)Errno.EIO);
        if (f.OpenedInode is FuseInode fuseDir && engine.Owner is FiberTask fuseTask)
            return FuseGetdents64(engine, f, fuseDir, fuseTask, bufAddr, count);

        try
        {
            var task = engine.Owner as FiberTask;
            var entries = task != null && f.OpenedInode is IContextualDirectoryInode contextualDirectory
                ? contextualDirectory.GetEntries(task)
                : f.OpenedInode.GetEntries();

            // Simplified logic: uses f.Position as index in entries list
            var startIdx = (int)f.Position;
            if (startIdx >= entries.Count) return ValueTask.FromResult(0);

            var writeOffset = 0;
            for (var i = startIdx; i < entries.Count; i++)
            {
                var entry = entries[i];
                var nameBytes = entry.Name.Bytes;
#if FIBER_NATIVE_KERNEL
                var recLen = NativeDirectory.Size(nameBytes.Length, true);
#else
                var nameLen = nameBytes.Length + 1;
                var recLen = (8 + 8 + 2 + 1 + nameLen + 7) & ~7;
#endif

                if (writeOffset + recLen > count) break;

                if (!WriteDirentRecord(engine, bufAddr + (uint)writeOffset, entry, recLen, writeOffset + recLen))
                    return ValueTask.FromResult(-(int)Errno.EFAULT);

                writeOffset += recLen;
                f.Position = i + 1;
            }

            return ValueTask.FromResult(writeOffset);
        }
        catch
        {
            return ValueTask.FromResult(-(int)Errno.EPERM);
        }
    }

    private static byte DirectoryEntryType(InodeType type) => type switch
    {
        InodeType.Fifo => 1,
        InodeType.CharDev => 2,
        InodeType.Directory => 4,
        InodeType.BlockDev => 6,
        InodeType.File => 8,
        InodeType.Symlink => 10,
        InodeType.Socket => 12,
        _ => 0,
    };

    private static bool WriteDirentRecord(Engine engine, ulong baseAddr, DirectoryEntry entry, int recLen, long nextOffset)
    {
        byte[]? rented = null;
        try
        {
            Span<byte> buf = recLen <= StackDirentBufferLimit
                ? stackalloc byte[recLen]
                : (rented = ArrayPool<byte>.Shared.Rent(recLen)).AsSpan(0, recLen);
#if FIBER_NATIVE_KERNEL
            if (!NativeDirectory.Pack(true, entry.Ino, nextOffset, DirectoryEntryType(entry.Type), entry.Name.Bytes, buf)) return false;
#else
            buf.Clear();
            BinaryPrimitives.WriteUInt64LittleEndian(buf.Slice(0, 8), entry.Ino);
            BinaryPrimitives.WriteInt64LittleEndian(buf.Slice(8, 8), nextOffset);
            BinaryPrimitives.WriteUInt16LittleEndian(buf.Slice(16, 2), (ushort)recLen);

            buf[18] = DirectoryEntryType(entry.Type);

            var nameBytes = entry.Name.Bytes;
            nameBytes.CopyTo(buf.Slice(19, nameBytes.Length));
            buf[19 + nameBytes.Length] = 0;

#endif

            return engine.CopyToUser(baseAddr, buf.Slice(0, recLen));
        }
        finally
        {
            if (rented != null)
                ArrayPool<byte>.Shared.Return(rented, clearArray: false);
        }
    }

    private static void RefreshHostfsProjectionForCaller(SyscallManager sm, Inode inode)
    {
        if (inode is not HostInode hostInode) return;
        var task = sm.CurrentTask;
        var uid = task?.Process.EUID ?? 0;
        var gid = task?.Process.EGID ?? 0;
        hostInode.RefreshProjectedMetadata(uid, gid);
    }

    private static int ApplyOwnershipChange(Inode inode, int uid, int gid)
    {
        var target = ResolveMetadataMutationTarget(inode, out var resolveRc);
        if (resolveRc != 0)
            return resolveRc;

        var oldUid = target.Uid;
        var oldGid = target.Gid;
        var newUid = uid == -1 ? oldUid : uid;
        var newGid = gid == -1 ? oldGid : gid;

        if (target is HostInode hostInode)
        {
            var rc = hostInode.SetProjectedOwnership(uid, gid);
            if (rc != 0) return rc;
            target.Mode = DacPolicy.ApplySetIdClearOnChown(target, oldUid, oldGid, newUid, newGid);
            return 0;
        }

        target.Uid = newUid;
        target.Gid = newGid;
        target.Mode = DacPolicy.ApplySetIdClearOnChown(target, oldUid, oldGid, newUid, newGid);
        target.CTime = DateTime.Now;
        PersistMetadataMutationIfNeeded(target);
        return 0;
    }

    private static int ApplyModeChange(Inode inode, int mode, Process? process = null)
    {
        var target = ResolveMetadataMutationTarget(inode, out var resolveRc);
        if (resolveRc != 0)
            return resolveRc;

        var normalizedMode = process == null ? mode & 0xFFF : DacPolicy.NormalizeChmodMode(process, target, mode);
        if (target is HostInode hostInode) return hostInode.SetProjectedMode(normalizedMode);

        target.Mode = normalizedMode;
        target.CTime = DateTime.Now;
        PersistMetadataMutationIfNeeded(target);
        return 0;
    }

    private static Inode ResolveMetadataMutationTarget(Inode inode, out int rc)
    {
        if (inode is OverlayInode overlayInode)
        {
            rc = overlayInode.ResolveMetadataMutationTarget(out var target);
            return target!;
        }

        rc = 0;
        return inode;
    }

    private static void PersistMetadataMutationIfNeeded(Inode inode)
    {
        if (inode is SilkInode silkInode)
            silkInode.PersistMetadataImmediately();
    }

    private static bool WriteAArch64Stat(Engine engine, ulong addr, Inode inode)
    {
        Span<byte> buf = stackalloc byte[128];
        buf.Clear();

        BinaryPrimitives.WriteUInt64LittleEndian(buf, inode.Dev);
        BinaryPrimitives.WriteUInt64LittleEndian(buf[8..], inode.Ino);
        BinaryPrimitives.WriteUInt32LittleEndian(buf[16..], (uint)inode.Mode | (uint)inode.Type);
        BinaryPrimitives.WriteUInt32LittleEndian(buf[20..], inode.GetLinkCountForStat());
        BinaryPrimitives.WriteUInt32LittleEndian(buf[24..], (uint)inode.Uid);
        BinaryPrimitives.WriteUInt32LittleEndian(buf[28..], (uint)inode.Gid);
        BinaryPrimitives.WriteUInt64LittleEndian(buf[32..], inode.Rdev);
        var size = inode.Size;
        BinaryPrimitives.WriteUInt64LittleEndian(buf[48..], size);
        BinaryPrimitives.WriteUInt32LittleEndian(buf[56..], LinuxConstants.PageSize);
        BinaryPrimitives.WriteUInt64LittleEndian(buf[64..], (size + 511) / 512);
        WriteStatxTime(buf, 72, inode.ATime);
        WriteStatxTime(buf, 88, inode.MTime);
        WriteStatxTime(buf, 104, inode.CTime);
        return engine.CopyToUser(addr, buf);
    }

    private static void WriteStat64(Engine engine, ulong addr, Inode inode)
    {
        Span<byte> buf = stackalloc byte[96];
        buf.Clear();

        var mode = (uint)inode.Mode | (uint)inode.Type;
        var size = (long)inode.Size;
        var uid = (uint)inode.Uid;
        var gid = (uint)inode.Gid;

        BinaryPrimitives.WriteUInt64LittleEndian(buf.Slice(0), inode.Dev);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(12), (uint)inode.Ino); // __st_ino
        BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(16), mode);
        var nlink = inode.GetDebugNlinkForStat("WriteStat64", inode.GetLinkCountForStat());
        BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(20), nlink);

        BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(24), uid);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(28), gid);

        BinaryPrimitives.WriteUInt64LittleEndian(buf.Slice(32), inode.Rdev); // st_rdev
        BinaryPrimitives.WriteUInt64LittleEndian(buf.Slice(44), (ulong)size);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(52), 4096);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.Slice(56), (ulong)((size + 511) / 512));

        BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(64),
            (uint)new DateTimeOffset(inode.ATime).ToUnixTimeSeconds());
        BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(72),
            (uint)new DateTimeOffset(inode.MTime).ToUnixTimeSeconds());
        BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(80),
            (uint)new DateTimeOffset(inode.CTime).ToUnixTimeSeconds());
        BinaryPrimitives.WriteUInt64LittleEndian(buf.Slice(88), inode.Ino);

        if (!engine.CopyToUser(addr, buf)) return;
    }

    private static void WriteStat(Engine engine, uint addr, Inode inode)
    {
        Span<byte> buf = stackalloc byte[64];
        buf.Clear();

        var mode = (uint)inode.Mode | (uint)inode.Type;
        var size = (long)inode.Size;
        var uid = (uint)inode.Uid;
        var gid = (uint)inode.Gid;

        BinaryPrimitives.WriteUInt16LittleEndian(buf.Slice(0), (ushort)inode.Dev); // st_dev
        BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(4), (uint)inode.Ino);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.Slice(8), (ushort)mode);
        var nlink = inode.GetDebugNlinkForStat("WriteStat", inode.GetLinkCountForStat());
        BinaryPrimitives.WriteUInt16LittleEndian(buf.Slice(10), (ushort)nlink);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.Slice(12), (ushort)uid);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.Slice(14), (ushort)gid);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.Slice(16), (ushort)inode.Rdev); // st_rdev
        BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(20), (uint)size);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(24), 4096); // blksize
        BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(28), (uint)((size + 511) / 512));

        BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(32),
            (uint)new DateTimeOffset(inode.ATime).ToUnixTimeSeconds());
        BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(40),
            (uint)new DateTimeOffset(inode.MTime).ToUnixTimeSeconds());
        BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(48),
            (uint)new DateTimeOffset(inode.CTime).ToUnixTimeSeconds());

        if (!engine.CopyToUser(addr, buf)) return;
    }

    private static bool WriteStatx(Engine engine, ulong addr, Inode inode, uint mask, Mount? mount)
    {
        Span<byte> buf = stackalloc byte[256];
        buf.Clear();

        var actualMask = LinuxConstants.STATX_BASIC_STATS;
        if (mount != null)
            actualMask |= LinuxConstants.STATX_MNT_ID;

        BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(0x00), actualMask);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(0x04), 4096); // blksize
        BinaryPrimitives.WriteUInt64LittleEndian(buf.Slice(0x08), 0); // attributes

        var nlink = inode.GetDebugNlinkForStat("WriteStatx", inode.GetLinkCountForStat());
        BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(0x10), nlink);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(0x14), (uint)inode.Uid);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(0x18), (uint)inode.Gid);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.Slice(0x1C), (ushort)((uint)inode.Mode | (uint)inode.Type));

        BinaryPrimitives.WriteUInt64LittleEndian(buf.Slice(0x20), inode.Ino);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.Slice(0x28), inode.Size);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.Slice(0x30), (inode.Size + 511) / 512);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.Slice(0x38), 0); // attributes_mask

        WriteStatxTime(buf, 0x40, inode.ATime);
        // We don't track a filesystem-independent birth time yet, so leave stx_btime zeroed
        // and keep STATX_BTIME clear in stx_mask.
        WriteStatxTime(buf, 0x50, DateTime.UnixEpoch);
        WriteStatxTime(buf, 0x60, inode.CTime);
        WriteStatxTime(buf, 0x70, inode.MTime);

        // rdev is encoded as (major << 8) | minor, decode for statx
        BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(0x80), (inode.Rdev >> 8) & 0xFF); // rdev_major
        BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(0x84), inode.Rdev & 0xFF); // rdev_minor
        BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(0x88), (inode.Dev >> 8) & 0xFF); // dev_major
        BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(0x8C), inode.Dev & 0xFF); // dev_minor
        BinaryPrimitives.WriteUInt64LittleEndian(buf.Slice(0x90), mount != null ? (ulong)mount.Id : 0);

        // STATX_DIOALIGN is intentionally left unsupported for now: most in-memory/virtual
        // filesystems in the emulator don't expose direct-I/O alignment constraints.
        BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(0x98), 0); // stx_dio_mem_align
        BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(0x9C), 0); // stx_dio_offset_align

        return engine.CopyToUser(addr, buf);
    }

    private static void WriteStatxTime(Span<byte> buffer, int offset, DateTime dt)
    {
        var dto = new DateTimeOffset(dt);
        BinaryPrimitives.WriteInt64LittleEndian(buffer.Slice(offset), dto.ToUnixTimeSeconds());
        var nsec = (uint)(dto.UtcDateTime.Ticks % TimeSpan.TicksPerSecond * 100);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.Slice(offset + 8), nsec);
    }

    private static int GetFsMagic(SuperBlock superBlock)
    {
        return superBlock.Type.Name switch
        {
            "tmpfs" => 0x01021994,
            "devtmpfs" => 0x01021994,
            "devpts" => 0x00001CD1,
            "proc" => 0x00009FA0,
            "sysfs" => 0x62656572,
            "overlay" => unchecked((int)0x794C7630),
            "hostfs" => 0x0000EF53,
            _ => 0x0000EF53
        };
    }

    private static int WriteStatfs(Engine engine, ulong addr, PathLocation location, bool wideI386 = false)
    {
        var sb = location.Mount?.SB ?? location.Dentry!.SuperBlock;
        var capacity = sb.GetCapacity();
        const int blockSize = LinuxConstants.PageSize;
        // Inode capacity is not supported by the current backends. Zero is
        // the conservative unknown result, not a made-up inode quota.
        const int fsid0 = 0x78656D75, fsid1 = 0x46535031;
        uint flags = (location.Mount?.Flags ?? 0) & (LinuxConstants.MS_RDONLY | LinuxConstants.MS_NOSUID |
            LinuxConstants.MS_NODEV | LinuxConstants.MS_NOEXEC);
        if (engine.IsAArch64)
        {
            Span<byte> buf = stackalloc byte[120];
            buf.Clear();
            BinaryPrimitives.WriteUInt64LittleEndian(buf, (uint)GetFsMagic(sb));
            BinaryPrimitives.WriteUInt64LittleEndian(buf[8..], blockSize);
            BinaryPrimitives.WriteUInt64LittleEndian(buf[16..], capacity.Blocks);
            BinaryPrimitives.WriteUInt64LittleEndian(buf[24..], capacity.FreeBlocks);
            BinaryPrimitives.WriteUInt64LittleEndian(buf[32..], capacity.AvailableBlocks);
            BinaryPrimitives.WriteUInt32LittleEndian(buf[56..], fsid0);
            BinaryPrimitives.WriteUInt32LittleEndian(buf[60..], fsid1);
            BinaryPrimitives.WriteUInt64LittleEndian(buf[64..], 255);
            BinaryPrimitives.WriteUInt64LittleEndian(buf[72..], blockSize);
            BinaryPrimitives.WriteUInt64LittleEndian(buf[80..], flags);
            return engine.CopyToUser(addr, buf) ? 0 : -(int)Errno.EFAULT;
        }

        if (wideI386)
        {
            // i386 statfs64: sizeof(struct statfs64) = 84 bytes.
            Span<byte> buf = stackalloc byte[84];
            buf.Clear();
            BinaryPrimitives.WriteInt32LittleEndian(buf, GetFsMagic(sb));
            BinaryPrimitives.WriteInt32LittleEndian(buf[4..], blockSize);
            BinaryPrimitives.WriteUInt64LittleEndian(buf[8..], capacity.Blocks);
            BinaryPrimitives.WriteUInt64LittleEndian(buf[16..], capacity.FreeBlocks);
            BinaryPrimitives.WriteUInt64LittleEndian(buf[24..], capacity.AvailableBlocks);
            BinaryPrimitives.WriteInt32LittleEndian(buf[48..], fsid0);
            BinaryPrimitives.WriteInt32LittleEndian(buf[52..], fsid1);
            BinaryPrimitives.WriteUInt32LittleEndian(buf[56..], 255);
            BinaryPrimitives.WriteUInt32LittleEndian(buf[60..], blockSize);
            BinaryPrimitives.WriteUInt32LittleEndian(buf[64..], flags);
            return engine.CopyToUser(addr, buf) ? 0 : -(int)Errno.EFAULT;
        }

        if (capacity.Blocks > uint.MaxValue || capacity.FreeBlocks > uint.MaxValue ||
            capacity.AvailableBlocks > uint.MaxValue)
            return -(int)Errno.EOVERFLOW;
        Span<byte> narrow = stackalloc byte[64];
        narrow.Clear();
        BinaryPrimitives.WriteInt32LittleEndian(narrow, GetFsMagic(sb));
        BinaryPrimitives.WriteInt32LittleEndian(narrow[4..], blockSize);
        BinaryPrimitives.WriteUInt32LittleEndian(narrow[8..], (uint)capacity.Blocks);
        BinaryPrimitives.WriteUInt32LittleEndian(narrow[12..], (uint)capacity.FreeBlocks);
        BinaryPrimitives.WriteUInt32LittleEndian(narrow[16..], (uint)capacity.AvailableBlocks);
        BinaryPrimitives.WriteInt32LittleEndian(narrow[28..], fsid0);
        BinaryPrimitives.WriteInt32LittleEndian(narrow[32..], fsid1);
        BinaryPrimitives.WriteUInt32LittleEndian(narrow[36..], 255);
        BinaryPrimitives.WriteUInt32LittleEndian(narrow[40..], blockSize);
        BinaryPrimitives.WriteUInt32LittleEndian(narrow[44..], flags);
        return engine.CopyToUser(addr, narrow) ? 0 : -(int)Errno.EFAULT;
    }

    private async ValueTask<int> SysStatfs(Engine engine, ulong a1, ulong a2, uint a3, uint a4, uint a5, uint a6)
    {
        var pathErr = ReadPathArgumentBytes(a1, out var path);
        if (pathErr != 0) return pathErr;
        using var pathLease = path;
        var loc = PathWalker.PathWalk(path.UnsafeBuffer, path.Length, LookupFlags.FollowSymlink);
        if (!loc.IsValid || loc.Dentry?.Inode == null) return -(int)Errno.ENOENT;
        if (loc.Dentry.Inode is FuseInode fuse && engine.Owner is FiberTask task)
            return await FuseStatfs(engine, a2, fuse, task, engine.IsAArch64 ? 64 : 32);
        return WriteStatfs(engine, a2, loc);
    }

    private async ValueTask<int> SysFstatfs(Engine engine, uint a1, ulong a2, uint a3, uint a4, uint a5, uint a6)
    {
        var file = GetFD((int)a1);
        if (file?.OpenedInode == null) return -(int)Errno.EBADF;
        if (file.OpenedInode is FuseInode fuse && engine.Owner is FiberTask task)
            return await FuseStatfs(engine, a2, fuse, task, engine.IsAArch64 ? 64 : 32);
        return WriteStatfs(engine, a2, file.LivePath);
    }

    private async ValueTask<int> SysStatfs64(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
        var size = (int)a2;
        if (size < 84) return -(int)Errno.EINVAL;
        var pathErr = ReadPathArgumentBytes(a1, out var path);
        if (pathErr != 0) return pathErr;
        using var pathLease = path;
        var loc = PathWalker.PathWalk(path.UnsafeBuffer, path.Length, LookupFlags.FollowSymlink);
        if (!loc.IsValid || loc.Dentry?.Inode == null) return -(int)Errno.ENOENT;
        if (loc.Dentry.Inode is FuseInode fuse && engine.Owner is FiberTask task)
            return await FuseStatfs(engine, a3, fuse, task, 84);
        return WriteStatfs(engine, a3, loc, wideI386: true);
    }

    private async ValueTask<int> SysFstatfs64(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5,
        uint a6)
    {
        var size = (int)a2;
        if (size < 84) return -(int)Errno.EINVAL;
        var file = GetFD((int)a1);
        if (file?.OpenedInode == null) return -(int)Errno.EBADF;
        if (file.OpenedInode is FuseInode fuse && engine.Owner is FiberTask task)
            return await FuseStatfs(engine, a3, fuse, task, 84);
        return WriteStatfs(engine, a3, file.LivePath, wideI386: true);
    }

    private async ValueTask<int> SysStat64(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
        return ImplStat64(this, engine, a1, a2, true);
    }

    private async ValueTask<int> SysLstat64(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
        return ImplStat64(this, engine, a1, a2, false);
    }

    private static int ImplStat64(SyscallManager sm, Engine engine, uint ptrPath, uint ptrStat, bool followLink)
    {
        var pathErr = sm.ReadPathArgumentBytes(ptrPath, out var path);
        if (pathErr != 0) return pathErr;
        using var pathLease = path;

        Logger.LogInformationDeferred("[Stat64] Path='{Path}'", $"{FsEncoding.DecodeUtf8Lossy(path.Span)}");
        var loc = sm.PathWalker.PathWalk(path.UnsafeBuffer, path.Length,
            followLink ? LookupFlags.FollowSymlink : LookupFlags.None);
        if (!loc.IsValid || loc.Dentry!.Inode == null)
        {
            Logger.LogWarningDeferred("[Stat64] PathWalk failed for '{Path}'", $"{FsEncoding.DecodeUtf8Lossy(path.Span)}");
            return -(int)Errno.ENOENT;
        }

        RefreshHostfsProjectionForCaller(sm, loc.Dentry.Inode);
        WriteStat64(engine, ptrStat, loc.Dentry.Inode);
        return 0;
    }

    private async ValueTask<int> SysFstat64(Engine engine, uint a1, ulong a2, uint a3, uint a4, uint a5, uint a6)
    {
        var fd = (int)a1;
        var f = GetFD(fd);
        if (f == null || f.OpenedInode == null) return -(int)Errno.EBADF;

        if (f.OpenedInode is FuseInode fuse && engine.Owner is FiberTask task)
        {
            var rc = await fuse.Refresh(task, f);
            if (rc != 0) return rc;
        }
        RefreshHostfsProjectionForCaller(this, f.OpenedInode);
        if (engine.IsAArch64)
            return WriteAArch64Stat(engine, a2, f.OpenedInode) ? 0 : -(int)Errno.EFAULT;
        WriteStat64(engine, a2, f.OpenedInode);
        return 0;
    }

    private async ValueTask<int> SysSymlink(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
        var targetErr = ReadPathArgumentBytes(a1, out var target);
        if (targetErr != 0) return targetErr;
        using var _ = target;
        var linkPathErr = ReadPathArgumentBytes(a2, out var linkpath);
        if (linkPathErr != 0) return linkPathErr;
        using var __ = linkpath;

        var (parentLoc, name, err) = PathWalker.PathWalkForCreate(linkpath.UnsafeBuffer, linkpath.Length);
        if (err != 0) return err;
#if FIBER_NATIVE_KERNEL
        var createPolicy = NativeNameiPolicy.ReadOnly(parentLoc.Mount?.IsReadOnly == true);
        if (createPolicy != 0) return createPolicy;
#else
        if (parentLoc.Mount != null && parentLoc.Mount.IsReadOnly) return -(int)Errno.EROFS;
#endif

#if FIBER_NATIVE_KERNEL
        using var nameReservation = NativeNameReservations.Reserve(parentLoc.Dentry!, name,
            parentLoc.Dentry!.Inode is FuseInode ? engine.Owner as FiberTask : null);
        if (nameReservation == null) return -(int)Errno.EBUSY;
#endif
        var dentry = new Dentry(name, null, parentLoc.Dentry, parentLoc.Dentry!.SuperBlock);
        var create = DacPolicy.ComputeCreationMetadata((engine.Owner as FiberTask)?.Process, parentLoc.Dentry.Inode!,
            0, false);
        if (parentLoc.Dentry.Inode is FuseInode fuseDir && engine.Owner is FiberTask fuseTask)
        {
            return await fuseDir.SymlinkAsync(fuseTask, dentry, target.ToArray());
        }
        return parentLoc.Dentry.Inode!.Symlink(dentry, target.ToArray(), create.Uid, create.Gid);
    }

    private async ValueTask<int> SysReadlink(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
        var bufAddr = a2;
        var bufSize = (int)a3;
        if (bufSize <= 0) return -(int)Errno.EINVAL;
        var pathErr = ReadPathArgumentBytes(a1, out var path);
        if (pathErr != 0) return pathErr;
        using var _ = path;

        var lookup = PathWalker.PathWalkState(path.UnsafeBuffer, path.Length, null, LookupFlags.None);
        if (lookup.HasError) return lookup.ErrorCode;
        var loc = lookup.Path;
        if (!loc.IsValid || loc.Dentry!.Inode == null) return -(int)Errno.ENOENT;
        if (loc.Dentry.Inode.Type != InodeType.Symlink) return -(int)Errno.EINVAL;

        var task = engine.Owner as FiberTask;
        byte[]? target;
        if (task != null && loc.Dentry.Inode is IContextualSymlinkInode contextualSymlink)
        {
            target = contextualSymlink.Readlink(task);
        }
        else
        {
            var readlinkRc = loc.Dentry.Inode.Readlink(out target);
            if (readlinkRc < 0)
                return readlinkRc;
        }

        if (target == null)
            return -(int)Errno.ENOENT;

        var len = Math.Min(target.Length, bufSize);
        if (!engine.CopyToUser(bufAddr, target.AsSpan(0, len))) return -(int)Errno.EFAULT;
        return len;
    }

    private async ValueTask<int> SysReadlinkAt(Engine engine, uint a1, ulong a2, ulong a3, uint a4, uint a5,
        uint a6)
    {
        var dirfd = (int)a1;
        var bufAddr = a3;
        var bufSize = (int)a4;
        if (bufSize <= 0) return -(int)Errno.EINVAL;
        var pathErr = ReadPathArgumentBytes(a2, out var path, allowEmpty: true);
        if (pathErr != 0) return pathErr;
        using var _ = path;

        PathLocation loc;
        if (path.IsEmpty)
        {
            if (dirfd == unchecked((int)LinuxConstants.AT_FDCWD))
                return -(int)Errno.ENOENT;
            var fdir = GetFD(dirfd);
            if (fdir == null) return -(int)Errno.EBADF;
            loc = fdir.LivePath;
        }
        else
        {
            PathLocation? startAt = null;
            if (dirfd != unchecked((int)LinuxConstants.AT_FDCWD) && !path.IsAbsolute)
            {
                var fdir = GetFD(dirfd);
                if (fdir == null) return -(int)Errno.EBADF;
                if (fdir.OpenedInode?.Type != InodeType.Directory) return -(int)Errno.ENOTDIR;
                startAt = fdir.LivePath;
            }

            var lookup = PathWalker.PathWalkState(path.UnsafeBuffer, path.Length, startAt ?? CurrentWorkingDirectory,
                LookupFlags.None);
            if (lookup.HasError) return lookup.ErrorCode;
            loc = lookup.Path;
        }

        if (!loc.IsValid || loc.Dentry!.Inode == null) return -(int)Errno.ENOENT;
        if (loc.Dentry.Inode.Type != InodeType.Symlink) return -(int)Errno.EINVAL;

        var task = engine.Owner as FiberTask;
        byte[]? target;
        if (task != null && loc.Dentry.Inode is IContextualSymlinkInode contextualSymlink)
        {
            target = contextualSymlink.Readlink(task);
        }
        else
        {
            var readlinkRc = loc.Dentry.Inode.Readlink(out target);
            if (readlinkRc < 0)
                return readlinkRc;
        }

        if (target == null)
            return -(int)Errno.ENOENT;

        var len = Math.Min(target.Length, bufSize);
        if (!engine.CopyToUser(bufAddr, target.AsSpan(0, len))) return -(int)Errno.EFAULT;
        return len;
    }

    private async ValueTask<int> SysSymlinkAt(Engine engine, ulong a1, uint a2, ulong a3, uint a4, uint a5, uint a6)
    {
        var targetErr = ReadPathArgumentBytes(a1, out var target);
        if (targetErr != 0) return targetErr;
        using var _ = target;
        var dirfd = (int)a2;
        var linkPathErr = ReadPathArgumentBytes(a3, out var linkpath);
        if (linkPathErr != 0) return linkPathErr;
        using var __ = linkpath;

        PathLocation? startAt = null;
        if (dirfd != -100 && !linkpath.IsAbsolute)
        {
            var fdir = GetFD(dirfd);
#if FIBER_NATIVE_KERNEL
            var fdPolicy = NativeNameiPolicy.DirFd(dirfd, linkpath.IsAbsolute, fdir != null,
                fdir?.OpenedInode?.Type == InodeType.Directory, true);
            if (fdPolicy < 0) return fdPolicy;
#else
            if (fdir == null) return -(int)Errno.EBADF;
            if (fdir.OpenedInode?.Type != InodeType.Directory) return -(int)Errno.ENOTDIR;
#endif
            startAt = fdir!.LivePath;
        }

        var (parentLoc, name, err) = PathWalker.PathWalkForCreate(linkpath.UnsafeBuffer, linkpath.Length, startAt);
        if (err != 0) return err;
#if FIBER_NATIVE_KERNEL
        var createPolicy = NativeNameiPolicy.ReadOnly(parentLoc.Mount?.IsReadOnly == true);
        if (createPolicy != 0) return createPolicy;
#else
        if (parentLoc.Mount != null && parentLoc.Mount.IsReadOnly) return -(int)Errno.EROFS;
#endif

#if FIBER_NATIVE_KERNEL
        using var nameReservation = NativeNameReservations.Reserve(parentLoc.Dentry!, name,
            parentLoc.Dentry!.Inode is FuseInode ? engine.Owner as FiberTask : null);
        if (nameReservation == null) return -(int)Errno.EBUSY;
#endif
        var dentry2 = new Dentry(name, null, parentLoc.Dentry, parentLoc.Dentry!.SuperBlock);
        var create = DacPolicy.ComputeCreationMetadata((engine.Owner as FiberTask)?.Process, parentLoc.Dentry.Inode!,
            0, false);
        if (parentLoc.Dentry.Inode is FuseInode fuseDir && engine.Owner is FiberTask fuseTask)
        {
            return await fuseDir.SymlinkAsync(fuseTask, dentry2, target.ToArray());
        }
        return parentLoc.Dentry.Inode!.Symlink(dentry2, target.ToArray(), create.Uid, create.Gid);
    }

    private async ValueTask<int> SysMount(Engine engine, ulong a1, ulong a2, ulong a3, uint a4, ulong a5, uint a6)
    {
        RentedUserBytes source = default;
        if (a1 != 0)
        {
            var sourceErr = ReadPathArgumentBytes(a1, out source, allowEmpty: true);
            if (sourceErr != 0) return sourceErr;
        }
        using var sourceLease = source;
        var sourceText = source.IsEmpty ? string.Empty : FsEncoding.DecodeUtf8Lossy(source.Span);
        var targetErr = ReadPathArgumentBytes(a2, out var target);
        if (targetErr != 0) return targetErr;
        using var targetLease = target;
        var fstype = a3 == 0 ? "" : ReadString(a3);
        var flags = a4;
        var dataAddr = a5;
        string? dataString = null;
        if (dataAddr != 0) dataString = ReadString(dataAddr);

        var targetLoc = PathWalker.PathWalk(target.UnsafeBuffer, target.Length, LookupFlags.None);
        if (!targetLoc.IsValid) return -(int)Errno.ENOENT;

        var targetDentry = targetLoc.Dentry!;
        var targetMount = targetLoc.Mount!;

#if FIBER_NATIVE_KERNEL
        var mountAction = NativeMountPolicy.LegacyAction(flags);
#endif
        // Handle MS_REMOUNT - change flags on existing mount
#if FIBER_NATIVE_KERNEL
        if (mountAction == 1)
#else
        if ((flags & LinuxConstants.MS_REMOUNT) != 0)
#endif
        {
            if (targetMount == null) return -(int)Errno.EINVAL;
#if FIBER_NATIVE_KERNEL
            var privileged = engine.Owner is FiberTask task && task.Process.HasEffectiveCapabilityOrRoot(Process.CapabilitySysAdmin);
            var remountError = NativeMountPath.Remount(flags, targetMount.Flags, targetMount.SB is FuseSuperBlock,
                targetMount.SB is LayerSuperBlock, privileged, out var remountFlags);
            if (remountError != 0) return remountError;
            targetMount.Flags = remountFlags;
#else
            if (targetMount.SB is FuseSuperBlock)
            {
                if (engine.Owner is not FiberTask task || !task.Process.HasEffectiveCapabilityOrRoot(Process.CapabilitySysAdmin))
                    return -(int)Errno.EPERM;
                flags |= LinuxConstants.MS_NODEV | LinuxConstants.MS_NOSUID;
            }

            if (targetMount.SB is LayerSuperBlock && (flags & LinuxConstants.MS_RDONLY) == 0)
                return -(int)Errno.EROFS;
            var remountSet = flags & MountFlagMask;
            var remountClear = ~flags & MountFlagMask;
            targetMount.Flags = ApplyMountFlagUpdate(targetMount.Flags, remountSet, remountClear);
#endif
            RefreshMountOptions(targetMount);
            _mountNamespace.NotifyChanged();

            // Update MountList
            var targetPath = GetAbsolutePath(targetLoc);

            return 0;
        }

        // Check if target is already a mount point
        if (_mountNamespace.HasMountAt(targetMount, targetDentry))
            return -(int)Errno.EBUSY;

        // Handle MS_BIND (Bind Mount)
#if FIBER_NATIVE_KERNEL
        if (mountAction == 2)
#else
        if ((flags & LinuxConstants.MS_BIND) != 0)
#endif
        {
            if (source.IsEmpty)
                return -(int)Errno.ENOENT;

            var srcLoc = PathWalker.PathWalk(source.UnsafeBuffer, source.Length, LookupFlags.FollowSymlink);
            if (!srcLoc.IsValid || srcLoc.Dentry!.Inode == null)
                return -(int)Errno.ENOENT;

            var srcDentry = srcLoc.Dentry;
            var srcMount = srcLoc.Mount!;
#if FIBER_NATIVE_KERNEL
            var privileged = engine.Owner is FiberTask task && task.Process.HasEffectiveCapabilityOrRoot(Process.CapabilitySysAdmin);
            var bindError = NativeMountPath.Bind(flags, srcMount.Flags, srcMount.SB is FuseSuperBlock,
                targetMount.SB is FuseSuperBlock, privileged, out var bindFlags);
            if (bindError != 0) return bindError;
#else
            if (srcMount.SB is FuseSuperBlock || targetMount.SB is FuseSuperBlock)
            {
                if (engine.Owner is not FiberTask task || !task.Process.HasEffectiveCapabilityOrRoot(Process.CapabilitySysAdmin))
                    return -(int)Errno.EPERM;
                if (srcMount.SB is FuseSuperBlock)
                    flags |= srcMount.Flags & (LinuxConstants.MS_RDONLY | LinuxConstants.MS_NODEV | LinuxConstants.MS_NOSUID | LinuxConstants.MS_NOEXEC);
            }
#endif

            // Create a bind mount - clone the source mount with the specific dentry as root
            var bindMount = srcMount.Clone(srcDentry);
            bindMount.Source = sourceText;
            bindMount.FsType = "none"; // bind mounts show as "none" in /proc/mounts
#if FIBER_NATIVE_KERNEL
            bindMount.Flags = bindFlags;
#else
            bindMount.Flags = (flags & MountFlagMask) | (srcMount.Flags & MountFlagMask);
#endif
            bindMount.Options = BuildMountOptions(bindMount.Flags);

            var attachRc = AttachDetachedMount(bindMount, targetLoc);
            if (attachRc != 0)
            {
                bindMount.Get();
                bindMount.Put();
                return attachRc;
            }

            var targetPath = GetAbsolutePath(targetLoc);

            return 0;
        }

        if (fstype == "fuse" || fstype.StartsWith("fuse.", StringComparison.Ordinal))
            return MountFuse(engine.Owner as FiberTask, sourceText, fstype, flags, dataString, targetLoc);

        // Regular mount (non-bind): converge to fs context + detached mount path
        var mountFlags = flags & MountFlagMask;
        var fsCtx = BuildFsContextFromLegacyMount(fstype, sourceText, mountFlags, dataString);
        var mountRc = CreateDetachedMountFromFsContext(fsCtx, 0, out var newMount, (int)flags);
        if (mountRc != 0 || newMount == null)
            return mountRc != 0 ? mountRc : -(int)Errno.EINVAL;

        var attachRegularRc = AttachDetachedMount(newMount, targetLoc);
        if (attachRegularRc != 0)
        {
            newMount.Get();
            newMount.Put();
            return attachRegularRc;
        }

        var targetPath2 = GetAbsolutePath(targetLoc);

        return 0;
    }

    private async ValueTask<int> SysUmount(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
        var targetErr = ReadPathArgumentBytes(a1, out var target);
        if (targetErr != 0) return targetErr;
        using var targetLease = target;
        var targetLoc = PathWalker.PathWalk(target.UnsafeBuffer, target.Length, LookupFlags.FollowSymlink);

        if (!targetLoc.IsValid || targetLoc.Mount == null) return -22; // EINVAL

        var mount = targetLoc.Mount;
        if (mount.SB is FuseSuperBlock &&
            (engine.Owner is not FiberTask task || !task.Process.HasEffectiveCapabilityOrRoot(Process.CapabilitySysAdmin)))
            return -(int)Errno.EPERM;
#if FIBER_NATIVE_KERNEL
        var locationError = NativeMountPolicy.UnmountLocation(true, targetLoc.Dentry == mount.Root, mount == Root.Mount);
        if (locationError != 0) return locationError;
#else
        // If the path is not the root of the mount, it's not a mount point
        if (targetLoc.Dentry != mount.Root) return -22; // EINVAL
        if (mount == Root.Mount) return -22; // EINVAL
#endif

        // Check if filesystem is busy (has active inodes)
#if FIBER_NATIVE_KERNEL
        var busyError = NativeMountPolicy.UnmountBusy(0, mount.SB.HasActiveInodes());
        if (busyError != 0) return busyError;
#else
        if (mount.SB.HasActiveInodes()) return -16; // EBUSY
#endif

        var targetPath = GetAbsolutePath(targetLoc);

        // Namespace ownership releases the mount's superblock ref.
        UnregisterMount(mount);
        return 0;
    }

    private async ValueTask<int> SysUmount2(Engine engine, ulong a1, uint flags, uint a3, uint a4, uint a5,
        uint a6)
    {
        var targetErr = ReadPathArgumentBytes(a1, out var target);
        if (targetErr != 0) return targetErr;
        using var targetLease = target;
        var targetLoc = PathWalker.PathWalk(target.UnsafeBuffer, target.Length, LookupFlags.FollowSymlink);

        if (!targetLoc.IsValid || targetLoc.Mount == null) return -22; // EINVAL

        var mount = targetLoc.Mount;
        if (mount.SB is FuseSuperBlock &&
            (engine.Owner is not FiberTask task || !task.Process.HasEffectiveCapabilityOrRoot(Process.CapabilitySysAdmin)))
            return -(int)Errno.EPERM;
#if FIBER_NATIVE_KERNEL
        var locationError = NativeMountPolicy.UnmountLocation(true, targetLoc.Dentry == mount.Root, mount == Root.Mount);
        if (locationError != 0) return locationError;
#else
        if (targetLoc.Dentry != mount.Root) return -22; // EINVAL
        if (mount == Root.Mount) return -22; // EINVAL
#endif

#if !FIBER_NATIVE_KERNEL
        const uint MNT_FORCE = 1;
#endif
        const uint MNT_DETACH = 2;

        var targetPath = GetAbsolutePath(targetLoc);

        if ((flags & MNT_DETACH) != 0)
        {
            // Lazy unmount: detach immediately but allow active references to continue
            UnregisterMount(mount);
            // Don't call sb.Put() - let reference counting naturally decrease when files close
            return 0;
        }

        // Normal umount with optional force
#if FIBER_NATIVE_KERNEL
        var busyError = NativeMountPolicy.UnmountBusy(flags, mount.SB.HasActiveInodes());
        if (busyError != 0) return busyError;
#else
        if (mount.SB.HasActiveInodes() && (flags & MNT_FORCE) == 0) return -16; // EBUSY
#endif

        // Force unmount or no active inodes
        UnregisterMount(mount);
        return 0;
    }

    private async ValueTask<int> SysChroot(Engine engine, ulong a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
        var task = engine.Owner as FiberTask;
        if (task == null) return -(int)Errno.EPERM;

        var pathErr = ReadPathArgumentBytes(a1, out var path);
        if (pathErr != 0) return pathErr;
        using var pathLease = path;
        var loc = PathWalker.PathWalk(path.UnsafeBuffer, path.Length, LookupFlags.FollowSymlink);

        if (!loc.IsValid || loc.Dentry!.Inode == null) return -(int)Errno.ENOENT;
        if (loc.Dentry.Inode.Type != InodeType.Directory) return -(int)Errno.ENOTDIR; // ENOTDIR

        // Resolve path and search permissions before reporting the capability
        // failure: an unprivileged caller without search permission sees EACCES.
        var searchRc = DacPolicy.CheckPathAccess(task.Process, loc.Dentry.Inode, AccessMode.MayExec, true);
        if (searchRc != 0) return searchRc;
        var allowed = DacPolicy.CanChroot(task.Process);
        if (allowed != 0) return allowed;

        UpdateProcessRoot(loc, "SysChroot");
        return 0;
    }

    private async ValueTask<int> SysFlock(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
        var fd = (int)a1;
        var op = (int)a2;

        var f = GetIoFD(fd);
        if (f == null || f.OpenedInode == null) return -(int)Errno.EBADF;

        return await f.OpenedInode.FlockAsync(f, engine.Owner as FiberTask, op);
    }

    #region New Mount API (open_tree, move_mount, mount_setattr)

    // fsopen flags
    private const uint FSOPEN_CLOEXEC = 0x00000001;

    // fsconfig commands
    private const uint FSCONFIG_SET_FLAG = 0;
    private const uint FSCONFIG_SET_STRING = 1;
    private const uint FSCONFIG_CMD_CREATE = 6;

    // fsmount flags
    private const uint FSMOUNT_CLOEXEC = 0x00000001;

    // open_tree flags
    private const uint OPEN_TREE_CLONE = 1;
    private const uint OPEN_TREE_CLOEXEC = (uint)FileFlags.O_CLOEXEC;
    private const uint AT_EMPTY_PATH = 0x1000;
    private const uint AT_SYMLINK_NOFOLLOW = 0x100;

    // move_mount flags
    private const uint MOVE_MOUNT_F_SYMLINKS = 0x00000001;
    private const uint MOVE_MOUNT_F_AUTOMOUNTS = 0x00000002;
    private const uint MOVE_MOUNT_F_EMPTY_PATH = 0x00000004;
    private const uint MOVE_MOUNT_T_SYMLINKS = 0x00000010;
    private const uint MOVE_MOUNT_T_AUTOMOUNTS = 0x00000020;
    private const uint MOVE_MOUNT_T_EMPTY_PATH = 0x00000040;

    // mount_setattr flags
    private const uint MOUNT_ATTR_RDONLY = 0x00000001;
    private const uint MOUNT_ATTR_NOSUID = 0x00000002;
    private const uint MOUNT_ATTR_NODEV = 0x00000004;
    private const uint MOUNT_ATTR_NOEXEC = 0x00000008;
    private const uint MOUNT_ATTR_ATIME = 0x00000010;
    private const uint MOUNT_ATTR_NOATIME = 0x00000020;
    private const uint MOUNT_ATTR_STRICTATIME = 0x00000040;
    private const uint MOUNT_ATTR_NODIRATIME = 0x00000080;
    private const uint MOUNT_ATTR_IDMAP = 0x00100000;

    /// <summary>
    ///     fsopen(2) - Open filesystem context
    ///     syscall number 430 on x86
    /// </summary>
    private async ValueTask<int> SysFsopen(Engine engine, ulong a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
        var fsName = ReadString(a1);
        var flags = a2;

        if (string.IsNullOrEmpty(fsName)) return -(int)Errno.EINVAL;
#if FIBER_NATIVE_KERNEL
        var flagError = NativeMountPolicy.OpenFlags(flags);
        if (flagError != 0) return flagError;
#else
        if ((flags & ~FSOPEN_CLOEXEC) != 0) return -(int)Errno.EINVAL;
#endif

        var fsType = FileSystemRegistry.Get(fsName);
        if (fsType == null) return -(int)Errno.ENODEV;

        var fileFlags = (flags & FSOPEN_CLOEXEC) != 0 ? FileFlags.O_CLOEXEC | FileFlags.O_RDONLY : FileFlags.O_RDONLY;
        var fsCtx = new FsContextFile(AnonMount.Root, AnonMount, fsName, fileFlags);
        return AllocFD(fsCtx);
    }

    /// <summary>
    ///     fsconfig(2) - Configure filesystem context
    ///     syscall number 431 on x86
    /// </summary>
    private async ValueTask<int> SysFsconfig(Engine engine, uint a1, uint a2, ulong a3, ulong a4, uint a5,
        uint a6)
    {
        var fsFd = (int)a1;
        var cmd = a2;
        var keyPtr = a3;
        var valuePtr = a4;
        var aux = (int)a5;

        var file = GetFD(fsFd);
        if (file is not FsContextFile fsCtx) return -(int)Errno.EBADF;
#if FIBER_NATIVE_KERNEL
        var policyError = NativeMountPolicy.Fsconfig(fsCtx.State == FsContextState.Created, cmd);
        if (policyError != 0) return policyError;
#else
        if (fsCtx.State == FsContextState.Created && cmd != FSCONFIG_CMD_CREATE) return -(int)Errno.EBUSY;
#endif

        switch (cmd)
        {
            case FSCONFIG_SET_FLAG:
            {
                var key = ReadString(keyPtr);
                if (string.IsNullOrEmpty(key)) return -(int)Errno.EINVAL;
                fsCtx.SetFlag(key);
                return 0;
            }
            case FSCONFIG_SET_STRING:
            {
                var key = ReadString(keyPtr);
                if (string.IsNullOrEmpty(key)) return -(int)Errno.EINVAL;
                if (valuePtr == 0) return -(int)Errno.EINVAL;
                var value = ReadString(valuePtr);
                fsCtx.SetString(key, value);
                return 0;
            }
            case FSCONFIG_CMD_CREATE:
            {
                // Minimal validation: only one create transition.
                if (fsCtx.State == FsContextState.Created) return -(int)Errno.EBUSY;
                fsCtx.State = FsContextState.Created;
                return 0;
            }
            default:
                _ = aux; // reserved for future command support
                return -(int)Errno.EINVAL;
        }
    }

    /// <summary>
    ///     fsmount(2) - Create detached mount from context
    ///     syscall number 432 on x86
    /// </summary>
    private async ValueTask<int> SysFsmount(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5,
        uint a6)
    {
        var fsFd = (int)a1;
        var flags = a2;
        var mountAttrs = a3;

#if FIBER_NATIVE_KERNEL
        var flagError = NativeMountPolicy.OpenFlags(flags);
        if (flagError != 0) return flagError;
#else
        if ((flags & ~FSMOUNT_CLOEXEC) != 0) return -(int)Errno.EINVAL;
#endif

        var file = GetFD(fsFd);
        if (file is not FsContextFile fsCtx) return -(int)Errno.EBADF;
        if (fsCtx.State != FsContextState.Created) return -(int)Errno.EINVAL;

        var mountRc = CreateDetachedMountFromFsContext(fsCtx, mountAttrs, out var detachedMount);
        if (mountRc != 0) return mountRc;

        var mountFileFlags =
            (flags & FSMOUNT_CLOEXEC) != 0 ? FileFlags.O_CLOEXEC | FileFlags.O_RDONLY : FileFlags.O_RDONLY;
        var mountFile = new MountFile(detachedMount!, mountFileFlags);
        return AllocFD(mountFile);
    }

    /// <summary>
    ///     open_tree(2) - Get a file descriptor for a mount point
    ///     syscall number 428 on x86
    /// </summary>
    private async ValueTask<int> SysOpenTree(Engine engine, uint a1, ulong a2, uint a3, uint a4, uint a5, uint a6)
    {
        var dfd = (int)a1; // dirfd
        var pathname = a2; // path string address
        var flags = a3; // flags (OPEN_TREE_CLONE, etc.)

#if FIBER_NATIVE_KERNEL
        var plan = NativeMountPolicy.OpenTreePlan(flags, pathname == 0);
#endif
        // Resolve path
        PathLocation loc;
#if FIBER_NATIVE_KERNEL
        if ((plan & 1) != 0)
#else
        if ((flags & AT_EMPTY_PATH) != 0 && pathname == 0)
#endif
        {
            // Use dfd directly
            var f = GetFD(dfd);
            if (f == null) return -(int)Errno.EBADF;
            loc = f.LivePath;
        }
        else
        {
            var pathErr = ReadPathArgumentBytes(pathname, out var path);
            if (pathErr != 0) return pathErr;
            using var pathLease = path;
#if FIBER_NATIVE_KERNEL
            var followSymlinks = (plan & 2) != 0;
#else
            var followSymlinks = (flags & AT_SYMLINK_NOFOLLOW) == 0;
#endif
            loc = PathWalker.PathWalk(path.UnsafeBuffer, path.Length,
                followSymlinks ? LookupFlags.FollowSymlink : LookupFlags.None);
        }

        if (!loc.IsValid) return -(int)Errno.ENOENT;
        if (loc.Dentry!.Inode == null) return -(int)Errno.ENOENT;

        var mount = loc.Mount!;

        MountFile mountFile;
#if FIBER_NATIVE_KERNEL
        if ((plan & 4) != 0)
#else
        if ((flags & OPEN_TREE_CLONE) != 0)
#endif
        {
            // Clone the mount with the specific dentry as root (for bind mounts)
            var clonedMount = mount.Clone(loc.Dentry);
            var mountFileFlags =
                #if FIBER_NATIVE_KERNEL
                (plan & 8) != 0 ? FileFlags.O_CLOEXEC | FileFlags.O_RDONLY : FileFlags.O_RDONLY;
#else
                (flags & OPEN_TREE_CLOEXEC) != 0 ? FileFlags.O_CLOEXEC | FileFlags.O_RDONLY : FileFlags.O_RDONLY;
#endif
            mountFile = new MountFile(clonedMount, mountFileFlags);
        }
        else
        {
            // Return a file descriptor for the mount point (not cloning)
            var mountFileFlags =
                #if FIBER_NATIVE_KERNEL
                (plan & 8) != 0 ? FileFlags.O_CLOEXEC | FileFlags.O_RDONLY : FileFlags.O_RDONLY;
#else
                (flags & OPEN_TREE_CLOEXEC) != 0 ? FileFlags.O_CLOEXEC | FileFlags.O_RDONLY : FileFlags.O_RDONLY;
#endif
            mountFile = new MountFile(mount, mountFileFlags);
        }

        // Allocate FD
        var newFd = AllocFD(mountFile);
        return newFd;
    }

    /// <summary>
    ///     move_mount(2) - Move a mount from one place to another
    ///     syscall number 429 on x86
    /// </summary>
    private async ValueTask<int> SysMoveMount(Engine engine, uint a1, ulong a2, uint a3, ulong a4, uint a5, uint a6)
    {
        var fromDfd = (int)a1; // source dirfd
        var fromPath = a2; // source path
        var toDfd = (int)a3; // target dirfd
        var toPath = a4; // target path
        var flags = a5; // flags

        // Get source mount from fromDfd (must be a MountFile from open_tree)
        var fromFile = GetFD(fromDfd);
        if (fromFile == null) return -(int)Errno.EBADF;
        if (fromFile is not MountFile mountFile) return -(int)Errno.EINVAL;

        var mount = mountFile.Mount;
        if (mount == null) return -(int)Errno.EINVAL;

        // Resolve target path
        PathLocation toLoc;
#if FIBER_NATIVE_KERNEL
        if (NativeMountPolicy.UseFd(flags, MOVE_MOUNT_T_EMPTY_PATH, toPath == 0))
#else
        if ((flags & MOVE_MOUNT_T_EMPTY_PATH) != 0 && toPath == 0)
#endif
        {
            var f = GetFD(toDfd);
            if (f == null) return -(int)Errno.EBADF;
            toLoc = f.LivePath;
        }
        else
        {
            var pathErr = ReadPathArgumentBytes(toPath, out var path);
            if (pathErr != 0) return pathErr;
            using var pathLease = path;
            toLoc = PathWalker.PathWalk(path.UnsafeBuffer, path.Length, LookupFlags.FollowSymlink);
        }

        if (!toLoc.IsValid) return -(int)Errno.ENOENT;
        if (toLoc.Dentry!.Inode == null) return -(int)Errno.ENOENT;

        var attachRc = AttachDetachedMount(mount, toLoc);
        if (attachRc != 0) return attachRc;

        var targetPathStr = GetAbsolutePath(toLoc);

        return 0;
    }

    /// <summary>
    ///     mount_setattr(2) - Set attributes on a mount
    ///     syscall number 442 on x86
    /// </summary>
    private async ValueTask<int> SysMountSetattr(Engine engine, uint a1, ulong a2, uint a3, ulong a4, uint a5,
        uint a6)
    {
        var dfd = (int)a1; // dirfd
        var pathAddr = a2; // path
        var flags = a3; // flags (AT_RECURSIVE, etc.)
        var uattr = a4; // struct mount_attr pointer
        var usize = (int)a5; // size of mount_attr

        // Resolve path
        PathLocation loc;
#if FIBER_NATIVE_KERNEL
        if (NativeMountPolicy.UseFd(flags, AT_EMPTY_PATH, pathAddr == 0))
#else
        if ((flags & AT_EMPTY_PATH) != 0 && pathAddr == 0)
#endif
        {
            var f = GetFD(dfd);
            if (f == null) return -(int)Errno.EBADF;
            loc = f.LivePath;
        }
        else
        {
            var pathErr = ReadPathArgumentBytes(pathAddr, out var path);
            if (pathErr != 0) return pathErr;
            using var pathLease = path;
            loc = PathWalker.PathWalk(path.UnsafeBuffer, path.Length, LookupFlags.FollowSymlink);
        }

        if (!loc.IsValid) return -(int)Errno.ENOENT;

        var mount = loc.Mount!;
        if (mount == null) return -(int)Errno.ENOENT;

        // Read mount_attr structure from guest memory
        // struct mount_attr {
        //     __u64 attr_set;     /* Mount properties to set */
        //     __u64 attr_clr;     /* Mount properties to clear */
        //     __u64 propagation;  /* Mount propagation type */
        //     __u64 userns_fd;    /* User namespace file descriptor */
        // };
        if (uattr == 0 || usize < 32) return -(int)Errno.EINVAL;

        var buf = new byte[32];
        if (!engine.CopyFromUser(uattr, buf))
            return -(int)Errno.EFAULT;

        var attrSet = BitConverter.ToUInt64(buf, 0);
        var attrClr = BitConverter.ToUInt64(buf, 8);

        var setMask = MapMountAttrToMountFlags(attrSet);
        var clearMask = MapMountAttrToMountFlags(attrClr);
        if (mount.SB is FuseSuperBlock)
        {
            if (engine.Owner is not FiberTask task || !task.Process.HasEffectiveCapabilityOrRoot(Process.CapabilitySysAdmin))
                return -(int)Errno.EPERM;
            setMask |= LinuxConstants.MS_NODEV | LinuxConstants.MS_NOSUID;
            clearMask &= ~(LinuxConstants.MS_NODEV | LinuxConstants.MS_NOSUID);
        }
        if (mount.SB is LayerSuperBlock && (clearMask & LinuxConstants.MS_RDONLY) != 0)
            return -(int)Errno.EROFS;
        mount.Flags = ApplyMountFlagUpdate(mount.Flags, setMask, clearMask);
        RefreshMountOptions(mount);

        if (_mountNamespace.Mounts.Contains(mount)) _mountNamespace.NotifyChanged();

        return 0;
    }

    #endregion
}
