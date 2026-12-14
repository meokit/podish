#if FIBER_NATIVE_KERNEL
using System.Runtime.InteropServices;
using Fiberish.Core;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.VFS;

internal sealed class NativeMountPath : SafeHandleZeroOrMinusOneIsInvalid
{
    internal NativeMountPath() : base(true) => SetHandle(fk_mount_path_new());
    internal unsafe void Push(string component)
    {
        fixed (char* ptr = component) fk_mount_path_push(this, ptr, (nuint)component.Length);
    }
    internal unsafe string Finish()
    {
        var length = checked((int)fk_mount_path_result(this, null, 0));
        var chars = new char[length];
        fixed (char* ptr = chars) fk_mount_path_result(this, ptr, (nuint)length);
        return new string(chars);
    }
    internal static int Step(bool relative, bool exists, bool atRoot, bool atMountRoot, bool mountParent, bool parent, bool selfParent) =>
        fk_mount_path_step(relative ? 1 : 0, exists ? 1 : 0, atRoot ? 1 : 0, atMountRoot ? 1 : 0,
            mountParent ? 1 : 0, parent ? 1 : 0, selfParent ? 1 : 0);
    internal static int Remount(uint requested, uint current, bool fuse, bool layer, bool privileged, out uint result) =>
        fk_mount_remount_plan(requested, current, fuse ? 1 : 0, layer ? 1 : 0, privileged ? 1 : 0, out result);
    internal static int Bind(uint requested, uint source, bool sourceFuse, bool targetFuse, bool privileged, out uint result) =>
        fk_mount_bind_plan(requested, source, sourceFuse ? 1 : 0, targetFuse ? 1 : 0, privileged ? 1 : 0, out result);
    protected override bool ReleaseHandle() { fk_mount_path_drop(handle); return true; }
    private const string Lib = NativeKernel.Library;
    [DllImport(Lib)] private static extern nint fk_mount_path_new();
    [DllImport(Lib)] private static extern void fk_mount_path_drop(nint path);
    [DllImport(Lib)] private static extern unsafe void fk_mount_path_push(NativeMountPath path, char* chars, nuint length);
    [DllImport(Lib)] private static extern unsafe nuint fk_mount_path_result(NativeMountPath path, char* chars, nuint capacity);
    [DllImport(Lib)] private static extern int fk_mount_path_step(int mode, int exists, int atRoot, int atMountRoot, int mountParent, int parent, int selfParent);
    [DllImport(Lib)] private static extern int fk_mount_remount_plan(uint requested, uint current, int fuse, int layer, int privileged, out uint result);
    [DllImport(Lib)] private static extern int fk_mount_bind_plan(uint requested, uint source, int sourceFuse, int targetFuse, int privileged, out uint result);
}
#endif
