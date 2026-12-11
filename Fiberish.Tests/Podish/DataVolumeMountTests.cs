using System.Formats.Tar;
using System.IO.Compression;
using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.SilkFS;
using Fiberish.Syscalls;
using Fiberish.VFS;
using Microsoft.Extensions.Logging.Abstractions;
using Podish.Core;
using Podish.Core.Graphics;
using Xunit;

namespace Fiberish.Tests.Podish;

public sealed class DataVolumeMountTests
{
    [Theory]
    [InlineData("/")]
    [InlineData("relative")]
    [InlineData("/data/")]
    [InlineData("/data/../tmp")]
    [InlineData("/data//sub")]
    [InlineData("/dev")]
    [InlineData("/proc/any")]
    public void InvalidManagedTargetsRejected(string target)
    {
        Assert.Throws<ArgumentException>(() => ContainerStorageMounts.ValidateGuestPath(target));
    }

    [Fact]
    public void IndependentMountsRequireSeparateTargetsAndVolumeLocation()
    {
        using var workspace = new TestWorkspace("podish-independent-data-");
        Assert.Throws<ArgumentException>(() => ContainerStorageMounts.ValidateTargets(["/data", "/data"]));
        Assert.Throws<ArgumentException>(() => ContainerStorageMounts.ValidateTargets(["/data", "/data/sub"]));
        ContainerStorageMounts.ValidateTargets(["/data", "/tmp", "/runtime"]);

        var container = workspace.GetPath("containers", "session-id");
        Assert.Throws<ArgumentException>(() => NativeDataVolume.Parse(
            workspace.GetPath("containers", "not-stable") + ":/data", container));
        var volume = NativeDataVolume.Parse(workspace.GetPath("volume") + ":/data", container);
        Assert.Equal(workspace.GetPath("volume"), volume.StorePath);
        Assert.Equal("/data", volume.GuestPath);
    }

    [Fact]
    public void AndroidNativeQuotaDefaultsToFiniteLogicalLimitButGenericVolumesRemainUnlimited()
    {
        var volume = new NativeDataVolume(Path.GetFullPath("volume"), "/data");
        var other = volume with { GuestPath = "/scratch" };
        Assert.Equal(AndroidDeviceConfig.DefaultPersistentDataQuotaBytes,
            ContainerStorageMounts.ResolveNativeDataQuotaBytes(volume, true, null));
        Assert.Equal(0, ContainerStorageMounts.ResolveNativeDataQuotaBytes(volume, false, null));
        Assert.Equal(0, ContainerStorageMounts.ResolveNativeDataQuotaBytes(other, true, null));
        Assert.Equal(0, ContainerStorageMounts.ResolveNativeDataQuotaBytes(null, true, null));
        Assert.Equal(0, ContainerStorageMounts.ResolveNativeDataQuotaBytes(volume, true, 0));
        Assert.Equal(8192, ContainerStorageMounts.ResolveNativeDataQuotaBytes(volume, true, 8192));
        Assert.Throws<ContainerConfigurationException>(() =>
            ContainerStorageMounts.ResolveNativeDataQuotaBytes(volume, true, -1));
        Assert.Throws<ContainerConfigurationException>(() =>
            ContainerStorageMounts.ResolveNativeDataQuotaBytes(volume, false, 0));
        Assert.Throws<ContainerConfigurationException>(() =>
            ContainerStorageMounts.ResolveNativeDataQuotaBytes(other, true, 0));
        Assert.Throws<ContainerConfigurationException>(() =>
            ContainerStorageMounts.ResolveNativeDataQuotaBytes(null, true, 8192));
    }

    [Fact]
    public void AndroidDataUsesSoftwareCacheWithoutOverridingGenericVolumePreferences()
    {
        var volume = new NativeDataVolume(Path.GetFullPath("volume"), "/data");
        var options = SilkFsOptions.FromSource(volume.StorePath, 8192) with
        {
            PageCacheMode = SilkFsPageCacheMode.HostMapped,
            InlineThresholdBytes = 1024
        };
        var android = ContainerStorageMounts.SelectNativeVolumeOptions(volume, true, options);
        Assert.Equal(SilkFsPageCacheMode.Software, android.PageCacheMode);
        Assert.Equal(options with { PageCacheMode = SilkFsPageCacheMode.Software }, android);
        Assert.Equal(SilkFsPageCacheMode.HostMapped, options.PageCacheMode);
        Assert.Same(options, ContainerStorageMounts.SelectNativeVolumeOptions(volume, false, options));
        Assert.Same(options, ContainerStorageMounts.SelectNativeVolumeOptions(
            volume with { GuestPath = "/scratch" }, true, options));
    }

