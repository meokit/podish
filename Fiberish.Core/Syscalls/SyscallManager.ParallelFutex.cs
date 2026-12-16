#if FIBER_AARCH64_SMP
using Fiberish.Core;
using Fiberish.Native;

namespace Fiberish.Syscalls;

public partial class SyscallManager
{
    internal void CompleteStagedFutexWait(Waiter staged, Engine engine, FiberTask task)
    {
        var previous = engine.CurrentSyscallManager;
        engine.CurrentSyscallManager = this;
        try
        {
            CurrentSyscallEngine = engine;
            MemoryContext.AddressSpacePolicy.MaybeRunMaintenance(Mem, engine);
            task.SyscallEip = engine.InstructionPointer - 4;

            Span<ulong> args = stackalloc ulong[6];
            var number = engine.ReadSyscall(args);
            var flags = (uint)args[1];
            var opName = (flags & ~(uint)LinuxConstants.FUTEX_PRIVATE_FLAG) == LinuxConstants.FUTEX_WAIT_BITSET
                ? "WAIT_BITSET"
                : "WAIT";
            var uaddr = args[0];
            var expectedValue = (uint)args[2];
#if PODISH_BROWSER_SYNC
            using var service = task.CommonKernel.BrowserServices?.Begin(task, number);
#endif

            void Complete(int result)
            {
                engine.SetSyscallResult(result);
                if (task.Exited || task.PtraceSyscallCompleted() ||
                    (task.GetVisiblePendingSignals() & ~task.SignalMask) != 0)
                    engine.Yield();
            }

            if (staged.Result)
            {
                engine.StagedFutexWait = null;
                Complete(0);
                return;
            }

            ValueTask<int> pending = default;
            var isCompleted = false;
            var result = 0;
            try
            {
                // The staged waiter keeps its key, bitset and checkpoint metadata.
                pending = ArmFutexWait(task, staged.Key, staged,
                    Futex.CreateWaitRegistration(staged.Key, staged), null, opName, uaddr, expectedValue,
                    staged.BitsetMask, true);
                engine.StagedFutexWait = null;
                isCompleted = pending.IsCompleted;
                if (isCompleted) result = pending.Result;
            }
            catch (Exception error)
            {
                var errno = MapSyscallExceptionToErrno(error);
                LogDispatchSyscallFailure(error, number, task.TID, errno);
                engine.SetSyscallResult(errno);
                if (task.PtraceSyscallCompleted()) engine.Yield();
                return;
            }

            if (isCompleted && result != -(int)Errno.ERESTARTSYS)
            {
                Complete(result);
                return;
            }

            SuspendAsyncSyscall(task, number, X86SyscallNumbers.futex_time64, args, pending, null, isCompleted);
            engine.Yield();
        }
        finally
        {
            engine.CurrentSyscallManager = previous;
        }
    }

    private bool TryDispatchParallelFutex(Engine engine, ReadOnlySpan<ulong> args, out long result)
    {
        result = 0;
        const uint privateFlag = LinuxConstants.FUTEX_PRIVATE_FLAG;
        var flags = (uint)args[1];
        if ((flags & privateFlag) == 0) return false;
        var operation = flags & ~privateFlag;
        var wait = operation == LinuxConstants.FUTEX_WAIT || operation == LinuxConstants.FUTEX_WAIT_BITSET;
        if (!wait && operation != LinuxConstants.FUTEX_WAKE && operation != LinuxConstants.FUTEX_WAKE_BITSET)
            return false;
        if (wait && args[3] != 0) return false;

        var address = args[0];
        var bitset = operation == LinuxConstants.FUTEX_WAIT_BITSET || operation == LinuxConstants.FUTEX_WAKE_BITSET
            ? (uint)args[5]
            : LinuxConstants.FUTEX_BITSET_MATCH_ANY;
        if (ValidateFutexAddress(address) != 0 || bitset == 0)
        {
            result = -(int)Errno.EINVAL;
            return true;
        }

        var key = ResolvePrivateFutexKeyUnchecked(address);
#if FIBER_NATIVE_KERNEL
        if (engine.CanStageFutex)
        {
            if (wait)
            {
                var epoch = Futex.ReadEpoch(key);
                if (!TryReadUserUInt32(engine, address, out var word)) return false;
                ParallelSyscallDispatching?.Invoke(engine, X86SyscallNumbers.futex_time64);
                if (word != (uint)args[2])
                {
                    result = -(int)Errno.EAGAIN;
                    return true;
                }

                // A conflicting wake forces a fresh comparison on the owner.
                engine.StagedFutexWait = Futex.TryParkParallel(key, bitset, epoch);
                return engine.StagedFutexWait != null;
            }

            if (!engine.CanCopyFromParallelGuest(address, 1)) return false;
            ParallelSyscallDispatching?.Invoke(engine, X86SyscallNumbers.futex_time64);
            result = Futex.WakeParallel(key, (int)(uint)args[2], bitset);
            if (result < 0) return false; // PI waiters require owner coordination.
            if (result > 0) engine.StagedFutexWake = key;
            return true;
        }
#endif
        if (wait)
        {
            // This is only a failed comparison. The owner still registers
            // waiters and compares again before allowing a thread to sleep.
            if (!TryReadUserUInt32(engine, address, out var value) || value == (uint)args[2]) return false;
            ParallelSyscallDispatching?.Invoke(engine, X86SyscallNumbers.futex_time64);
            result = -(int)Errno.EAGAIN;
            return true;
        }

        if (!engine.CanCopyFromParallelGuest(address, 1)) return false;
        // Mixed execution has no staged-futex join. Only probe here.
        if (!Futex.CanCompleteEmptyPrivateWake(key, (int)(uint)args[2], bitset))
            return false;
        ParallelSyscallDispatching?.Invoke(engine, X86SyscallNumbers.futex_time64);
        return true;
    }
}
#endif
