using Fiberish.Core;
using Fiberish.Native;
using static System.Buffers.Binary.BinaryPrimitives;
using static Fiberish.Native.LinuxConstants;

namespace Fiberish.Syscalls;

public partial class SyscallManager
{
    private static FiberTask? SchedTarget(FiberTask caller, uint tid) =>
        tid == 0 || tid == caller.TID ? caller : caller.CommonKernel.GetTask((int)tid);

    private static bool CanSchedule(FiberTask caller) =>
        caller.Process.HasEffectiveCapability(Process.CapabilitySysNice) ||
        (!caller.Process.UseLinuxCapabilityTransitions && caller.Process.EUID == 0);

    private static bool OwnsThread(FiberTask caller, FiberTask target) =>
        caller.Process.EUID == target.Process.UID || caller.Process.EUID == target.Process.EUID;

    private static bool MayNice(FiberTask target, int nice) =>
        (ulong)(20 - nice) <= target.Process.ResourceLimits[RLIMIT_NICE].Soft;

    private static int ChangeNice(FiberTask caller, FiberTask target, int nice, bool increment = false)
    {
        if (!CanSchedule(caller))
        {
            if (!OwnsThread(caller, target)) return -(int)Errno.EPERM;
            if (nice < target.Nice && !MayNice(target, nice))
                return increment ? -(int)Errno.EPERM : -(int)Errno.EACCES;
        }
        target.Nice = nice;
        return 0;
    }

    private static int Nice(FiberTask caller, int increment) =>
        ChangeNice(caller, caller, Math.Clamp(caller.Nice + Math.Clamp(increment, -40, 40), -20, 19), true);

    private static int Priority(FiberTask caller, uint which, uint who, int? requested)
    {
        var nice = Math.Clamp(requested ?? 0, -20, 19);
        if (which == 0)
        {
            var t = SchedTarget(caller, who);
            if (t == null) return -(int)Errno.ESRCH;
            return requested.HasValue ? ChangeNice(caller, t, nice) : 20 - t.Nice;
        }
        if (which > 2) return -(int)Errno.EINVAL;
        var id = who != 0 ? (int)who : which == 1 ? caller.Process.PGID : caller.Process.UID;
        var best = 0;
        var error = 0;
        foreach (var t in caller.CommonKernel.RegisteredThreads)
        {
            if ((which == 1 ? t.Process.PGID : t.Process.UID) != id) continue;
            best = Math.Max(best, 20 - t.Nice);
            if (requested.HasValue)
            {
                var rc = ChangeNice(caller, t, nice);
                if (rc < 0) error = rc;
            }
        }
        return best == 0 ? -(int)Errno.ESRCH : requested.HasValue ? error : best;
    }

    private static int PriorityBound(uint policy, bool maximum) => policy switch
    {
        SCHED_FIFO or SCHED_RR => maximum ? 99 : 1,
        SCHED_OTHER or SCHED_BATCH or SCHED_IDLE or SCHED_DEADLINE => 0,
        _ => -(int)Errno.EINVAL
    };

    private static int ConfigureScheduling(FiberTask caller, FiberTask t, int policy, int priority,
        int nice, bool reset)
    {
        var rt = policy is SCHED_FIFO or SCHED_RR;
        if (PriorityBound((uint)policy, false) < 0 ||
            (rt ? priority is < 1 or > 99 : priority != 0)) return -(int)Errno.EINVAL;
        if (policy == SCHED_DEADLINE) return -(int)Errno.EOPNOTSUPP;
        if (!CanSchedule(caller))
        {
            if (!OwnsThread(caller, t) || (t.ResetOnFork && !reset)) return -(int)Errno.EPERM;
            if (rt)
            {
                var limit = t.Process.ResourceLimits[RLIMIT_RTPRIO].Soft;
                if ((limit == 0 && t.Policy != policy) ||
                    (priority > t.RtPriority && (ulong)priority > limit)) return -(int)Errno.EPERM;
            }
            if ((nice < t.Nice && !MayNice(t, nice)) ||
                (t.Policy == SCHED_IDLE && policy != SCHED_IDLE && !MayNice(t, t.Nice)))
                return -(int)Errno.EPERM;
        }
        if (t.Policy != policy || t.RtPriority != priority)
        {
            t.RetainRealtimePosition = false;
            t.RrUsedNs = 0;
        }
        t.Policy = policy;
        t.RtPriority = priority;
        t.Nice = nice;
        t.ResetOnFork = reset;
        return 0;
    }

