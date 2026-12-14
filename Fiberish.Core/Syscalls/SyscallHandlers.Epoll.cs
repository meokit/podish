using System.Buffers;
using System.Buffers.Binary;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.VFS;

namespace Fiberish.Syscalls;

public partial class SyscallManager
{
    private static readonly FsName Epoll = FsName.FromString("[epoll]");
    private const int EpollEventSize = 12;
    private const int StackEpollBufferLimit = 256;

#pragma warning disable CS1998
    internal static int ValidateAndNormalizeEpollCtlEvents(ref uint events)
    {
#if FIBER_NATIVE_KERNEL
        return NativeFdPolicy.EpollEvents(ref events);
#else
        const uint supportedEvents = LinuxConstants.EPOLLIN |
                                     LinuxConstants.EPOLLPRI |
                                     LinuxConstants.EPOLLOUT |
                                     LinuxConstants.EPOLLERR |
                                     LinuxConstants.EPOLLHUP |
                                     LinuxConstants.EPOLLRDNORM |
                                     LinuxConstants.EPOLLRDBAND |
                                     LinuxConstants.EPOLLWRNORM |
                                     LinuxConstants.EPOLLWRBAND |
                                     LinuxConstants.EPOLLMSG |
                                     LinuxConstants.EPOLLRDHUP |
                                     LinuxConstants.EPOLLET |
                                     LinuxConstants.EPOLLONESHOT |
                                     LinuxConstants.EPOLLWAKEUP |
                                     LinuxConstants.EPOLLEXCLUSIVE;

        if ((events & ~supportedEvents) != 0)
            return -(int)Errno.EINVAL;

        if ((events & LinuxConstants.EPOLLWAKEUP) != 0)
            // Linux may silently ignore EPOLLWAKEUP if the caller lacks CAP_BLOCK_SUSPEND.
            // We don't model autosleep/capability-gated wake locks yet, so accept the flag
            // but treat it as a no-op hint.
            events &= ~LinuxConstants.EPOLLWAKEUP;

        if ((events & LinuxConstants.EPOLLEXCLUSIVE) != 0)
            // Exclusive wakeups require kernel-level thundering-herd avoidance across
            // multiple epoll instances. We don't model that dispatch policy yet.
            return -(int)Errno.EINVAL;

        return 0;
#endif
    }

    private async ValueTask<int> SysEpollCreate(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5,
        uint a6)
    {
        var task = engine.Owner as FiberTask;
        if (task == null) return -(int)Errno.EPERM;

        var size = (int)a1;
#if FIBER_NATIVE_KERNEL
        var createError = NativeFdPolicy.EpollCreate(size, false);
        if (createError != 0) return createError;
#else
        if (size <= 0) return -(int)Errno.EINVAL;
#endif

        var inode = new EpollInode(0, MemfdSuperBlock, task.CommonKernel);
        var dentry = new Dentry(Epoll, inode, null, MemfdSuperBlock);
        var file = new LinuxFile(dentry, FileFlags.O_RDWR, AnonMount);

        return AllocFD(file);
    }

    private async ValueTask<int> SysEpollCreate1(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5,
        uint a6)
    {
        var task = engine.Owner as FiberTask;
        if (task == null) return -(int)Errno.EPERM;

        var flags = (int)a1;
#if FIBER_NATIVE_KERNEL
        var createError = NativeFdPolicy.EpollCreate(flags, true);
        if (createError != 0) return createError;
#else
        if ((flags & ~(int)FileFlags.O_CLOEXEC) != 0) return -(int)Errno.EINVAL;
#endif

        var inode = new EpollInode(0, MemfdSuperBlock, task.CommonKernel);
        var fileFlags = FileFlags.O_RDWR;
        if ((flags & (int)FileFlags.O_CLOEXEC) != 0) fileFlags |= FileFlags.O_CLOEXEC;

        var dentry = new Dentry(Epoll, inode, null, MemfdSuperBlock);
        var file = new LinuxFile(dentry, fileFlags, AnonMount);
        return AllocFD(file);
    }

