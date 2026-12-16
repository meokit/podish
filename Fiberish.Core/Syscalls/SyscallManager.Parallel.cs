#if FIBER_AARCH64_SMP
using Fiberish.Auth.Permission;
using Fiberish.Core;
using Fiberish.Native;

namespace Fiberish.Syscalls;

public partial class SyscallManager
{
    internal Action<Engine, uint>? ParallelSyscallDispatching { get; set; }

    private bool CanEnterParallelSyscallPolicy(FiberTask task, bool localResume) =>
        !Strace && task.Ptrace == null && !task.IsRetiring && (localResume || task.PendingSyscall == null) &&
        ((task.PendingSignals | task.Process.PendingProcessSignals) & ~task.SignalMask) == 0;

    private bool CanEnterParallelSyscall(FiberTask task, bool localResume = false) =>
        task.Status == FiberTaskStatus.Running && CanEnterParallelSyscallPolicy(task, localResume);

    // Signal ingress and policy changes run on the owner after the join.
    // Filtered calls and hooks still need the per-SVC managed dispatch.
    // A claimed local wake can still have its old wait awaiting cleanup.
    // All other checks apply to the replacement slice as well.
    internal bool CanEnterNativeKernel(FiberTask task, bool localResume, bool preparingCandidate = false)
    {
        if (ParallelSyscallDispatching != null || task.SeccompFilters != null) return false;
        var expected = preparingCandidate
            ? (localResume ? FiberTaskStatus.Waiting : FiberTaskStatus.Ready)
            : FiberTaskStatus.Running;
        return task.Status == expected && CanEnterParallelSyscallPolicy(task, localResume);
    }

    // False means the owner can execute the original SVC. All paths that return
    // false must leave registers, guest buffers and kernel objects untouched.
    internal bool TryHandleParallelSyscall(Engine engine, FiberTask task)
    {
        if (!CanEnterParallelSyscall(task)) return false;

        Span<ulong> args = stackalloc ulong[6];
        var number = engine.ReadSyscall(args);
        var (operation, sizes) = DecodeAArch64Syscall(number);
        if (operation == uint.MaxValue) return false;

        var previous = engine.CurrentSyscallManager;
        engine.CurrentSyscallManager = this;
        using var context = new KernelScheduler.ParallelSyscallTaskContext(task);
        long result;
        try
        {
            // Only pure reads and descriptor operations are eligible under a
            // filter. Evaluate the immutable chain against the original ABI
            // before dispatch. Logging, traps and errors stay on the owner.
            var read = CanDispatchParallelRead(engine, operation, args);
            if (task.SeccompFilters is { } filters &&
                ((!read && operation is not (X86SyscallNumbers.dup or X86SyscallNumbers.close or X86SyscallNumbers.fcntl)) ||
                 filters.Evaluate(number, SeccompFilter.AuditArchAarch64, engine.InstructionPointer, args)
                     != SeccompFilter.Allow))
                return false;

            if (!ValidateAArch64SyscallArguments(args, sizes))
                result = -(int)Errno.EINVAL;
#if FIBER_NATIVE_KERNEL
            else if (read && number is >= 172 and <= 178)
            {
                ParallelSyscallDispatching?.Invoke(engine, operation);
                result = NativeTask.fk_identity_aarch64(task.NativeState, number);
            }
#endif
            else if (read)
                result = DispatchParallelRead(engine, number, operation, args);
            else if (operation == X86SyscallNumbers.readlinkat)
            {
                if (!TryDispatchParallelReadlinkAt(engine, task, args, out result)) return false;
                ParallelSyscallDispatching?.Invoke(engine, operation);
            }
            else if (operation == X86SyscallNumbers.futex_time64)
            {
                if (!TryDispatchParallelFutex(engine, args, out result)) return false;
            }
            else if (operation == X86SyscallNumbers.fstatat64)
            {
                if (!TryDispatchParallelFstatAt(engine, task, args)) return false;
                ParallelSyscallDispatching?.Invoke(engine, operation);
                result = 0;
            }
            else if (!TryDispatchParallelFileSyscall(engine, operation, args, out result))
                return false;
        }
        catch (Exception error)
        {
            var errno = MapSyscallExceptionToErrno(error);
            LogDispatchSyscallFailure(error, number, task.TID, errno);
            result = errno;
        }
        finally
        {
            engine.CurrentSyscallManager = previous;
        }

#if FIBER_NATIVE_KERNEL
        // Preserve all original registers until the owner arms this wait.
        if (engine.StagedFutexWait != null) return true;
#endif
        task.SyscallEip = engine.InstructionPointer - 4;
        engine.SetSyscallResult(result);
        return true;
    }