    [Fact]
    public void AndroidDataCapacityMeasuresLogicalUseAcrossRemountAndQuotaReduction()
    {
        const long memoryQuota = 1536L * 1024 * 1024;
        const int page = LinuxConstants.PageSize;
        using var workspace = new TestWorkspace("podish-data-quota-");
        var volume = new NativeDataVolume(workspace.GetPath("volume"), "/data");
        using var lease = ContainerStorageMounts.AcquireVolumeLease(volume.StorePath);

        void WithMount(long? requestedQuota, Action<MemoryRuntimeContext, SilkSuperBlock, SuperBlock> check)
        {
            using var memory = new MemoryRuntimeContext { MemoryQuotaBytes = memoryQuota };
            using var runtime = KernelRuntime.BootstrapBare(false, memoryContext: memory);
            var index = new LayerIndex();
            AndroidBootStorage.PrepareIndex(index);
            var type = FileSystemRegistry.Get("layerfs")!;
            var lower = type.CreateFileSystem(runtime.DeviceNumbers, memory).ReadSuper(type, 0, "android",
                new LayerMountOptions { Index = index });
            runtime.Syscalls.MountRoot(lower, new SyscallManager.RootMountOptions
                { FsType = "layerfs", Options = "ro,relatime" });
            try
            {
                var quota = ContainerStorageMounts.ResolveNativeDataQuotaBytes(volume, true, requestedQuota);
                ContainerStorageMounts.Mount(runtime, ContainerStorageMounts.SilkFs(volume, quota, androidBinder: true));
                foreach (var spec in AndroidBootStorage.Mounts(runtime).ToArray())
                    ContainerStorageMounts.Mount(runtime, spec);
                var data = Assert.IsType<SilkSuperBlock>(runtime.Syscalls.PathWalk("/data").Dentry!.SuperBlock);
                var cache = Assert.IsType<TmpfsSuperBlock>(runtime.Syscalls.PathWalk("/cache").Dentry!.SuperBlock);
                Assert.Same(memory, data.MemoryContext);
                Assert.Equal(SilkFsPageCacheMode.Software, data.Repository.Options.PageCacheMode);
                Assert.Same(memory, cache.MemoryContext);
                Assert.True(runtime.Syscalls.RootMount!.IsReadOnly);
                Assert.Equal((ulong)(memoryQuota / page), cache.GetCapacity().Blocks);
                Assert.Equal((ulong)(Math.Max(0, memoryQuota - memory.GetTotalTrackedBytes()) / page),
                    cache.GetCapacity().AvailableBlocks);
                check(memory, data, cache);
            }
            finally
            {
                runtime.Syscalls.Close();
            }
        }

        WithMount(null, (memory, data, cache) =>
        {
            var quota = AndroidDeviceConfig.DefaultPersistentDataQuotaBytes;
            var blocks = (ulong)(quota / page);
            Assert.Equal(new FileSystemCapacity(blocks, blocks, blocks), data.GetCapacity());

            // Anonymous memory changes tmpfs availability, not the logical
            // /data file quota, even though both use the runtime's page cache.
            var cacheBefore = cache.GetCapacity();
            var anon = memory.BackingPagePool.AllocAnonPage();
            try
            {
                Assert.Equal(cacheBefore.AvailableBlocks - 1, cache.GetCapacity().AvailableBlocks);
                Assert.Equal(new FileSystemCapacity(blocks, blocks, blocks), data.GetCapacity());
            }
            finally
            {
                BackingPageHandle.Release(ref anon);
            }
            DataVolumeInbox.ImportFile(data, "payload.bin", new MemoryStream(new byte[3 * page]));
            Assert.Equal(3 * page, data.UsedBytes);
            Assert.Equal(new FileSystemCapacity(blocks, blocks - 3, blocks - 3), data.GetCapacity());
        });
        WithMount(2 * page, (_, data, _) =>
        {
            Assert.Equal(3 * page, data.UsedBytes);
            Assert.Equal(new FileSystemCapacity(2, 0, 0), data.GetCapacity());
            Assert.Throws<IOException>(() =>
                DataVolumeInbox.ImportFile(data, "over-quota.bin", new MemoryStream(new byte[page])));
            Assert.Equal(3 * page, data.UsedBytes);
            Assert.NotNull(data.Root.Inode!.Lookup("inbox")!.Inode!.Lookup("payload.bin"));
            Assert.Null(data.Root.Inode.Lookup("inbox")!.Inode!.Lookup("over-quota.bin"));
        });
    }

