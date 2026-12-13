#if FIBER_AARCH64_SMP
using Fiberish.Core;
using Fiberish.Native;

namespace Fiberish.Syscalls;

public partial class SyscallManager
{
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
