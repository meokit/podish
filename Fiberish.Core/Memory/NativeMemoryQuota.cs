#if FIBER_NATIVE_KERNEL
using System.Runtime.InteropServices;
using Fiberish.Core;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.Memory;

internal sealed class NativeMemoryQuota : SafeHandleZeroOrMinusOneIsInvalid
{
    internal NativeMemoryQuota() : base(true) => SetHandle(fk_quota_new());
    internal long Bytes { get => fk_quota_get(this); set => fk_quota_set(this, value); }
    internal bool Capacity(long tracked, long pageSize) => fk_quota_capacity(this, tracked, pageSize) != 0;
    [StructLayout(LayoutKind.Sequential)]
    internal struct Cursor { public ulong Victim, Through; public uint Phase; }
    internal enum Action { Fail = -1, Allocate, Discard, Reclaim }
    internal Action Step(long tracked, long size, ref Cursor cursor) => fk_quota_step(this, tracked, size, ref cursor);
    internal ulong Track() => fk_quota_track(this);
    internal bool Untrack(ulong id) => fk_quota_untrack(this, id) != 0;
    [DllImport(NativeKernel.Library)] private static extern Action fk_quota_step(NativeMemoryQuota quota, long tracked, long size, ref Cursor cursor);
    [DllImport(NativeKernel.Library)] private static extern ulong fk_quota_track(NativeMemoryQuota quota);
    [DllImport(NativeKernel.Library)] private static extern int fk_quota_untrack(NativeMemoryQuota quota, ulong id);
    protected override bool ReleaseHandle() { fk_quota_drop(handle); return true; }
    [DllImport(NativeKernel.Library)] private static extern nint fk_quota_new();
    [DllImport(NativeKernel.Library)] private static extern void fk_quota_drop(nint quota);
    [DllImport(NativeKernel.Library)] private static extern long fk_quota_get(NativeMemoryQuota quota);
    [DllImport(NativeKernel.Library)] private static extern void fk_quota_set(NativeMemoryQuota quota, long value);
    [DllImport(NativeKernel.Library)] private static extern int fk_quota_capacity(NativeMemoryQuota quota, long tracked, long pageSize);
}
#endif