    private async ValueTask<int> SysEpollCtl(Engine engine, uint a1, uint a2, uint a3, ulong a4, uint a5, uint a6)
    {
        var task = engine.Owner as FiberTask;
        if (task == null) return -(int)Errno.EPERM;

        var epfd = (int)a1;
        var op = (int)a2;
        var fd = (int)a3;
        var eventPtr = a4;

#if FIBER_NATIVE_KERNEL
        if (!FileIoLease.TryAcquire(this, epfd, out var epFile, out var epLease, task)) return -(int)Errno.EBADF;
        using var heldEpoll = epLease;
        if (epFile!.OpenedInode is not EpollInode epollInode) return -(int)Errno.EINVAL;
        if (!FileIoLease.TryAcquire(this, fd, out var targetFile, out var targetLease, task)) return -(int)Errno.EBADF;
        using var heldTarget = targetLease;
        var policy = NativeFdPolicy.EpollCtl(true, true, true, ReferenceEquals(epFile, targetFile),
            targetFile is MountFile || targetFile!.IsPathOnly, IsEpollSupportedInode(targetFile.IoInode));
        if (policy != 0) return policy;
#else
        var epFile = GetFD(epfd);
        if (epFile == null) return -(int)Errno.EBADF;

        if (epFile.OpenedInode is not EpollInode epollInode) return -(int)Errno.EINVAL; // Not an epoll fd

        var targetFile = GetFD(fd);
        if (targetFile == null) return -(int)Errno.EBADF;

        if (epFile == targetFile) return -(int)Errno.EINVAL; // Cannot watch itself
        if (targetFile is MountFile) return -(int)Errno.EBADF;
        if ((targetFile.Flags & FileFlags.O_PATH) != 0) return -(int)Errno.EBADF;
        if (!IsEpollSupportedInode(targetFile.IoInode)) return -(int)Errno.EPERM;
#endif

        uint events = 0;
        ulong data = 0;

        if (op != LinuxConstants.EPOLL_CTL_DEL)
        {
            if (eventPtr == 0) return -(int)Errno.EFAULT;
            var size = engine.IsAArch64 ? 16 : EpollEventSize;
            Span<byte> buf = stackalloc byte[size];
            if (!task.CPU.CopyFromUser(eventPtr, buf)) return -(int)Errno.EFAULT;

            events = BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(0, 4));
            data = BinaryPrimitives.ReadUInt64LittleEndian(buf[^8..]);

            var validateRc = ValidateAndNormalizeEpollCtlEvents(ref events);
            if (validateRc != 0) return validateRc;
        }

