#if FIBER_NATIVE_KERNEL
using System.Runtime.InteropServices;
using Fiberish.Core;
using Fiberish.Syscalls;
using Fiberish.Syscalls;

namespace Fiberish.VFS;

internal static class NativeMountPolicy
{
    private const string Lib = NativeKernel.Library;
    internal static int Attach(bool valid, bool root, bool attached, bool occupied, bool targetDir, bool sourceDir) =>
        fk_mount_attach_policy(valid ? 1 : 0, root ? 1 : 0, attached ? 1 : 0, occupied ? 1 : 0, targetDir ? 1 : 0, sourceDir ? 1 : 0);
    internal static int UnmountLocation(bool valid, bool atRoot, bool namespaceRoot) =>
        fk_mount_unmount_location(valid ? 1 : 0, atRoot ? 1 : 0, namespaceRoot ? 1 : 0);
    internal static int UnmountBusy(uint flags, bool active) => fk_mount_unmount_busy(flags, active ? 1 : 0);
    internal static uint UpdateFlags(uint current, uint set, uint clear) => fk_mount_flag_update(current, set, clear);
    internal static uint MapAttrs(ulong attrs) => fk_mount_map_attrs(attrs);
    internal static int OpenFlags(uint flags) => fk_mount_open_flags(flags);
    internal static int LegacyAction(uint flags) => fk_mount_legacy_action(flags);
    internal static uint OpenTreePlan(uint flags, bool nullPath) => fk_mount_open_tree_plan(flags, nullPath ? 1 : 0);
    internal static bool UseFd(uint flags, uint emptyFlag, bool nullPath) => fk_mount_use_fd(flags, emptyFlag, nullPath ? 1 : 0) != 0;
    internal static int ParentFacts(Dentry? node, Mount? mount, PathLocation root) =>
        fk_mount_parent_facts((ulong)(node?.Id ?? 0), (ulong)(mount?.Id ?? 0),
            (ulong)(root.Dentry?.Id ?? 0), (ulong)(root.Mount?.Id ?? 0),
            (ulong)(mount?.Root.Id ?? 0), (ulong)(mount?.Parent?.Id ?? 0));
    internal static int LinkPlan(NamespaceLinkDeltaKind kind, Inode? inode, Inode? parent, Inode? secondary) =>
        fk_namespace_link_plan((int)kind, inode != null ? 1 : 0, parent != null ? 1 : 0,
            secondary != null ? 1 : 0, ReferenceEquals(parent, secondary) ? 1 : 0,
            inode != null && ReferenceEquals(inode, secondary) ? 1 : 0);
    internal static int Fsconfig(bool created, uint command) => fk_mount_fsconfig(created ? 1 : 0, command);
    [DllImport(Lib)] private static extern int fk_mount_attach_policy(int valid, int root, int attached, int occupied, int targetDir, int sourceDir);
    [DllImport(Lib)] private static extern int fk_mount_unmount_location(int valid, int atRoot, int namespaceRoot);
    [DllImport(Lib)] private static extern int fk_mount_unmount_busy(uint flags, int active);
    [DllImport(Lib)] private static extern uint fk_mount_flag_update(uint current, uint set, uint clear);
    [DllImport(Lib)] private static extern uint fk_mount_map_attrs(ulong attrs);
    [DllImport(Lib)] private static extern int fk_mount_open_flags(uint flags);
    [DllImport(Lib)] private static extern int fk_mount_legacy_action(uint flags);
    [DllImport(Lib)] private static extern uint fk_mount_open_tree_plan(uint flags, int nullPath);
    [DllImport(Lib)] private static extern int fk_mount_use_fd(uint flags, uint emptyFlag, int nullPath);
    [DllImport(Lib)] private static extern int fk_mount_parent_facts(ulong node, ulong mount, ulong rootNode, ulong rootMount, ulong mountRoot, ulong parent);
    [DllImport(Lib)] private static extern int fk_namespace_link_plan(int kind, int inode, int parent, int secondary, int sameParents, int sameInodes);
    [DllImport(Lib)] private static extern int fk_mount_fsconfig(int created, uint command);
}
#endif
