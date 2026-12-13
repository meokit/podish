using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.X86.Native;
using Microsoft.Extensions.Logging;
using Timer = Fiberish.Core.Timer;

namespace Fiberish.Syscalls;

public partial class SyscallManager
{
#pragma warning disable CS1998 // Async method lacks await operators - syscall handlers require async signature
    private async ValueTask<int> SysSignal(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
        if (engine.Owner is not FiberTask task) return -(int)Errno.EPERM;

        var sig = (int)a1;
        var handler = a2;
        if (sig < 1 || sig > 64) return -(int)Errno.EINVAL;
        if (sig == (int)Signal.SIGKILL || sig == (int)Signal.SIGSTOP) return -(int)Errno.EINVAL;

        task.Process.SignalActions.TryGetValue(sig, out var oldAction);

        // signal(2) compatibility shim: map to our sigaction storage.
        // Keep restart-friendly behavior for legacy callers.
        var newAction = new SigAction
        {
            Handler = handler,
            Flags = LinuxConstants.SA_RESTART,
            Restorer = 0,
            Mask = 0
        };
        task.Process.SignalActions[sig] = newAction;

        return unchecked((int)oldAction.Handler);
    }

    private async ValueTask<int> SysRtSigAction(Engine engine, uint a1, ulong a2, ulong a3, uint a4, uint a5,
        uint a6)
    {
        // a1: sig, a2: new_sa, a3: old_sa, a4: sigsetsize
        var sig = (int)a1;
        var newSaPtr = a2;
        var oldSaPtr = a3;
        var sigsetsize = a4;

        if (sigsetsize != 8) return -(int)Errno.EINVAL;

        var task = engine.Owner as FiberTask;
        if (task == null) return -(int)Errno.EPERM;

        if (sig < 1 || sig > 64) return -(int)Errno.EINVAL;

        var wordSize = GuestWordSize(engine);
        var actionSize = wordSize * 3 + 8;
        if (oldSaPtr != 0)
        {
            task.Process.SignalActions.TryGetValue(sig, out var oldSa);
            Span<byte> buf = stackalloc byte[actionSize];
            WriteGuestWord(buf, wordSize, oldSa.Handler);
            WriteGuestWord(buf[wordSize..], wordSize, oldSa.Flags);
            WriteGuestWord(buf[(wordSize * 2)..], wordSize, oldSa.Restorer);
            BinaryPrimitives.WriteUInt64LittleEndian(buf[(wordSize * 3)..], oldSa.Mask);
            if (!engine.CopyToUser(oldSaPtr, buf)) return -(int)Errno.EFAULT;
        }

        if (newSaPtr != 0)
        {
            if (sig == (int)Signal.SIGKILL || sig == (int)Signal.SIGSTOP)
                return -(int)Errno.EINVAL;

            Span<byte> buf = stackalloc byte[actionSize];
            if (!engine.CopyFromUser(newSaPtr, buf)) return -(int)Errno.EFAULT;
            task.Process.SignalActions[sig] = new SigAction
            {
                Handler = ReadGuestWord(buf, wordSize),
                Flags = (uint)ReadGuestWord(buf[wordSize..], wordSize),
                // The kernel ABI round-trips this word. Arm64 glibc can leave
                // it uninitialized when SA_RESTORER is clear.
                Restorer = ReadGuestWord(buf[(wordSize * 2)..], wordSize),
                Mask = BinaryPrimitives.ReadUInt64LittleEndian(buf[(wordSize * 3)..])
            };
        }

        return 0;
    }

