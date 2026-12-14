using Fiberish.VFS;
using Fiberish.Syscalls;
using Xunit;

namespace Fiberish.Tests.VFS;

public class MountNamespaceIndexTests
{
#if FIBER_NATIVE_KERNEL
    [Fact]
    public void ConcurrentFinalNamespaceReleaseRejectsFurtherReferences()
    {
        var ns = new MountNamespace();
        for (var i = 0; i < 15; i++) ns.Get();
        Parallel.For(0, 16, _ => ns.Put());
        Assert.Equal(0, ns.RefCount);
        Assert.Throws<InvalidOperationException>(ns.Get);
        Assert.Throws<InvalidOperationException>(ns.Put);
        Assert.Empty(ns.Mounts);
    }

    [Fact]
    public void ConcurrentAttachReservesOneMountAndBalancesPins()
    {
        var runtime = new TestRuntimeFactory();
        using var engine = runtime.CreateEngine();
        var sm = new SyscallManager(engine, runtime.CreateAddressSpace(), 0);
        var fs = FileSystemRegistry.Get("tmpfs")!;
        var sb = fs.CreateAnonymousFileSystem().ReadSuper(fs, 0, "mount-reservation", null);
        var first = new Dentry(FsName.FromString("first"), null, sb.Root, sb);
        var second = new Dentry(FsName.FromString("second"), null, sb.Root, sb);
        var mount = new Mount(sb, sb.Root);
        mount.Get();
        var attached = new bool[2];
        Parallel.Invoke(() => attached[0] = mount.TryAttach(first, null),
            () => attached[1] = mount.TryAttach(second, null));
        Assert.Single(attached.Where(value => value));
        Assert.True(mount.IsAttached);
        Assert.True(attached[0] ? first.IsMounted : second.IsMounted);
        Assert.False(attached[0] ? second.IsMounted : first.IsMounted);
        mount.Detach();
        Assert.False(first.IsMounted);
        Assert.False(second.IsMounted);
        mount.Put();
        Assert.Equal(0, mount.RefCount);
        Assert.Throws<InvalidOperationException>(mount.Get);
        Assert.Throws<InvalidOperationException>(mount.Put);
        sm.Close();
    }
#endif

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
