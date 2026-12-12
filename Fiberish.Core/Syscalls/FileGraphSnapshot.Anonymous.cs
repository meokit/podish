using Fiberish.Core;
using Fiberish.Native;
using Fiberish.VFS;

namespace Fiberish.Syscalls;

public sealed class AnonymousFileCheckpoint
{
    public PipeFileCheckpoint? Pipe { get; set; }
    public EventFdFileCheckpoint? EventFd { get; set; }
    public SignalFdFileCheckpoint? SignalFd { get; set; }
    public TimerFdFileCheckpoint? TimerFd { get; set; }
    public TimerFdFileCheckpoint? ArmedTimerFd { get; set; }
    public TmpfsCheckpointInode? Memfd { get; set; }
    public TmpfsCheckpointInode? BinderArena { get; set; }
    public TmpfsCheckpointInode? DmaHeapBacking { get; set; }
    internal TmpfsCheckpointInode? Shmem => Memfd ?? BinderArena ?? DmaHeapBacking;

    internal void Validate()
    {
        int kinds = (Pipe != null ? 1 : 0) + (EventFd != null ? 1 : 0) + (SignalFd != null ? 1 : 0) + (TimerFd != null ? 1 : 0) + (ArmedTimerFd != null ? 1 : 0) +
            (Memfd != null ? 1 : 0) + (BinderArena != null ? 1 : 0) + (DmaHeapBacking != null ? 1 : 0);
        if (kinds != 1) throw new InvalidDataException("Invalid anonymous checkpoint object kind.");
        Pipe?.Validate();
        if (EventFd is { Counter: ulong.MaxValue }) throw new InvalidDataException("Invalid eventfd counter.");
        if ((TimerFd ?? ArmedTimerFd) is { } timer && (timer.IntervalMs < 0 || (timer.TimerDelay == null ? timer.TimerOrder != -1 :
                timer.TimerDelay <= 0 || timer.TimerOrder < 0) || timer.ClockId is not
            (LinuxConstants.CLOCK_REALTIME or LinuxConstants.CLOCK_MONOTONIC or LinuxConstants.CLOCK_BOOTTIME or
                LinuxConstants.CLOCK_REALTIME_ALARM or LinuxConstants.CLOCK_BOOTTIME_ALARM)))
            throw new InvalidDataException("Invalid timerfd checkpoint.");
        if ((TimerFd != null && (TimerFd.TimerDelay != null || TimerFd.MonotonicDeadlineMs != null)) ||
            (ArmedTimerFd != null && ArmedTimerFd.TimerDelay == null) ||
            (ArmedTimerFd?.CancelOnSetRequested == true) ||
            (ArmedTimerFd?.MonotonicDeadlineMs is long deadline &&
                (deadline <= 0 || ArmedTimerFd.ClockId is not (LinuxConstants.CLOCK_MONOTONIC or
                    LinuxConstants.CLOCK_BOOTTIME or LinuxConstants.CLOCK_BOOTTIME_ALARM))))
            throw new InvalidDataException("Invalid armed timerfd checkpoint variant.");
        if (Memfd is { } memfd && (!memfd.IsMemfd || memfd.Type != InodeType.File || memfd.Pages == null ||
            memfd.Xattrs == null || string.IsNullOrEmpty(memfd.MemfdDisplayName)))
            throw new InvalidDataException("Invalid detached memfd checkpoint.");
        if (BinderArena is { } arena && (arena.IsMemfd || arena.Type != InodeType.File || arena.Pages == null ||
            arena.Size == 0 || arena.Size > 4 * 1024 * 1024 || arena.Xattrs == null))
            throw new InvalidDataException("Invalid detached Binder arena checkpoint.");
        if (DmaHeapBacking is { } dma && (dma.IsMemfd || dma.Type != InodeType.File || dma.Size == 0 ||
            (dma.Size & LinuxConstants.PageOffsetMask) != 0))
            throw new InvalidDataException("Invalid DMA heap backing.");
        if (Shmem is { } shmem) TmpfsCheckpoint.ValidateDetached(shmem);
    }

    internal long ShmemBytes()
    {
        if (Shmem is not { } shmem) return 0;
        long size = 0;
        foreach (var page in shmem.Pages)
        {
            if (page?.Data == null || page.Data.Length is < 1 or > LinuxConstants.PageSize)
                throw new InvalidDataException("Invalid memfd page checkpoint.");
            size += page.Data.Length;
        }
        return size;
    }

    internal static bool IsDetachedMemfd(Inode? inode) =>
        inode?.GetType() == typeof(TmpfsInode) && inode is TmpfsInode { IsMemfd: true, LinkCount: 0 };

    internal static bool CanCapture(Inode? inode) => inode is PipeInode or EventFdInode or TimerFdInode or SignalFdInode || IsDetachedMemfd(inode);
    internal static bool IsDmaHeapBacking(Inode? inode) =>
        inode is TmpfsInode { IsDmaHeapBacking: true, IsMemfd: false, LinkCount: 0, Type: InodeType.File };