    private async ValueTask<int> SysRtSigProcMask(Engine engine, uint a1, ulong a2, ulong a3, uint a4, uint a5,
        uint a6)
    {
        // a1: how, a2: set, a3: oldset, a4: sigsetsize
        var how = (int)a1;
        var setPtr = a2;
        var oldSetPtr = a3;
        var sigsetsize = a4;

        if (sigsetsize != 8) return -(int)Errno.EINVAL;

        var task = engine.Owner as FiberTask;
        if (task == null) return -(int)Errno.EPERM;

        if (oldSetPtr != 0)
        {
            var buf = new byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(buf, task.SignalMask);
            if (!task.CPU.CopyToUser(oldSetPtr, buf)) return -(int)Errno.EFAULT;
        }

        if (setPtr != 0)
        {
            var setBuf = new byte[8];
            if (!task.CPU.CopyFromUser(setPtr, setBuf)) return -(int)Errno.EFAULT;
            var set = BinaryPrimitives.ReadUInt64LittleEndian(setBuf);

            // SIGKILL and SIGSTOP cannot be blocked
            set &= ~(1UL << 8); // SIGKILL (9) - 1 bit shift
            set &= ~(1UL << 18); // SIGSTOP (19)

            switch (how)
            {
                case (int)SigProcMaskAction.SIG_BLOCK:
                    task.SignalMask |= set;
                    break;
                case (int)SigProcMaskAction.SIG_UNBLOCK:
                    task.SignalMask &= ~set;
                    // After unblocking, re-check if any pending signals became deliverable
                    CheckAndTriggerPendingSignals(task);
                    break;
                case (int)SigProcMaskAction.SIG_SETMASK:
                    task.SignalMask = set;
                    // After changing mask, re-check if any pending signals became deliverable
                    CheckAndTriggerPendingSignals(task);
                    break;
                default:
                    return -(int)Errno.EINVAL;
            }
        }

        return 0;
    }

    private static void CheckAndTriggerPendingSignals(FiberTask task)
    {
        var unblocked = task.GetVisiblePendingSignals() & ~task.SignalMask;
        if (unblocked != 0)
            // Find the first unblocked pending signal and mark as interrupting
            // so the guest execution loop will pick it up after the syscall returns
            for (var i = 1; i <= 64; i++)
                if ((unblocked & (1UL << (i - 1))) != 0)
                {
                    task.NotifyPendingSignal(i);
                    break;
                }
    }

    private async ValueTask<int> SysSigPending(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
        if (engine.Owner is not FiberTask task) return -(int)Errno.EPERM;

        var buf = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(buf, (uint)task.GetVisiblePendingSignals());
        return engine.CopyToUser(a1, buf) ? 0 : -(int)Errno.EFAULT;
    }

    private async ValueTask<int> SysRtSigPending(Engine engine, ulong a1, uint a2, uint a3, uint a4, uint a5,
        uint a6)
    {
        if (engine.Owner is not FiberTask task) return -(int)Errno.EPERM;
        if (a2 != 8) return -(int)Errno.EINVAL;

        var buf = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(buf, task.GetVisiblePendingSignals());
        return engine.CopyToUser(a1, buf) ? 0 : -(int)Errno.EFAULT;
    }

    private async ValueTask<int> SysSigAltStack(Engine engine, ulong a1, ulong a2, uint a3, uint a4, uint a5,
        uint a6)
    {
        if (engine.Owner is not FiberTask task) return -(int)Errno.EPERM;

        var newStackPtr = a1;
        var oldStackPtr = a2;

        // Snapshot the old state before applying the new stack, including when
        // the input and output stack_t pointers alias.
        var wordSize = GuestWordSize(engine);
        var stackSize = wordSize * 3;
        Span<byte> oldBuf = stackalloc byte[stackSize];
        oldBuf.Clear();
        WriteGuestWord(oldBuf, wordSize, task.AltStackSp);
        BinaryPrimitives.WriteInt32LittleEndian(oldBuf[wordSize..], task.GetAltStackFlags(engine.StackPointer));
        WriteGuestWord(oldBuf[(wordSize * 2)..], wordSize, task.AltStackSize);

        if (newStackPtr != 0)
        {
            Span<byte> buf = stackalloc byte[stackSize];
            if (!engine.CopyFromUser(newStackPtr, buf)) return -(int)Errno.EFAULT;

            var ssSp = ReadGuestWord(buf, wordSize);
            var ssFlags = BinaryPrimitives.ReadUInt32LittleEndian(buf[wordSize..]);
            var ssSize = ReadGuestWord(buf[(wordSize * 2)..], wordSize);
            var error = task.SetAltStack(ssSp, ssSize, ssFlags);
            if (error != 0) return error;
        }

        if (oldStackPtr != 0 && !engine.CopyToUser(oldStackPtr, oldBuf)) return -(int)Errno.EFAULT;

        return 0;
    }

