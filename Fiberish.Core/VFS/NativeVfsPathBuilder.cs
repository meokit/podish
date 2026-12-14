#if FIBER_NATIVE_KERNEL
using System.Runtime.InteropServices;
using Fiberish.Core;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.VFS;

internal sealed class NativeVfsPathBuilder : SafeHandleZeroOrMinusOneIsInvalid
{
    internal NativeVfsPathBuilder() : base(true) => SetHandle(fk_vfs_path_builder_new());
    internal unsafe void Push(ReadOnlySpan<byte> name)
    {
        fixed (byte* ptr = name) fk_vfs_path_builder_push(this, ptr, (nuint)name.Length);
    }
    internal unsafe byte[] Finish()
    {
        var size = checked((int)fk_vfs_path_builder_result(this, null, 0));
        var output = new byte[size];
        fixed (byte* ptr = output) fk_vfs_path_builder_result(this, ptr, (nuint)size);
        return output;
    }
    internal static int Step(bool guest, bool exists, bool root, bool mountRoot, bool mountParent, bool mountPoint, bool parent, bool selfParent, bool skipName) =>
        fk_vfs_path_builder_step(guest ? 1 : 0, exists ? 1 : 0, root ? 1 : 0, mountRoot ? 1 : 0,
            mountParent ? 1 : 0, mountPoint ? 1 : 0, parent ? 1 : 0, selfParent ? 1 : 0, skipName ? 1 : 0);
    protected override bool ReleaseHandle() { fk_vfs_path_builder_drop(handle); return true; }
    private const string Lib = NativeKernel.Library;
    [DllImport(Lib)] private static extern nint fk_vfs_path_builder_new();
    [DllImport(Lib)] private static extern void fk_vfs_path_builder_drop(nint path);
    [DllImport(Lib)] private static extern unsafe void fk_vfs_path_builder_push(NativeVfsPathBuilder path, byte* name, nuint length);
    [DllImport(Lib)] private static extern unsafe nuint fk_vfs_path_builder_result(NativeVfsPathBuilder path, byte* output, nuint capacity);
    [DllImport(Lib)] private static extern int fk_vfs_path_builder_step(int mode, int exists, int root, int mountRoot, int mountParent, int mountPoint, int parent, int selfParent, int skipName);
}
#endif
