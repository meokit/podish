#if FIBER_NATIVE_KERNEL
using System.Runtime.InteropServices;
using Fiberish.Core;

namespace Fiberish.Memory;

internal static class NativeBackingPolicy
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct DontNeedPlan
    {
        internal uint First, After;
        internal int ResetCode, ReleasePrivate;
    }
    [DllImport(NativeKernel.Library)] internal static extern int fk_area_dontneed(NativeRangeHandle area, ulong start, ulong end, int hasAnon, out DontNeedPlan plan);
    [DllImport(NativeKernel.Library)] internal static extern int fk_area_truncate_tail(int action, int privatePresent, int hostWindow);
}
#endif