    private async ValueTask<int> SysKill(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
        var task = engine.Owner as FiberTask;
        if (task == null) return -(int)Errno.EPERM;

        var pid = (int)a1;
        var sig = (int)a2;

        if (sig < 0 || sig > 64) return -(int)Errno.EINVAL;
        var kernel = task.CommonKernel;
        var found = false;
        var permitted = false;
        foreach (var target in kernel.GetProcessesSnapshot())
        {
            var matches = pid > 0 ? target.TGID == pid
                : pid == 0 ? target.PGID == task.Process.PGID
                : pid == -1 ? target.TGID != task.Process.TGID && target.TGID != 1
                : pid != int.MinValue && target.PGID == -pid;
            if (!matches) continue;
            found = true;
            if (!CanSignalProcess(task, target, sig)) continue;
            permitted = true;
            if (sig == 0) continue;

            var info = UserSignalInfo(task, sig, 0); // SI_USER
            if (!CanQueueSignal(task, target, sig))
                info.PendingWithoutInfo = true;
            kernel.SignalProcessInfo(target.TGID, sig, info);
        }

        return permitted ? 0 : found ? -(int)Errno.EPERM : -(int)Errno.ESRCH;
    }

    private async ValueTask<int> SysTkill(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
        if (engine.Owner is not FiberTask task) return -(int)Errno.EPERM;

        var tid = (int)a1;
        var sig = (int)a2;

        if (tid <= 0) return -(int)Errno.EINVAL;
        if (sig < 0 || sig > 64) return -(int)Errno.EINVAL;

        var kernel = (engine.Owner as FiberTask)!.CommonKernel;
        var target = kernel.GetTask(tid);
        if (target == null) return -(int)Errno.ESRCH;
        if (!CanSignalProcess(task, target.Process, sig))
            return -(int)Errno.EPERM;

        if (sig != 0)
        {
            if (!CanQueueSignal(task, target.Process, sig)) return -(int)Errno.EAGAIN;
            target.PostSignalInfo(UserSignalInfo(task, sig, -6)); // SI_TKILL
        }

        return 0;
    }

    private async ValueTask<int> SysTgkill(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
        var tgid = (int)a1;
        var tid = (int)a2;
        var sig = (int)a3;

        if (tgid <= 0 || tid <= 0) return -(int)Errno.EINVAL;
        if (sig < 0 || sig > 64) return -(int)Errno.EINVAL;

        if (engine.Owner is not FiberTask task) return -(int)Errno.EPERM;
        var kernel = task.CommonKernel;
        var target = kernel.GetTask(tid);
        if (target == null) return -(int)Errno.ESRCH;
        if (target.Process.TGID != tgid) return -(int)Errno.ESRCH;
        if (!CanSignalProcess(task, target.Process, sig))
            return -(int)Errno.EPERM;

        if (sig != 0)
        {
            if (!CanQueueSignal(task, target.Process, sig)) return -(int)Errno.EAGAIN;
            target.PostSignalInfo(UserSignalInfo(task, sig, -6)); // SI_TKILL
        }

        return 0;
    }

    private async ValueTask<int> SysSigReturn(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
        var task = engine.Owner as FiberTask;
        if (task == null) return -(int)Errno.EPERM;

        var sp = task.CPU.RegRead(Reg.ESP);

        // On i386 sigreturn, ESP points to the saved sigcontext
        // (after popl %eax which was done in __restore)
        var extraMask = new byte[4];
        if (!engine.CopyFromUser(sp + 712, extraMask) || !task.RestoreSigContext(sp))
        {
            task.FailSignalFrame();
            return 0;
        }
        task.SignalMask |= (ulong)BinaryPrimitives.ReadUInt32LittleEndian(extraMask) << 32;
        task.SignalMask &= ~((1UL << 8) | (1UL << 18));
        task.RestoreDeferredSignalMaskIfAny();

        return (int)task.CPU.RegRead(Reg.EAX);
    }

