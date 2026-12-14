#if FIBER_NATIVE_KERNEL
using Fiberish.Auth.Permission;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.VFS;
using Effect = Fiberish.Syscalls.NativePathParts.Action;
using Entry = Fiberish.Syscalls.NativePathParts.Entry;

namespace Fiberish.Syscalls;

public partial class PathWalker
{
    private bool LinkPathWalk(ref NameDataState nd) =>
        RunWalk(ref nd, nd.PathBytes.AsSpan(0, nd.PathLength), Entry.Walk);

    private bool WalkComponent(ref NameDataState nd, ReadOnlySpan<byte> name, bool isLast) =>
        RunWalk(ref nd, name, isLast ? Entry.LastComponent : Entry.MiddleComponent);

    private bool HandleDotDot(ref NameDataState nd) => RunWalk(ref nd, default, Entry.DotDot);

    private bool FollowSymlink(ref NameDataState nd, Dentry symlink, Mount? currentMount, FiberTask? task = null,
        bool forceFollowFinal = false) =>
        RunWalk(ref nd, default, forceFollowFinal ? Entry.ForceLink : Entry.Link, symlink, currentMount, task);

    private int ParentFacts(Dentry? node, Mount? mount)
    {
        return NativeMountPolicy.ParentFacts(node, mount, _sm.ProcessRoot);
    }

