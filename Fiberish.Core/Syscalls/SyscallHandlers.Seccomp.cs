using System.Buffers.Binary;
using Fiberish.Auth.Permission;
using Fiberish.Core;
using Fiberish.Native;
using Microsoft.Extensions.Logging;

namespace Fiberish.Syscalls;

public partial class SyscallManager
{
    private static int Seccomp(Engine engine, ulong operation, ulong flags, ulong address)
    {
        if (engine.Owner is not FiberTask task) return -(int)Errno.EPERM;
        if (operation == 1) return InstallSeccomp(engine, task, address, flags);
        // Only advertise actions actually implemented (TRACE/USER_NOTIF return
        // ENOSYS, never delegate authority to an external listener).
        if (operation == 2 && flags == 0)
        {
            Span<byte> action = stackalloc byte[4];
            if (!engine.CopyFromUser(address, action)) return -(int)Errno.EFAULT;
            return BinaryPrimitives.ReadUInt32LittleEndian(action) is
                SeccompFilter.KillProcess or SeccompFilter.KillThread or SeccompFilter.Trap or
                SeccompFilter.Errno or SeccompFilter.Log or SeccompFilter.Allow
                ? 0 : -(int)Errno.EOPNOTSUPP;
        }
        // Unsupported modes and flags never succeed without enforcement.
        return -(int)Errno.EINVAL;
    }

    private static int InstallSeccomp(Engine engine, FiberTask task, ulong address, ulong flags)
    {
        const ulong ThreadSync = 1, ThreadSyncEsrch = 16;
        bool synchronize = (flags & ThreadSync) != 0;
        if ((flags & ~(ThreadSync | ThreadSyncEsrch)) != 0 ||
            (!synchronize && (flags & ThreadSyncEsrch) != 0))
            return -(int)Errno.EINVAL;

        // Filter installation is an owner-thread syscall. SMP syscall dispatch
        // only handles its read-only allowlist on worker threads; the owner
        // defers or quiesces guest peers before invoking this handler.
        task.CommonKernel.AssertSchedulerThread();
        if (!task.Process.NoNewPrivs && !task.Process.HasEffectiveCapability(Process.CapabilitySysAdmin))
            return -(int)Errno.EACCES;

        Span<byte> header = stackalloc byte[engine.IsAArch64 ? 16 : 8];
        if (!engine.CopyFromUser(address, header)) return -(int)Errno.EFAULT;
        int length = BinaryPrimitives.ReadUInt16LittleEndian(header);
        if (length is < 1 or > 4096) return -(int)Errno.EINVAL;
        if (length + (task.SeccompFilters == null ? 0 : task.SeccompFilters.PathLength + 4) > 32768)
            return -(int)Errno.ENOMEM;
        ulong pointer = engine.IsAArch64
            ? BinaryPrimitives.ReadUInt64LittleEndian(header[8..])
            : BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
        var bytes = new byte[length * 8];
        if (!engine.CopyFromUser(pointer, bytes)) return -(int)Errno.EFAULT;
        var filter = SeccompFilter.Verify(bytes, task.SeccompFilters);
        if (filter == null) return -(int)Errno.EINVAL;
        if (!synchronize)
        {
            task.SeccompFilters = filter;
            return 0;
        }

        // All-or-nothing: every sibling must have either no filter or an
        // identical prefix of the caller's existing immutable chain. A
        // separately attached filter is not equivalent to that prefix.
        foreach (var sibling in task.Process.Threads)
        {
            var existing = sibling.SeccompFilters;
            if (existing == null) continue;
            var prefix = filter.Previous;
            while (prefix != null && !ReferenceEquals(prefix, existing))
                prefix = prefix.Previous;
            if (prefix == null)
                return (flags & ThreadSyncEsrch) != 0 ? -(int)Errno.ESRCH : sibling.TID;
        }

        // The new chain contains every pre-existing restriction of every
        // thread. Publish only after validating the complete group.
        foreach (var sibling in task.Process.Threads)
            sibling.SeccompFilters = filter;
        return 0;
    }

    private static bool CheckSeccomp(FiberTask task, uint number, ReadOnlySpan<ulong> args, ulong pc,
        out int result)
    {
        uint arch = task.CPU.IsAArch64 ? SeccompFilter.AuditArchAarch64 : SeccompFilter.AuditArchI386;
        uint action = task.SeccompFilters!.Evaluate(number, arch, pc, args);
        int data = (int)(action & 0xffff);
        result = -(int)Errno.ENOSYS;
        switch (action & SeccompFilter.ActionMask)
        {
            case SeccompFilter.Allow:
                return false;
            case SeccompFilter.Log:
                Logger.LogInformation("Seccomp LOG: guest tid {Tid}, arch {Arch}, syscall {Number}", task.TID, arch, number);
                return false;
            case SeccompFilter.Errno:
                result = -Math.Min(data, 4095);
                return true;
            case SeccompFilter.Trap:
                task.SeccompTrap(number, arch, data);
                return true;
            case SeccompFilter.Trace:
            case SeccompFilter.UserNotif:
                return true;
            case SeccompFilter.KillThread:
                task.SeccompKill(wholeProcess: false);
                return true;
            default:
                task.SeccompKill(wholeProcess: true);
                return true;
        }
    }
}