    private async ValueTask<int> SysRtSigReturn(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5,
        uint a6)
    {
        var task = engine.Owner as FiberTask;
        if (task == null) return -(int)Errno.EPERM;

        if (engine.IsAArch64)
        {
            if (!task.RestoreAArch64SignalFrame()) task.FailSignalFrame();
            return 0; // The restored x0 is already in the engine.
        }

        var sp = task.CPU.RegRead(Reg.ESP);

        // Linux derives uc from the frame itself, not the user-editable puc
        // argument: restorer ESP = frame + 4; uc follows 16-byte args + siginfo.
        uint ucontextAddr = sp + 140;

        // Restore
        // ucontext.mcontext is at offset 20
        var stackBuf = new byte[12];
        var maskBuf = new byte[8];
        if (!engine.CopyFromUser(ucontextAddr + 8, stackBuf) ||
            !engine.CopyFromUser(ucontextAddr + 108, maskBuf) ||
            !task.RestoreSigContext(ucontextAddr + 20))
        {
            task.FailSignalFrame();
            return 0;
        }
        // Linux restores uc_stack after the saved SP. As with restore_altstack,
        // invalid configurations (including an active outer stack) are ignored.
        task.SetAltStack(BinaryPrimitives.ReadUInt32LittleEndian(stackBuf.AsSpan(0, 4)),
            BinaryPrimitives.ReadUInt32LittleEndian(stackBuf.AsSpan(8, 4)),
            BinaryPrimitives.ReadUInt32LittleEndian(stackBuf.AsSpan(4, 4)));

        // RT signals have full 64-bit signal mask in ucontext (offset 20 + 88 roughly, wait: ucontext layout is different)
        // Normal i386 ucontext:
        // uc_flags (4)
        // uc_link (4)
        // uc_stack (12)
        // uc_mcontext (88)
        // uc_sigmask (128 bytes, but we only use 8) -> offset 108
        task.SignalMask = BinaryPrimitives.ReadUInt64LittleEndian(maskBuf) & ~((1UL << 8) | (1UL << 18));
        task.RestoreDeferredSignalMaskIfAny();

        return (int)task.CPU.RegRead(Reg.EAX);
    }

    private ValueTask<int> SysRtSigSuspend(Engine engine, ulong a1, uint a2, uint a3, uint a4, uint a5,
        uint a6)
    {
        if (engine.Owner is not FiberTask task) return new ValueTask<int>(-(int)Errno.EPERM);
        if (a2 != 8) return new ValueTask<int>(-(int)Errno.EINVAL);
        Span<byte> bytes = stackalloc byte[8];
        if (!task.CPU.CopyFromUser(a1, bytes)) return new ValueTask<int>(-(int)Errno.EFAULT);
        var oldMask = task.SignalMask;
        task.SignalMask = BinaryPrimitives.ReadUInt64LittleEndian(bytes) & ~((1UL << 8) | (1UL << 18));
        task.CPU.RegWrite(Reg.EAX, unchecked((uint)-(int)Errno.EINTR));
        try
        {
            if (task.TryWaitFile(new CheckpointSignalSuspend(task, oldMask), out var pending)) return pending;
            task.DeferSignalMaskRestore(oldMask);
            return AwaitSignalSuspendLegacy(engine, task);
        }
        catch { task.SignalMask = oldMask; throw; }
    }

    private async ValueTask<int> AwaitSignalSuspendLegacy(Engine engine, FiberTask task)
    {
        var result = await SysPause(engine, 0, 0, 0, 0, 0, 0);
        if (result >= 0) task.RestoreDeferredSignalMaskIfAny();
        return result;
    }

    internal static ICheckpointFileWait RestoreSignalSuspend(FiberTask task, CheckpointWait wait)
    {
        if (wait.Kind != "signal-suspend" || wait.FileData?.Length != 8 || wait.FileTimed)
            throw new InvalidDataException("Invalid signal suspend checkpoint.");
        return new CheckpointSignalSuspend(task, BinaryPrimitives.ReadUInt64LittleEndian(wait.FileData));
    }

    private sealed class CheckpointSignalSuspend(FiberTask task, ulong oldMask) : ICheckpointSignalWait
    {
        public ulong SignalSet => 0;
        public bool InterruptingOnly => true;
        public CheckpointWait Capture()
        {
            if (task.HasInterruptingPendingSignal()) throw new CheckpointNotQuiescentException("Signal suspend is ready to wake.");
            var data = new byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(data, oldMask);
            return new CheckpointWait { Kind = "signal-suspend", FileData = data };
        }
        public IDisposable Register(Action ready) => EmptySignalWaitRegistration.Instance;
        public int? Complete(WakeReason reason)
        {
            task.DeferSignalMaskRestore(oldMask);
            return -(int)Errno.ERESTARTSYS;
        }
    }

    private sealed class EmptySignalWaitRegistration : IDisposable
    {
        internal static readonly EmptySignalWaitRegistration Instance = new();
        public void Dispose() { }
    }