    internal static AnonymousFileCheckpoint Capture(Inode inode, long shmemByteBudget) => inode switch
    {
        PipeInode pipe => new() { Pipe = pipe.CaptureCheckpoint() },
        EventFdInode eventFd => new() { EventFd = eventFd.CaptureCheckpoint() },
        SignalFdInode signalFd => new() { SignalFd = new SignalFdFileCheckpoint(signalFd.CaptureCheckpointMask()) },
        TimerFdInode timerFd => CaptureTimerFd(timerFd),
        TmpfsInode memfd when IsDetachedMemfd(memfd) => new() { Memfd = TmpfsCheckpoint.CaptureDetached(memfd, shmemByteBudget) },
        TmpfsInode backing when IsDmaHeapBacking(backing) => new() { DmaHeapBacking = TmpfsCheckpoint.CaptureDetached(backing, shmemByteBudget) },
        _ => throw new NotSupportedException("Unsupported anonymous kernel object.")
    };

    private static AnonymousFileCheckpoint CaptureTimerFd(TimerFdInode timerFd)
    {
        var state = timerFd.CaptureCheckpoint();
        return timerFd.CheckpointIsArmed
            ? new AnonymousFileCheckpoint { ArmedTimerFd = state }
            : new AnonymousFileCheckpoint { TimerFd = state };
    }

    internal Inode Restore(SyscallManager syscalls, KernelScheduler scheduler)
    {
        if (Pipe != null) return PipeInode.RestoreCheckpoint(syscalls.MemfdSuperBlock, scheduler, Pipe);
        if (EventFd != null) return EventFdInode.RestoreCheckpoint(syscalls.MemfdSuperBlock, EventFd);
        if (SignalFd != null) return new SignalFdInode(0, syscalls.MemfdSuperBlock, SignalFd.Mask);
        if (Shmem is { } shmem)
        {
            var inode = TmpfsCheckpoint.RestoreDetached((TmpfsSuperBlock)syscalls.MemfdSuperBlock, shmem);
            inode.IsDmaHeapBacking = DmaHeapBacking != null;
            return inode;
        }
        return TimerFdInode.RestoreCheckpoint(syscalls.MemfdSuperBlock, (TimerFd ?? ArmedTimerFd)!);
    }

    internal FsName FileName(FileFlags flags) => FsName.FromString(
        Pipe != null ? (flags & FileFlags.O_ACCMODE) == FileFlags.O_RDONLY ? "pipe:[read]" : "pipe:[write]"
        : EventFd != null ? "anon_inode:[eventfd]" : SignalFd != null ? "anon_inode:[signalfd]" : TimerFd != null || ArmedTimerFd != null ? "anon_inode:[timerfd]"
        : BinderArena != null ? ".restored-binder" : DmaHeapBacking != null ? ".restored-dma-heap" : ".restored-memfd");
}

public sealed record SignalFdFileCheckpoint(ulong Mask);
public sealed record EventFdFileCheckpoint(ulong Counter, bool Semaphore);
public sealed record TimerFdFileCheckpoint(int ClockId, long IntervalMs, ulong Expirations)
{
    public long? TimerDelay { get; set; }
    public int TimerOrder { get; set; } = -1;
    public long? MonotonicDeadlineMs { get; set; }
    public bool CancelOnSetRequested { get; set; }
}

public sealed class PipeFileCheckpoint
{
    internal const int MaximumCapacity = 16 * 1024 * 1024;

    public int Capacity { get; set; }
    public int AccountingUid { get; set; } = -1;
    public int Readers { get; set; }
    public int Writers { get; set; }
    public bool PacketMode { get; set; }
    public byte[] Bytes { get; set; } = [];
    public int[] PacketLengths { get; set; } = [];

    internal void Validate()
    {
        if (Capacity < PipeInode.PipeBuf || Capacity > MaximumCapacity || (Capacity & (Capacity - 1)) != 0 ||
            AccountingUid < -1 || Readers < 0 || Writers < 0 || (Readers == 0 && Writers == 0) ||
            Bytes == null || Bytes.Length > Capacity || PacketLengths == null || PacketLengths.Length > Bytes.Length ||
            (!PacketMode && PacketLengths.Length != 0))
            throw new InvalidDataException("Invalid pipe checkpoint.");
        if (!PacketMode) return;
        long bytesInPackets = 0;
        foreach (var length in PacketLengths)
        {
            if (length <= 0 || length > PipeInode.PipeBuf) throw new InvalidDataException("Invalid pipe packet.");
            bytesInPackets += length;
        }
        if (bytesInPackets != Bytes.Length) throw new InvalidDataException("Pipe packet lengths do not match buffered bytes.");
    }
}