    [Fact]
    public void VolumeLeaseRejectsConcurrentUseAndUnrelatedExistingDirectory()
    {
        using var workspace = new TestWorkspace("podish-data-lease-");
        var store = workspace.GetPath("volume");
        using (ContainerStorageMounts.AcquireVolumeLease(store))
            Assert.ThrowsAny<IOException>(() => ContainerStorageMounts.AcquireVolumeLease(store));
        using (ContainerStorageMounts.AcquireVolumeLease(store)) { }

        var unrelated = workspace.CreateDirectory("unrelated");
        File.WriteAllText(Path.Combine(unrelated, "user-file"), "keep me");
        Assert.Throws<IOException>(() => ContainerStorageMounts.AcquireVolumeLease(unrelated));
        Assert.Equal("keep me", File.ReadAllText(Path.Combine(unrelated, "user-file")));
    }

    [Fact]
    public void RuntimeFactoryMountUsesExplicitExistingReadonlyRootMountpoint()
    {
        using var memory = new MemoryRuntimeContext();
        using var runtime = KernelRuntime.BootstrapBare(false, memoryContext: memory);
        var type = FileSystemRegistry.Get("layerfs")!;
        var nodes = LayerNode.Directory("").AddChild(LayerNode.Directory("data"))
            .AddChild(LayerNode.Symlink("alias", "data"));
        var lower = type.CreateFileSystem(runtime.DeviceNumbers, memory).ReadSuper(type, 0, "layer-test",
            new LayerMountOptions { Root = nodes });
        runtime.Syscalls.MountRoot(lower, new SyscallManager.RootMountOptions { FsType = "layerfs", Options = "ro,relatime" });
        try
        {
            var factoryCalled = false;
            SuperBlock Create(KernelRuntime r)
            {
                factoryCalled = true;
                var fsType = FileSystemRegistry.Get("tmpfs")!;
                return fsType.CreateFileSystem(r.DeviceNumbers, r.MemoryContext).ReadSuper(fsType, 0, "data", null);
            }

            Assert.Throws<ContainerConfigurationException>(() =>
                ContainerStorageMounts.Mount(runtime, new ContainerFileSystemMount("/missing", "data", Create)));
            Assert.Throws<ContainerConfigurationException>(() =>
                ContainerStorageMounts.Mount(runtime, new ContainerFileSystemMount("/alias", "data", Create)));
            Assert.False(factoryCalled);
            ContainerStorageMounts.Mount(runtime, new ContainerFileSystemMount("/data", "data", Create));
            var mounted = runtime.Syscalls.PathWalk("/data");
            Assert.True(factoryCalled);
            Assert.Equal("tmpfs", mounted.Mount!.FsType);
            Assert.False(mounted.Mount.IsReadOnly);
            Assert.True(runtime.Syscalls.RootMount!.IsReadOnly);
            Assert.Equal("layerfs", runtime.Syscalls.RootMount.FsType);
            Assert.Throws<ContainerConfigurationException>(() =>
                ContainerStorageMounts.Mount(runtime, new ContainerFileSystemMount("/data", "data", Create)));
        }
        finally
        {
            runtime.Syscalls.Close();
        }
    }

