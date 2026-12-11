using System.Buffers;
using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.VFS;
using Microsoft.Extensions.Logging;

namespace Fiberish.Syscalls;

public partial class SyscallManager
{
#pragma warning disable CS1998 // Async method lacks await operators - syscall handlers require async signature
    private ValueTask<int> SysBrk(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
        => ValueTask.FromResult(unchecked((int)Brk(engine, a1)));

    private long Brk(Engine engine, ulong newBrk)
    {
        var taskSize = Mem.GetTaskSize(engine);
        if (newBrk == 0) return (long)BrkAddr;

        if (newBrk < BrkBase)
            return (long)BrkAddr;
        if (newBrk > taskSize)
            return (long)BrkAddr;

        using var scope = ProcessAddressSpaceSync.EnterAddressSpaceScope(engine);
        if (newBrk > BrkAddr)
        {
            var start = (BrkAddr + 0xFFF) & LinuxConstants.PageMask64;
            var end = (newBrk + 0xFFF) & LinuxConstants.PageMask64;
            if (end > start)
                try
                {
                    var brkFlags = MapFlags.Private | MapFlags.Anonymous | MapFlags.FixedNoReplace;
                    var lockOnFault = Mem.LockFutureMappings && Mem.LockFutureOnFault;
                    if (Mem.LockFutureMappings)
                    {
                        if (engine.Owner is FiberTask brkTask && brkTask.Process != null &&
                            brkTask.Process.EUID != 0 &&
                            brkTask.Process.TryGetResourceLimit(LinuxConstants.RLIMIT_MEMLOCK, out var brkLimit))
                        {
                            if (brkLimit.Soft == 0 || (ulong)Mem.GetTotalLockedVmBytes() + (end - start) > brkLimit.Soft)
                                return (long)BrkAddr;
                        }
                        brkFlags |= MapFlags.Locked;
                    }

                    var extended = Mem.TryExtendHeapVma(start, end, brkFlags, lockOnFault);
                    if (!extended)
                    {
                        var mapped = ProcessAddressSpaceSync.Mmap(Mem, engine, start, end - start,
                            Protection.Read | Protection.Write, brkFlags, null, 0,
                            "HEAP");
                        if (mapped != start)
                            return (long)BrkAddr;
                    }

                    if ((brkFlags & MapFlags.Locked) != 0)
                    {
                        if (lockOnFault)
                        {
                            if (!extended && Mem.FindVmArea(start) is { } lockedHeapVma)
                                lockedHeapVma.LockOnFault = true;
                        }
                        else if (Mem.LockRange(start, end - start, false, engine) < 0 &&
                                 Mem.FindVmArea(start) is { } heapVma)
                        {
                            heapVma.Flags &= ~MapFlags.Locked;
                        }
                    }
                }
                catch
                {
                    return (long)BrkAddr;
                }

            BrkAddr = newBrk;
            return (long)BrkAddr;
        }

        if (newBrk < BrkAddr)
        {
            var start = (newBrk + 0xFFF) & LinuxConstants.PageMask64;
            var end = (BrkAddr + 0xFFF) & LinuxConstants.PageMask64;
            if (end > start) ProcessAddressSpaceSync.Munmap(Mem, engine, start, end - start);

            BrkAddr = newBrk;
        }

        return (long)BrkAddr;
    }

    private async ValueTask<int> SysMmap2(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
        => unchecked((int)await Mmap(engine, a1, a2, (int)a3, (int)a4, (int)a5,
            (long)a6 * LinuxConstants.PageSize));

    private async ValueTask<long> Mmap(Engine engine, ulong addr, ulong len, int prot, int flags, int fd, long offset)
    {
        var isAnon = (flags & (int)MapFlags.Anonymous) != 0;
        LinuxFile? f = null;
        LinuxFile? mmapFile = null;
        LinuxFile? binderBacking = null;
        BinderDeviceInode? binder = null;
        LinuxFile? backing = null;
        // Linux resolves a file descriptor before do_mmap validates length.
        if (!isAnon)
        {
            f = GetFD(fd);
            const FileFlags O_PATH = (FileFlags)0x200000;
            if (f == null || (f.Flags & O_PATH) != 0) return -(int)Errno.EBADF;
            if (offset < 0) return -(int)Errno.EOVERFLOW;
        }
        if (len == 0) return -(int)Errno.EINVAL;
        var taskSize = Mem.GetTaskSize(engine);
        if (len > taskSize) return -(int)Errno.ENOMEM;

        var isNoReplace = (flags & (int)MapFlags.FixedNoReplace) != 0;
        var isFixed = (flags & (int)MapFlags.Fixed) != 0 || isNoReplace;
        if (isFixed && (addr & LinuxConstants.PageOffsetMask) != 0)
            return -(int)Errno.EINVAL;
        if (!isFixed)
            addr = addr >= taskSize ? 0 : addr & LinuxConstants.PageMask64;
        if (isFixed && addr == 0)
            return -(int)Errno.EINVAL;

        var mapType = flags & 0xF;
        var sharedValidate = mapType == 3;
        if (mapType != 1 && mapType != 2 && (!sharedValidate || isAnon))
            return -(int)Errno.EINVAL;
        var isShared = mapType == 1 || sharedValidate;
        if (sharedValidate)
        {
            // Linux's legacy mmap flags; unknown bits are ignored for MAP_SHARED
            // but explicitly rejected by MAP_SHARED_VALIDATE (MAP_SYNC is not supported).
            const int legacyFlags = 0x01 | 0x02 | 0x10 | 0x20 | 0x40 | 0x100 | 0x800 | 0x1000 |
                                    0x2000 | 0x4000 | 0x8000 | 0x10000 | 0x20000 | 0x40000 |
                                    0x100000;
            if ((flags & ~legacyFlags) != 0) return -(int)Errno.EOPNOTSUPP;
            flags = (flags & ~0xF) | (int)MapFlags.Shared;
        }

        var mapLen = (len + LinuxConstants.PageOffsetMask) & LinuxConstants.PageMask64;
        if (isFixed && (addr >= taskSize || mapLen > taskSize - addr))
            return -(int)Errno.ENOMEM;
        if (isNoReplace)
        {
            var hasOverlap = false;
            Mem.VisitVmAreasInRange(addr, addr + mapLen, _ => hasOverlap = true);
            if (hasOverlap)
                return -(int)Errno.EEXIST;
        }

        if (isAnon)
        {
            fd = -1;
            offset = 0;
        }
        else
        {
            var inode = f!.OpenedInode;
            if (inode == null) return -(int)Errno.EBADF;
            if ((f.Flags & (FileFlags.O_WRONLY | FileFlags.O_RDWR)) == FileFlags.O_WRONLY)
                return -(int)Errno.EACCES;
            if (!inode.SupportsMmap) return -(int)Errno.ENODEV;
            if (inode is BinderDeviceInode device)
            {
                if (engine.Owner is not FiberTask binderTask) return -(int)Errno.EPERM;
                var validate = device.ValidateMmap(f, binderTask, (Protection)prot, mapLen, (ulong)offset);
                if (validate != 0) return validate;
                binder = device;
                // Binder fills this read-only arena from the kernel side, even when
                // libbinder requests MAP_PRIVATE. Use the common backing page cache.
                flags = (flags & ~0xf) | (int)MapFlags.Shared;
            }
            else
            {
                var resolve = inode.ResolveMmapBacking(f, mapLen, ref offset, out backing);
                if (resolve != 0) return resolve;
            }
            if (isShared && (prot & (int)Protection.Write) != 0)
            {
                if (!inode.SupportsWritableSharedMmap) return -(int)Errno.EOPNOTSUPP;
                if (inode is TmpfsInode { BlocksNewWrites: true }) return -(int)Errno.EPERM;
                var canWrite = (f.Flags & (FileFlags.O_WRONLY | FileFlags.O_RDWR)) != 0;
                if (!canWrite) return -(int)Errno.EACCES;
            }
        }

        var futureLock = Mem.LockFutureMappings && (flags & (int)MapFlags.Locked) == 0;
        if (futureLock)
            flags |= (int)MapFlags.Locked;

        if ((flags & (int)MapFlags.Locked) != 0 &&
            engine.Owner is FiberTask lockTask && lockTask.Process != null &&
            lockTask.Process.EUID != 0 &&
            lockTask.Process.TryGetResourceLimit(LinuxConstants.RLIMIT_MEMLOCK, out var memlockLimit))
        {
            if (memlockLimit.Soft == 0 || (ulong)Mem.GetTotalLockedVmBytes() + mapLen > memlockLimit.Soft)
                return -(int)Errno.EAGAIN;
        }

        try
        {
            if (binder != null)
            {
                var owner = ((FiberTask)engine.Owner!).Process;
                binderBacking = engine.MemoryContext.CreateBinderArenaFile(mapLen, owner.EUID, owner.EGID, AnonMount);
                backing = binderBacking;
            }
            if (backing != null)
            {
                // The mapping keeps its own inode FileMmap reference (as before), but its
                // IN_CLOSE notification is deferred through a barrier shared with the fd's
                // open file description.
                var barrier = backing.CloseBarrier ??= new LinuxFile.CloseNotificationBarrier(
                    backing.Dentry, backing.OpenedInode, ((int)backing.Flags & 3) != 0);
                barrier.AddMapping();
                mmapFile = new LinuxFile(backing.LivePath, backing.Flags, LinuxFile.ReferenceKind.MmapHold,
                    backing.OpenedInode, mmapIoFile: backing.OpenedInode is MappingBackedInode { RequiresMmapIoFile: true }
                        ? backing : null)
                {
                    CloseBarrier = barrier
                };
            }

            var res = ProcessAddressSpaceSync.Mmap(Mem, engine, addr, len, (Protection)prot, (MapFlags)flags,
                mmapFile, offset, "MMAP2");
            mmapFile = null; // ownership transferred to VMAs
            if (binder != null)
            {
                Mem.FindVmArea(res)!.DontFork = true;
                binder.SetArena(f!, res, mapLen, binderBacking!);
                binderBacking = null; // ownership transferred to the Binder connection
            }

            const int MAP_POPULATE = 0x8000;
            var endAddr = res + mapLen;
            if ((flags & (int)MapFlags.Locked) != 0)
            {
                if (futureLock && Mem.LockFutureOnFault)
                {
                    if (Mem.FindVmArea(res) is { } lockedVma)
                        lockedVma.LockOnFault = true;
                }
                else
                {
                    var memory = Mem;
                    var mappedVma = memory.FindVmArea(res);
                    var prepared = engine.Owner is FiberTask task
                        ? await memory.PrepareLockRangeAsync(task, res, endAddr)
                        : 0;
                    if (mappedVma != null && ReferenceEquals(memory.FindVmArea(res), mappedVma) &&
                        (prepared < 0 || memory.LockRange(res, mapLen, false, engine) < 0))
                    {
                        mappedVma.Flags &= ~MapFlags.Locked;
                        mappedVma.LockOnFault = false;
                    }
                }
            }
            else if ((flags & MAP_POPULATE) != 0)
            {
                var memory = Mem;
                if (engine.Owner is FiberTask task)
                    await memory.PopulateMappingAsync(task, memory.FindVmArea(res), res, endAddr);
                else
                    for (var p = res; p < endAddr; p += LinuxConstants.PageSize)
                        memory.HandleFault(p, false, engine);
            }

            return (long)res;
        }
        catch (Exception ex)
        {
            Logger.LogErrorDeferred(ex, "[SysMmap2] Unexpected exception during mmap: {Message}", $"{ex.Message}");
            return -(int)Errno.ENOMEM;
        }
        finally
        {
            binderBacking?.Close();
            if (mmapFile != null)
            {
                mmapFile.Close();
                mmapFile.CloseBarrier?.OnMappingReleased();
            }
        }
    }

    private async ValueTask<int> SysMunmap(Engine engine, ulong a1, ulong a2, uint a3, uint a4, uint a5, uint a6)
    {
        if (a2 == 0) return -(int)Errno.EINVAL;
        if ((a1 & LinuxConstants.PageOffsetMask) != 0) return -(int)Errno.EINVAL;
        var taskSize = Mem.GetTaskSize(engine);
        if (a2 > taskSize) return -(int)Errno.EINVAL;
        var roundedLength = (a2 + LinuxConstants.PageOffsetMask) & LinuxConstants.PageMask64;
        if (a1 >= taskSize || roundedLength > taskSize - a1) return -(int)Errno.EINVAL;
        var rc = ProcessAddressSpaceSync.Munmap(Mem, engine, a1, roundedLength);
        return rc < 0 ? rc : 0;
    }

    private async ValueTask<int> SysMprotect(Engine engine, ulong a1, ulong a2, uint a3, uint a4, uint a5, uint a6)
    {
        var addr = a1;
        var len = a2;
        const uint protGrowsDown = 0x01000000;
        var prot = (Protection)(a3 & 7);

        if (len == 0) return 0;
        if ((addr & LinuxConstants.PageOffsetMask) != 0) return -(int)Errno.EINVAL;
        if ((a3 & ~(protGrowsDown | 7u)) != 0) return -(int)Errno.EINVAL;
        var taskSize = Mem.GetTaskSize(engine);
        if (addr >= taskSize || len > taskSize) return -(int)Errno.ENOMEM;
        var roundedLength = (len + LinuxConstants.PageOffsetMask) & LinuxConstants.PageMask64;
        if (roundedLength > taskSize - addr) return -(int)Errno.ENOMEM;
        var endLong = addr + roundedLength;

        if ((a3 & protGrowsDown) != 0)
        {
            if (!Mem.TryGetVmaWindowForSyscall(addr, endLong, out var first, out _))
                return -(int)Errno.ENOMEM;
            var vma = Mem.VMAs[first];
            if ((vma.Flags & MapFlags.GrowDown) == 0) return -(int)Errno.EINVAL;
            addr = vma.Start;
            roundedLength = endLong - addr;
        }

        if (Mem.TryGetVmaWindowForSyscall(addr, endLong, out var startIndex, out var endIndexExclusive))
        {
            var vmas = Mem.VMAs;
            for (var i = startIndex; i < endIndexExclusive; i++)
            {
                var vma = vmas[i];
                if ((prot & Protection.Write) != 0 && (vma.Flags & MapFlags.Shared) != 0 &&
                    vma.LogicalInode is { SupportsWritableSharedMmap: false })
                    return -(int)Errno.EOPNOTSUPP;
                if ((prot & Protection.Write) != 0 && (vma.Flags & MapFlags.Shared) != 0 && vma.File != null &&
                    ((vma.File.Flags & FileFlags.O_RDWR) == 0 || vma.LogicalInode is TmpfsInode { HasWriteSeal: true } ||
                     vma.FileMapping is { SharedWriteSealed: true }))
                    return -(int)Errno.EACCES;
            }
        }

        return ProcessAddressSpaceSync.Mprotect(Mem, engine, addr, roundedLength, prot);
    }

    private async ValueTask<int> SysMadvise(Engine engine, ulong a1, ulong a2, uint a3, uint a4, uint a5, uint a6)
    {
        const uint MADV_NORMAL = 0;
        const uint MADV_RANDOM = 1;
        const uint MADV_SEQUENTIAL = 2;
        const uint MADV_WILLNEED = 3;
        const uint MADV_DONTNEED = 4;
        const uint MADV_FREE = 8;
        const uint MADV_REMOVE = 9;
        const uint MADV_DONTFORK = 10;
        const uint MADV_DOFORK = 11;
        const uint MADV_MERGEABLE = 12;
        const uint MADV_UNMERGEABLE = 13;
        const uint MADV_HUGEPAGE = 14;
        const uint MADV_NOHUGEPAGE = 15;
        const uint MADV_DONTDUMP = 16;
        const uint MADV_DODUMP = 17;
        const uint MADV_WIPEONFORK = 18;
        const uint MADV_KEEPONFORK = 19;
        const uint MADV_COLD = 20;
        const uint MADV_PAGEOUT = 21;

        // There is no hardware memory-failure injection facility in this runtime.
        if (a3 is 100 or 101) return -(int)Errno.EINVAL; // MADV_HWPOISON / MADV_SOFT_OFFLINE
        if (a2 == 0) return 0;
        if ((a1 & LinuxConstants.PageOffsetMask) != 0) return -(int)Errno.EINVAL;

        var taskSize = Mem.GetTaskSize(engine);
        if (a1 >= taskSize || a2 > taskSize) return -(int)Errno.ENOMEM;
        var alignedLen = (a2 + LinuxConstants.PageOffsetMask) & LinuxConstants.PageMask64;
        if (alignedLen > taskSize - a1) return -(int)Errno.ENOMEM;
        var end = a1 + alignedLen;

        var knownAdvice = a3 is MADV_NORMAL or MADV_RANDOM or MADV_SEQUENTIAL or MADV_WILLNEED or
                          MADV_DONTNEED or MADV_FREE or MADV_REMOVE or MADV_DONTFORK or MADV_DOFORK or
                          MADV_MERGEABLE or MADV_UNMERGEABLE or MADV_HUGEPAGE or MADV_NOHUGEPAGE or
                          MADV_DONTDUMP or MADV_DODUMP or MADV_WIPEONFORK or MADV_KEEPONFORK or
                          MADV_COLD or MADV_PAGEOUT;
        if (!knownAdvice) return -(int)Errno.EINVAL;

        if (!Mem.TryGetContiguousVmaWindow(a1, end, out var startIndex, out var endIndexExclusive))
            return -(int)Errno.ENOMEM;

        var vmas = Mem.VMAs;
        if (a3 == MADV_REMOVE)
        {
            for (var i = startIndex; i < endIndexExclusive; i++)
            {
                var vma = vmas[i];
                if ((vma.Perms & Protection.Write) == 0 || (vma.Flags & MapFlags.Shared) == 0 || vma.LogicalInode is not TmpfsInode)
                    return -(int)Errno.EINVAL;
                if (vma.LogicalInode is TmpfsInode { BlocksNewWrites: true })
                    return -(int)Errno.EPERM;
            }
            return MadviseRemoveRange(engine, a1, end, startIndex, endIndexExclusive);
        }

        if (a3 is MADV_MERGEABLE or MADV_UNMERGEABLE)
        {
            for (var i = startIndex; i < endIndexExclusive; i++)
            {
                var vma = vmas[i];
                if ((vma.Flags & MapFlags.Shared) != 0 && (vma.Perms & Protection.Write) == 0)
                    return -(int)Errno.EINVAL;
            }
        }

        if (a3 == MADV_FREE)
        {
            for (var i = startIndex; i < endIndexExclusive; i++)
            {
                var vma = vmas[i];
                if (vma.IsFileBacked || (vma.Flags & MapFlags.Private) == 0 || (vma.Flags & MapFlags.Shared) != 0)
                    return -(int)Errno.EINVAL;
            }
        }

        return a3 switch
        {
            MADV_DONTNEED => ProcessAddressSpaceSync.MadviseDontNeed(Mem, engine, a1, alignedLen),
            MADV_DONTFORK => ProcessAddressSpaceSync.MadviseForkInheritance(Mem, engine, a1, alignedLen, true),
            MADV_DOFORK => ProcessAddressSpaceSync.MadviseForkInheritance(Mem, engine, a1, alignedLen, false),
            MADV_WIPEONFORK => ProcessAddressSpaceSync.MadviseWipeOnFork(Mem, engine, a1, alignedLen, true),
            MADV_KEEPONFORK => ProcessAddressSpaceSync.MadviseWipeOnFork(Mem, engine, a1, alignedLen, false),
            _ => 0
        };
    }

    private int MadviseRemoveRange(Engine engine, ulong start, ulong end, int startIndex, int endIndexExclusive)
    {
        var vmas = Mem.VMAs;
        var mutationCtx = CreateFileMutationContext(engine);
        for (var i = startIndex; i < endIndexExclusive; i++)
        {
            var vma = vmas[i];
            var overlapStart = Math.Max(vma.Start, start);
            var overlapEnd = Math.Min(vma.End, end);
            if (overlapStart >= overlapEnd)
                continue;

            var inode = vma.BackingInode ?? vma.LogicalInode;
            if (inode == null)
                return -(int)Errno.EINVAL;

            var fileOffset = vma.Offset + (long)(overlapStart - vma.Start);
            var holeLen = (long)(overlapEnd - overlapStart);
            var rc = inode.PunchHole(fileOffset, holeLen, mutationCtx);
            if (rc < 0)
                return rc;
        }
        return 0;
    }

    private async ValueTask<int> SysMsync(Engine engine, ulong addr, ulong len, uint flags, uint a4, uint a5,
        uint a6)
    {
        const uint MS_ASYNC = 1, MS_INVALIDATE = 2, MS_SYNC = 4;
        if ((addr & LinuxConstants.PageOffsetMask) != 0 || (flags & ~7u) != 0 ||
            (flags & (MS_ASYNC | MS_SYNC)) == (MS_ASYNC | MS_SYNC))
            return -(int)Errno.EINVAL;
        if (len == 0) return 0;
        var taskSize = Mem.GetTaskSize(engine);
        if (addr >= taskSize || len > taskSize) return -(int)Errno.ENOMEM;
        var roundedLength = (len + LinuxConstants.PageOffsetMask) & LinuxConstants.PageMask64;
        if (roundedLength > taskSize - addr) return -(int)Errno.ENOMEM;
        var end = addr + roundedLength;

        var hasHole = !Mem.TryGetContiguousVmaWindow(addr, end, out var startIndex, out var endIndexExclusive);
        if ((flags & MS_INVALIDATE) != 0 &&
            Mem.TryGetVmaWindowForSyscall(addr, end, out var winStart, out var winEnd))
        {
            var vmas = Mem.VMAs;
            for (var i = winStart; i < winEnd; i++)
            {
                if ((vmas[i].Flags & MapFlags.Locked) != 0)
                    return -(int)Errno.EBUSY;
            }
        }
        _ = startIndex;
        _ = endIndexExclusive;
        ProcessAddressSpaceSync.SyncSharedRange(Mem, engine, addr, len);
        return hasHole ? -(int)Errno.ENOMEM : 0;
    }

    private async ValueTask<int> SysMincore(Engine engine, ulong a1, ulong a2, ulong a3, uint a4, uint a5, uint a6)
    {
        var addr = a1;
        var len = a2;
        var vecPtr = a3;

        if ((addr & LinuxConstants.PageOffsetMask) != 0) return -(int)Errno.EINVAL;
        if (len == 0) return 0;
        if (vecPtr == 0) return -(int)Errno.EFAULT;

        var taskSize = Mem.GetTaskSize(engine);
        if (addr >= taskSize || len > taskSize) return -(int)Errno.ENOMEM;
        var roundedLen = (len + LinuxConstants.PageOffsetMask) & LinuxConstants.PageMask64;
        if (roundedLen > taskSize - addr) return -(int)Errno.ENOMEM;
        var end = addr + roundedLen;

        if (!Mem.TryGetContiguousVmaWindow(addr, end, out var startIndex, out var endIndexExclusive))
            return -(int)Errno.ENOMEM;

        var vmas = Mem.VMAs;
        var pageCount = (int)(roundedLen / LinuxConstants.PageSize);
        if (!engine.IsUserRange(vecPtr, (ulong)pageCount)) return -(int)Errno.EFAULT;
        const int ChunkSize = 256;
        Span<byte> chunk = stackalloc byte[ChunkSize];

        var vmaIdx = startIndex;
        var currentVma = vmas[vmaIdx];
        var written = 0;

        while (written < pageCount)
        {
            var batch = Math.Min(ChunkSize, pageCount - written);
            for (var i = 0; i < batch; i++)
            {
                var p = addr + (ulong)(written + i) * LinuxConstants.PageSize;
                while (p >= currentVma.End && vmaIdx + 1 < endIndexExclusive)
                    currentVma = vmas[++vmaIdx];

                var isResident = false;
                if (p >= currentVma.Start && p < currentVma.End)
                {
                    var pageIndex = currentVma.GetPageIndex(p);
                    if (currentVma.IsFileBacked)
                    {
                        if (Mem.PageMapping.TryGet(p, out _))
                            isResident = true;
                        else if (currentVma.VmAnonVma is { } anon && anon.PeekPage(pageIndex) != IntPtr.Zero)
                            isResident = true;
                        else if (currentVma.VmMapping is { } mapping && mapping.PeekPage(pageIndex) != IntPtr.Zero)
                            isResident = true;
                        else if (currentVma.LogicalInode is IHostMappedCacheDropper dropper &&
                                 dropper.CheckPageResidency((long)pageIndex) == HostPageResidencyStatus.Resident)
                            isResident = true;
                    }
                    else
                    {
                        if (currentVma.VmAnonVma is { } anon && anon.PeekPage(pageIndex) != IntPtr.Zero)
                            isResident = true;
                        else if ((currentVma.Flags & MapFlags.Locked) != 0 && Mem.PageMapping.TryGet(p, out _))
                            isResident = true;
                    }
                }

                chunk[i] = (byte)(isResident ? 1 : 0);
            }

            if (!engine.CopyToUser(vecPtr + (uint)written, chunk[..batch]))
                return -(int)Errno.EFAULT;

            written += batch;
        }

        return 0;
    }

    private async ValueTask<int> SysMlock(Engine engine, ulong a1, ulong a2, uint a3, uint a4, uint a5, uint a6)
    {
        return await SysMlock2(engine, a1, a2, 0, a4, a5, a6);
    }

    private async ValueTask<int> SysMlock2(Engine engine, ulong a1, ulong a2, uint a3, uint a4, uint a5, uint a6)
    {
        var addr = a1;
        var len = a2;
        var flags = a3;

        const uint MLOCK_ONFAULT = 0x01;
        if ((flags & ~MLOCK_ONFAULT) != 0) return -(int)Errno.EINVAL;
        if (len == 0) return 0;

        var taskSize = Mem.GetTaskSize(engine);
        if (addr >= taskSize || len > taskSize - addr) return -(int)Errno.ENOMEM;
        var start = addr & LinuxConstants.PageMask64;
        var end = (addr + len + LinuxConstants.PageOffsetMask) & LinuxConstants.PageMask64;
        if (end <= start || end > taskSize) return -(int)Errno.ENOMEM;

        var memory = Mem;
        var task = engine.Owner as FiberTask;
        var onFault = (flags & MLOCK_ONFAULT) != 0;
        while (true)
        {
            if (!memory.TryGetContiguousVmaWindow(start, end, out _, out _))
                return -(int)Errno.ENOMEM;

            if (task?.Process is { EUID: not 0 } process &&
                process.TryGetResourceLimit(LinuxConstants.RLIMIT_MEMLOCK, out var limit))
            {
                if (limit.Soft == 0) return -(int)Errno.EPERM;
                var totalLockedAfter = memory.GetTotalLockedVmBytes() + memory.GetAdditionalLockBytes(start, end);
                if ((ulong)totalLockedAfter > limit.Soft) return -(int)Errno.ENOMEM;
            }

            if (!onFault && task != null && memory.HasColdLockPages(start, end))
            {
                var prepared = await memory.PrepareLockRangeAsync(task, start, end);
                if (prepared < 0) return prepared == -(int)Errno.EFAULT ? -(int)Errno.ENOMEM : prepared;
                continue;
            }

            using var scope = ProcessAddressSpaceSync.EnterAddressSpaceScope(engine);
            return memory.LockRange(start, end - start, onFault, engine);
        }
    }

    private async ValueTask<int> SysMunlock(Engine engine, ulong a1, ulong a2, uint a3, uint a4, uint a5, uint a6)
    {
        var addr = a1;
        var len = a2;
        if (len == 0) return 0;

        var taskSize = Mem.GetTaskSize(engine);
        if (addr >= taskSize || len > taskSize - addr) return -(int)Errno.ENOMEM;
        var start = addr & LinuxConstants.PageMask64;
        var end = (addr + len + LinuxConstants.PageOffsetMask) & LinuxConstants.PageMask64;
        if (end <= start || end > taskSize) return -(int)Errno.ENOMEM;

        if (!Mem.TryGetContiguousVmaWindow(start, end, out _, out _))
            return -(int)Errno.ENOMEM;

        using var scope = ProcessAddressSpaceSync.EnterAddressSpaceScope(engine);
        return Mem.UnlockRange(start, end - start);
    }

    private async ValueTask<int> SysMlockall(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
        var flags = a1;
        const uint MCL_CURRENT = 1, MCL_FUTURE = 2, MCL_ONFAULT = 4;
        if (flags == 0 || (flags & ~(MCL_CURRENT | MCL_FUTURE | MCL_ONFAULT)) != 0)
            return -(int)Errno.EINVAL;
        if ((flags & MCL_ONFAULT) != 0 && (flags & (MCL_CURRENT | MCL_FUTURE)) == 0)
            return -(int)Errno.EINVAL;

        var memory = Mem;
        var task = engine.Owner as FiberTask;
        var current = (flags & MCL_CURRENT) != 0;
        var onFault = (flags & MCL_ONFAULT) != 0;
        while (true)
        {
            if (task?.Process is { EUID: not 0 } process &&
                process.TryGetResourceLimit(LinuxConstants.RLIMIT_MEMLOCK, out var limit))
            {
                if (limit.Soft == 0) return -(int)Errno.EPERM;
                if (current && (ulong)memory.GetTotalVmBytes() > limit.Soft)
                    return -(int)Errno.ENOMEM;
            }

            if (current && !onFault && task != null && memory.HasColdLockPages(0, memory.GetTaskSize(engine)))
            {
                // The current VMA set can change while preparing these ranges.
                // Check it and the resource limit again before locking any pages.
                var ranges = memory.VMAs.Where(vma => vma.IsFileBacked).Select(vma => (vma.Start, vma.End)).ToArray();
                foreach (var (start, end) in ranges)
                {
                    var prepared = await memory.PrepareLockRangeAsync(task, start, end, skipUnmapped: true);
                    if (prepared < 0) return prepared == -(int)Errno.EFAULT ? -(int)Errno.ENOMEM : prepared;
                }
                continue;
            }

            using var scope = ProcessAddressSpaceSync.EnterAddressSpaceScope(engine);
            return memory.MlockAll(current, (flags & MCL_FUTURE) != 0, onFault, engine);
        }
    }

    private async ValueTask<int> SysMunlockall(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
        using var scope = ProcessAddressSpaceSync.EnterAddressSpaceScope(engine);
        Mem.MunlockAll();
        return 0;
    }

    private ValueTask<int> SysMremap(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
        => ValueTask.FromResult(unchecked((int)Mremap(engine, a1, a2, a3, (int)a4, a5)));

    private long Mremap(Engine engine, ulong oldAddr, ulong oldLen, ulong newLen, int flags, ulong newAddr)
    {

        const int MREMAP_MAYMOVE = 1;
        const int MREMAP_FIXED = 2;

        if (newLen == 0) return -(int)Errno.EINVAL;
        if ((oldAddr & LinuxConstants.PageOffsetMask) != 0) return -(int)Errno.EINVAL;
        if ((flags & ~(MREMAP_MAYMOVE | MREMAP_FIXED)) != 0) return -(int)Errno.EINVAL;
        var taskSize = Mem.GetTaskSize(engine);
        if (oldLen > taskSize || newLen > taskSize) return -(int)Errno.ENOMEM;

        var mayMove = (flags & MREMAP_MAYMOVE) != 0;
        var isFixed = (flags & MREMAP_FIXED) != 0;

        if (isFixed && !mayMove) return -(int)Errno.EINVAL;
        if (isFixed && (newAddr & LinuxConstants.PageOffsetMask) != 0) return -(int)Errno.EINVAL;

        using var scope = ProcessAddressSpaceSync.EnterAddressSpaceScope(engine);
        // Align sizes to page boundaries
        var oldLenAligned = (oldLen + LinuxConstants.PageOffsetMask) & LinuxConstants.PageMask64;
        var newLenAligned = (newLen + LinuxConstants.PageOffsetMask) & LinuxConstants.PageMask64;
        if (oldAddr >= taskSize || oldLenAligned > taskSize - oldAddr) return -(int)Errno.EFAULT;
        if (isFixed)
        {
            if (newAddr >= taskSize || newLenAligned > taskSize - newAddr) return -(int)Errno.EINVAL;
            if (newAddr < oldAddr + oldLenAligned &&
                oldAddr < newAddr + newLenAligned) return -(int)Errno.EINVAL;
            if (newAddr < LinuxConstants.MinMmapAddr) return -(int)Errno.EPERM;
        }

        // Find the existing VmArea containing oldAddr
        var oldVma = Mem.FindVmArea(oldAddr);
        if (oldVma == null) return -(int)Errno.EFAULT;
        if (oldLen == 0 && (oldVma.Flags & MapFlags.Shared) == 0) return -(int)Errno.EINVAL;

        var oldEnd = oldAddr + oldLenAligned;
        List<VmArea>? sourceSlices = null;
        if (oldEnd > oldVma.End)
        {
            sourceSlices = GetPrivateAnonymousRemapSlices(oldAddr, oldEnd);
            if (sourceSlices == null) return -(int)Errno.EFAULT;
        }
        var lastSourceVma = sourceSlices?[^1] ?? oldVma;

        // Case 1: Shrinking
        if (!isFixed && newLenAligned < oldLenAligned)
        {
            var unmapStart = oldAddr + newLenAligned;
            var unmapLen = oldLenAligned - newLenAligned;
            ProcessAddressSpaceSync.Munmap(Mem, engine, unmapStart, unmapLen);
            return (long)oldAddr;
        }

        // Case 2: Same size
        if (!isFixed && newLenAligned == oldLenAligned) return (long)oldAddr;

        // Case 3: Growing — try in place first
        var growLen = newLenAligned > oldLenAligned ? newLenAligned - oldLenAligned : 0;
        var growStart = oldAddr + oldLenAligned;

        // Check if there's free space right after the old region
        var canGrowInPlace = !isFixed && oldAddr + newLenAligned <= taskSize &&
                             !Mem.TryGetVmaWindowForSyscall(growStart, growStart + growLen, out _, out _);

        if (canGrowInPlace)
        {
            if ((oldVma.Flags & MapFlags.Locked) != 0 &&
                engine.Owner is FiberTask lockTask && lockTask.Process != null &&
                lockTask.Process.EUID != 0 &&
                lockTask.Process.TryGetResourceLimit(LinuxConstants.RLIMIT_MEMLOCK, out var memlockLimit))
            {
                if (memlockLimit.Soft == 0 || (ulong)Mem.GetTotalLockedVmBytes() + growLen > memlockLimit.Soft)
                    return -(int)Errno.ENOMEM;
            }

            // Extend the trailing VMA when the old range contains all of it.
            if (oldAddr <= lastSourceVma.Start && oldEnd == lastSourceVma.End)
            {
                lastSourceVma.End = oldAddr + newLenAligned;
                Mem.ResetVmAreaAttachmentsAfterResize(lastSourceVma);
                if ((lastSourceVma.Flags & MapFlags.Locked) != 0 && !lastSourceVma.LockOnFault)
                {
                    if (Mem.LockRange(growStart, growLen, false, engine) < 0)
                        lastSourceVma.Flags &= ~MapFlags.Locked;
                }
                return (long)oldAddr;
            }

            // For partial-range growth, map the appended slice with the same backing.
            var growRc = TryMapRemapSlice(this, engine, lastSourceVma, growStart, growLen, growStart);
            if (growRc == 0)
                return (long)oldAddr;
            if (growRc != -(int)Errno.ENOMEM)
                return growRc;
        }

        // Case 4: Need to move
        if (!mayMove) return -(int)Errno.ENOMEM;

        var copyLen = Math.Min(oldLenAligned, newLenAligned);
        var sourceOffset = ComputeSliceOffset(oldVma, oldAddr);

        var splitMiddle = oldAddr > oldVma.Start && oldAddr + oldLenAligned < oldVma.End;
        var neededVmas = 1 + (splitMiddle ? 1 : 0);
        if (!Mem.CanAllocateVmas(neededVmas))
            return -(int)Errno.ENOMEM;

        if (newLenAligned > oldLenAligned && (oldVma.Flags & MapFlags.Locked) != 0 &&
            engine.Owner is FiberTask moveLockTask && moveLockTask.Process != null &&
            moveLockTask.Process.EUID != 0 &&
            moveLockTask.Process.TryGetResourceLimit(LinuxConstants.RLIMIT_MEMLOCK, out var moveLimit))
        {
            var delta = newLenAligned - oldLenAligned;
            if (moveLimit.Soft == 0 || (ulong)Mem.GetTotalLockedVmBytes() + delta > moveLimit.Soft)
                return -(int)Errno.ENOMEM;
        }

        // Find or use target address
        ulong targetAddr;
        if (isFixed)
        {
            targetAddr = newAddr;
            // MREMAP_FIXED acts like MAP_FIXED — unmap anything at the target
            ProcessAddressSpaceSync.Munmap(Mem, engine, targetAddr, newLenAligned);
        }
        else
        {
            targetAddr = Mem.FindFreeRegion(newLenAligned);
            if (targetAddr == 0) return -(int)Errno.ENOMEM;
        }

        // Allocate new region
        var mapRc = TryMapRemapSlice(this, engine, oldVma, targetAddr, newLenAligned, oldAddr, sourceOffset);
        if (mapRc != 0)
            return mapRc;

        var targetVma = Mem.FindVmArea(targetAddr);
        if (targetVma != null)
        {
            if (sourceSlices == null)
                Mem.MigrateVmaPages(oldVma, oldAddr, targetVma, targetAddr, copyLen, engine);
            else
                foreach (var slice in sourceSlices)
                {
                    var sliceStart = Math.Max(oldAddr, slice.Start);
                    var sliceEnd = Math.Min(oldAddr + copyLen, slice.End);
                    if (sliceStart >= sliceEnd) break;
                    Mem.MigrateVmaPages(slice, sliceStart, targetVma, targetAddr + (sliceStart - oldAddr),
                        sliceEnd - sliceStart, engine);
                }

            if ((targetVma.Flags & MapFlags.Locked) != 0 && !targetVma.LockOnFault && newLenAligned > copyLen)
            {
                var tailStart = targetAddr + copyLen;
                if (Mem.LockRange(tailStart, newLenAligned - copyLen, false, engine) < 0)
                    targetVma.Flags &= ~MapFlags.Locked;
            }
        }

        // Unmap old region
        ProcessAddressSpaceSync.Munmap(Mem, engine, oldAddr, oldLenAligned);

        return (long)targetAddr;
    }

    private List<VmArea>? GetPrivateAnonymousRemapSlices(ulong start, ulong end)
    {
        if (!Mem.TryGetContiguousVmaWindow(start, end, out var first, out var endExclusive))
            return null;

        var vmas = Mem.VMAs;
        var initial = vmas[first];
        const MapFlags privateAnonymous = MapFlags.Private | MapFlags.Anonymous;
        if ((initial.Flags & privateAnonymous) != privateAnonymous || initial.FileMapping != null ||
            initial.HasSyntheticZeroRange)
            return null;

        // A partial mprotect may leave VMA boundaries after the original protection is restored.
        // Only treat compatible slices of the same anonymous allocation as a remap source.
        var slices = new List<VmArea>(endExclusive - first) { initial };
        var previous = initial;
        for (var i = first + 1; i < endExclusive; i++)
        {
            var next = vmas[i];
            if (next.FileMapping != null || next.HasSyntheticZeroRange ||
                !ReferenceEquals(previous.VmMapping, next.VmMapping) ||
                !ReferenceEquals(previous.VmAnonVma?.ForkOrigin, next.VmAnonVma?.ForkOrigin) ||
                previous.VmPgoff + previous.Length / LinuxConstants.PageSize != next.VmPgoff ||
                previous.Perms != next.Perms || previous.Flags != next.Flags || previous.Name != next.Name ||
                previous.DontFork != next.DontFork || previous.WipeOnFork != next.WipeOnFork ||
                previous.LockOnFault != next.LockOnFault || previous.GrowDownLimit != next.GrowDownLimit ||
                previous.GrowDownGuardGap != next.GrowDownGuardGap)
                return null;

            slices.Add(next);
            previous = next;
        }

        return slices;
    }

    private async ValueTask<int> SysRemapFilePages(Engine engine, ulong a1, ulong a2, uint a3, ulong a4, uint a5, uint a6)
    {
        var addr = a1;
        var size = a2;
        var prot = a3;
        var pgoff = a4;
        var flags = (int)a5;

        if (size == 0) return -(int)Errno.EINVAL;
        if ((addr & LinuxConstants.PageOffsetMask) != 0) return -(int)Errno.EINVAL;
        if ((size & LinuxConstants.PageOffsetMask) != 0) return -(int)Errno.EINVAL;
        if (prot != 0) return -(int)Errno.EINVAL;
        if (flags != 0) return -(int)Errno.EINVAL;

        var taskSize = Mem.GetTaskSize(engine);
        if (addr >= taskSize || size > taskSize - addr) return -(int)Errno.EINVAL;

        using var scope = ProcessAddressSpaceSync.EnterAddressSpaceScope(engine);

        var end = addr + size;
        if (!Mem.TryGetContiguousVmaWindow(addr, end, out var startIndex, out var endIndexExclusive))
            return -(int)Errno.ENOMEM;

        var vmas = Mem.VMAs;
        for (var i = startIndex; i < endIndexExclusive; i++)
        {
            var v = vmas[i];
            if (!v.IsFileBacked || (v.Flags & MapFlags.Shared) == 0)
                return -(int)Errno.EINVAL;
        }

        if (pgoff > (ulong)(long.MaxValue / LinuxConstants.PageSize)) return -(int)Errno.EINVAL;
        var newOffset = (long)pgoff * LinuxConstants.PageSize;
        if (size > (ulong)(long.MaxValue - newOffset)) return -(int)Errno.EINVAL;
        return ProcessAddressSpaceSync.RemapFileRange(Mem, engine, addr, size, newOffset, pgoff);
    }

    private static int TryMapRemapSlice(SyscallManager sm, Engine engine, VmArea sourceVma, ulong targetAddr,
        ulong length, ulong sourceAddr, long? sourceOffset = null)
    {
        LinuxFile? clonedFile = null;
        try
        {
            clonedFile = CloneMappingFile(sourceVma);
            var offset = sourceOffset ?? ComputeSliceOffset(sourceVma, sourceAddr);
            var flags = (sourceVma.Flags | MapFlags.Fixed) & ~MapFlags.FixedNoReplace;

            _ = ProcessAddressSpaceSync.Mmap(sm.Mem, engine, targetAddr, length, sourceVma.Perms, flags,
                clonedFile, offset, sourceVma.Name);
            clonedFile = null; // ownership transferred to the new VmArea
            if (sm.Mem.FindVmArea(targetAddr) is { } targetVma)
            {
                if (!sourceVma.IsFileBacked)
                    targetVma.VmPgoff = sourceVma.GetPageIndex(sourceAddr);
                if (targetVma.FileMapping != null && sourceVma.FileMapping != null)
                    targetVma.FileMapping.SharedWriteSealed = sourceVma.FileMapping.SharedWriteSealed;
                targetVma.DontFork = sourceVma.DontFork;
                targetVma.AnonymousName = sourceVma.AnonymousName;
                targetVma.WipeOnFork = sourceVma.WipeOnFork;
                targetVma.LockOnFault = sourceVma.LockOnFault;
                targetVma.GrowDownLimit = sourceVma.GrowDownLimit;
                targetVma.GrowDownGuardGap = sourceVma.GrowDownGuardGap;
            }
            return 0;
        }
        catch (OutOfMemoryException)
        {
            return -(int)Errno.ENOMEM;
        }
        catch (ArgumentException)
        {
            return -(int)Errno.EINVAL;
        }
        catch (InvalidOperationException)
        {
            return -(int)Errno.ENOMEM;
        }
        finally
        {
            clonedFile?.Close();
        }
    }

    private static LinuxFile? CloneMappingFile(VmArea sourceVma)
    {
        var file = sourceVma.File;
        if (file == null) return null;
        file.Get();
        return file;
    }

    private static long ComputeSliceOffset(VmArea sourceVma, ulong sourceAddr)
    {
        if (!sourceVma.IsFileBacked) return 0;
        return sourceVma.Offset + sourceVma.GetRelativeOffsetForAddress(sourceAddr);
    }
}
