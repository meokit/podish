using System.Text;
using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.Syscalls;
using Fiberish.Tests.Syscalls;
using Fiberish.VFS;
using Xunit;

namespace Fiberish.Tests.VFS;

public class LayerFsTests
{
    private readonly TestRuntimeFactory _runtime = new();

    [Fact]
    public void ImmutableMountCannotBecomeWritableAndExistingMountpointsReturnExist()
    {
        using var env = new SyscallTestEnv();
        const uint path = 0x10000, target = 0x11000;
        env.PutString(path, "/mnt");
        Assert.Equal(0, env.Invoke("SysMkdir", path, 0x1ed));
        env.PutString(target, "/alias");
        Assert.Equal(0, env.Invoke("SysMkdir", target, 0x1ed));
        var type = FileSystemRegistry.Get("layerfs")!;
        var sb = type.CreateFileSystem(env.Sm.DeviceNumbers, env.Sm.MemoryContext)
            .ReadSuper(type, 0, "layer-test", new LayerMountOptions
            {
                Root = LayerNode.Directory("/").AddChild(LayerNode.Directory("existing"))
            });
        var mount = env.Sm.CreateDetachedMount(sb, "layer-test", "layerfs", 0);
        Assert.True(mount.IsReadOnly);
        Assert.Equal(0, env.Sm.AttachDetachedMount(mount, env.Sm.PathWalk("/mnt")));

        env.PutString(path, "/mnt/existing");
        Assert.Equal(-(int)Errno.EEXIST, env.Invoke("SysMkdir", path, 0x1ed));
        Assert.Equal(-(int)Errno.EEXIST, env.Invoke("SysMkdirAt", LinuxConstants.AT_FDCWD, path, 0x1ed));
        Assert.Equal(0, env.Invoke("SysMount", path, target, 0, LinuxConstants.MS_BIND));
        Assert.True(env.Sm.PathWalk("/alias").Mount!.IsReadOnly);
        Assert.Equal(-(int)Errno.EROFS, env.Invoke("SysMount", 0, target, 0, LinuxConstants.MS_REMOUNT));
        Assert.Equal(0, env.Invoke("SysUmount", target));
        Assert.True(env.Sm.PathWalk("/mnt/existing").IsValid);
        env.PutString(path, "/mnt/new");
        Assert.Equal(-(int)Errno.EROFS, env.Invoke("SysMkdir", path, 0x1ed));
    }

    [Fact]
    public void Lookup_IsCaseSensitive()
    {
        var rootNode = LayerNode.Directory("/")
            .AddChild(LayerNode.File("Readme", "hello"u8.ToArray()));
        var fs = new LayerFileSystem(memoryContext: _runtime.MemoryContext);
        var sb = fs.ReadSuper(
            new FileSystemType { Name = "layerfs" },
            0,
            "layer",
            new LayerMountOptions { Root = rootNode });

        var hit = sb.Root.Inode!.Lookup("Readme");
        var miss = sb.Root.Inode!.Lookup("readme");

        Assert.NotNull(hit);
        Assert.Null(miss);
    }

    [Fact]
    public void Read_FileContent_Works()
    {
        var rootNode = LayerNode.Directory("/")
            .AddChild(LayerNode.File("x.txt", Encoding.UTF8.GetBytes("abc")));
        var fs = new LayerFileSystem(memoryContext: _runtime.MemoryContext);
        var sb = fs.ReadSuper(
            new FileSystemType { Name = "layerfs" },
            0,
            "layer",
            new LayerMountOptions { Root = rootNode });

        var d = sb.Root.Inode!.Lookup("x.txt");
        Assert.NotNull(d);
        var lf = new LinuxFile(d!, FileFlags.O_RDONLY, null!);
        var buf = new byte[8];
        var n = d!.Inode!.ReadToHost(null, lf, buf, 0);

        Assert.Equal(3, n);
        Assert.Equal("abc", Encoding.UTF8.GetString(buf, 0, n));
    }

