#if FIBER_NATIVE_KERNEL
using System.Runtime.InteropServices;
using Fiberish.Core;

namespace Fiberish.Memory;

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativeSmallAliasIndex
{
    private fixed ulong _mm[4];
    private fixed ulong _vma[4];
    private uint _count;
    internal void Clear() => fk_alias_small_clear(ref this);
    internal void Add(ulong mm, ulong vma)
    {
        if (fk_alias_small_add(ref this, mm, vma) == 0) throw new InvalidOperationException("Small alias index overflow.");
    }
    internal int Find(ulong mm, ulong vma) => fk_alias_small_find(ref this, mm, vma);
    [DllImport(NativeKernel.Library)] private static extern void fk_alias_small_clear(ref NativeSmallAliasIndex index);
    [DllImport(NativeKernel.Library)] private static extern int fk_alias_small_add(ref NativeSmallAliasIndex index, ulong mm, ulong vma);
    [DllImport(NativeKernel.Library)] private static extern int fk_alias_small_find(ref NativeSmallAliasIndex index, ulong mm, ulong vma);
}
#endif
