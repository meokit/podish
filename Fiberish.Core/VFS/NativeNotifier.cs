#if FIBER_NATIVE_KERNEL
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Fiberish.Core;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.VFS;

internal sealed class NativeInodeNotifier : SafeHandleZeroOrMinusOneIsInvalid
{
    private sealed class Identity { internal readonly ulong Id = unchecked((ulong)Interlocked.Increment(ref _next)); }
    private static long _next;
    private static readonly ConditionalWeakTable<object, Identity> Ids = new();
    private static ulong Id(object? value) => value == null ? 0 : Ids.GetValue(value, static _ => new Identity()).Id;
    internal NativeInodeNotifier() : base(true) => SetHandle(fk_notify_inode_new());
    internal int Lease(LinuxFile file, object? owner, int kind, bool permitted, int access) => fk_notify_lease(this, Id(file), Id(owner), kind, permitted ? 1 : 0, access);
    internal int GetLease() => fk_notify_get_lease(this);
    internal int Event(int action, object? file = null, object? owner = null, int access = 0) => fk_notify_inode_event(this, action, Id(file), Id(owner), access);
    protected override bool ReleaseHandle() { fk_notify_inode_drop(handle); return true; }
    private const string Lib = NativeKernel.Library;
    [DllImport(Lib)] private static extern nint fk_notify_inode_new();
    [DllImport(Lib)] private static extern void fk_notify_inode_drop(nint state);
    [DllImport(Lib)] private static extern int fk_notify_lease(NativeInodeNotifier state, ulong file, ulong owner, int kind, int permitted, int access);
    [DllImport(Lib)] private static extern int fk_notify_get_lease(NativeInodeNotifier state);
    [DllImport(Lib)] private static extern int fk_notify_inode_event(NativeInodeNotifier state, int action, ulong file, ulong owner, int access);
}
internal sealed class NativeNotificationBarrier : SafeHandleZeroOrMinusOneIsInvalid
{
    internal NativeNotificationBarrier() : base(true) => SetHandle(fk_notify_barrier_new());
    internal bool Event(int action) => fk_notify_barrier_event(this, action) != 0;
    protected override bool ReleaseHandle() { fk_notify_barrier_drop(handle); return true; }
    private const string Lib = NativeKernel.Library;
    [DllImport(Lib)] private static extern nint fk_notify_barrier_new();
    [DllImport(Lib)] private static extern void fk_notify_barrier_drop(nint state);
    [DllImport(Lib)] private static extern int fk_notify_barrier_event(NativeNotificationBarrier state, int action);
}
internal sealed class NativeFileNotifier : SafeHandleZeroOrMinusOneIsInvalid
{
    internal NativeFileNotifier() : base(true) => SetHandle(fk_notify_file_new());
    internal int Get(int index) => fk_notify_file_field(this, (nuint)index, 0, 0);
    internal void Set(int index, int value) => fk_notify_file_field(this, (nuint)index, 1, value);
    internal static int Dnotify(int mask, int events, bool scheduler, int pid) => fk_notify_dnotify(mask, events, scheduler ? 1 : 0, pid);
    internal static bool Async(int flags, int owner) => fk_notify_async(flags, owner) != 0;
    internal static int Signal(int signal, int fallback) => fk_notify_signal(signal, fallback);
    protected override bool ReleaseHandle() { fk_notify_file_drop(handle); return true; }
    private const string Lib = NativeKernel.Library;
    [DllImport(Lib)] private static extern nint fk_notify_file_new();
    [DllImport(Lib)] private static extern void fk_notify_file_drop(nint state);
    [DllImport(Lib)] private static extern int fk_notify_file_field(NativeFileNotifier state, nuint index, int set, int value);
    [DllImport(Lib)] private static extern int fk_notify_dnotify(int mask, int events, int scheduler, int pid);
    [DllImport(Lib)] private static extern int fk_notify_async(int flags, int owner);
    [DllImport(Lib)] private static extern int fk_notify_signal(int signal, int fallback);
}
#endif
