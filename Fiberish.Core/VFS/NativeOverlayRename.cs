using System.Runtime.InteropServices;
using Fiberish.Core;

namespace Fiberish.VFS;

internal static unsafe class NativeOverlayRename
{
    internal const int CopyOldParent = 2, CopyNewParent = 4, CopySource = 8, ParkTarget = 16;
    internal const int HideOld = 32, MakeOpaque = 64, RefreshDirs = 128, CrossParent = 256;

    internal static int CheckNames(ReadOnlySpan<byte> oldName, ReadOnlySpan<byte> newName,
        bool sameMount, bool sameParent)
    {
        fixed (byte* oldPtr = oldName)
        fixed (byte* newPtr = newName)
            return fk_overlay_rename_names(oldPtr, (nuint)oldName.Length, newPtr, (nuint)newName.Length,
                sameMount ? 1 : 0, sameParent ? 1 : 0);
    }

    internal static int Plan(OverlayInode oldParent, OverlayInode newParent, OverlayInode source,
        OverlayInode? target, Inode? upperTarget, Inode? lowerTarget, bool sameParent, bool descendant)
    {
        var directory = target?.Type == InodeType.Directory;
        var codec = ((OverlaySuperBlock)oldParent.SuperBlock).WhiteoutCodec;
        var facts = (source.Type == InodeType.Directory ? 1 : 0)
                    | (source.UpperInode != null ? 2 : 0)
                    | (source.LowerInode != null ? 4 : 0)
                    | (target != null ? 8 : 0)
                    | (directory ? 16 : 0)
                    | (directory && target!.GetEntries().Any(e => !e.Name.IsDotOrDotDot) ? 32 : 0)
                    | (lowerTarget?.Type == InodeType.Directory ? 64 : 0)
                    | (upperTarget?.Type == InodeType.Directory ? 128 : 0)
                    | (codec.IsWhiteoutInode(upperTarget) ? 256 : 0)
                    | (target != null && SameBacking(source.UpperInode ?? source.LowerInode,
                        target.UpperInode ?? target.LowerInode) ? 512 : 0)
                    | (oldParent.UpperInode != null ? 1024 : 0)
                    | (newParent.UpperInode != null ? 2048 : 0)
                    | (sameParent ? 4096 : 0)
                    | (descendant ? 8192 : 0);
        return fk_overlay_rename_plan(facts);
    }

    internal static bool SameBacking(Inode? first, Inode? second) =>
        ReferenceEquals(first, second) || (first != null && second != null &&
            ReferenceEquals(first.SuperBlock, second.SuperBlock) && first.Ino == second.Ino && first.Type == second.Type);

    internal static int Validate(int plan, bool oldParent, bool newParent, bool source, bool target) =>
        fk_overlay_rename_validate(plan, oldParent ? 1 : 0, newParent ? 1 : 0, source ? 1 : 0, target ? 1 : 0);

    [DllImport(NativeKernel.Library, EntryPoint = "fk_overlay_rename_publish")]
    internal static extern int Publish(int plan, int result);
    [DllImport(NativeKernel.Library)] private static extern int fk_overlay_rename_names(
        byte* oldName, nuint oldLength, byte* newName, nuint newLength, int sameMount, int sameParent);
    [DllImport(NativeKernel.Library)] private static extern int fk_overlay_rename_plan(int facts);
    [DllImport(NativeKernel.Library)] private static extern int fk_overlay_rename_validate(
        int plan, int oldParent, int newParent, int source, int target);
}
