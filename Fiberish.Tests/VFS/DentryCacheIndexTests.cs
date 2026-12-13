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
