#if FIBER_NATIVE_KERNEL
using System.Runtime.InteropServices;
using Fiberish.Core;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.VFS;

// Called under the superblock lock. Managed roots keep driver objects alive.
internal sealed class NativeDentryLru : SafeHandleZeroOrMinusOneIsInvalid
{
    private readonly Dictionary<long, Dentry> _roots = [];
    internal NativeDentryLru() : base(true) => SetHandle(fk_dentry_lru_new());
    protected override bool ReleaseHandle() { fk_dentry_lru_drop(handle); return true; }
    internal bool Register(Dentry dentry, bool idle)
    {
        if (fk_dentry_lru_register(this, dentry.Id, idle ? 1 : 0) == 0) return false;
        _roots.Add(dentry.Id, dentry);
        return true;
    }
    internal bool Unregister(Dentry dentry)
    {
        if (fk_dentry_lru_unregister(this, dentry.Id) == 0) return false;
        _roots.Remove(dentry.Id);
        return true;
    }
    internal void Acquire(Dentry dentry) => fk_dentry_lru_acquire(this, dentry.Id);
    internal bool Idle(Dentry dentry) => fk_dentry_lru_idle(this, dentry.Id) != 0;
    internal void Clear() { fk_dentry_lru_clear(this); _roots.Clear(); }
    internal unsafe List<Dentry> Snapshot()
    {
        var count = fk_dentry_lru_snapshot(this, null, 0);
        var ids = new long[checked((int)count)];
        fixed (long* ptr = ids) fk_dentry_lru_snapshot(this, ptr, count);
        return ids.Select(id => _roots[id]).ToList();
    }
    private const string Lib = NativeKernel.Library;
    [DllImport(Lib)] private static extern nint fk_dentry_lru_new();
    [DllImport(Lib)] private static extern void fk_dentry_lru_drop(nint lru);
    [DllImport(Lib)] private static extern int fk_dentry_lru_register(NativeDentryLru lru, long id, int idle);
    [DllImport(Lib)] private static extern int fk_dentry_lru_unregister(NativeDentryLru lru, long id);
    [DllImport(Lib)] private static extern void fk_dentry_lru_acquire(NativeDentryLru lru, long id);
    [DllImport(Lib)] private static extern int fk_dentry_lru_idle(NativeDentryLru lru, long id);
    [DllImport(Lib)] private static extern void fk_dentry_lru_clear(NativeDentryLru lru);
    [DllImport(Lib)] private static extern unsafe nuint fk_dentry_lru_snapshot(NativeDentryLru lru, long* output, nuint capacity);
}
#endif
