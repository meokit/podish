#if FIBER_NATIVE_KERNEL
using System.Runtime.InteropServices;
using Fiberish.Core;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.VFS;

internal sealed class NativeMountState : SafeHandleZeroOrMinusOneIsInvalid
{
    internal NativeMountState() : base(true) => SetHandle(fk_mount_state_new());
    protected override bool ReleaseHandle() { fk_mount_state_drop(handle); return true; }
    internal long Id => fk_mount_state_id(this);
    internal int Refs => fk_mount_state_refs(this);
    internal int Ref(int delta) => fk_mount_state_ref(this, delta);
    internal int FileRef(int delta) => fk_mount_state_file_ref(this, delta);
    internal uint Flags { get => fk_mount_state_flags(this); set => fk_mount_state_set_flags(this, value); }
    internal bool IsAttached => fk_mount_is_attached(this) != 0;
    internal bool BeginAttach() => fk_mount_begin_attach(this) != 0;
    internal void FinishAttach(bool success) => fk_mount_finish_attach(this, success ? 1 : 0);
    internal bool BeginDetach() => fk_mount_begin_detach(this) != 0;
    internal void FinishDetach() => fk_mount_finish_detach(this);
    private const string Lib = NativeKernel.Library;
    [DllImport(Lib)] private static extern nint fk_mount_state_new();
    [DllImport(Lib)] private static extern void fk_mount_state_drop(nint state);
    [DllImport(Lib)] private static extern long fk_mount_state_id(NativeMountState state);
    [DllImport(Lib)] private static extern int fk_mount_state_refs(NativeMountState state);
    [DllImport(Lib)] private static extern int fk_mount_state_ref(NativeMountState state, int delta);
    [DllImport(Lib)] private static extern int fk_mount_state_file_ref(NativeMountState state, int delta);
    [DllImport(Lib)] private static extern uint fk_mount_state_flags(NativeMountState state);
    [DllImport(Lib)] private static extern void fk_mount_state_set_flags(NativeMountState state, uint flags);
    [DllImport(Lib)] private static extern int fk_mount_is_attached(NativeMountState state);
    [DllImport(Lib)] private static extern int fk_mount_begin_attach(NativeMountState state);
    [DllImport(Lib)] private static extern void fk_mount_finish_attach(NativeMountState state, int success);
    [DllImport(Lib)] private static extern int fk_mount_begin_detach(NativeMountState state);
    [DllImport(Lib)] private static extern void fk_mount_finish_detach(NativeMountState state);
}
#endif