    [Fact]
    public void Readlink_Symlink_Works()
    {
        var rootNode = LayerNode.Directory("/")
            .AddChild(LayerNode.Symlink("sh", "/bin/busybox"));
        var fs = new LayerFileSystem(memoryContext: _runtime.MemoryContext);
        var sb = fs.ReadSuper(
            new FileSystemType { Name = "layerfs" },
            0,
            "layer",
            new LayerMountOptions { Root = rootNode });

        var d = sb.Root.Inode!.Lookup("sh");
        Assert.NotNull(d);
        Assert.Equal(0, d!.Inode!.Readlink(out byte[]? target));
        Assert.Equal("/bin/busybox"u8.ToArray(), target);
    }

    [Fact]
    public void Lookup_InvalidUtf8Name_IsTreatedAsMissing()
    {
        var rootNode = LayerNode.Directory("/")
            .AddChild(LayerNode.File("ok", "hello"u8.ToArray()));
        var fs = new LayerFileSystem(memoryContext: _runtime.MemoryContext);
        var sb = fs.ReadSuper(
            new FileSystemType { Name = "layerfs" },
            0,
            "layer",
            new LayerMountOptions { Root = rootNode });

        var miss = sb.Root.Inode!.Lookup([0xFF]);

        Assert.Null(miss);
        Assert.Equal(-(int)Errno.ENOENT, sb.Root.Inode.ConsumeLookupFailureError("invalid"));
    }

