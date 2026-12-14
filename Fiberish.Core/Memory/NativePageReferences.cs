#if FIBER_NATIVE_KERNEL
using System.Runtime.InteropServices;
using Fiberish.Core;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.Memory;

internal sealed class NativePageReferences : SafeHandleZeroOrMinusOneIsInvalid
{
    internal NativePageReferences() : base(true) => SetHandle(fk_page_refs_new());
    internal int Get(int kind) => fk_page_refs_get(this, (nuint)kind);
    internal void Set(int kind, int value) => fk_page_refs_set(this, (nuint)kind, value);
    internal int Add(int kind, int delta) => fk_page_refs_add(this, (nuint)kind, delta);
    internal bool Transferable => fk_page_refs_transferable(this) != 0;
    internal int Unbind() => fk_page_refs_unbind(this);
    internal bool Unpin(bool hasOwner) => fk_page_refs_unpin(this, hasOwner ? 1 : 0) != 0;
    internal bool Removable(bool hasOwner) => fk_page_refs_removable(this, hasOwner ? 1 : 0) != 0;
    protected override bool ReleaseHandle() { fk_page_refs_drop(handle); return true; }

    [DllImport(NativeKernel.Library)] private static extern nint fk_page_refs_new();
    [DllImport(NativeKernel.Library)] private static extern void fk_page_refs_drop(nint state);
    [DllImport(NativeKernel.Library)] private static extern int fk_page_refs_get(NativePageReferences state, nuint kind);
    [DllImport(NativeKernel.Library)] private static extern void fk_page_refs_set(NativePageReferences state, nuint kind, int value);
    [DllImport(NativeKernel.Library)] private static extern int fk_page_refs_add(NativePageReferences state, nuint kind, int delta);
    [DllImport(NativeKernel.Library)] private static extern int fk_page_refs_unpin(NativePageReferences state, int hasOwner);
    [DllImport(NativeKernel.Library)] private static extern int fk_page_refs_removable(NativePageReferences state, int hasOwner);
    [DllImport(NativeKernel.Library)] private static extern int fk_page_refs_transferable(NativePageReferences state);
    [DllImport(NativeKernel.Library)] private static extern int fk_page_refs_unbind(NativePageReferences state);
}
#endif
