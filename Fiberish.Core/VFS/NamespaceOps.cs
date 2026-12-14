namespace Fiberish.VFS;

public enum NamespaceLinkDeltaKind
{
    LinkAdded,
    DirectoryCreated,
    EntryRemoved,
    DirectoryRemoved,
    DirectoryMovedAcrossParents,
    RenameOverwrite
}

/// <summary>
///     Centralized namespace link-count transitions.
///     Filesystems should route link/unlink/rmdir/rename-overwrite through this helper
///     so link semantics stay consistent across implementations.
/// </summary>
public static class NamespaceOps
{
    public static void ApplyLinkDelta(
        NamespaceLinkDeltaKind kind,
        string reason,
        Inode? inode = null,
        Inode? parentDirectory = null,
        Inode? secondaryInode = null)
    {
        var plan = NativeMountPolicy.LinkPlan(kind, inode, parentDirectory, secondaryInode);
        switch (plan)
        {
            case 0: return;
            case -1:
                VfsDebugTrace.FailInvariant($"NamespaceOps.{kind} missing inode(s) reason={reason}");
                return;
            case -2:
                VfsDebugTrace.FailInvariant($"NamespaceOps.ApplyLinkDelta unknown kind={kind} reason={reason}");
                return;
            case 1: inode!.IncLink(reason); return;
            case 2:
                inode!.SetInitialLinkCount(2, $"{reason}.child-init");
                parentDirectory!.IncLink($"{reason}.parent-inc");
                return;
            case 3: inode!.DecLink(reason); return;
            case 4:
                parentDirectory!.DecLink($"{reason}.parent-dec");
                inode!.DecLink($"{reason}.child-dec-parent");
                inode.DecLink($"{reason}.child-dec-dot");
                return;
            case 5:
                parentDirectory!.DecLink($"{reason}.old-parent-dec");
                secondaryInode!.IncLink($"{reason}.new-parent-inc");
                return;
            case 6: secondaryInode!.DecLink(reason); return;
            default: throw new InvalidOperationException("Unknown native namespace link plan");
        }
    }

    public static void OnLinkAdded(Inode inode, string reason)
    {
        ApplyLinkDelta(NamespaceLinkDeltaKind.LinkAdded, reason, inode);
    }

    public static void OnDirectoryCreated(Inode parentDirectory, Inode childDirectory, string reason)
    {
        ApplyLinkDelta(
            NamespaceLinkDeltaKind.DirectoryCreated,
            reason,
            childDirectory,
            parentDirectory);
    }

    public static void OnEntryRemoved(Inode? inode, string reason)
    {
        ApplyLinkDelta(NamespaceLinkDeltaKind.EntryRemoved, reason, inode);
    }

    public static void OnDirectoryRemoved(Inode parentDirectory, Inode removedDirectory, string reason)
    {
        ApplyLinkDelta(
            NamespaceLinkDeltaKind.DirectoryRemoved,
            reason,
            removedDirectory,
            parentDirectory);
    }

    public static void OnDirectoryMovedAcrossParents(Inode oldParentDirectory, Inode newParentDirectory, string reason)
    {
        ApplyLinkDelta(
            NamespaceLinkDeltaKind.DirectoryMovedAcrossParents,
            reason,
            parentDirectory: oldParentDirectory,
            secondaryInode: newParentDirectory);
    }

    public static void OnRenameOverwrite(Inode? sourceInode, Inode? replacedInode, string reason)
    {
        ApplyLinkDelta(
            NamespaceLinkDeltaKind.RenameOverwrite,
            reason,
            sourceInode,
            secondaryInode: replacedInode);
    }
}