    [Fact]
    public void AndroidBootDirectoriesPreserveModesAndNeverMaskImageContents()
    {
        using var memory = new MemoryRuntimeContext();
        using var runtime = KernelRuntime.BootstrapBare(false, memoryContext: memory);
        var index = new LayerIndex();
        index.AddEntry(new LayerIndexEntry("/cache", InodeType.Directory, 0x1f8, 1000, 2001));
        index.AddEntry(new LayerIndexEntry("/system/bin/init", InodeType.File, 0x1ed));
        AndroidBootStorage.PrepareIndex(index);
        Assert.True(index.TryGetEntry("/run", out _));
        Assert.True(index.TryGetEntry("/system/bin/init", out _));
        Assert.True(index.TryGetEntry("/data", out _));

        var type = FileSystemRegistry.Get("layerfs")!;
        var lower = type.CreateFileSystem(runtime.DeviceNumbers, memory).ReadSuper(type, 0, "android",
            new LayerMountOptions { Index = index });
        runtime.Syscalls.MountRoot(lower, new SyscallManager.RootMountOptions { FsType = "layerfs", Options = "ro,relatime" });
        try
        {
            foreach (var mount in AndroidBootStorage.Mounts(runtime).ToArray())
                ContainerStorageMounts.Mount(runtime, mount);
            var cache = runtime.Syscalls.PathWalk("/cache");
            Assert.Equal("tmpfs", cache.Mount!.FsType);
            Assert.Equal(0x1f8, cache.Dentry!.Inode!.Mode);
            Assert.Equal(1000, cache.Dentry.Inode.Uid);
            Assert.Equal(2001, cache.Dentry.Inode.Gid);
            Assert.Equal(0x3ff, runtime.Syscalls.PathWalk("/tmp").Dentry!.Inode!.Mode);
            Assert.True(runtime.Syscalls.PathWalk("/system/bin/init").Mount!.IsReadOnly);
            Assert.Equal("layerfs", runtime.Syscalls.PathWalk("/data").Mount!.FsType);
        }
        finally { runtime.Syscalls.Close(); }

        var seededApex = new LayerIndex();
        seededApex.AddEntry(new LayerIndexEntry("/apex/com.android.runtime", InodeType.Directory, 0x1ed));
        Assert.Throws<ContainerConfigurationException>(() => AndroidBootStorage.PrepareIndex(seededApex));
        var symlink = new LayerIndex();
        symlink.AddEntry(new LayerIndexEntry("/data", InodeType.Symlink, 0x1ff, SymlinkTarget: "/system"));
        Assert.Throws<ContainerConfigurationException>(() => AndroidBootStorage.PrepareIndex(symlink));
    }

    [Fact]
    public void AndroidNativeGraphicsOnImmutableRootGetsWritableSysfsMountpoint()
    {
        using var memory = new MemoryRuntimeContext();
        using var runtime = KernelRuntime.BootstrapBare(false, memoryContext: memory);
        using var scheduler = new KernelScheduler();
        var ordinary = new LayerIndex();
        AndroidBootStorage.PrepareIndex(ordinary);
        Assert.False(ordinary.TryGetEntry("/sys", out _)); // Browser/default behavior stays unchanged.

        var index = new LayerIndex();
        index.AddEntry(new LayerIndexEntry("/dev", InodeType.Directory, 0x1ed));
        index.AddEntry(new LayerIndexEntry("/sys", InodeType.Directory, 0x1ed));
        index.AddEntry(new LayerIndexEntry("/system/bin/init", InodeType.File, 0x1ed));
        AndroidBootStorage.PrepareIndex(index, nativeGraphicsSysfs: true);
        var type = FileSystemRegistry.Get("layerfs")!;
        var lower = type.CreateFileSystem(runtime.DeviceNumbers, memory).ReadSuper(type, 0, "android",
            new LayerMountOptions { Index = index });
        runtime.Syscalls.MountRoot(lower, new SyscallManager.RootMountOptions { FsType = "layerfs", Options = "ro,relatime" });
        try
        {
            runtime.Syscalls.MountStandardDev(ensureMountPoint: false);
            foreach (var mount in AndroidBootStorage.Mounts(runtime, nativeGraphicsSysfs: true).ToArray())
                ContainerStorageMounts.Mount(runtime, mount);
            ContainerGraphics.Mount(runtime.Syscalls, scheduler, null, null, false, false, null,
                new VirtualDrmScanout(960, 540), null, NullLogger.Instance);
            Assert.Equal("tmpfs", runtime.Syscalls.PathWalk("/sys").Mount!.FsType);
            Assert.True(runtime.Syscalls.PathWalk("/sys/class/drm").Mount!.IsReadOnly);
            Assert.True(runtime.Syscalls.PathWalk("/sys/class/drm/card0/dev").IsValid);
            Assert.True(runtime.Syscalls.PathWalk("/system/bin/init").Mount!.IsReadOnly);
        }
        finally { runtime.Syscalls.Close(); }

        var nonempty = new LayerIndex();
        nonempty.AddEntry(new LayerIndexEntry("/sys", InodeType.Directory, 0x1ed));
        nonempty.AddEntry(new LayerIndexEntry("/sys/old-state", InodeType.File, 0x1a4));
        Assert.Throws<ContainerConfigurationException>(() =>
            AndroidBootStorage.PrepareIndex(nonempty, nativeGraphicsSysfs: true));
    }