    private long DispatchParallelRead(Engine engine, uint number, uint operation, ReadOnlySpan<ulong> args)
    {
        ParallelSyscallDispatching?.Invoke(engine, operation);
        var result = DispatchAArch64Syscall(number, operation, engine, args, 0, out var handled,
            out var wideResult, out var wideTask);
        if (!handled || !(wideTask?.IsCompleted ?? result.IsCompleted))
            throw new InvalidOperationException($"Parallel read syscall {number} must complete synchronously.");
        var completed = wideTask?.Result ?? result.Result;
        if (completed == -(int)Errno.ERESTARTSYS)
            throw new InvalidOperationException($"Parallel read syscall {number} requested a restart.");
        return wideResult ?? completed;
    }

    private static bool CanDispatchParallelRead(Engine engine, uint operation, ReadOnlySpan<ulong> args)
    {
        const int word = sizeof(uint);
        const int pair64 = 2 * sizeof(ulong);
        return operation switch
        {
            X86SyscallNumbers.getpid or X86SyscallNumbers.getppid or X86SyscallNumbers.gettid or
                X86SyscallNumbers.getuid32 or X86SyscallNumbers.geteuid32 or X86SyscallNumbers.getgid32 or
                X86SyscallNumbers.getegid32 or X86SyscallNumbers.getpgid or X86SyscallNumbers.getsid or
                X86SyscallNumbers.sched_getscheduler => true,
            X86SyscallNumbers.getpriority => args[0] == 0,
            X86SyscallNumbers.clock_gettime64 =>
                unchecked((int)args[0]) is not (LinuxConstants.CLOCK_THREAD_CPUTIME_ID or LinuxConstants.CLOCK_PROCESS_CPUTIME_ID) &&
                engine.CanCopyToParallelGuest(args[1], pair64),
            X86SyscallNumbers.clock_getres_time64 => CanWriteIfPresent(engine, args[1], pair64),
            X86SyscallNumbers.gettimeofday => CanWriteIfPresent(engine, args[0], pair64) &&
                CanWriteIfPresent(engine, args[1], 2 * word),
            X86SyscallNumbers.getcpu => CanWriteIfPresent(engine, args[0], word) &&
                CanWriteIfPresent(engine, args[1], word),
            X86SyscallNumbers.uname => engine.CanCopyToParallelGuest(args[0], 6 * 65),
            X86SyscallNumbers.sched_getparam => engine.CanCopyToParallelGuest(args[1], word),
            X86SyscallNumbers.sched_getaffinity => engine.CanCopyToParallelGuest(args[2], sizeof(ulong)),
            X86SyscallNumbers.ugetrlimit => engine.CanCopyToParallelGuest(args[1], pair64),
            X86SyscallNumbers.prlimit64 => args[2] == 0 && CanWriteIfPresent(engine, args[3], pair64),
            X86SyscallNumbers.getresuid32 or X86SyscallNumbers.getresgid32 =>
                engine.CanCopyToParallelGuest(args[0], word) && engine.CanCopyToParallelGuest(args[1], word) &&
                engine.CanCopyToParallelGuest(args[2], word),
            _ => false
        };
    }

    private static bool CanWriteIfPresent(Engine engine, ulong address, int length) =>
        address == 0 || engine.CanCopyToParallelGuest(address, length);
}
#endif
