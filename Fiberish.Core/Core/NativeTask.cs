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

internal sealed partial class NativeProcess : SafeHandleZeroOrMinusOneIsInvalid
{
    internal enum Field { TGID, PPID, PGID, SID, State, UID, EUID, SUID, FSUID, GID, EGID, SGID, FSGID, Umask, TID, PID }
    internal NativeProcess() : base(true) => SetHandle(fk_process_new());
    protected override bool ReleaseHandle() { fk_process_drop(handle); return true; }
    internal int this[Field field]
    {
        get => fk_process_read(this, field);
        set => fk_process_write(this, field, value);
    }
}

internal sealed partial class NativeTask : SafeHandleZeroOrMinusOneIsInvalid
{
    internal NativeTask(NativeProcess process, int tid) : base(true) => SetHandle(fk_task_new(process, tid));
    protected override bool ReleaseHandle() { fk_task_drop(handle); return true; }
    internal int this[NativeProcess.Field field] => fk_task_identity(this, field);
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
