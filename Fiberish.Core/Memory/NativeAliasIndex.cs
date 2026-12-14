#if FIBER_NATIVE_KERNEL
using System.Runtime.InteropServices;
using Fiberish.Core;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.Memory;

internal sealed class NativeAliasIndex : SafeHandleZeroOrMinusOneIsInvalid
{
    internal NativeAliasIndex() : base(true) => SetHandle(fk_alias_index_new());
    internal bool Put(ulong mm, ulong vma, int value, bool replace) => fk_alias_index_put(this, mm, vma, value, replace ? 1 : 0) != 0;
    internal bool Get(ulong mm, ulong vma, out int value) => fk_alias_index_get(this, mm, vma, out value) != 0;
    internal bool Remove(ulong mm, ulong vma, out int value) => fk_alias_index_remove(this, mm, vma, out value) != 0;
    protected override bool ReleaseHandle() { fk_alias_index_drop(handle); return true; }
    [DllImport(NativeKernel.Library)] private static extern nint fk_alias_index_new();
    [DllImport(NativeKernel.Library)] private static extern void fk_alias_index_drop(nint index);
    [DllImport(NativeKernel.Library)] private static extern int fk_alias_index_put(NativeAliasIndex index, ulong mm, ulong vma, int value, int replace);
    [DllImport(NativeKernel.Library)] private static extern int fk_alias_index_get(NativeAliasIndex index, ulong mm, ulong vma, out int value);
    [DllImport(NativeKernel.Library)] private static extern int fk_alias_index_remove(NativeAliasIndex index, ulong mm, ulong vma, out int value);
}
#endif