    private async ValueTask<int> SysRtSigQueueInfo(Engine engine, uint a1, uint a2, ulong a3, uint a4, uint a5,
        uint a6)
    {
        var pid = (int)a1;
        var sig = (int)a2;
        var uinfoPtr = a3;

        if (sig < 0 || sig > 64) return -(int)Errno.EINVAL;
        if (!TryReadSigInfo(engine, uinfoPtr, sig, out var info, out var readErr)) return readErr;

        var task = engine.Owner as FiberTask;
        if (task == null) return -(int)Errno.EPERM;
        if ((info.Code >= 0 || info.Code == -6) && task.TID != pid) return -(int)Errno.EPERM;
        info.Signo = sig;
        var kernel = task.CommonKernel;

        // Linux resolves the passed identifier as a task id, then signals its
        // thread group. This allows a non-leader TID to identify the process.
        var targetTask = kernel.GetTask(pid);
        if (targetTask == null) return -(int)Errno.ESRCH;
        var target = targetTask.Process;
        if (!CanSignalProcess(task, target, sig))
            return -(int)Errno.EPERM;

        if (sig != 0)
        {
            if (!CanQueueSignal(task, target, sig))
            {
                if (info.Code != 0) return -(int)Errno.EAGAIN;
                info.PendingWithoutInfo = true;
            }
            kernel.SignalProcessInfo(target.TGID, sig, info);
        }

        return 0;
    }

    private async ValueTask<int> SysRtTgSigQueueInfo(Engine engine, uint a1, uint a2, uint a3, ulong a4, uint a5,
        uint a6)
    {
        var tgid = (int)a1;
        var tid = (int)a2;
        var sig = (int)a3;
        var uinfoPtr = a4;

        if (sig < 0 || sig > 64) return -(int)Errno.EINVAL;
        if (!TryReadSigInfo(engine, uinfoPtr, sig, out var info, out var readErr)) return readErr;

        var task = engine.Owner as FiberTask;
        if (task == null) return -(int)Errno.EPERM;
        if (tgid <= 0 || tid <= 0) return -(int)Errno.EINVAL;
        if ((info.Code >= 0 || info.Code == -6) && task.TID != tid) return -(int)Errno.EPERM;
        info.Signo = sig;
        var kernel = task.CommonKernel;
        var targetTask = kernel.GetTask(tid);
        if (targetTask == null) return -(int)Errno.ESRCH;
        if (targetTask.Process.TGID != tgid) return -(int)Errno.ESRCH;
        if (!CanSignalProcess(task, targetTask.Process, sig))
            return -(int)Errno.EPERM;

        if (sig != 0)
        {
            if (!CanQueueSignal(task, targetTask.Process, sig))
            {
                if (info.Code != 0) return -(int)Errno.EAGAIN;
                info.PendingWithoutInfo = true;
            }
            targetTask.PostSignalInfo(info);
        }

        return 0;
    }

    private static SigInfo UserSignalInfo(FiberTask sender, int sig, int code)
    {
        return new SigInfo
        {
            Signo = sig,
            Code = code,
            Pid = sender.Process.TGID,
            Uid = (uint)sender.Process.UID
        };
    }

    private static bool CanSignalProcess(FiberTask sender, Process target, int sig)
    {
        if (sender.Process.HasEffectiveCapabilityOrRoot(Process.CapabilityKill)) return true;
        if (sender.Process.TGID == target.TGID) return true;
        if (sig == (int)Signal.SIGCONT && sender.Process.SID == target.SID) return true;

        var uid = sender.Process.UID;
        var euid = sender.Process.EUID;
        return uid == target.UID || uid == target.SUID ||
               euid == target.UID || euid == target.SUID;
    }

    private static bool CanQueueSignal(FiberTask sender, Process target, int sig)
    {
        // RLIMIT_SIGPENDING applies to queued real-time signals.
        if (sig < 32) return true;
        if (!target.TryGetResourceLimit(LinuxConstants.RLIMIT_SIGPENDING, out var limit)) return true;
        return limit.Soft == LinuxConstants.RLIM64_INFINITY ||
               (ulong)sender.CommonKernel.GetPendingSignalCountForUser(target.UID) < limit.Soft;
    }

