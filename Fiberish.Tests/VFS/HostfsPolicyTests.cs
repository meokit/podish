using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.Syscalls;
using Fiberish.VFS;
using Xunit;

namespace Fiberish.Tests.VFS;

public class HostfsPolicyTests
{
    private readonly TestRuntimeFactory _runtime = new();

    [Fact(Timeout = 1000)]
    public void Hostfs_CustomSpecialNodePolicy_CanHideRegularFiles()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Directory.CreateDirectory(tempRoot);
        File.WriteAllText(Path.Combine(tempRoot, "a.txt"), "data");

        try
        {
            var fsType = new FileSystemType { Name = "hostfs" };
            var opts = new HostfsMountOptions { SpecialNodePolicy = new DirectoriesOnlySpecialNodePolicy() };
            var sb = new HostSuperBlock(fsType, tempRoot, opts);
            sb.Root = sb.GetDentry(tempRoot, FsName.Empty, null)!;
            var root = Assert.IsType<HostInode>(sb.Root.Inode);

            Assert.Null(root.Lookup("a.txt"));
            Assert.Equal(-(int)Errno.EOPNOTSUPP, root.ConsumeLookupFailureError("a.txt"));
            var names = root.GetEntries().Select(e => e.Name).ToHashSet();
            Assert.DoesNotContain("a.txt", names);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    [Fact(Timeout = 1000)]
    public void Hostfs_CustomMountBoundaryPolicy_CanBlockDescendants()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Directory.CreateDirectory(tempRoot);
        File.WriteAllText(Path.Combine(tempRoot, "a.txt"), "data");

        try
        {
            var fsType = new FileSystemType { Name = "hostfs" };
            var opts = new HostfsMountOptions { MountBoundaryPolicy = new RootOnlyMountBoundaryPolicy() };
            var sb = new HostSuperBlock(fsType, tempRoot, opts);
            sb.Root = sb.GetDentry(tempRoot, FsName.Empty, null)!;
            var root = Assert.IsType<HostInode>(sb.Root.Inode);

            Assert.Null(root.Lookup("a.txt"));
            Assert.Equal(-(int)Errno.EXDEV, root.ConsumeLookupFailureError("a.txt"));
            var names = root.GetEntries().Select(e => e.Name).ToHashSet();
            Assert.DoesNotContain("a.txt", names);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    [Fact(Timeout = 1000)]
    public void Hostfs_PathWalkCreate_PropagatesPolicyError()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Directory.CreateDirectory(tempRoot);
        File.WriteAllText(Path.Combine(tempRoot, "a.txt"), "data");

        try
        {
            using var engine = _runtime.CreateEngine();
            var vma = _runtime.CreateAddressSpace();
            var sm = new SyscallManager(engine, vma, 0);

            var fsType = new FileSystemType { Name = "hostfs" };
            var opts = new HostfsMountOptions { MountBoundaryPolicy = new RootOnlyMountBoundaryPolicy() };
            var sb = new HostSuperBlock(fsType, tempRoot, opts);
            sb.Root = sb.GetDentry(tempRoot, FsName.Empty, null)!;
            sb.Root.Parent = sb.Root;
            var mount = new Mount(sb, sb.Root) { Source = tempRoot, FsType = "hostfs", Options = "rw" };
            sm.InitializeRoot(sb.Root, mount);

            var nd = sm.PathWalkWithData("/a.txt", LookupFlags.Create | LookupFlags.FollowSymlink);
            Assert.True(nd.HasError);
            Assert.Equal(-(int)Errno.EXDEV, nd.ErrorCode);
            sm.Close();
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public void Hostfs_ListingRechecksVisibilityForPreviouslyObservedFiles()
    {
        var tempRoot = Directory.CreateTempSubdirectory();
        try
        {
            var original = Path.Combine(tempRoot.FullName, "original");
            File.WriteAllText(original, "data");
            File.WriteAllText(Path.Combine(tempRoot.FullName, "cold"), "data");
            Directory.CreateDirectory(Path.Combine(tempRoot.FullName, ".fiberish_meta"));

            var policy = new RegularFileVisibilityPolicy();
            var sb = new HostSuperBlock(new FileSystemType { Name = "hostfs" }, tempRoot.FullName,
                new HostfsMountOptions { SpecialNodePolicy = policy });
            sb.Root = sb.GetDentry(tempRoot.FullName, FsName.Empty, null)!;
            var root = Assert.IsType<HostInode>(sb.Root.Inode);
            var inode = Assert.IsType<HostInode>(root.Lookup("original")?.Inode);
            var alias = new Dentry(FsName.FromString("alias"), null, sb.Root, sb);
            Assert.Equal(0, root.Link(alias, inode));

            var entries = root.GetEntries();
            Assert.Contains(entries, e => e.Name == "original" && e.Ino == inode.Ino && e.Type == InodeType.File);
            Assert.Contains(entries, e => e.Name == "alias" && e.Ino == inode.Ino && e.Type == InodeType.File);
            var coldEntry = Assert.Single(entries, e => e.Name == "cold");
            Assert.Equal(InodeType.File, coldEntry.Type);
            Assert.Equal(coldEntry.Ino, root.Lookup("cold")?.Inode?.Ino);
            Assert.DoesNotContain(entries, e => e.Name == ".fiberish_meta");

            File.Delete(original);
            if (!OperatingSystem.IsWindows())
                File.CreateSymbolicLink(original, "alias");
            entries = root.GetEntries();
            Assert.DoesNotContain(entries, e => e.Name == "original");
            Assert.Contains(entries, e => e.Name == "alias" && e.Ino == inode.Ino);

            policy.AllowRegularFiles = false;
            Assert.DoesNotContain(root.GetEntries(), e => e.Name == "alias" || e.Name == "cold");
        }
        finally
        {
            tempRoot.Delete(recursive: true);
        }
    }

    [Fact]
    public void Hostfs_DarwinDirectoryMetadataMatchesStatAndFallsBackForSymlinkedPaths()
    {
        if (!OperatingSystem.IsMacOS()) return;

        var tempRoot = Directory.CreateTempSubdirectory();
        try
        {
            var directory = Directory.CreateDirectory(Path.Combine(tempRoot.FullName, "directory"));
            var file = Path.Combine(directory.FullName, "entry");
            File.WriteAllText(file, "data");
            Assert.True(HostInodeIdentityResolver.TryProbe(file, out var stat));
            Assert.True(HostInodeIdentityResolver.TryReadDarwinDirectory(directory.FullName, out var entries));
            var entry = Assert.Single(entries, e => e.Name == "entry");
            Assert.Equal(stat.Identity, entry.File);

            var sb = new HostSuperBlock(new FileSystemType { Name = "hostfs" }, tempRoot.FullName,
                new HostfsMountOptions());
            sb.Root = sb.GetDentry(tempRoot.FullName, FsName.Empty, null)!;
            var root = Assert.IsType<HostInode>(sb.Root.Inode);
            var cachedDirectory = Assert.IsType<HostInode>(root.Lookup("directory")?.Inode);
            var destination = Path.Combine(tempRoot.FullName, "destination");
            Directory.Move(directory.FullName, destination);
            Directory.CreateSymbolicLink(directory.FullName, destination);

            Assert.False(HostInodeIdentityResolver.TryReadDarwinDirectory(directory.FullName, out _));
            Assert.Contains(cachedDirectory.GetEntries(), e => e.Name == "entry" && e.Type == InodeType.File);
        }
        finally
        {
            tempRoot.Delete(recursive: true);
        }
    }

    private sealed class RegularFileVisibilityPolicy : ISpecialNodePolicy
    {
        public bool AllowRegularFiles { get; set; } = true;

        public bool TryMapType(InodeType rawType, out InodeType type)
        {
            type = rawType;
            return rawType == InodeType.Directory || (AllowRegularFiles && rawType == InodeType.File);
        }
    }

    private sealed class DirectoriesOnlySpecialNodePolicy : ISpecialNodePolicy
    {
        public bool TryMapType(InodeType rawType, out InodeType type)
        {
            if (rawType == InodeType.Directory)
            {
                type = InodeType.Directory;
                return true;
            }

            type = InodeType.Unknown;
            return false;
        }
    }

    private sealed class RootOnlyMountBoundaryPolicy : IMountBoundaryPolicy
    {
        public bool Allows(string mountRootPath, string candidatePath, ulong? rootMountDomainId,
            ulong? candidateMountDomainId)
        {
            var comparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            return string.Equals(
                Path.GetFullPath(mountRootPath),
                Path.GetFullPath(candidatePath),
                comparison);
        }
    }
}