    private static int SetSchedParam(Engine engine, uint tid, int? policy, ulong ptr)
    {
        if ((int)tid < 0 || ptr == 0 || policy < 0) return -(int)Errno.EINVAL;
        Span<byte> data = stackalloc byte[4];
        if (!engine.CopyFromUser(ptr, data)) return -(int)Errno.EFAULT;
        var caller = (FiberTask)engine.Owner!;
        var t = SchedTarget(caller, tid);
        if (t == null) return -(int)Errno.ESRCH;
        return ConfigureScheduling(caller, t, (policy & ~SCHED_RESET_ON_FORK) ?? t.Policy,
            ReadInt32LittleEndian(data), t.Nice,
            policy.HasValue ? (policy.Value & SCHED_RESET_ON_FORK) != 0 : t.ResetOnFork);
    }

    private ValueTask<int> SysSchedGetParam(Engine engine, uint tid, ulong ptr, uint a3, uint a4, uint a5, uint a6)
    {
        if ((int)tid < 0 || ptr == 0) return new(-(int)Errno.EINVAL);
        var t = SchedTarget((FiberTask)engine.Owner!, tid);
        if (t == null) return new(-(int)Errno.ESRCH);
        Span<byte> data = stackalloc byte[4];
        WriteInt32LittleEndian(data, t.RtPriority);
        return new(engine.CopyToUser(ptr, data) ? 0 : -(int)Errno.EFAULT);
    }

    private ValueTask<int> SysSchedGetScheduler(Engine engine, uint tid, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
        if ((int)tid < 0) return new(-(int)Errno.EINVAL);
        var t = SchedTarget((FiberTask)engine.Owner!, tid);
        return new(t == null ? -(int)Errno.ESRCH : t.Policy | (t.ResetOnFork ? SCHED_RESET_ON_FORK : 0));
    }

    private const int AttrV0 = 48, AttrV1 = 56;
    private const ulong ResetFork = 1, KeepPolicy = 8, KeepParams = 16;

    private static int SetSchedAttr(Engine engine, uint tid, ulong ptr, uint flags)
    {
        if ((int)tid < 0 || ptr == 0 || flags != 0) return -(int)Errno.EINVAL;
        Span<byte> data = stackalloc byte[AttrV1];
        if (!engine.CopyFromUser(ptr, data[..4])) return -(int)Errno.EFAULT;
        var size = ReadUInt32LittleEndian(data);
        if (size == 0) size = AttrV0;
        var badSize = size is < AttrV0 or > PageSize;
        if (!badSize && size > AttrV1)
        {
            Span<byte> tail = stackalloc byte[(int)size - AttrV1];
            if (!engine.CopyFromUser(ptr + AttrV1, tail)) return -(int)Errno.EFAULT;
            badSize = tail.ContainsAnyExcept((byte)0);
        }
        if (badSize)
        {
            WriteUInt32LittleEndian(data, AttrV1);
            engine.CopyToUser(ptr, data[..4]);
            return -(int)Errno.E2BIG;
        }
        if (!engine.CopyFromUser(ptr, data[..Math.Min((int)size, AttrV1)])) return -(int)Errno.EFAULT;
        var policy = ReadInt32LittleEndian(data[4..]);
        var options = ReadUInt64LittleEndian(data[8..]);
        if (policy < 0 || (options & ~0x7fUL) != 0 || ((options & 0x60) != 0 && size < AttrV1))
            return -(int)Errno.EINVAL;
        if ((options & ~(ResetFork | KeepPolicy | KeepParams)) != 0) return -(int)Errno.EOPNOTSUPP;
        var caller = (FiberTask)engine.Owner!;
        var t = SchedTarget(caller, tid);
        if (t == null) return -(int)Errno.ESRCH;
        if ((options & KeepPolicy) != 0) policy = t.Policy;
        var keep = (options & KeepParams) != 0;
        var priority = keep ? t.RtPriority : ReadInt32LittleEndian(data[20..]);
        var nice = !keep && policy is SCHED_OTHER or SCHED_BATCH
            ? Math.Clamp(ReadInt32LittleEndian(data[16..]), -20, 19) : t.Nice;
        return ConfigureScheduling(caller, t, policy, priority, nice, (options & ResetFork) != 0);
    }

