#if FIBER_NATIVE_KERNEL
using System.Runtime.InteropServices;
using Fiberish.Core;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.VFS;

internal sealed class NativeSuperBlock : SafeHandleZeroOrMinusOneIsInvalid
{
    private readonly Dictionary<Inode, ulong> _roots = new(ReferenceEqualityComparer.Instance);
    private ulong _next;
    internal NativeSuperBlock() : base(true) => SetHandle(fk_superblock_new());
    internal int RefCount { get => fk_superblock_refs(this); set => fk_superblock_set_refs(this, value); }
    internal bool Get()
    {
        if (fk_superblock_ref(this, 1) < 0) throw new InvalidOperationException("Cannot retain a retired superblock.");
        return true;
    }
    internal bool Put() => fk_superblock_ref(this, -1) == 1;
    // Caller holds the superblock gate; roots retain managed driver objects.
    internal bool Track(Inode inode)
    {
        if (!_roots.TryGetValue(inode, out var id)) { id = ++_next; _roots.Add(inode, id); }
        return fk_superblock_inode(this, id, 1) != 0;
    }
    internal void Untrack(Inode inode)
    {
        if (!_roots.Remove(inode, out var id)) return;
        fk_superblock_inode(this, id, 0);
    }
    internal void Clear() { fk_superblock_clear(this); _roots.Clear(); }
    protected override bool ReleaseHandle() { fk_superblock_drop(handle); return true; }
    [DllImport(NativeKernel.Library)] private static extern nint fk_superblock_new();
    [DllImport(NativeKernel.Library)] private static extern void fk_superblock_drop(nint state);
    [DllImport(NativeKernel.Library)] private static extern int fk_superblock_refs(NativeSuperBlock state);
    [DllImport(NativeKernel.Library)] private static extern void fk_superblock_set_refs(NativeSuperBlock state, int value);
    [DllImport(NativeKernel.Library)] private static extern int fk_superblock_ref(NativeSuperBlock state, int delta);
    [DllImport(NativeKernel.Library)] private static extern int fk_superblock_inode(NativeSuperBlock state, ulong id, int add);
    [DllImport(NativeKernel.Library)] private static extern void fk_superblock_clear(NativeSuperBlock state);
}
#endif
