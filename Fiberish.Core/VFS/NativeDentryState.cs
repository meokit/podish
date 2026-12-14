#if FIBER_NATIVE_KERNEL
using System.Runtime.InteropServices;
using Fiberish.Core;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.VFS;

// Managed references keep the filesystem driver objects alive. Rust owns the
// dentry identity and synchronizes the scalar lifetime transitions.
internal sealed class NativeDentryState : SafeHandleZeroOrMinusOneIsInvalid
{
    internal NativeDentryState() : base(true) => SetHandle(fk_dentry_new());
    protected override bool ReleaseHandle() { fk_dentry_drop(handle); return true; }
    internal long Id => fk_dentry_id(this);
    internal int Refs => fk_dentry_refs(this);
    internal bool Hashed => fk_dentry_hashed(this) != 0;
    internal bool Mounted => fk_dentry_mounted(this) != 0;
    internal int Ref(int delta) => fk_dentry_ref(this, delta);
    internal bool Hash(bool value) => fk_dentry_hash(this, value ? 1 : 0) != 0;
    internal bool Pin(int delta) => fk_dentry_pin(this, delta) != 0;
    internal bool Positive { get => fk_dentry_positive(this) != 0; set => fk_dentry_set_positive(this, value ? 1 : 0); }
    internal bool Reclaimable(bool tracked, bool root, bool protectedPath) =>
        fk_dentry_reclaimable(this, tracked ? 1 : 0, root ? 1 : 0, protectedPath ? 1 : 0) != 0;
    [DllImport(Lib)] private static extern int fk_dentry_positive(NativeDentryState state);
    [DllImport(Lib)] private static extern void fk_dentry_set_positive(NativeDentryState state, int positive);
    [DllImport(Lib)] private static extern int fk_dentry_reclaimable(NativeDentryState state, int tracked, int root, int protectedPath);
    internal bool Renaming => fk_dentry_renaming(this) != 0;
    internal bool TryBeginRename() => fk_dentry_begin_rename(this) != 0;
    internal void EndRename() => fk_dentry_end_rename(this);
    [DllImport(Lib)] private static extern int fk_dentry_renaming(NativeDentryState state);
    [DllImport(Lib)] private static extern int fk_dentry_begin_rename(NativeDentryState state);
    [DllImport(Lib)] private static extern void fk_dentry_end_rename(NativeDentryState state);
    private const string Lib = NativeKernel.Library;
    [DllImport(Lib)] private static extern nint fk_dentry_new();
    [DllImport(Lib)] private static extern void fk_dentry_drop(nint state);
    [DllImport(Lib)] private static extern long fk_dentry_id(NativeDentryState state);
    [DllImport(Lib)] private static extern int fk_dentry_refs(NativeDentryState state);
    [DllImport(Lib)] private static extern int fk_dentry_hashed(NativeDentryState state);
    [DllImport(Lib)] private static extern int fk_dentry_mounted(NativeDentryState state);
    [DllImport(Lib)] private static extern int fk_dentry_ref(NativeDentryState state, int delta);
    [DllImport(Lib)] private static extern int fk_dentry_hash(NativeDentryState state, int hashed);
    [DllImport(Lib)] private static extern int fk_dentry_pin(NativeDentryState state, int delta);
}
#endif
