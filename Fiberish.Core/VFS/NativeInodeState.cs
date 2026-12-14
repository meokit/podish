#if FIBER_NATIVE_KERNEL
using System.Runtime.InteropServices;
using Fiberish.Core;
using Fiberish.Memory;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.VFS;

internal sealed class NativeInodeState : SafeHandleZeroOrMinusOneIsInvalid
{
    internal NativeInodeState() : base(true) => SetHandle(fk_inode_new());
    protected override bool ReleaseHandle() { fk_inode_drop(handle); return true; }
    [DllImport(NativeKernel.Library)] internal static extern int fk_inode_mapping(NativeInodeState state, NativeVmaIndex index, int add);
    internal int Get(uint field) => fk_inode_get(this, field);
    internal int Writable(int delta) => fk_inode_writable(this, delta);
    internal bool AliasCleanupEligible => fk_inode_alias_cleanup_eligible(this) != 0;
    internal void SetRefs(int value) => fk_inode_set_refs(this, value);
    internal int Ref(InodeRefKind kind, int delta) => fk_inode_ref(this, (uint)kind, delta);
    internal int SetLinks(int value) => fk_inode_set_links(this, value);
    internal int Link(int defaultCount, int delta, out int initialized) => fk_inode_link(this, defaultCount, delta, out initialized);
    [DllImport(NativeKernel.Library)] private static extern int fk_inode_candidate(NativeInodeState state, int root);
    internal bool Candidate(bool root) => fk_inode_candidate(this, root ? 1 : 0) != 0;
    internal bool Evict() => fk_inode_evict(this) != 0;
    internal bool FinalizeDelete() => fk_inode_finalize(this) != 0;
    internal void FinalizeDone() => fk_inode_finalize_done(this);
    private const string Lib = NativeKernel.Library;
    [DllImport(Lib)] private static extern nint fk_inode_new();
    [DllImport(Lib)] private static extern void fk_inode_drop(nint state);
    [DllImport(Lib)] private static extern int fk_inode_get(NativeInodeState state, uint field);
    [DllImport(Lib)] private static extern int fk_inode_writable(NativeInodeState state, int delta);
    [DllImport(Lib)] private static extern int fk_inode_alias_cleanup_eligible(NativeInodeState state);
    [DllImport(Lib)] private static extern void fk_inode_set_refs(NativeInodeState state, int refs);
    [DllImport(Lib)] private static extern int fk_inode_ref(NativeInodeState state, uint kind, int delta);
    [DllImport(Lib)] private static extern int fk_inode_set_links(NativeInodeState state, int count);
    [DllImport(Lib)] private static extern int fk_inode_link(NativeInodeState state, int defaultCount, int delta, out int initialized);
    [DllImport(Lib)] private static extern int fk_inode_evict(NativeInodeState state);
    [DllImport(Lib)] private static extern int fk_inode_finalize(NativeInodeState state);
    [DllImport(Lib)] private static extern void fk_inode_finalize_done(NativeInodeState state);
}
#endif
