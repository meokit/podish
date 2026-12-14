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
    [StructLayout(LayoutKind.Sequential)]
    internal struct UnmapPlan
    {
        internal ulong Start, End, First, After;
        internal int ExcludeCow;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct UnmapRange { internal ulong Start, Length; }
    internal static unsafe void AddUnshadowedRanges(in UnmapPlan plan, List<uint> indices, List<VMAManager.NativeRange> output)
    {
        var input = indices.ToArray();
        var native = new UnmapRange[checked(input.Length + 1)];
        nuint count;
        fixed (uint* pages = input)
        fixed (UnmapRange* ranges = native)
            count = fk_unmap_backing_exclude(in plan, pages, (nuint)input.Length, ranges, (nuint)native.Length);
        for (var i = 0; i < checked((int)count); i++) output.Add(new(native[i].Start, native[i].Length));
    }
    [DllImport(NativeKernel.Library)] internal static extern int fk_area_dontneed(NativeRangeHandle area, ulong start, ulong end, int hasAnon, out DontNeedPlan plan);
    [DllImport(NativeKernel.Library)] internal static extern int fk_area_truncate_tail(int action, int privatePresent, int hostWindow);
    [DllImport(NativeKernel.Library)] internal static extern int fk_area_unmap_backing(NativeRangeHandle area, long start, long length, int evenCows, int hasAnon, out UnmapPlan plan);
    [DllImport(NativeKernel.Library)] private static extern unsafe nuint fk_unmap_backing_exclude(in UnmapPlan plan, uint* indices, nuint count, UnmapRange* output, nuint capacity);
}
#endif