    private static bool TryReadSigInfo(Engine engine, ulong ptr, int defaultSig, out SigInfo info, out int error)
    {
        info = new SigInfo { Signo = defaultSig, Code = 0 };
        error = 0;
        if (ptr == 0)
        {
            error = -(int)Errno.EFAULT;
            return false;
        }

        var wordSize = GuestWordSize(engine);
        var payloadOffset = wordSize == 8 ? 16 : 12;
        Span<byte> buf = stackalloc byte[payloadOffset + 8 + wordSize];
        if (!engine.CopyFromUser(ptr, buf))
        {
            error = -(int)Errno.EFAULT;
            return false;
        }

        var signo = BinaryPrimitives.ReadInt32LittleEndian(buf);
        var errno = BinaryPrimitives.ReadInt32LittleEndian(buf[4..]);
        var code = BinaryPrimitives.ReadInt32LittleEndian(buf[8..]);
        var pid = BinaryPrimitives.ReadInt32LittleEndian(buf[payloadOffset..]);
        var uid = BinaryPrimitives.ReadUInt32LittleEndian(buf[(payloadOffset + 4)..]);
        var value = ReadGuestWord(buf[(payloadOffset + 8)..], wordSize);

        info = new SigInfo
        {
            Signo = signo != 0 ? signo : defaultSig,
            Errno = errno,
            Code = code,
            Pid = pid,
            Uid = uid,
            Value = value
        };
        return true;
    }

    /// <summary>
    ///     rt_sigtimedwait - wait for a signal with timeout (32-bit timespec)
    ///     syscall 177
    /// </summary>
    private ValueTask<int> SysRtSigTimedWait(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6) =>
        BeginRtSigTimedWait(engine, a1, a2, a3, a4, time64: false);

    private ValueTask<int> SysRtSigTimedWaitTime64(Engine engine, ulong a1, ulong a2, ulong a3, uint a4, uint a5,
        uint a6) => BeginRtSigTimedWait(engine, a1, a2, a3, a4, time64: true);

    private ValueTask<int> BeginRtSigTimedWait(Engine engine, ulong setPtr, ulong infoPtr, ulong timeoutPtr,
        uint sigsetsize, bool time64)
    {
        if (engine.Owner is not FiberTask task) return new ValueTask<int>(-(int)Errno.EPERM);
        if (sigsetsize != 8) return new ValueTask<int>(-(int)Errno.EINVAL);
        Span<byte> set = stackalloc byte[8];
        if (!engine.CopyFromUser(setPtr, set)) return new ValueTask<int>(-(int)Errno.EFAULT);
        var waitSet = BinaryPrimitives.ReadUInt64LittleEndian(set) & ~((1UL << 8) | (1UL << 18));
        long? timeoutMs = null;
        if (timeoutPtr != 0)
        {
            Span<byte> ts = stackalloc byte[16];
            var size = time64 ? 16 : 8;
            if (!engine.CopyFromUser(timeoutPtr, ts[..size])) return new ValueTask<int>(-(int)Errno.EFAULT);
            var sec = time64 ? BinaryPrimitives.ReadInt64LittleEndian(ts) : BinaryPrimitives.ReadInt32LittleEndian(ts);
            var nsec = time64 ? BinaryPrimitives.ReadInt64LittleEndian(ts[8..]) : BinaryPrimitives.ReadInt32LittleEndian(ts[4..]);
            if (sec < 0 || nsec < 0 || nsec >= 1_000_000_000) return new ValueTask<int>(-(int)Errno.EINVAL);
            timeoutMs = sec * 1000L + nsec / 1_000_000L;
            if (timeoutMs < 0) timeoutMs = 0;
        }
        if (TryConsumePendingSignal(task, waitSet, out var consumed))
            return new ValueTask<int>(infoPtr != 0 && !WriteSigInfoForTask(engine, task, infoPtr, consumed)
                ? -(int)Errno.EFAULT : consumed.Signo);
        if (timeoutMs == 0) return new ValueTask<int>(-(int)Errno.EAGAIN);
        if (timeoutMs is null or <= int.MaxValue && task.TryWaitFile(
            new CheckpointSignalWait(task, waitSet, infoPtr, timeoutMs.HasValue), out var pending,
            timeoutMs is long timeout ? (int)timeout : null)) return pending;
        return AwaitRtSigTimedWaitLegacy(engine, task, waitSet, timeoutMs, infoPtr);
    }