    private static int GetSchedAttr(Engine engine, uint tid, ulong ptr, uint size, uint flags)
    {
        if ((int)tid < 0 || ptr == 0 || flags != 0 || size is < AttrV0 or > PageSize) return -(int)Errno.EINVAL;
        var t = SchedTarget((FiberTask)engine.Owner!, tid);
        if (t == null) return -(int)Errno.ESRCH;
        Span<byte> data = stackalloc byte[Math.Min((int)size, AttrV1)];
        data.Clear();
        WriteInt32LittleEndian(data, data.Length);
        WriteInt32LittleEndian(data[4..], t.Policy);
        WriteUInt64LittleEndian(data[8..], t.ResetOnFork ? ResetFork : 0);
        WriteInt32LittleEndian(data[16..], t.IsRealtime ? 0 : t.Nice);
        WriteInt32LittleEndian(data[20..], t.RtPriority);
        return engine.CopyToUser(ptr, data) ? 0 : -(int)Errno.EFAULT;
    }

    private static int GetRrInterval(Engine engine, uint tid, ulong ptr, bool wide)
    {
        if ((int)tid < 0) return -(int)Errno.EINVAL;
        var t = SchedTarget((FiberTask)engine.Owner!, tid);
        if (t == null) return -(int)Errno.ESRCH;
        Span<byte> data = stackalloc byte[wide ? 16 : 8];
        data.Clear();
        if (t.Policy == SCHED_RR) WriteInt32LittleEndian(data[(wide ? 8 : 4)..], (int)FiberTask.RoundRobinNs);
        return engine.CopyToUser(ptr, data) ? 0 : -(int)Errno.EFAULT;
    }

    private static int SetAffinity(Engine engine, uint tid, uint size, ulong ptr)
    {
        Span<byte> data = stackalloc byte[8];
        data.Clear();
        if (size != 0 && !engine.CopyFromUser(ptr, data[..(int)Math.Min(size, 8u)])) return -(int)Errno.EFAULT;
        var caller = (FiberTask)engine.Owner!;
        var t = SchedTarget(caller, tid);
        if (t == null) return -(int)Errno.ESRCH;
        if (!OwnsThread(caller, t) && !CanSchedule(caller)) return -(int)Errno.EPERM;
        var mask = ReadUInt64LittleEndian(data) & t.AvailableCpus;
        if (mask == 0) return -(int)Errno.EINVAL;
        t.Affinity = mask;
        if ((mask & (1UL << t.LastVirtualCpu)) == 0)
        {
            t.LastVirtualCpu = System.Numerics.BitOperations.TrailingZeroCount(mask);
            if (caller == t) engine.Yield();
        }
        return 0;
    }

    private ValueTask<int> SysSchedGetAffinity(Engine engine, uint tid, uint size, ulong ptr, uint a4, uint a5, uint a6)
    {
        var t = SchedTarget((FiberTask)engine.Owner!, tid);
        if (t == null) return new(-(int)Errno.ESRCH);
        var bytes = engine.IsAArch64 || t.AvailableCpus > uint.MaxValue ? 8 : 4;
        if (size < bytes || size % GuestWordSize(engine) != 0) return new(-(int)Errno.EINVAL);
        Span<byte> data = stackalloc byte[8];
        WriteUInt64LittleEndian(data, t.AllowedCpus);
        return new(engine.CopyToUser(ptr, data[..bytes]) ? bytes : -(int)Errno.EFAULT);
    }
}
