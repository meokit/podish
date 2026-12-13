#if FIBER_NATIVE_KERNEL
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.Core;

[StructLayout(LayoutKind.Sequential)]
internal struct NativeIds(int real, int effective, int saved, int fs)
{
    internal int Real = real, Effective = effective, Saved = saved, Fs = fs;
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativeCredentials
{
    internal NativeIds Uid, Gid;
    internal int Umask;
}

internal sealed class NativeProcess : SafeHandleZeroOrMinusOneIsInvalid
{
    internal enum Field { TGID, PPID, PGID, SID, State, UID, EUID, SUID, FSUID, GID, EGID, SGID, FSGID, Umask, TID, PID }
    internal NativeProcess() : base(true) => SetHandle(fk_process_new());
    protected override bool ReleaseHandle() { fk_process_drop(handle); return true; }
    internal int this[Field field]
    {
        get => fk_process_read(this, field);
        set => fk_process_write(this, field, value);
    }

    [DllImport(NativeKernel.Library)] internal static extern int fk_limits_read(NativeProcess process, int resource, out ResourceLimit limit);
    [DllImport(NativeKernel.Library)] internal static extern int fk_limits_write(NativeProcess process, int resource, ResourceLimit limit);
    [DllImport(NativeKernel.Library)] internal static extern unsafe void fk_limits_replace(NativeProcess process, ResourceLimit* limits);
    [DllImport(NativeKernel.Library)] internal static extern void fk_limits_copy(NativeProcess destination, NativeProcess source);
    [DllImport(NativeKernel.Library)] private static extern nint fk_process_new();
    [DllImport(NativeKernel.Library)] private static extern void fk_process_drop(nint process);
    [DllImport(NativeKernel.Library)] private static extern int fk_process_read(NativeProcess process, Field field);
    [DllImport(NativeKernel.Library)] internal static extern int fk_process_write(NativeProcess process, Field field, int value);
    [DllImport(NativeKernel.Library)] internal static extern void fk_credentials_read(NativeProcess process, out NativeCredentials result);
    [DllImport(NativeKernel.Library)] internal static extern void fk_credentials_commit(NativeProcess process, in NativeCredentials value, out NativeCredentials old);
    [DllImport(NativeKernel.Library)] internal static extern int fk_ids_change(ref NativeIds ids, int kind, int privileged, int real, int effective, int saved);
}

internal sealed class NativeTask : SafeHandleZeroOrMinusOneIsInvalid
{
    internal NativeTask(NativeProcess process, int tid) : base(true) => SetHandle(fk_task_new(process, tid));
    protected override bool ReleaseHandle() { fk_task_drop(handle); return true; }
    internal int this[NativeProcess.Field field] => fk_task_identity(this, field);

    [DllImport(NativeKernel.Library)] internal static extern int fk_identity_aarch64(NativeTask task, uint number);
    [DllImport(NativeKernel.Library)] private static extern nint fk_task_new(NativeProcess process, int tid);
    [DllImport(NativeKernel.Library)] private static extern void fk_task_drop(nint task);
    [DllImport(NativeKernel.Library)] private static extern int fk_task_identity(NativeTask task, NativeProcess.Field field);
    [DllImport(NativeKernel.Library)] internal static extern FiberTaskStatus fk_task_status(NativeTask task);
    [DllImport(NativeKernel.Library)] internal static extern void fk_task_set_status(NativeTask task, FiberTaskStatus status);
    [DllImport(NativeKernel.Library)] internal static extern long fk_wait_begin(NativeTask task);
    [DllImport(NativeKernel.Library)] internal static extern long fk_wait_active(NativeTask task);
    [DllImport(NativeKernel.Library)] internal static extern WakeReason fk_wait_reason(NativeTask task);
    [DllImport(NativeKernel.Library)] internal static extern int fk_wait_set(NativeTask task, long id, WakeReason reason, int replace);
    [DllImport(NativeKernel.Library)] internal static extern WakeReason fk_wait_complete(NativeTask task, long id);
}

public sealed class ResourceLimitTable : IReadOnlyList<ResourceLimit>
{
    private readonly NativeProcess _state;
    internal ResourceLimitTable(NativeProcess state, ResourceLimit[] defaults)
    {
        _state = state;
        Replace(defaults);
    }

    internal unsafe void Replace(ResourceLimit[] limits)
    {
        if (limits.Length != Length) throw new ArgumentException("Invalid resource limit table.");
        fixed (ResourceLimit* values = limits) NativeProcess.fk_limits_replace(_state, values);
    }

    public int Count => Length;
    public int Length => Fiberish.Native.LinuxConstants.RLIMIT_NLIMITS;
    public ResourceLimit this[int index]
    {
        get => NativeProcess.fk_limits_read(_state, index, out var limit) != 0 ? limit : throw new IndexOutOfRangeException();
        set
        {
            if (NativeProcess.fk_limits_write(_state, index, value) == 0)
                throw new ArgumentOutOfRangeException(nameof(value));
        }
    }

    public IEnumerator<ResourceLimit> GetEnumerator()
    {
        for (int i = 0; i < Length; i++) yield return this[i];
    }
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}
#endif