        return epollInode.Ctl(task, op, fd, targetFile!, events, data);
    }

    internal static bool IsEpollSupportedInode(Inode? inode)
    {
        return inode is IPollNotificationSource or IDispatcherWaitSource or ITaskWaitSource or InotifyInode or TimerFdInode;
    }

    private ValueTask<int> SysEpollWait(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6) =>
        DoEpollWait(this, engine, a1, a2, a3, (int)a4, X86SyscallNumbers.epoll_wait);

    private ValueTask<int> SysEpollPwait(Engine engine, uint a1, ulong a2, uint a3, uint a4, ulong a5,
        uint a6)
    {
        var task = engine.Owner as FiberTask;
        if (task == null) return new ValueTask<int>(-(int)Errno.EPERM);
        if (!TryReadDirectSigmask(engine, a5, a6, out var hasMask, out var newMask, out var maskErr))
            return new ValueTask<int>(maskErr);
        return hasMask
            ? DoMaskedEpollWait(task, engine, a1, a2, a3, (int)a4, X86SyscallNumbers.epoll_pwait, newMask)
            : DoEpollWait(this, engine, a1, a2, a3, (int)a4, X86SyscallNumbers.epoll_pwait);
    }

    private ValueTask<int> SysEpollPwait2(Engine engine, uint a1, ulong a2, uint a3, ulong a4, ulong a5,
        uint a6)
    {
        var task = engine.Owner as FiberTask;
        if (task == null) return new ValueTask<int>(-(int)Errno.EPERM);
        if (!TryReadTimespec64TimeoutMs(engine, a4, out var timeoutMs, out var tsErr)) return new ValueTask<int>(tsErr);
        if (!TryReadDirectSigmask(engine, a5, a6, out var hasMask, out var newMask, out var maskErr))
            return new ValueTask<int>(maskErr);
        return hasMask
            ? DoMaskedEpollWait(task, engine, a1, a2, a3, timeoutMs, X86SyscallNumbers.epoll_pwait2, newMask)
            : DoEpollWait(this, engine, a1, a2, a3, timeoutMs, X86SyscallNumbers.epoll_pwait2);
    }

    private ValueTask<int> DoMaskedEpollWait(FiberTask task, Engine engine, uint fd, ulong events,
        uint maxEvents, int timeout, uint syscallNr, ulong newMask)
    {
        var oldMask = task.SignalMask;
        task.SignalMask = newMask;
        try
        {
            var mask = new EpollMaskContext(oldMask);
            var pending = DoEpollWait(this, engine, fd, events, maxEvents, timeout, syscallNr, mask);
            if (mask.HandledByWait || !pending.IsCompletedSuccessfully) return pending;
            var result = pending.Result;
            RestoreEpollSignalMask(task, oldMask, result);
            return new ValueTask<int>(result);
        }
        catch
        {
            task.SignalMask = oldMask;
            throw;
        }
    }

    private sealed class EpollMaskContext(ulong oldMask)
    {
        internal ulong OldMask { get; } = oldMask;
        internal bool HandledByWait { get; set; }
    }

    private static void RestoreEpollSignalMask(FiberTask task, ulong oldMask, int result)
    {
        if (result == -(int)Errno.ERESTARTSYS) task.DeferSignalMaskRestore(oldMask);
        else task.SignalMask = oldMask;
    }

    private static async ValueTask<int> DoMaskedEpollWaitSlow(FiberTask task, EpollInode inode, ulong pointer,
        int maxEvents, int bytes, int timeout, uint syscallNr, ulong oldMask)
    {
        var result = await DoEpollWaitSlow(task, inode, pointer, maxEvents, bytes, timeout, syscallNr);
        RestoreEpollSignalMask(task, oldMask, result);
        return result;
    }

    private static ValueTask<int> DoEpollWait(SyscallManager sm, Engine engine, uint epfdArg, ulong eventsPtr,
        uint maxeventsArg, int timeoutMs, uint syscallNr, EpollMaskContext? maskContext = null)
    {
        var task = engine.Owner as FiberTask;
        if (task == null) return new ValueTask<int>(-(int)Errno.EPERM);

        var epfd = (int)epfdArg;
        var maxevents = (int)maxeventsArg;
        var eventSize = engine.IsAArch64 ? 16 : EpollEventSize;
#if FIBER_NATIVE_KERNEL
        var sizeError = NativeFdPolicy.EpollWait(maxevents, eventSize);
        if (sizeError != 0) return new ValueTask<int>(sizeError);
#else
        if (maxevents <= 0) return new ValueTask<int>(-(int)Errno.EINVAL);
        if (maxevents > int.MaxValue / eventSize) return new ValueTask<int>(-(int)Errno.EINVAL);
#endif

#if FIBER_NATIVE_KERNEL
        if (!FileIoLease.TryAcquire(sm, epfd, out var epFile, out var lease, task))
            return new ValueTask<int>(-(int)Errno.EBADF);
        try
        {
            if (epFile!.OpenedInode is not EpollInode epollInode) return new ValueTask<int>(-(int)Errno.EINVAL);
#else
        var epFile = sm.GetFD(epfd);
        if (epFile == null) return new ValueTask<int>(-(int)Errno.EBADF);
        if (epFile.OpenedInode is not EpollInode epollInode) return new ValueTask<int>(-(int)Errno.EINVAL);
#endif

        var bytesNeeded = maxevents * eventSize;

        var ready = TryHarvestEpollEvents(task, epollInode, eventsPtr, maxevents, bytesNeeded, out var fastPathError);
        if (fastPathError != 0)
            return new ValueTask<int>(fastPathError);
#if FIBER_NATIVE_KERNEL
        if (!NativeFdPolicy.Wait(ready, timeoutMs)) return new ValueTask<int>(ready);
#else
        if (ready > 0 || timeoutMs == 0) return new ValueTask<int>(ready);
#endif

        if (maskContext != null) maskContext.HandledByWait = true;
        var checkpointWait = new CheckpointEpollWait(task, epFile, epollInode, epfd, eventsPtr, maxevents, maskContext?.OldMask, timeoutMs > 0);
#if FIBER_NATIVE_KERNEL
        checkpointWait.AdoptPin(lease.DetachFirst());
#endif
        if (task.TryWaitFile(checkpointWait, out var pending, timeoutMs > 0 ? timeoutMs : null))
            return pending;
#if FIBER_NATIVE_KERNEL
        lease = FileIoLease.FromPinned(checkpointWait.TakePin());
#endif
        var slow = maskContext?.OldMask is ulong mask
            ? DoMaskedEpollWaitSlow(task, epollInode, eventsPtr, maxevents, bytesNeeded, timeoutMs, syscallNr, mask)
            : DoEpollWaitSlow(task, epollInode, eventsPtr, maxevents, bytesNeeded, timeoutMs, syscallNr);
#if FIBER_NATIVE_KERNEL
        return lease.Complete(slow, task);
        }
        finally { lease.Dispose(); }
#else
        return slow;
#endif
    }

    internal static ICheckpointFileWait RestoreEpollWait(FiberTask task, LinuxFile file, CheckpointWait wait)
    {
        if (file.OpenedInode is not EpollInode inode || wait.FileDescriptor < 0 || wait.Bitset == 0 ||
            wait.Bitset > int.MaxValue || wait.Ordinal < 0 || (wait.FileData != null && wait.FileData.Length != 8) ||
            wait.Bitset > int.MaxValue / (task.CPU.IsAArch64 ? 16 : EpollEventSize) ||
            inode.CheckpointWaiterCount != wait.Ordinal)
            throw new InvalidDataException("Invalid epoll wait checkpoint.");
        var oldMask = wait.FileData == null ? (ulong?)null : BinaryPrimitives.ReadUInt64LittleEndian(wait.FileData);
        return new CheckpointEpollWait(task, file, inode, wait.FileDescriptor, wait.FileArgument, (int)wait.Bitset, oldMask, wait.FileTimed);
    }

    private sealed class CheckpointEpollWait(FiberTask task, LinuxFile file, EpollInode inode,
        int fd, ulong pointer, int maxEvents, ulong? oldMask, bool timed) : ICheckpointFileWait, IDisposable
    {
        private EpollInode.CheckpointWaitRegistration? _registration;
#if FIBER_NATIVE_KERNEL
        private LinuxFile? _ownedPin;
        internal void AdoptPin(LinuxFile value) => _ownedPin = value;
        internal LinuxFile TakePin() => Interlocked.Exchange(ref _ownedPin, null) ?? throw new InvalidOperationException("Missing epoll wait pin.");
#endif
        public void Dispose()
        {
#if FIBER_NATIVE_KERNEL
            Interlocked.Exchange(ref _ownedPin, null)?.Close();
#endif
        }

        public CheckpointWait Capture()
        {
            if (!ReferenceEquals(task.Process.Syscalls.GetFD(fd, task), file) || _registration == null)
                throw new NotSupportedException("Epoll wait no longer has its original descriptor.");
            byte[]? savedMask = null;
            if (oldMask is ulong mask)
            {
                savedMask = new byte[8];
                BinaryPrimitives.WriteUInt64LittleEndian(savedMask, mask);
            }
            return new CheckpointWait { Kind = "epoll", FileDescriptor = fd, FileArgument = pointer,
                Bitset = (uint)maxEvents, Ordinal = _registration.Ordinal, FileData = savedMask, FileTimed = timed };
        }

        public IDisposable Register(Action ready)
        {
#if FIBER_NATIVE_KERNEL
            // Restored waits are constructed from an existing descriptor rather than
            // the syscall's lease transfer. Retain it once across every re-arm.
            if (_ownedPin == null)
            {
                if (!file.TryGet()) throw new InvalidOperationException("Epoll description is closed.");
                _ownedPin = file;
            }
#endif
            _registration = inode.RegisterCheckpointWait(() => { ready(); return true; });
            return _registration;
        }

        public int? Complete(WakeReason reason)
        {
            _registration = null;
            if (reason == WakeReason.Signal) return Finish(-(int)Errno.ERESTARTSYS);
            var bytes = maxEvents * (task.CPU.IsAArch64 ? 16 : EpollEventSize);
            var count = TryHarvestEpollEvents(task, inode, pointer, maxEvents, bytes, out var error);
            if (error != 0) return Finish(error);
            if (count != 0 || reason == WakeReason.Timer) return Finish(count);
            return null;
        }

        private int Finish(int result)
        {
            if (oldMask is ulong mask) RestoreEpollSignalMask(task, mask, result);
            return result;
        }
    }

    private static int TryHarvestEpollEvents(FiberTask task, EpollInode epollInode, ulong eventsPtr, int maxevents,
        int bytesNeeded, out int error)
    {
        byte[]? rented = null;
        try
        {
            Span<byte> fastBuffer = bytesNeeded <= StackEpollBufferLimit
                ? stackalloc byte[bytesNeeded]
                : (rented = ArrayPool<byte>.Shared.Rent(bytesNeeded)).AsSpan(0, bytesNeeded);

            var ready = epollInode.TryHarvestNow(fastBuffer, maxevents);
            if (ready > 0 && !CopyEpollEvents(task.CPU, eventsPtr, fastBuffer, ready))
            {
                error = -(int)Errno.EFAULT;
                return 0;
            }

            error = 0;
            return ready;
        }
        finally
        {
            if (rented != null)
                ArrayPool<byte>.Shared.Return(rented, clearArray: false);
        }
    }

    private static async ValueTask<int> DoEpollWaitSlow(FiberTask task, EpollInode epollInode, ulong eventsPtr,
        int maxevents, int bytesNeeded, int timeoutMs, uint syscallNr)
    {
        var rented = ArrayPool<byte>.Shared.Rent(bytesNeeded);
        try
        {
            var result = await epollInode.WaitAsync(task, rented, maxevents, timeoutMs, syscallNr);
            if (result > 0 && !CopyEpollEvents(task.CPU, eventsPtr, rented, result))
                return -(int)Errno.EFAULT;

            return result;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented, clearArray: false);
        }
    }
    private static bool CopyEpollEvents(Engine engine, ulong destination, Span<byte> buffer, int count)
    {
        if (!engine.IsAArch64)
            return engine.CopyToUser(destination, buffer[..(count * EpollEventSize)]);

        // EpollInode emits packed events. Expand in place from the end so the
        // source and destination can share a buffer.
        for (var i = count - 1; i >= 0; i--)
        {
            var source = buffer.Slice(i * EpollEventSize, EpollEventSize);
            var target = buffer.Slice(i * 16, 16);
            var events = BinaryPrimitives.ReadUInt32LittleEndian(source);
            var data = BinaryPrimitives.ReadUInt64LittleEndian(source[4..]);
            target.Clear();
            BinaryPrimitives.WriteUInt32LittleEndian(target, events);
            BinaryPrimitives.WriteUInt64LittleEndian(target[8..], data);
        }
        return engine.CopyToUser(destination, buffer[..(count * 16)]);
    }
#pragma warning restore CS1998
}
