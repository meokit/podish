using Fiberish.VFS;
using Fiberish.Syscalls;
using Xunit;

namespace Fiberish.Tests.VFS;

public class MountNamespaceIndexTests
{
#if FIBER_NATIVE_KERNEL
    [Fact]
    public void DetachedMountStaysAliveUntilFileAndMappingDescriptionsClose()
    {
        var runtime = new TestRuntimeFactory();
        using var engine = runtime.CreateEngine();
        var sm = new SyscallManager(engine, runtime.CreateAddressSpace(), 0);
        var fs = FileSystemRegistry.Get("tmpfs")!;
        var sb = fs.CreateAnonymousFileSystem().ReadSuper(fs, 0, "mount-file-hold", null);
        var mount = new Mount(sb, sb.Root);
        var ns = new MountNamespace();
        ns.RegisterMount(mount, null, sb.Root);
        var file = new LinuxFile(sb.Root, FileFlags.O_RDONLY, mount);
        var mapping = new LinuxFile(new PathLocation(sb.Root, mount), FileFlags.O_RDONLY,
            LinuxFile.ReferenceKind.MmapHold, sb.Root.Inode, file);
        Assert.Equal(3, mount.RefCount);
        ns.UnregisterMount(mount);
        Assert.Equal(2, mount.RefCount);
        file.Close();
        Assert.Equal(2, mount.RefCount); // mapping also retains the original description
        Assert.NotNull(mapping.OpenedInode);
        mapping.Close();
        Assert.Equal(0, mount.RefCount);
        Assert.Throws<InvalidOperationException>(mount.Get);
        ns.Put();
        sm.Close();
    }

    [Fact]
    public void FailedFileOpenReleasesMountHold()
    {
        var runtime = new TestRuntimeFactory();
        using var engine = runtime.CreateEngine();
        var sm = new SyscallManager(engine, runtime.CreateAddressSpace(), 0);
        var fs = FileSystemRegistry.Get("tmpfs")!;
        var sb = fs.CreateAnonymousFileSystem().ReadSuper(fs, 0, "mount-failed-open", null);
        var mount = new Mount(sb, sb.Root);
        mount.Get();
        var dentry = new Dentry("bad", new FailingOpenInode { SuperBlock = sb }, sb.Root, sb);
        Assert.Throws<InvalidOperationException>(() => new LinuxFile(dentry, FileFlags.O_RDONLY, mount));
        Assert.Equal(1, mount.RefCount);
        mount.Put();
        sm.Close();
    }

    [Fact]
    public void UnpublishedMountSurvivesTemporaryFilesUntilCreatorReleasesIt()
    {
        var runtime = new TestRuntimeFactory();
        using var engine = runtime.CreateEngine();
        var sm = new SyscallManager(engine, runtime.CreateAddressSpace(), 0);
        var fs = FileSystemRegistry.Get("tmpfs")!;
        var sb = fs.CreateAnonymousFileSystem().ReadSuper(fs, 0, "implicit-mount", null);
        var mount = new Mount(sb, sb.Root);
        using (var file = new LinuxFile(sb.Root, FileFlags.O_RDONLY, mount))
            Assert.Equal(1, mount.RefCount);
        Assert.Equal(0, mount.RefCount);
        using (var second = new LinuxFile(sb.Root, FileFlags.O_RDONLY, mount))
            Assert.Same(mount, second.Mount);
        mount.Put();
        Assert.Throws<InvalidOperationException>(mount.Get);
        sm.Close();
    }

    private sealed class FailingOpenInode : Inode
    {
        public override void Open(LinuxFile file) => throw new InvalidOperationException("open failure");
    }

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
