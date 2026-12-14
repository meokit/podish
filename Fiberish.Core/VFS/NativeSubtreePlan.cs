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
    [DllImport(NativeKernel.Library)] private static extern int fk_subtree_discover(NativeSubtreePlan plan, long id);
    [DllImport(NativeKernel.Library)] private static extern long fk_subtree_next(NativeSubtreePlan plan);
    [DllImport(NativeKernel.Library)] private static extern int fk_subtree_recheck(NativeSubtreePlan plan,
        long id, int blocked, long child, int mounted);
    private readonly Dictionary<long, Dentry> _roots = [];
    internal Dentry Root(long id) => _roots[id];
    private void Discover(Dentry node)
    {
        if (fk_subtree_discover(this, node.Id) != 0) _roots.Add(node.Id, node);
    }
    internal Step[] Build(Dentry root)
    {
        Discover(root);
        long id;
        while ((id = fk_subtree_next(this)) != 0)
        {
            var current = _roots[id];
            Node(current);
            if (current.IsMounted || ReferenceEquals(current, current.SuperBlock.Root)) continue;
            foreach (var child in current.Children.Values)
            {
                Edge(current, child);
                Discover(child);
            }
        }
        return Snapshot(root);
    }
    internal bool CanDetach(Step step, Dentry current)
    {
        if (fk_subtree_recheck(this, step.Id, step.Protected, 0, current.IsMounted ? 1 : 0) == 0) return false;
        foreach (var child in current.Children.Values)
            if (fk_subtree_recheck(this, step.Id, 0, child.Id, child.IsMounted ? 1 : 0) == 0) return false;
        return current.IsReclaimable(ReferenceEquals(current, current.SuperBlock.Root));
    }
    private void Node(Dentry dentry) => fk_subtree_plan_node(this, dentry.Id, dentry.IsMounted ? 1 : 0,
        ReferenceEquals(dentry, dentry.SuperBlock.Root) ? 1 : 0);
    private void Edge(Dentry parent, Dentry child) => fk_subtree_plan_edge(this, parent.Id, child.Id);
    private unsafe Step[] Snapshot(Dentry root)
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