    private static async ValueTask<int> AwaitRtSigTimedWaitLegacy(Engine engine, FiberTask task, ulong waitSet,
        long? timeoutMs, ulong infoPtr)
    {
        var result = await new SigTimedWaitAwaitable(task, waitSet, timeoutMs ?? -1);
        if (result.SignalNumber > 0)
        {
            if (infoPtr != 0 && !WriteSigInfoForTask(engine, task, infoPtr, result.Info)) return -(int)Errno.EFAULT;
            return result.SignalNumber;
        }
        return result.TimedOut ? -(int)Errno.EAGAIN : -(int)Errno.EINTR;
    }

    internal static ICheckpointFileWait RestoreSignalWait(FiberTask task, CheckpointWait wait)
    {
        if (wait.Kind != "signal-wait" || wait.FileData?.Length != 8)
            throw new InvalidDataException("Invalid signal wait checkpoint.");
        var set = BinaryPrimitives.ReadUInt64LittleEndian(wait.FileData);
        if ((set & ((1UL << 8) | (1UL << 18))) != 0)
            throw new InvalidDataException("Invalid signal wait set.");
        return new CheckpointSignalWait(task, set, wait.FileArgument, wait.FileTimed);
    }

    private sealed class CheckpointSignalWait(FiberTask task, ulong set, ulong pointer, bool timed) : ICheckpointSignalWait
    {
        public ulong SignalSet => set;
        public bool InterruptingOnly => false;
        public CheckpointWait Capture()
        {
            if ((task.GetVisiblePendingSignals() & set) != 0)
                throw new CheckpointNotQuiescentException("A selected signal is already pending.");
            var data = new byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(data, set);
            return new CheckpointWait { Kind = "signal-wait", FileArgument = pointer, FileData = data, FileTimed = timed };
        }
        public IDisposable Register(Action ready) => new SigTimedWaitSignalRegistration(task, set, ready);
        public int? Complete(WakeReason reason)
        {
            if (TryConsumePendingSignal(task, set, out var info))
                return pointer != 0 && !WriteSigInfoForTask(task.CPU, task, pointer, info) ? -(int)Errno.EFAULT : info.Signo;
            return reason == WakeReason.Timer ? -(int)Errno.EAGAIN : -(int)Errno.EINTR;
        }
    }

    private static bool WriteSigInfoForTask(Engine engine, FiberTask task, ulong addr, SigInfo info)
    {
        // Async syscall continuations may run without a current syscall manager.
        // Without it, an invalid user pointer would be routed through ordinary
        // guest page-fault handling (SIGSEGV) instead of returning EFAULT.
        var previous = engine.CurrentSyscallManager;
        if (previous == null) engine.CurrentSyscallManager = task.Process.Syscalls;
        try
        {
            return WriteSigInfo(engine, addr, info);
        }
        finally
        {
            if (previous == null) engine.CurrentSyscallManager = null;
        }
    }

    /// <summary>
    ///     Try to consume a pending signal from the wait set.
    /// </summary>
    private static bool TryConsumePendingSignal(FiberTask task, ulong waitSet, out SigInfo info)
    {
#if FIBER_NATIVE_KERNEL
        return task.PendingSignalQueue.TryTake(task.Process, SignalSelection.Visible, waitSet, out info);
#else
        var pending = task.GetVisiblePendingSignals();
        var available = pending & waitSet;

        if (available == 0)
        {
            info = default;
            return false;
        }

        // Find the first matching signal
        for (var sig = 1; sig <= 64; sig++)
        {
            var mask = 1UL << (sig - 1);
            if ((available & mask) == 0) continue;

            // Try to dequeue from thread or process pending queue
            var target = task.ResolvePendingTargetUnsafe(sig);
            if (target == PendingSignalTarget.Thread)
            {
                var dequeued = task.DequeueSignalUnsafe(sig);
                if (dequeued.HasValue)
                {
                    info = dequeued.Value;
                    return true;
                }
            }
            else if (target == PendingSignalTarget.Process)
            {
                var dequeued = task.Process.DequeueProcessSignalUnsafe(sig);
                if (dequeued.HasValue)
                {
                    info = dequeued.Value;
                    return true;
                }
            }
        }

        info = default;
        return false;
#endif
    }