    [Fact]
    public void ExportProducesStoppedVolumePaxArchiveWithIdentityAndMetadata()
    {
        using var workspace = new TestWorkspace("podish-data-export-");
        var store = workspace.GetPath("silk");
        var archive = workspace.GetPath("data.tar.gz");
        byte[] contents = [1, 2, 0, 255, 3];
        byte[] xattr = [0, 255, 10];

        using (var lease = ContainerStorageMounts.AcquireVolumeLease(store))
        using (var memory = new MemoryRuntimeContext())
        {
            var devices = new DeviceNumberManager();
            var type = new FileSystemType { Name = "silkfs", Factory = d => new SilkFileSystem(d, memory) };
            var sb = type.CreateFileSystem(devices, memory).ReadSuper(type, 0, store, null);
            var mount = new Mount(sb, sb.Root);
            mount.Get();
            try
            {
                var root = sb.Root;
                var inode = root.Inode!;
                var file = new Dentry(FsName.FromString("data.bin"), null, root, sb);
                Assert.Equal(0, inode.Create(file, 0x1A0, 1000, 1001)); // 0640
                var open = new LinuxFile(file, FileFlags.O_WRONLY, mount);
                try
                {
                    file.Inode!.Open(open);
                    Assert.Equal(contents.Length, file.Inode.WriteFromHost(null, open, contents, 0));
                }
                finally
                {
                    open.Close();
                }
                file.Inode!.MTime = DateTime.UnixEpoch.AddSeconds(12345);
                Assert.Equal(0, file.Inode.SetXAttr("user.binary", xattr, 0));

                var hard = new Dentry(FsName.FromString("hardlink"), null, root, sb);
                Assert.Equal(0, inode.Link(hard, file.Inode));
                var sym = new Dentry(FsName.FromString("symlink"), null, root, sb);
                Assert.Equal(0, inode.Symlink(sym, "data.bin", 2000, 2001));
                Assert.ThrowsAny<IOException>(() => DataVolumeArchive.ExportNativeSilkFs(store, archive));
                Assert.False(File.Exists(archive));
            }
            finally
            {
                mount.Put();
            }
        }

        DataVolumeArchive.ExportNativeSilkFs(store, archive);
        Assert.Throws<IOException>(() => DataVolumeArchive.ExportNativeSilkFs(store, archive));
        Assert.Throws<ArgumentException>(() =>
            DataVolumeArchive.ExportNativeSilkFs(store, Path.Combine(store, "bad.tar")));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(archive));

        using var fileStream = File.OpenRead(archive);
        using var gzip = new GZipStream(fileStream, CompressionMode.Decompress);
        using var reader = new TarReader(gzip);
        var entries = new Dictionary<string, TarEntry>();
        while (reader.GetNextEntry(copyData: true) is { } e) entries.Add(e.Name, e);

        var data = Assert.IsType<PaxTarEntry>(entries["./data.bin"]);
        Assert.Equal(1000, data.Uid);
        Assert.Equal(1001, data.Gid);
        Assert.Equal((UnixFileMode)0x1A0, data.Mode);
        Assert.Equal(DateTimeOffset.UnixEpoch.AddSeconds(12345), data.ModificationTime);
        Assert.Equal(Convert.ToBase64String(xattr).TrimEnd('='), data.ExtendedAttributes["LIBARCHIVE.xattr.user.binary"]);
        using var copy = new MemoryStream();
        data.DataStream!.CopyTo(copy);
        Assert.Equal(contents, copy.ToArray());
        Assert.Equal(TarEntryType.HardLink, entries["./hardlink"].EntryType);
        Assert.Equal("./data.bin", entries["./hardlink"].LinkName);
        Assert.Equal(TarEntryType.SymbolicLink, entries["./symlink"].EntryType);
        Assert.Equal("data.bin", entries["./symlink"].LinkName);
    }
}
