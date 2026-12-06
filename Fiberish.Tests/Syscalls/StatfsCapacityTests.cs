using System.Buffers.Binary;
using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.VFS;
using Xunit;

namespace Fiberish.Tests.Syscalls;

public class StatfsCapacityTests
{
    private const uint PathAddress = 0x10000, StatAddress = 0x11000, DataAddress = 0x12000;
    private const ulong LimitBlocks = 8 * 1024 * 1024 / LinuxConstants.PageSize;

    private static SyscallTestEnv Create(GuestArchitecture architecture, string? options)
        => new(context => (TmpfsSuperBlock)new Tmpfs(memoryContext: context)
            .ReadSuper(new FileSystemType { Name = "tmpfs" }, 0, "capacity-test", options), architecture);

    private static FileSystemCapacity ReadCapacity(SyscallTestEnv env, bool wide = false)
    {
        Span<byte> data = stackalloc byte[120];
        Assert.True(env.Engine.CopyFromUser(StatAddress, data));
        if (env.Engine.IsAArch64)
        {
            Assert.Equal(0x01021994UL, BinaryPrimitives.ReadUInt64LittleEndian(data));
            Assert.Equal((ulong)LinuxConstants.PageSize, BinaryPrimitives.ReadUInt64LittleEndian(data[8..]));
            return new(BinaryPrimitives.ReadUInt64LittleEndian(data[16..]),
                BinaryPrimitives.ReadUInt64LittleEndian(data[24..]), BinaryPrimitives.ReadUInt64LittleEndian(data[32..]));
        }
        Assert.Equal(0x01021994u, BinaryPrimitives.ReadUInt32LittleEndian(data));
        Assert.Equal((uint)LinuxConstants.PageSize, BinaryPrimitives.ReadUInt32LittleEndian(data[4..]));
        return wide ? new(BinaryPrimitives.ReadUInt64LittleEndian(data[8..]),
            BinaryPrimitives.ReadUInt64LittleEndian(data[16..]), BinaryPrimitives.ReadUInt64LittleEndian(data[24..]))
            : new(BinaryPrimitives.ReadUInt32LittleEndian(data[8..]), BinaryPrimitives.ReadUInt32LittleEndian(data[12..]),
                BinaryPrimitives.ReadUInt32LittleEndian(data[16..]));
    }

