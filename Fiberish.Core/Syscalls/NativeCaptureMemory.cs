#if FIBER_NATIVE_KERNEL
using System.Runtime.InteropServices;
using Fiberish.Core;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.Syscalls;

internal sealed unsafe class NativeCaptureMemory : SafeHandleZeroOrMinusOneIsInvalid
{
    internal NativeCaptureMemory() : base(true) => SetHandle(fk_capture_mm_new());
    internal int Root(ulong token) => fk_capture_mm_root(this, token);
    internal int Page(nint pointer, out int id) => fk_capture_mm_page(this, (byte*)pointer, 4096, out id);
    internal void CancelPage(nint pointer, int id)
    {
        if (fk_capture_mm_cancel_page(this, (nuint)pointer, id) == 0)
            throw new InvalidOperationException("Cannot roll back captured page");
    }
    protected override bool ReleaseHandle() { fk_capture_mm_drop(handle); return true; }
    [DllImport(NativeKernel.Library)] private static extern nint fk_capture_mm_new();
    [DllImport(NativeKernel.Library)] private static extern void fk_capture_mm_drop(nint plan);
    [DllImport(NativeKernel.Library)] private static extern int fk_capture_mm_root(NativeCaptureMemory plan, ulong token);
    [DllImport(NativeKernel.Library)] private static extern int fk_capture_mm_page(NativeCaptureMemory plan, byte* bytes, nuint length, out int id);
    [DllImport(NativeKernel.Library)] private static extern int fk_capture_mm_cancel_page(NativeCaptureMemory plan, nuint pointer, int id);
}
#endif
