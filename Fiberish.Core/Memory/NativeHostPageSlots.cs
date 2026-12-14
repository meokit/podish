#if FIBER_NATIVE_KERNEL
using System.Runtime.InteropServices;
using Fiberish.Core;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.Memory;

internal sealed class NativeHostPageSlots : SafeHandleZeroOrMinusOneIsInvalid
{
    internal NativeHostPageSlots() : base(true) => SetHandle(fk_host_slots_new());
    internal int Peek() => checked((int)fk_host_slots_peek(this));
    internal int Rent(out uint generation) => checked((int)fk_host_slots_rent(this, out generation));
    internal bool Release(int slot, uint generation) => fk_host_slots_release(this, (nuint)slot, generation) != 0;
    internal int FreeCount => checked((int)fk_host_slots_free_count(this));
    internal void Reset() => fk_host_slots_reset(this);
    protected override bool ReleaseHandle() { fk_host_slots_drop(handle); return true; }
    [DllImport(NativeKernel.Library)] private static extern nint fk_host_slots_new();
    [DllImport(NativeKernel.Library)] private static extern void fk_host_slots_drop(nint directory);
    [DllImport(NativeKernel.Library)] private static extern nuint fk_host_slots_peek(NativeHostPageSlots directory);
    [DllImport(NativeKernel.Library)] private static extern nuint fk_host_slots_rent(NativeHostPageSlots directory, out uint generation);
    [DllImport(NativeKernel.Library)] private static extern int fk_host_slots_release(NativeHostPageSlots directory, nuint slot, uint generation);
    [DllImport(NativeKernel.Library)] private static extern nuint fk_host_slots_free_count(NativeHostPageSlots directory);
    [DllImport(NativeKernel.Library)] private static extern void fk_host_slots_reset(NativeHostPageSlots directory);
}
#endif