    /// <summary>
    ///     Awaitable for rt_sigtimedwait operation.
    /// </summary>
    private readonly struct SigTimedWaitAwaitable
    {
        private readonly FiberTask _task;
        private readonly ulong _waitSet;
        private readonly long _timeoutMs;

        public SigTimedWaitAwaitable(FiberTask task, ulong waitSet, long timeoutMs)
        {
            _task = task;
            _waitSet = waitSet;
            _timeoutMs = timeoutMs;
        }

        public SigTimedWaitAwaiter GetAwaiter()
        {
            return new SigTimedWaitAwaiter(_task, _waitSet, _timeoutMs);
        }
    }

    private struct SigTimedWaitAwaiter : INotifyCompletion
    {
        private readonly FiberTask _task;
        private readonly ulong _waitSet;
        private readonly long _timeoutMs;
        private readonly FiberTask.WaitToken _token;

        public SigTimedWaitAwaiter(FiberTask task, ulong waitSet, long timeoutMs)
        {
            _task = task;
            _waitSet = waitSet;
            _timeoutMs = timeoutMs;
            _token = task.BeginWaitToken();
        }

        public bool IsCompleted => false;

        public void OnCompleted(Action continuation)
        {
            if (!_task.TryEnterAsyncOperation(_token, out var operation) || operation == null)
                return;

            var state = new SigTimedWaitOperation(_task, _waitSet, _token, continuation, operation);

            if (_timeoutMs >= 0)
                state.RegisterTimeout(_task.CommonKernel, _timeoutMs);

            _task.RegisterSignalWait(_token, _waitSet, FiberTask.SignalWaitKind.WaitSet);
            state.RegisterSignalWait();
            _task.ArmInterruptingSignalSafetyNet(_token, state.OnSignal);
        }

        public SigTimedWaitResult GetResult()
        {
            var reason = _task.CompleteWaitToken(_token);

            // Check if a matching signal is now pending
            if (TryConsumePendingSignal(_task, _waitSet, out var info))
                return new SigTimedWaitResult { SignalNumber = info.Signo, Info = info };

            return new SigTimedWaitResult
            {
                TimedOut = reason == WakeReason.Timer,
                Interrupted = reason == WakeReason.Signal
            };
        }
    }

    private sealed class SigTimedWaitOperation
    {
        private readonly TaskAsyncOperationHandle _operation;
        private readonly FiberTask _task;
        private readonly ulong _waitSet;
        private Timer? _timer;

        public SigTimedWaitOperation(FiberTask task, ulong waitSet, FiberTask.WaitToken token,
            Action continuation, TaskAsyncOperationHandle operation)
        {
            _task = task;
            _waitSet = waitSet;
            _operation = operation;
            _operation.TryInitialize(continuation);
        }

        public void RegisterTimeout(KernelScheduler scheduler, long timeoutMs)
        {
            _timer = scheduler.ScheduleTimer(timeoutMs, OnTimeout);
            _operation.TryAddRegistration(TaskAsyncRegistration.From(_timer));
        }

        public void RegisterSignalWait()
        {
            _operation.TryAddRegistration(
                TaskAsyncRegistration.From(new SigTimedWaitSignalRegistration(_task, _waitSet, OnSignal)));
        }

        private void OnTimeout()
        {
            _operation.TryComplete(WakeReason.Timer);
        }

        public void OnSignal()
        {
            var pending = _task.GetVisiblePendingSignals();
            if ((pending & _waitSet) != 0 || _task.HasInterruptingPendingSignal())
                _operation.TryComplete(WakeReason.Signal);
        }
    }

    private sealed class SigTimedWaitSignalRegistration : IDisposable
    {
        private readonly Action _callback;
        private readonly FiberTask _task;
        private readonly ulong _waitSet;
        private int _disposed;

        public SigTimedWaitSignalRegistration(FiberTask task, ulong waitSet, Action callback)
        {
            _task = task;
            _waitSet = waitSet;
            _callback = callback;
            _task.SignalPosted += OnSignalPosted;

            if ((_task.GetVisiblePendingSignals() & _waitSet) != 0)
            {
                Dispose();
                _callback();
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            _task.SignalPosted -= OnSignalPosted;
        }

        private void OnSignalPosted(int sig)
        {
            if (sig <= 0 || sig > 64)
                return;

            if ((_waitSet & (1UL << (sig - 1))) == 0)
                return;

            Dispose();
            _callback();
        }
    }

    private struct SigTimedWaitResult
    {
        public int SignalNumber;
        public SigInfo Info;
        public bool TimedOut;
        public bool Interrupted;
    }
#pragma warning restore CS1998
}
