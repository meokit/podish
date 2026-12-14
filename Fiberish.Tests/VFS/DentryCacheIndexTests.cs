using Fiberish.Syscalls;
using Fiberish.VFS;
using Xunit;

namespace Fiberish.Tests.VFS;

public class DentryCacheIndexTests
{
    [Fact]
    public void CacheKeepsByteNamesAndInvalidatesReplacedAndRemovedEntries()
    {
        var runtime = new TestRuntimeFactory();
        using var engine = runtime.CreateEngine();
        var sm = new SyscallManager(engine, runtime.CreateAddressSpace(), 0);
        var fs = FileSystemRegistry.Get("tmpfs")!;
        var sb = fs.CreateAnonymousFileSystem().ReadSuper(fs, 0, "dcache-index", null);
        var parent = sb.Root;
        var name = FsName.FromBytes(new byte[] { 0xff, (byte)'a' });
        var first = new Dentry(name, null, parent, sb);
        var replacement = new Dentry(name, null, parent, sb);
        var other = new Dentry(FsName.FromString("other"), null, parent, sb);
        Assert.False(parent.TryGetCachedChild(name, out _));
        parent.CacheChild(first, "test");
        Assert.True(parent.TryGetCachedChild(new byte[] { 0xff, (byte)'a' }, out var found));
        Assert.Same(first, found);
        parent.CacheChild(replacement, "test");
        Assert.False(first.IsHashed);
        Assert.True(replacement.IsHashed);
        Assert.True(parent.TryGetCachedChild(name, out found));
        Assert.Same(replacement, found);
        parent.CacheChild(other, "test");
        Assert.Equal(2, parent.Children.Count);
        Assert.Equal(1, parent.PruneCachedChildren(child => ReferenceEquals(child, other), "test"));
        Assert.False(other.IsHashed);
        Assert.True(parent.TryUncacheChild(name, "test", out var removed));
        Assert.Same(replacement, removed);
        Assert.False(replacement.IsHashed);
        Assert.False(parent.TryGetCachedChild(name, out _));
        Assert.Empty(parent.Children);
        sm.Close();
    }

#if FIBER_NATIVE_KERNEL
    [Fact]
    public void RenameExcludesMountOnBothNamesAndRollsBackAfterConflict()
    {
        var runtime = new TestRuntimeFactory();
        using var engine = runtime.CreateEngine();
        var sm = new SyscallManager(engine, runtime.CreateAddressSpace(), 0);
        var fs = FileSystemRegistry.Get("tmpfs")!;
        var sb = fs.CreateAnonymousFileSystem().ReadSuper(fs, 0, "rename-reservation", null);
        var source = new Dentry("source", null, sb.Root, sb);
        var target = new Dentry("target", null, sb.Root, sb);
        sb.Root.CacheChild(source, "test");
        sb.Root.CacheChild(target, "test");
        var mount = new Mount(sb, sb.Root);
        mount.Get();
        var ns = new MountNamespace();
        using (var reservation = source.TryReserveRename(target))
        {
            Assert.NotNull(reservation);
            Assert.Null(target.TryReserveRename(source));
            Assert.False(ns.TryRegisterMount(mount, null, source));
            Assert.False(ns.TryRegisterMount(mount, null, target));
            Assert.False(mount.IsAttached);
        }
        Assert.True(ns.TryRegisterMount(mount, null, target));
        Assert.Null(source.TryReserveRename(target));
        Assert.False(source.IsRenaming);
        ns.UnregisterMount(mount);
        Assert.True(ns.TryRegisterMount(mount, null, source));
        ns.Put();
        mount.Put();
        sm.Close();
    }

    [Fact]
    public void MountAttachRacingCacheRemovalOrReplacementKeepsPinHashedAndIndexed()
    {
        var runtime = new TestRuntimeFactory();
        using var engine = runtime.CreateEngine();
        var sm = new SyscallManager(engine, runtime.CreateAddressSpace(), 0);
        var fs = FileSystemRegistry.Get("tmpfs")!;
        var sb = fs.CreateAnonymousFileSystem().ReadSuper(fs, 0, "dcache-mount-race", null);
        var parent = sb.Root;
        for (var i = 0; i < 100; i++)
        {
            var name = FsName.FromString("point-" + i);
            var point = new Dentry(name, null, parent, sb);
            var replacement = new Dentry(name, null, parent, sb);
            parent.CacheChild(point, "test");
            var mount = new Mount(sb, sb.Root);
            Parallel.Invoke(
                () => mount.Attach(point, null),
                () =>
                {
                    try
                    {
                        if ((i & 1) == 0) parent.TryUncacheChild(name, "test", out _);
                        else parent.CacheChild(replacement, "test");
                    }
                    catch (InvalidOperationException)
                    {
                        // Strict invariant mode rejects a mounted cache mutation.
                    }
                });
            Assert.True(point.IsMounted);
            Assert.True(point.IsHashed);
            Assert.True(parent.TryGetCachedChild(name, out var indexed));
            Assert.Same(point, indexed);
            mount.Detach();
            mount.Put();
            Assert.False(point.IsMounted);
            Assert.True(parent.TryUncacheChild(name, "test", out _));
        }
        sm.Close();
    }

    [Fact]
    public void NativeCacheMatchesManagedEnumerationAndSerializesConcurrentChanges()
    {
        var runtime = new TestRuntimeFactory();
        using var engine = runtime.CreateEngine();
        var sm = new SyscallManager(engine, runtime.CreateAddressSpace(), 0);
        var fs = FileSystemRegistry.Get("tmpfs")!;
        var sb = fs.CreateAnonymousFileSystem().ReadSuper(fs, 0, "dcache-order", null);
        var parent = sb.Root;
        var managed = new FsNameMap<Dentry>();
        var children = Enumerable.Range(0, 16).Select(i =>
            new Dentry(FsName.FromString("item-" + i), null, parent, sb)).ToArray();
        foreach (var child in children) { managed.Set(child.Name, child); parent.Children.Set(child.Name, child); }
        foreach (var child in children.Where((_, i) => i % 3 == 0))
        { managed.Remove(child.Name); parent.Children.Remove(child.Name); }
        foreach (var child in children.Where((_, i) => i % 3 == 0))
        { managed.Set(child.Name, child); parent.Children.Set(child.Name, child); }
        Assert.Equal(managed.Select(pair => pair.Key), parent.Children.Select(pair => pair.Key));
        parent.Children.Clear();
        Parallel.For(0, 4, worker =>
        {
            for (var i = 0; i < 500; i++)
            {
                var key = FsName.FromString(worker + "-" + i);
                parent.Children.Set(key, children[worker]);
                Assert.True(parent.Children.TryGetValue(key, out var value));
                Assert.Same(children[worker], value);
                Assert.True(parent.Children.Remove(key));
            }
        });
        Assert.Empty(parent.Children);
        sm.Close();
    }
#endif
}
