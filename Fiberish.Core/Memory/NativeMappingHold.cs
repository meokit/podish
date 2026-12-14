#if FIBER_NATIVE_KERNEL
using System.Runtime.InteropServices;
using Fiberish.Core;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.Memory;

internal sealed class NativeMappingHold : SafeHandleZeroOrMinusOneIsInvalid
{
    internal NativeMappingHold() : base(true) => SetHandle(fk_mapping_new());
    protected override bool ReleaseHandle() { fk_mapping_drop(handle); return true; }
    internal bool Sealed
    {
        get => fk_mapping_seal(this, -1) != 0;
        set => fk_mapping_seal(this, value ? 1 : 0);
    }
    internal int Release() => fk_mapping_ref(this, -1);
    internal void Retain()
    {
        if (fk_mapping_ref(this, 1) < 0) throw new ObjectDisposedException(nameof(VmaFileMapping));
    }
    [DllImport(NativeKernel.Library)] private static extern nint fk_mapping_new();
    [DllImport(NativeKernel.Library)] private static extern void fk_mapping_drop(nint mapping);
    [DllImport(NativeKernel.Library)] private static extern int fk_mapping_ref(NativeMappingHold mapping, int delta);
    [DllImport(NativeKernel.Library)] private static extern int fk_mapping_seal(NativeMappingHold mapping, int value);
}
#endif
