#if FIBER_NATIVE_KERNEL
using System.Runtime.InteropServices;
using Fiberish.Core;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.Memory;

internal sealed class NativeEngineAdmission : SafeHandleZeroOrMinusOneIsInvalid
{
    internal NativeEngineAdmission() : base(true) => SetHandle(fk_engine_admission_new());
    internal long Seen { get => fk_engine_admission_seen(this); set => fk_engine_admission_set(this, value); }
    internal bool Needs(long current) => fk_engine_admission_needs(this, current) != 0;
    protected override bool ReleaseHandle() { fk_engine_admission_drop(handle); return true; }
    [DllImport(NativeKernel.Library)] private static extern nint fk_engine_admission_new();
    [DllImport(NativeKernel.Library)] private static extern void fk_engine_admission_drop(nint state);
    [DllImport(NativeKernel.Library)] private static extern long fk_engine_admission_seen(NativeEngineAdmission state);
    [DllImport(NativeKernel.Library)] private static extern void fk_engine_admission_set(NativeEngineAdmission state, long seen);
    [DllImport(NativeKernel.Library)] private static extern int fk_engine_admission_needs(NativeEngineAdmission state, long current);
}
#endif
