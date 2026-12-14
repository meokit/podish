#if FIBER_NATIVE_KERNEL
using System.Runtime.InteropServices;
using Fiberish.Core;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.VFS;

internal sealed class NativeSubtreePlan : SafeHandleZeroOrMinusOneIsInvalid
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct Step { internal long Id; internal int Protected, Reserved; }
    internal NativeSubtreePlan() : base(true) => SetHandle(fk_subtree_plan_new());
    internal void Node(Dentry dentry) => fk_subtree_plan_node(this, dentry.Id, dentry.IsMounted ? 1 : 0,
        ReferenceEquals(dentry, dentry.SuperBlock.Root) ? 1 : 0);
    internal void Edge(Dentry parent, Dentry child) => fk_subtree_plan_edge(this, parent.Id, child.Id);
    internal unsafe Step[] Snapshot(Dentry root)
    {
        var count = checked((int)fk_subtree_plan_snapshot(this, root.Id, null, 0));
        if (count == 0) return Array.Empty<Step>();
        var steps = new Step[count];
        fixed (Step* p = steps) fk_subtree_plan_snapshot(this, root.Id, p, (nuint)count);
        return steps;
    }
    protected override bool ReleaseHandle() { fk_subtree_plan_drop(handle); return true; }
    [DllImport(NativeKernel.Library)] private static extern nint fk_subtree_plan_new();
    [DllImport(NativeKernel.Library)] private static extern void fk_subtree_plan_drop(nint plan);
    [DllImport(NativeKernel.Library)] private static extern void fk_subtree_plan_node(NativeSubtreePlan plan, long id, int mounted, int root);
    [DllImport(NativeKernel.Library)] private static extern void fk_subtree_plan_edge(NativeSubtreePlan plan, long parent, long child);
    [DllImport(NativeKernel.Library)] private static extern unsafe nuint fk_subtree_plan_snapshot(NativeSubtreePlan plan, long root, Step* output, nuint capacity);
}
#endif