    [Theory]
#if FIBER_GUEST_AARCH64
    [InlineData(GuestArchitecture.AArch64, false)]
#endif
#if FIBER_GUEST_I386
    [InlineData(GuestArchitecture.I386, false)]
    [InlineData(GuestArchitecture.I386, true)]
#endif
    public void PathAndFdReportActualTmpfsQuotaAndUsage(GuestArchitecture architecture, bool wide)
    {
        using var env = Create(architecture, "size=8M");
        env.PutString(PathAddress, "/data-file");
        var fd = env.Invoke("SysOpen", PathAddress, (uint)(FileFlags.O_CREAT | FileFlags.O_RDWR), 0x1a4);
        Assert.True(fd >= 0);
        int PathStat() => wide ? env.Invoke("SysStatfs64", PathAddress, 84, StatAddress)
            : env.Invoke("SysStatfs", PathAddress, StatAddress);
        int FdStat() => wide ? env.Invoke("SysFstatfs64", (uint)fd, 84, StatAddress)
            : env.Invoke("SysFstatfs", (uint)fd, StatAddress);
        Assert.Equal(0, PathStat());
        Assert.Equal(new FileSystemCapacity(LimitBlocks, LimitBlocks, LimitBlocks), ReadCapacity(env, wide));
        Assert.True(env.Engine.CopyToUser(DataAddress, new byte[LinuxConstants.PageSize]));
        Assert.Equal(LinuxConstants.PageSize, env.Invoke("SysWrite", (uint)fd, DataAddress, LinuxConstants.PageSize));
        Assert.Equal(0, PathStat());
        var used = ReadCapacity(env, wide);
        Assert.Equal(new FileSystemCapacity(LimitBlocks, LimitBlocks - 1, LimitBlocks - 1), used);
        Assert.Equal(0, FdStat());
        Assert.Equal(used, ReadCapacity(env, wide));
        Assert.Equal(0, env.Invoke("SysFtruncate", (uint)fd, 0));
        Assert.Equal(0, FdStat());
        Assert.Equal(new FileSystemCapacity(LimitBlocks, LimitBlocks, LimitBlocks), ReadCapacity(env, wide));
        // The same mounted filesystem flags and capacity are available via
        // the respective path and fd ABI; no synthetic success on copyout.
        env.Sm.Root.Mount!.Flags |= LinuxConstants.MS_RDONLY;
        Assert.Equal(0, PathStat());
        Span<byte> flags = stackalloc byte[120];
        Assert.True(env.Engine.CopyFromUser(StatAddress, flags));
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(flags[(env.Engine.IsAArch64 ? 80 : wide ? 64 : 44)..]) & 1u);
        Assert.Equal(-(int)Errno.EFAULT, wide ? env.Invoke("SysStatfs64", PathAddress, 84, 0)
            : env.Invoke("SysStatfs", PathAddress, 0));
        Assert.Equal(0, env.Invoke("SysClose", (uint)fd));
    }

    [Fact]
    public void UncappedTmpfsUsesActualRuntimeQuotaAndTrackedMemory()
    {
        using var context = new MemoryRuntimeContext();
        context.MemoryQuotaBytes = 16 * 1024 * 1024;
        var sb = (TmpfsSuperBlock)new Tmpfs(memoryContext: context)
            .ReadSuper(new FileSystemType { Name = "tmpfs" }, 0, "capacity-test", null);
        var actual = sb.GetCapacity();
        Assert.Equal((ulong)(context.MemoryQuotaBytes / LinuxConstants.PageSize), actual.Blocks);
        Assert.Equal((ulong)(Math.Max(0, context.MemoryQuotaBytes - context.GetTotalTrackedBytes()) /
                            LinuxConstants.PageSize), actual.AvailableBlocks);
        context.MemoryQuotaBytes = 0;
        Assert.Equal(default, sb.GetCapacity());
    }

    [Fact]
    public void OverlayUsesRealWritableUpperCapacity()
    {
        using var context = new MemoryRuntimeContext();
        var tmpfs = new Tmpfs(memoryContext: context);
        var type = new FileSystemType { Name = "tmpfs" };
        var lower = tmpfs.ReadSuper(type, 0, "lower", "size=1M");
        var upper = (TmpfsSuperBlock)tmpfs.ReadSuper(type, 0, "upper", "size=8M");
        var overlay = new OverlaySuperBlock(new FileSystemType { Name = "overlay" }, [lower], upper,
            memoryContext: context);
        Assert.Equal(new FileSystemCapacity(LimitBlocks, LimitBlocks, LimitBlocks), overlay.GetCapacity());
        Assert.True(upper.TryReserveDataBytes(LinuxConstants.PageSize));
        Assert.Equal(upper.GetCapacity(), overlay.GetCapacity());
        Assert.Equal(LimitBlocks - 1, overlay.GetCapacity().AvailableBlocks);
        upper.ReleaseDataBytes(LinuxConstants.PageSize);
    }

    [Fact]
    public void ImmutableLayerReportsIndexedLogicalBlocksAndNoFreeSpace()
    {
        using var context = new MemoryRuntimeContext();
        var index = new LayerIndex();
        index.AddEntry(new LayerIndexEntry("/a", InodeType.File, 0x1a4, Size: 1));
        index.AddEntry(new LayerIndexEntry("/b", InodeType.File, 0x1a4, Size: 4097));
        var layer = new LayerFileSystem(memoryContext: context).ReadSuper(
            new FileSystemType { Name = "layerfs" }, 0, "layer", new LayerMountOptions { Index = index });
        Assert.Equal(new FileSystemCapacity(3, 0, 0), layer.GetCapacity());
    }

    [Fact]
    public void DiskBackendsUseTheActualBackingVolume()
    {
        var path = Path.Combine(Path.GetTempPath(), $"statfs-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        try
        {
            using var context = new MemoryRuntimeContext();
            var host = new Hostfs(memoryContext: context).ReadSuper(new FileSystemType { Name = "hostfs" }, 0, path, null);
            Assert.Equal(default, FileSystemCapacity.ForHostPath(Path.Combine(path, "missing")));
            var actual = host.GetCapacity();
            Assert.True(actual.Blocks > 0);
            if (!OperatingSystem.IsWindows())
                Assert.Equal((ulong)new DriveInfo(path).TotalSize / LinuxConstants.PageSize, actual.Blocks);
            Assert.True(actual.AvailableBlocks <= actual.FreeBlocks && actual.FreeBlocks <= actual.Blocks);
            // Both backends are created on the same actual test volume.
            using var silk = (SilkSuperBlock)new SilkFileSystem(memoryContext: context)
                .ReadSuper(new FileSystemType { Name = "silkfs" }, 0, Path.Combine(path, "silk"), null);
            var lower = new Tmpfs(memoryContext: context).ReadSuper(new FileSystemType { Name = "tmpfs" }, 0, "lower", null);
            var overlay = new OverlaySuperBlock(new FileSystemType { Name = "overlay" }, [lower], silk,
                memoryContext: context);
            var disk = overlay.GetCapacity();
            Assert.Equal(actual.Blocks, disk.Blocks);
            Assert.True(disk.AvailableBlocks <= disk.FreeBlocks && disk.FreeBlocks <= disk.Blocks);
        }
        finally
        {
            Directory.Delete(path, true);
        }
    }
}