    [Fact]
    public void LayerIndex_ImplicitParentsAndReplacementsKeepOrderAndExactEntryKeys()
    {
        var index = new LayerIndex();
        var entries = index.Entries;
        index.AddEntry(new LayerIndexEntry(@"usr\lib//猫/", InodeType.File, 0x1a4));
        index.AddEntry(new LayerIndexEntry("/usr/lib/A", InodeType.File, 0x1a4));
        index.AddEntry(new LayerIndexEntry("/usr/lib", InodeType.Directory, 0x1c0));
        index.AddEntry(new LayerIndexEntry("/usr/lib/猫", InodeType.Symlink, 0x1ff, SymlinkTarget: "A"));

        Assert.Equal(new[] { "/", "/usr/lib/猫", "/usr/lib", "/usr", "/usr/lib/A" }, entries.Keys);
        Assert.Equal(entries.Keys, entries.Select(e => e.Value.Path));
        Assert.False(entries.ContainsKey("usr/lib"));
        Assert.Throws<KeyNotFoundException>(() => entries["usr/lib"]);
        Assert.Equal(0x1ed, entries["/usr"].Mode);
        Assert.Equal(0x1c0, entries["/usr/lib"].Mode);
        Assert.True(index.TryGetEntry("usr//lib/猫", out var entry));
        Assert.Same(entries["/usr/lib/猫"], entry);
        Assert.Equal("A"u8.ToArray(), entry.EncodedSymlinkTarget);
        Assert.Equal(new[] { "/usr/lib/猫", "/usr/lib/A" },
            index.GetChildren(@"\usr\lib\").Select(c => c.Path));
        Assert.True(index.TryGetChildPath("usr/lib", "猫", out var path));
        Assert.True(index.TryGetChildPath("/usr/lib/", "猫"u8, out var bytesPath));
        Assert.Equal(entry.Path, path);
        Assert.Equal(path, bytesPath);
        Assert.False(index.TryGetChildPath("/usr/lib", "a"u8, out _));
        Assert.False(index.TryGetChildPath("/usr/lib", "\ud800", out _));
        Assert.False(index.TryGetChildPath("/usr/lib", new byte[] { 0xff }, out _));
    }

    [Fact]
    public void LayerIndex_InvalidAncestorOrTargetDoesNotPublishPartialEdits()
    {
        var index = new LayerIndex();
        index.AddEntry(new LayerIndexEntry("/file", InodeType.File, 0x1a4));
        Assert.Throws<InvalidOperationException>(() =>
            index.AddEntry(new LayerIndexEntry("/file/sub/leaf", InodeType.File, 0x1a4)));
        Assert.Throws<ArgumentException>(() =>
            index.AddEntry(new LayerIndexEntry("/\ud800/leaf", InodeType.File, 0x1a4)));
        Assert.Throws<ArgumentException>(() =>
            index.AddEntry(new LayerIndexEntry("/a/leaf", InodeType.Symlink, 0x1ff, SymlinkTarget: "\ud800")));
        Assert.Equal(new[] { "/", "/file" }, index.Entries.Keys);
        Assert.Empty(index.GetChildren("/file"));
        Assert.Single(index.GetChildren("/"));
    }

    [Fact]
    public void LayerIndex_WideDirectoryKeepsInsertionOrderAndOrdinalInodes()
    {
        const int count = 4096;
        var index = new LayerIndex();
        var paths = Enumerable.Range(0, count).Select(i => $"/f{count - i}").Append("/\ue000").Append("/😀").ToArray();
        foreach (var path in paths)
            index.AddEntry(new LayerIndexEntry(path, InodeType.File, 0x1a4));
        foreach (var path in paths.Reverse())
            index.AddEntry(new LayerIndexEntry(path, InodeType.File, 0x1c0));

        var fs = new LayerFileSystem(memoryContext: _runtime.MemoryContext);
        var sb = Assert.IsType<LayerSuperBlock>(fs.ReadSuper(new FileSystemType { Name = "layerfs" },
            0, "wide", new LayerMountOptions { Index = index }));
        Assert.Equal(paths, index.GetChildren("/").Select(child => child.Path));
        var ino = 1UL;
        foreach (var path in index.Entries.Keys.Order(StringComparer.Ordinal))
            Assert.Equal(ino++, sb.GetStableIno(path));
        Assert.Equal(1, sb.CachedInodeCount);
    }

    [Fact]
    public void LayerIndex_ByteLookup_ShouldNotAllocate()
    {
        var index = new LayerIndex();
        index.AddEntry(new LayerIndexEntry("/ok", InodeType.File, 0x1A4));

        Assert.True(index.TryGetChildPath("/", "ok"u8, out var childPath));
        Assert.Equal("/ok", childPath);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 256; i++)
        {
            Assert.True(index.TryGetChildPath("/", "ok"u8, out childPath));
            Assert.Equal("/ok", childPath);
        }

        var after = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(0, after - before);
    }

    [Fact]
    public void LayerNode_RejectsNonUtf8RepresentableNamesAndTargets()
    {
        Assert.Throws<ArgumentException>(() => LayerNode.File("\uD800", []));
        Assert.Throws<ArgumentException>(() => LayerNode.Symlink("ok", "\uD800"));
        Assert.Throws<ArgumentException>(() =>
        {
            var index = new LayerIndex();
            index.AddEntry(new LayerIndexEntry("/\uD800", InodeType.File, 0x1A4));
        });
    }

    [Fact]
    public void Write_ReturnsErofs()
    {
        var rootNode = LayerNode.Directory("/")
            .AddChild(LayerNode.File("x.txt", Encoding.UTF8.GetBytes("abc")));
        var fs = new LayerFileSystem(memoryContext: _runtime.MemoryContext);
        var sb = fs.ReadSuper(
            new FileSystemType { Name = "layerfs" },
            0,
            "layer",
            new LayerMountOptions { Root = rootNode });

        var d = sb.Root.Inode!.Lookup("x.txt");
        Assert.NotNull(d);
        var lf = new LinuxFile(d!, FileFlags.O_WRONLY, null!);
        var rc = d!.Inode!.WriteFromHost(null, lf, "z"u8.ToArray(), 0);

        Assert.Equal(-(int)Errno.EROFS, rc);
    }

    [Fact]
    public void MountFromIndex_PreservesMetadata()
    {
        var index = new LayerIndex();
        index.AddEntry(new LayerIndexEntry(
            "/bin",
            InodeType.Directory,
            0x1ED,
            1000,
            1001));
        index.AddEntry(new LayerIndexEntry(
            "/bin/app",
            InodeType.File,
            0x1ED,
            2000,
            2001,
            3,
            InlineData: "abc"u8.ToArray()));

        var fs = new LayerFileSystem(memoryContext: _runtime.MemoryContext);
        var sb = fs.ReadSuper(
            new FileSystemType { Name = "layerfs" },
            0,
            "layer",
            new LayerMountOptions { Index = index });

        var bin = sb.Root.Inode!.Lookup("bin");
        Assert.NotNull(bin);
        Assert.Equal(0x1ED, bin!.Inode!.Mode);
        Assert.Equal(1000, bin.Inode.Uid);
        Assert.Equal(1001, bin.Inode.Gid);

        var app = bin.Inode.Lookup("app");
        Assert.NotNull(app);
        Assert.Equal(0x1ED, app!.Inode!.Mode);
        Assert.Equal(2000, app.Inode.Uid);
        Assert.Equal(2001, app.Inode.Gid);
    }

    [Fact]
    public void Read_FromIndexOffset_UsesContentProvider()
    {
        var blob = Encoding.UTF8.GetBytes("xxpayloadyy");
        var index = new LayerIndex();
        index.AddEntry(new LayerIndexEntry(
            "/f",
            InodeType.File,
            0x1A4,
            Size: 7,
            DataOffset: 2));

        var fs = new LayerFileSystem(memoryContext: _runtime.MemoryContext);
        var sb = fs.ReadSuper(
            new FileSystemType { Name = "layerfs" },
            0,
            "layer",
            new LayerMountOptions
            {
                Index = index,
                ContentProvider = new OffsetContentProvider(blob)
            });

        var d = sb.Root.Inode!.Lookup("f");
        Assert.NotNull(d);
        var lf = new LinuxFile(d!, FileFlags.O_RDONLY, null!);
        var buf = new byte[16];
        var n = d!.Inode!.ReadToHost(null, lf, buf, 0);

        Assert.Equal(7, n);
        Assert.Equal("payload", Encoding.UTF8.GetString(buf, 0, n));
    }

    [Fact]
    public void MmapFault_WhenProviderReturnsZeroBytesBeforeEof_ShouldFail()
    {
        var index = new LayerIndex();
        index.AddEntry(new LayerIndexEntry(
            "/faulty.bin",
            InodeType.File,
            0x1A4,
            Size: 4,
            DataOffset: 0));

        var fs = new LayerFileSystem(memoryContext: _runtime.MemoryContext);
        var sb = fs.ReadSuper(
            new FileSystemType { Name = "layerfs" },
            0,
            "layer",
            new LayerMountOptions
            {
                Index = index,
                ContentProvider = new ZeroByteSuccessContentProvider()
            });

        using var engine = _runtime.CreateEngine();
        var mm = _runtime.CreateAddressSpace();
        var dentry = sb.Root.Inode!.Lookup("faulty.bin");
        Assert.NotNull(dentry);

        const uint mapAddr = 0x51000000;
        mm.Mmap(mapAddr, LinuxConstants.PageSize, Protection.Read, MapFlags.Private | MapFlags.Fixed,
            new LinuxFile(dentry!, FileFlags.O_RDONLY, null!, LinuxFile.ReferenceKind.MmapHold), 0,
            "FAULTY_LAYER_MMAP", engine);

        try
        {
            Assert.False(mm.HandleFault(mapAddr, false, engine));
        }
        finally
        {
            mm.Munmap(mapAddr, LinuxConstants.PageSize, engine);
        }
    }

    [Fact]
    public void PageCacheOps_ReadPageWorks_AndWritePageReturnsErofs()
    {
        var rootNode = LayerNode.Directory("/")
            .AddChild(LayerNode.File("x.txt", Encoding.UTF8.GetBytes("abc")));
        var fs = new LayerFileSystem(memoryContext: _runtime.MemoryContext);
        var sb = fs.ReadSuper(
            new FileSystemType { Name = "layerfs" },
            0,
            "layer",
            new LayerMountOptions { Root = rootNode });

        var d = sb.Root.Inode!.Lookup("x.txt");
        Assert.NotNull(d);
        var lf = new LinuxFile(d!, FileFlags.O_RDONLY, null!);

        var page = new byte[LinuxConstants.PageSize];
        var readRc = d!.Inode!.ReadPage(lf, new PageIoRequest(0, 0, 3), page);
        Assert.Equal(0, readRc);
        Assert.Equal("abc", Encoding.UTF8.GetString(page, 0, 3));

        var writeRc = d.Inode.WritePage(lf, new PageIoRequest(0, 0, 1), "z"u8.ToArray(), true);
        Assert.Equal(-(int)Errno.EROFS, writeRc);
    }

    [Fact]
    public void ReadPage_WithMinimumReadAhead_PopulatesPageCacheWindow()
    {
        var payload = new byte[LinuxConstants.PageSize * 32];
        for (var i = 0; i < payload.Length; i++) payload[i] = (byte)(i % 256);

        var index = new LayerIndex();
        index.AddEntry(new LayerIndexEntry("/etc", InodeType.Directory, 0x1ED));
        index.AddEntry(new LayerIndexEntry("/etc/os-release", InodeType.File, 0x1A4, Size: (ulong)payload.Length,
            InlineData: payload));

        var fs = new LayerFileSystem(memoryContext: _runtime.MemoryContext);
        var sb = fs.ReadSuper(
            new FileSystemType { Name = "layerfs" },
            0,
            "layer",
            new LayerMountOptions
            {
                Index = index,
                ContentProvider = new InMemoryLayerContentProvider(),
                MinimumReadAheadBytes = 128 * 1024
            });

        var d = sb.Root.Inode!.Lookup("etc");
        Assert.NotNull(d);
        var osRelease = d!.Inode!.Lookup("os-release");
        Assert.NotNull(osRelease);

        var file = new LinuxFile(osRelease!, FileFlags.O_RDONLY, null!);
        var mappingRef = ((MappingBackedInode)osRelease!.Inode!).AcquireMappingRef();
        try
        {
            var pageBuffer = new byte[LinuxConstants.PageSize];
            var rc = osRelease.Inode.ReadPage(file, new PageIoRequest(0, 0, LinuxConstants.PageSize), pageBuffer);

            Assert.Equal(0, rc);
            Assert.NotNull(osRelease.Inode.Mapping);
            Assert.Equal(32, osRelease.Inode.Mapping.PageCount);
            Assert.Equal(payload.AsSpan(0, LinuxConstants.PageSize).ToArray(), pageBuffer);
        }
        finally
        {
            mappingRef.Release();
        }
    }

    [Fact]
    public void ShrinkAfterLookup_ReLookupMustUseFreshInodeObject()
    {
        var rootNode = LayerNode.Directory("/")
            .AddChild(LayerNode.File("x.txt", Encoding.UTF8.GetBytes("abc")));
        var fs = new LayerFileSystem(memoryContext: _runtime.MemoryContext);
        var sb = fs.ReadSuper(
            new FileSystemType { Name = "layerfs" },
            0,
            "layer",
            new LayerMountOptions { Root = rootNode });

        var first = sb.Root.Inode!.Lookup("x.txt");
        Assert.NotNull(first);
        sb.Root.CacheChild(first!, "LayerFsTests.ShrinkAfterLookup.cache");
        var oldInode = Assert.IsType<LayerInode>(first!.Inode);

        _ = VfsShrinker.DropDentryCache(sb);
        _ = VfsShrinker.EvictUnusedInodes(sb);
        Assert.True(oldInode.IsCacheEvicted);

        var second = sb.Root.Inode!.Lookup("x.txt");
        Assert.NotNull(second);
        Assert.NotSame(oldInode, second!.Inode);
        Assert.False(second.Inode!.IsCacheEvicted);

        var file = new LinuxFile(second, FileFlags.O_RDONLY, null!);
        try
        {
            var buffer = new byte[8];
            var n = second.Inode.ReadToHost(null, file, buffer, 0);
            Assert.Equal(3, n);
            Assert.Equal("abc", Encoding.UTF8.GetString(buffer, 0, n));
        }
        finally
        {
            file.Close();
        }
    }

    [Fact]
    public void GetEntries_MustNotInstantiateAllChildInodes()
    {
        var rootNode = LayerNode.Directory("/")
            .AddChild(LayerNode.File("a.txt", Encoding.UTF8.GetBytes("a")))
            .AddChild(LayerNode.File("b.txt", Encoding.UTF8.GetBytes("b")));
        var fs = new LayerFileSystem(memoryContext: _runtime.MemoryContext);
        var sb = fs.ReadSuper(
            new FileSystemType { Name = "layerfs" },
            0,
            "layer",
            new LayerMountOptions { Root = rootNode });

        var layerSb = Assert.IsType<LayerSuperBlock>(sb);
        Assert.Equal(1, layerSb.CachedInodeCount);

        var entries = sb.Root.Inode!.GetEntries();
        Assert.Equal(2, entries.Count);
        Assert.All(entries, static e => Assert.True(e.Ino > 0));
        Assert.Equal(1, layerSb.CachedInodeCount);

        var dentry = sb.Root.Inode.Lookup("a.txt");
        Assert.NotNull(dentry);
        Assert.Equal(2, layerSb.CachedInodeCount);
    }

    [Fact]
    public void MmapHold_ShouldBlockInodeEviction_UntilMunmap()
    {
        var rootNode = LayerNode.Directory("/")
            .AddChild(LayerNode.File("mapped.txt", Encoding.UTF8.GetBytes("abc")));
        var fs = new LayerFileSystem(memoryContext: _runtime.MemoryContext);
        var sb = fs.ReadSuper(
            new FileSystemType { Name = "layerfs" },
            0,
            "layer",
            new LayerMountOptions { Root = rootNode });

        using var engine = _runtime.CreateEngine();
        var mm = _runtime.CreateAddressSpace();
        var dentry = sb.Root.Inode!.Lookup("mapped.txt");
        Assert.NotNull(dentry);
        sb.Root.CacheChild(dentry!, "LayerFsTests.MmapHold.cache");
        var inode = Assert.IsType<LayerInode>(dentry!.Inode);

        const uint mapAddr = 0x52000000;
        var mmapFile = new LinuxFile(dentry, FileFlags.O_RDONLY, null!, LinuxFile.ReferenceKind.MmapHold);
        mm.Mmap(mapAddr, LinuxConstants.PageSize, Protection.Read, MapFlags.Shared | MapFlags.Fixed, mmapFile, 0,
            "MAP_SHARED", engine);
        Assert.True(mm.HandleFault(mapAddr, false, engine));

        _ = VfsShrinker.DropDentryCache(sb);
        _ = VfsShrinker.EvictUnusedInodes(sb);
        Assert.False(inode.IsCacheEvicted);

        mm.Munmap(mapAddr, LinuxConstants.PageSize, engine);

        _ = VfsShrinker.DropDentryCache(sb);
        _ = VfsShrinker.EvictUnusedInodes(sb);
        Assert.True(inode.IsCacheEvicted);
    }

    [Fact]
    public void PageCacheReclaim_ShouldSkipMappedPage_AndReadStillCorrectAfterUnmap()
    {
        var rootNode = LayerNode.Directory("/")
            .AddChild(LayerNode.File("reclaim.txt", Encoding.UTF8.GetBytes("hello")));
        var fs = new LayerFileSystem(memoryContext: _runtime.MemoryContext);
        var sb = fs.ReadSuper(
            new FileSystemType { Name = "layerfs" },
            0,
            "layer",
            new LayerMountOptions { Root = rootNode });

        using var engine = _runtime.CreateEngine();
        var mm = _runtime.CreateAddressSpace();
        var dentry = sb.Root.Inode!.Lookup("reclaim.txt");
        Assert.NotNull(dentry);
        var inode = Assert.IsType<LayerInode>(dentry!.Inode);

        const uint mapAddr = 0x53000000;
        var mmapFile = new LinuxFile(dentry, FileFlags.O_RDONLY, null!, LinuxFile.ReferenceKind.MmapHold);
        mm.Mmap(mapAddr, LinuxConstants.PageSize, Protection.Read, MapFlags.Shared | MapFlags.Fixed, mmapFile, 0,
            "MAP_SHARED", engine);
        Assert.True(mm.HandleFault(mapAddr, false, engine));

        var cache = Assert.IsType<AddressSpace>(inode.Mapping);
        Assert.True(cache.PageCount > 0);

        var reclaimedWhileMapped = _runtime.MemoryContext.AddressSpacePolicy.TryReclaimBytes(LinuxConstants.PageSize);
        Assert.True(reclaimedWhileMapped < LinuxConstants.PageSize);
        Assert.True(cache.PageCount > 0);

        mm.Munmap(mapAddr, LinuxConstants.PageSize, engine);

        var reclaimedAfterUnmap = _runtime.MemoryContext.AddressSpacePolicy.TryReclaimBytes(LinuxConstants.PageSize);
        Assert.True(reclaimedAfterUnmap >= LinuxConstants.PageSize);
        Assert.Equal(0, cache.PageCount);

        var rf = new LinuxFile(dentry, FileFlags.O_RDONLY, null!);
        try
        {
            var buf = new byte[16];
            var n = inode.ReadToHost(null, rf, buf, 0);
            Assert.Equal(5, n);
            Assert.Equal("hello", Encoding.UTF8.GetString(buf, 0, n));
        }
        finally
        {
            rf.Close();
        }
    }

    [Fact]
    public void EndToEnd_ShrinkAll_PathWalkAndMmapCanRebuild()
    {
        using var engine = _runtime.CreateEngine();
        var mm = _runtime.CreateAddressSpace();
        var sm = new SyscallManager(engine, mm, 0);

        var tmpfsType = FileSystemRegistry.Get("tmpfs")!;
        var rootSb = tmpfsType.CreateAnonymousFileSystem(sm.MemoryContext).ReadSuper(tmpfsType, 0, "test-root", null);
        var rootMount = new Mount(rootSb, rootSb.Root) { Source = "tmpfs", FsType = "tmpfs", Options = "rw" };
        sm.InitializeRoot(rootSb.Root, rootMount);

        var root = sm.Root.Dentry!;
        var mountPoint = root.Inode!.Lookup("mnt");
        if (mountPoint == null)
        {
            mountPoint = new Dentry(FsName.FromString("mnt"), null, root, root.SuperBlock);
            root.Inode.Mkdir(mountPoint, 0x1ED, 0, 0);
            root.CacheChild(mountPoint, "LayerFsTests.EndToEnd.mountpoint");
        }

        var layerFs = new LayerFileSystem(memoryContext: sm.MemoryContext);
        var layerSb = layerFs.ReadSuper(
            new FileSystemType { Name = "layerfs" },
            0,
            "layer",
            new LayerMountOptions
            {
                Root = LayerNode.Directory("/")
                    .AddChild(LayerNode.File("e2e.txt", Encoding.UTF8.GetBytes("hello-layer")))
            });

        var detached = sm.CreateDetachedMount(layerSb, "layer", "layerfs", 0);
        var target = sm.PathWalkWithFlags("/mnt", LookupFlags.FollowSymlink);
        Assert.Equal(0, sm.AttachDetachedMount(detached, target));

        var firstLoc = sm.PathWalkWithFlags("/mnt/e2e.txt", LookupFlags.FollowSymlink);
        Assert.True(firstLoc.IsValid);
        var firstDentry = firstLoc.Dentry!;
        var firstInode = Assert.IsType<LayerInode>(firstDentry.Inode);

        const uint mapAddr = 0x54000000;
        mm.Mmap(mapAddr, LinuxConstants.PageSize, Protection.Read, MapFlags.Shared | MapFlags.Fixed,
            new LinuxFile(firstDentry, FileFlags.O_RDONLY, firstLoc.Mount!, LinuxFile.ReferenceKind.MmapHold), 0,
            "MAP_SHARED", engine);
        Assert.True(mm.HandleFault(mapAddr, false, engine));

        var firstCache = Assert.IsType<AddressSpace>(firstInode.Mapping);
        Assert.True(firstCache.PageCount > 0);

        var firstShrink = VfsShrinker.Shrink(sm,
            VfsShrinkMode.PageCache | VfsShrinkMode.DentryCache | VfsShrinkMode.InodeCache);
        Assert.True(firstShrink.DentriesDropped >= 0);
        Assert.False(firstInode.IsCacheEvicted);
        Assert.True(firstCache.PageCount > 0);

        mm.Munmap(mapAddr, LinuxConstants.PageSize, engine);

        var secondShrink = VfsShrinker.Shrink(sm,
            VfsShrinkMode.PageCache | VfsShrinkMode.DentryCache | VfsShrinkMode.InodeCache);
        Assert.True(secondShrink.DentriesDropped > 0);
        Assert.True(secondShrink.InodesEvicted > 0);
        Assert.True(secondShrink.GuestPageCacheBytesReclaimed >= LinuxConstants.PageSize);
        Assert.True(firstInode.IsCacheEvicted);

        var secondLoc = sm.PathWalkWithFlags("/mnt/e2e.txt", LookupFlags.FollowSymlink);
        Assert.True(secondLoc.IsValid);
        var secondInode = Assert.IsType<LayerInode>(secondLoc.Dentry!.Inode);
        Assert.NotSame(firstInode, secondInode);

        var rf = new LinuxFile(secondLoc.Dentry!, FileFlags.O_RDONLY, secondLoc.Mount!);
        try
        {
            var buffer = new byte[32];
            var n = secondInode.ReadToHost(null, rf, buffer, 0);
            Assert.Equal(11, n);
            Assert.Equal("hello-layer", Encoding.UTF8.GetString(buffer, 0, n));
        }
        finally
        {
            rf.Close();
        }

        mm.Mmap(mapAddr, LinuxConstants.PageSize, Protection.Read, MapFlags.Shared | MapFlags.Fixed,
            new LinuxFile(secondLoc.Dentry!, FileFlags.O_RDONLY, secondLoc.Mount!, LinuxFile.ReferenceKind.MmapHold), 0,
            "MAP_SHARED", engine);
        Assert.True(mm.HandleFault(mapAddr, false, engine));
        mm.Munmap(mapAddr, LinuxConstants.PageSize, engine);
    }

    private sealed class OffsetContentProvider(byte[] blob) : ILayerContentProvider
    {
        public bool TryRead(LayerIndexEntry entry, long offset, Span<byte> buffer, out int bytesRead)
        {
            bytesRead = 0;
            if (entry.Type != InodeType.File) return true;
            if (entry.DataOffset < 0) return false;

            var start = (int)(entry.DataOffset + offset);
            if (start >= blob.Length) return true;

            var maxByBlob = blob.Length - start;
            var maxBySize = (int)Math.Max(0, (long)entry.Size - offset);
            var toCopy = Math.Min(buffer.Length, Math.Min(maxByBlob, maxBySize));
            if (toCopy <= 0) return true;

            blob.AsSpan(start, toCopy).CopyTo(buffer);
            bytesRead = toCopy;
            return true;
        }
    }

    private sealed class ZeroByteSuccessContentProvider : ILayerContentProvider
    {
        public bool TryRead(LayerIndexEntry entry, long offset, Span<byte> buffer, out int bytesRead)
        {
            _ = buffer;
            bytesRead = 0;
            if (entry.Type != InodeType.File)
                return true;

            return offset >= 0;
        }
    }
}