    private bool RunWalk(ref NameDataState nd, ReadOnlySpan<byte> bytes, Entry entry,
        Dentry? next = null, Mount? mount = null, FiberTask? linkTask = null)
    {
        using var walk = new NativePathParts(bytes, in nd, entry);
        var originalDepth = nd.Depth;
        PathLocation? rollback = null;
        Mount? child = null;
        FsName resolvedName = default;
        var reply = int.MaxValue;
        var success = false;
        try
        {
            while (true)
            {
                var effect = walk.Next(reply, out var part);
                if ((int)effect < 0) return nd.SetError((int)effect);
                if (entry == Entry.Walk) nd.PathPosition = checked((int)part.Position);
                nd.Depth = originalDepth + part.Depth;
                nd.TotalLinkCount = part.Links;
                if (part.Depth == 0) rollback = null;
                var current = nd.Dentry;
                var task = _sm.CurrentTask;
                reply = 0;
                switch (effect)
                {
                    case Effect.Done:
                        success = true;
                        return true;
                    case Effect.Dot:
                        nd.LastType = LastType.Dot;
                        break;
                    case Effect.BeginUp:
                        if (current == null || nd.Mount == null) return nd.SetError(-(int)Errno.ENOENT);
#if FIBER_AARCH64_SMP
                        if (nd.CachedOnly && !IsStableCachedPathInode(current.Inode)) return nd.DeferToOwner();
#endif
                        if (current.Inode is FuseInode up && task != null && !up.Allows(task))
                            return nd.SetError(-(int)Errno.EACCES);
                        next = current;
                        mount = nd.Mount;
                        reply = ParentFacts(next, mount);
                        break;
                    case Effect.CrossUp:
                        next = mount!.MountPoint;
                        mount = mount.Parent;
                        reply = ParentFacts(next, mount);
                        break;
                    case Effect.Stay:
                        nd.Path = new PathLocation(next, mount);
                        nd.LastType = LastType.DotDot;
                        break;
                    case Effect.Parent:
                        if (next?.Parent != null) nd.Path = new PathLocation(next.Parent, mount);
                        nd.LastType = LastType.DotDot;
                        break;
                    case Effect.Refresh:
                    case Effect.RefreshFinal:
                        if (!EnsureFuseInodeReady(ref nd, current?.Inode)) return false;
                        break;
                    case Effect.Directory:
                        if (current?.Inode == null || nd.Mount == null) return nd.SetError(-(int)Errno.ENOENT);
#if FIBER_AARCH64_SMP
                        if (nd.CachedOnly && !IsStableCachedPathInode(current.Inode)) return nd.DeferToOwner();
#endif
                        reply = current.Inode.Type == InodeType.Directory ? 1 : 0;
                        break;
                    case Effect.Search:
                        if (task != null)
                        {
                            var inode = current!.Inode!;
                            if (inode is FuseInode fuse && !fuse.Allows(task)) return nd.SetError(-(int)Errno.EACCES);
                            if (inode is HostInode host)
                                host.RefreshProjectedMetadata(task.Process.EUID, task.Process.EGID);
                            reply = DacPolicy.CheckPathAccess(task.Process, inode, AccessMode.MayExec, true);
                        }
                        break;
                    case Effect.SaveName:
                        nd.LastName = FsName.FromBytes(part.Name);
                        nd.LastType = LastType.Normal;
                        break;
                    case Effect.Missing:
                        nd.LastName = FsName.FromBytes(part.Name);
                        nd.LastType = LastType.Normal;
                        nd.MissingFinal = true;
                        break;
                    case Effect.Cached:
                        mount = nd.Mount;
                        if (current!.TryGetCachedChild(part.Name, out next)) reply = 1;
#if FIBER_AARCH64_SMP
                        if (nd.CachedOnly)
                        {
                            if (reply == 0) return nd.DeferToOwner();
                            reply = 2;
                        }
#endif
                        if (next != null) resolvedName = next.Name;
                        break;
                    case Effect.Revalidate:
                        var valid = task != null && current!.Inode is IContextualDirectoryInode directory
                            ? directory.RevalidateCachedChild(task, current, part.Name, next!)
                            : current!.Inode!.RevalidateCachedChild(current, part.Name, next!);
                        reply = valid ? 1 : 0;
                        break;
                    case Effect.Evict:
                        current!.TryUncacheChild(part.Name, "PathWalker.WalkComponent.revalidate-fail", out _);
                        break;
                    case Effect.Lookup:
                        next = task != null && current!.Inode is IContextualDirectoryInode lookup
                            ? lookup.Lookup(task, part.Name)
                            : current!.Inode!.Lookup(part.Name);
                        if (next == null) reply = current.Inode!.ConsumeLookupFailureError();
                        else resolvedName = next.Name;
                        break;
                    case Effect.Cache:
                        current!.CacheChild(next!, "PathWalker.WalkComponent.lookup-cache");
                        break;
                    case Effect.Mount:
                        child = _sm.FindMount(mount!, next!);
                        reply = child != null ? 1 : 0;
                        break;
                    case Effect.CrossDown:
                        mount = child;
                        next = child!.Root;
                        break;
                    case Effect.Inspect:
#if FIBER_AARCH64_SMP
                        if (nd.CachedOnly && !IsStableCachedPathInode(next!.Inode)) return nd.DeferToOwner();
#endif
                        if (next!.Inode is FuseInode target && task != null)
                        {
                            if (!target.Allows(task)) return nd.SetError(-(int)Errno.EACCES);
                            if (target.NodeId == 1 && FuseQueryScope.Current != null)
                            {
                                var rc = target.RefreshPath(task);
                                if (rc != 0) return nd.SetError(rc);
                            }
                        }
                        if (next.Inode?.Type == InodeType.Symlink)
                            reply = next.Inode is IMagicSymlinkInode ? 2 : 1;
                        break;
                    case Effect.AcceptLast:
#if FIBER_AARCH64_SMP
                        if (!nd.CachedOnly)
#endif
                            nd.LastName = resolvedName.Equals(part.Name) ? resolvedName : FsName.FromBytes(part.Name);
                        nd.LastType = LastType.Normal;
                        goto case Effect.Accept;
                    case Effect.Accept:
                        nd.Path = new PathLocation(next, mount);
                        break;
                    case Effect.Magic:
                        var magic = (IMagicSymlinkInode)next!.Inode!;
                        if ((task != null && magic is IContextualMagicSymlinkInode contextual &&
                             contextual.TryResolveLink(task, out var location)) || magic.TryResolveLink(out location))
                        {
                            nd.Path = location;
                            reply = 1;
                        }
                        break;
                    case Effect.ReadLink:
                        var reader = part.Depth == 0 && entry is Entry.Link or Entry.ForceLink ? linkTask : task;
                        byte[]? data = null;
                        if (reader != null && next!.Inode is IContextualSymlinkInode link)
                            data = link.Readlink(reader);
                        else
                        {
                            var rc = next!.Inode?.Readlink(out data) ?? -(int)Errno.ENOENT;
                            if (rc < 0) return nd.SetError(rc);
                        }
                        var absolute = walk.Push(data);
                        if (absolute < 0) return nd.SetError(absolute);
                        rollback ??= nd.Path;
                        nd.Path = absolute != 0 ? _sm.ProcessRoot : new PathLocation(next.Parent ?? current, mount ?? nd.Mount);
                        break;
                    case Effect.Finish:
#if FIBER_AARCH64_SMP
                        if (nd.CachedOnly && !IsStableCachedPathInode(current?.Inode)) return nd.DeferToOwner();
#endif
                        break;
                    case Effect.CheckFinal:
                        reply = current?.Inode?.Type == InodeType.Directory ? 1 : 0;
                        break;
                    default:
                        throw new InvalidOperationException("Unknown native path action.");
                }
            }
        }
        finally
        {
            if (!success && rollback.HasValue) nd.Path = rollback.Value;
            nd.Depth = originalDepth;
        }
    }
}
#endif
