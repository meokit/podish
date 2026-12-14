#if FIBER_NATIVE_KERNEL
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Fiberish.Core;
using Fiberish.Memory;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.Syscalls;

internal sealed class NativeSysVShm : SafeHandleZeroOrMinusOneIsInvalid
{
    private sealed class Identity(ulong value) { internal readonly ulong Value = value; }
    private static readonly ConditionalWeakTable<VMAManager, Identity> Identities = new();
    private static long _nextIdentity;
    private static ulong Id(VMAManager mm) => Identities.GetValue(mm, static _ =>
        new Identity(unchecked((ulong)Interlocked.Increment(ref _nextIdentity)))).Value;
    internal NativeSysVShm() : base(true) => SetHandle(fk_shm_new());
    internal bool Empty => fk_shm_empty(this) != 0;
    internal int Plan(int key, ulong size, int flags, int uid, int gid, ulong max, out int id, out ulong mapped) =>
        fk_shm_get_plan(this, key, size, flags, uid, gid, max, out id, out mapped);
    internal bool Commit(SysVShmSegment s) => fk_shm_commit(this, s.Shmid, s.Key, s.Size, s.MappedSize, s.Mode, s.Uid, s.Gid) != 0;
    internal bool Permission(SysVShmSegment s, int uid, int gid, int flags) => fk_shm_permission(this, s.Shmid, uid, gid, flags) != 0;
    internal void Attributes(SysVShmSegment s) => fk_shm_attributes(this, s.Shmid, s.Uid, s.Gid, s.Mode);
    internal bool Attach(VMAManager mm, ulong address, int id) => fk_shm_attach(this, Id(mm), address, id) != 0;
    internal int Find(VMAManager mm, ulong address) => fk_shm_find(this, Id(mm), address);
    internal int FindLast(VMAManager mm) => fk_shm_find_last(this, Id(mm), 0, 0, 0, 0);
    internal int FindLastOverlapping(VMAManager mm, ulong start, ulong end, ulong taskSize) => fk_shm_find_last(this, Id(mm), start, end, taskSize, 1);
    internal int Detach(int index, out int id) => fk_shm_detach(this, (nuint)index, out id);
    internal int MarkRemoved(int id) => fk_shm_mark_removed(this, id);
    internal void Destroy(int id) => fk_shm_destroy(this, id);
    protected override bool ReleaseHandle() { fk_shm_drop(handle); return true; }
    [DllImport(NativeKernel.Library)] private static extern nint fk_shm_new();
    [DllImport(NativeKernel.Library)] private static extern void fk_shm_drop(nint state);
    [DllImport(NativeKernel.Library)] private static extern int fk_shm_empty(NativeSysVShm state);
    [DllImport(NativeKernel.Library)] private static extern int fk_shm_get_plan(NativeSysVShm state, int key, ulong size, int flags, int uid, int gid, ulong max, out int id, out ulong mapped);
    [DllImport(NativeKernel.Library)] private static extern int fk_shm_commit(NativeSysVShm state, int id, int key, ulong size, ulong mapped, int mode, int uid, int gid);
    [DllImport(NativeKernel.Library)] private static extern int fk_shm_permission(NativeSysVShm state, int id, int uid, int gid, int flags);
    [DllImport(NativeKernel.Library)] private static extern void fk_shm_attributes(NativeSysVShm state, int id, int uid, int gid, int mode);
    [DllImport(NativeKernel.Library)] private static extern int fk_shm_attach(NativeSysVShm state, ulong mm, ulong address, int id);
    [DllImport(NativeKernel.Library)] private static extern int fk_shm_find(NativeSysVShm state, ulong mm, ulong address);
    [DllImport(NativeKernel.Library)] private static extern int fk_shm_find_last(NativeSysVShm state, ulong mm, ulong start, ulong end, ulong taskSize, int range);
    [DllImport(NativeKernel.Library)] private static extern int fk_shm_detach(NativeSysVShm state, nuint index, out int id);
    [DllImport(NativeKernel.Library)] private static extern int fk_shm_mark_removed(NativeSysVShm state, int id);
    [DllImport(NativeKernel.Library)] private static extern void fk_shm_destroy(NativeSysVShm state, int id);
}
#endif
