using Fiberish.VFS;
using Fiberish.Syscalls;
using Xunit;

namespace Fiberish.Tests.VFS;

public class MountNamespaceIndexTests
{
    [Fact]
    public void RegistrationUsesObjectIdentityAndPreservesOrderAcrossRemoval()
    {
        var runtime = new TestRuntimeFactory();
        using var engine = runtime.CreateEngine();
        var sm = new SyscallManager(engine, runtime.CreateAddressSpace(), 0);
        var fs = FileSystemRegistry.Get("tmpfs")!;
        var sb = fs.CreateAnonymousFileSystem().ReadSuper(fs, 0, "mount-index", null);
        var point = new Dentry(FsName.FromString("same"), null, sb.Root, sb);
        var otherPoint = new Dentry(FsName.FromString("other"), null, sb.Root, sb);
        var root = new Mount(sb, sb.Root);
        var child = new Mount(sb, sb.Root);
        var duplicate = new Mount(sb, sb.Root);
        var other = new Mount(sb, sb.Root);
        duplicate.Get();
        var ns = new MountNamespace();
        ns.RegisterMount(root, null, sb.Root);
        ns.RegisterMount(child, root, point);
        Assert.Throws<InvalidOperationException>(() => ns.RegisterMount(duplicate, root, point));
        Assert.Same(child, ns.FindMount(root, point));
        var sameName = new Dentry(point.Name, null, sb.Root, sb);
        Assert.Null(ns.FindMount(root, sameName));
        Assert.Null(ns.FindMount(root, otherPoint));
        ns.RegisterMount(other, root, otherPoint);
        Assert.Equal(new[] { root, child, other }, ns.Mounts);
        ns.UnregisterMount(child);
        Assert.Null(ns.FindMount(root, point));
        Assert.Equal(new[] { root, other }, ns.Mounts);
        ns.RegisterMount(duplicate, root, point);
        Assert.Equal(new[] { root, other, duplicate }, ns.Mounts);
        Assert.Same(duplicate, ns.FindMount(root, point));
        ns.Put();
        duplicate.Put();
        sm.Close();
    }
}
