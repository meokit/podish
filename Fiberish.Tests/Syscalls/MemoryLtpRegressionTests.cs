using System.Reflection;
using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.Syscalls;
using Fiberish.VFS;
using Xunit;

namespace Fiberish.Tests.Syscalls;

public sealed partial class LtpRegressionTests
{
    private const uint MemoryBase = 0x30000000;
    private const uint MemoryTarget = 0x31000000;
    private const uint Page = LinuxConstants.PageSize;

    [Theory]
    [InlineData(0u, 1u)]
    [InlineData(1u, 1u)]
    [InlineData(2u, 1u)]
    [InlineData(3u, 1u)]
    [InlineData(0u, 2u)]
    [InlineData(1u, 2u)]
    [InlineData(2u, 2u)]
    [InlineData(3u, 2u)]
    public async Task Mmap_WriteOnlyDescriptorAlwaysReturnsEacces(uint prot, uint flags)
    {
        using var env = new TestEnv();
        await env.CreateFile();
        var fd = await env.Call("SysOpen", 0x10000, (uint)FileFlags.O_WRONLY);
        Assert.Equal(-(int)Errno.EACCES,
            await env.Call("SysMmap2", 0, Page, prot, flags, (uint)fd));
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(4096u)]
    public async Task Mmap_InvalidFdPrecedesLengthValidation(uint length)
    {
        using var env = new TestEnv();
        var fd = await env.CreateFile();
        Assert.Equal(0, await env.Call("SysClose", (uint)fd));
        Assert.Equal(-(int)Errno.EBADF,
            await env.Call("SysMmap2", 0, length, 1, 1, (uint)fd));
    }

    [Fact]
    public async Task Mmap_SharedValidateRejectsUnknownFlags_ButLegacySharedIgnoresThem()
    {
        using var env = new TestEnv();
        var fd = (uint)await env.CreateFile();
        Assert.Equal(-(int)Errno.EOPNOTSUPP,
            await env.Call("SysMmap2", 0, Page, 1, 3 | 0x400, fd));
        var address = (uint)await env.Call("SysMmap2", 0, Page, 1, 1 | 0x400, fd);
        Assert.True(address < 0xFFFFF000u);
        address = (uint)await env.Call("SysMmap2", 0, Page, 1, 3, fd);
        Assert.True(address < 0xFFFFF000u);
        Assert.NotEqual((MapFlags)0, env.Vma.FindVmArea(address)!.Flags & MapFlags.Shared);
        Assert.Equal((MapFlags)0, env.Vma.FindVmArea(address)!.Flags & MapFlags.Private);
    }

    [Fact]
    public async Task Mmap_NonFixedHintIsRoundedDown()
    {
        using var env = new TestEnv();
        Assert.Equal(MemoryBase, (uint)await env.Call("SysMmap2", MemoryBase + 123, Page, 3, 0x22));
        Assert.Equal(-(int)Errno.EINVAL,
            await env.Call("SysMmap2", MemoryTarget + 123, Page, 3, 0x32));
    }

    [Theory]
    [InlineData(uint.MaxValue)]
    [InlineData(0xFFFFFFFEu)]
    public async Task Munmap_OverflowingLengthFailsWithoutUnmapping(uint length)
    {
        using var env = new TestEnv();
        MapAnonymous(env, MemoryBase, Page);
        Assert.Equal(-(int)Errno.EINVAL, await env.Call("SysMunmap", MemoryBase, length));
        Assert.NotNull(env.Vma.FindVmArea(MemoryBase));
    }

    [Theory]
    [InlineData(1u, 0u, -(int)Errno.EINVAL)]
    [InlineData(1u, 4u, -(int)Errno.EINVAL)]
    [InlineData(0u, 5u, -(int)Errno.EINVAL)]
    [InlineData(0u, 8u, -(int)Errno.EINVAL)]
    [InlineData(0u, uint.MaxValue, -(int)Errno.EINVAL)]
    public async Task Msync_RejectsBadAlignmentAndFlags(uint offset, uint flags, int expected)
    {
        using var env = new TestEnv();
        MapAnonymous(env, MemoryBase, Page);
        Assert.Equal(expected, await env.Call("SysMsync", MemoryBase + offset, Page, flags));
    }

    [Fact]
    public async Task Msync_UnmappedHoleReturnsEnomem_AndZeroLengthSucceeds()
    {
        using var env = new TestEnv();
        MapAnonymous(env, MemoryBase, Page);
        MapAnonymous(env, MemoryBase + 2 * Page, Page);
        Assert.Equal(-(int)Errno.ENOMEM, await env.Call("SysMsync", MemoryBase, 3 * Page, 4));
        Assert.Equal(0, await env.Call("SysMsync", MemoryTarget, 0, 4));
        Assert.Equal(0, await env.Call("SysMsync", 0xFFFFF000u, 0, 4));
    }

    [Theory]
    [InlineData(0u, -(int)Errno.EFAULT)]
    [InlineData(0xDEAD0000u, -(int)Errno.EFAULT)]
    public async Task Memfd_NameMustBeReadable(uint name, int expected)
    {
        using var env = new TestEnv();
        Assert.Equal(expected, await env.Call("SysMemfdCreate", name));
    }

    [Theory]
    [InlineData(249, 0)]
    [InlineData(250, -(int)Errno.EINVAL)]
    [InlineData(2047, -(int)Errno.EINVAL)]
    public async Task Memfd_NameLimitIs249Bytes(int length, int expected)
    {
        using var env = new TestEnv();
        env.WriteString(0x10000, new string('a', length));
        var rc = await env.Call("SysMemfdCreate", 0x10000);
        if (expected == 0) Assert.True(rc >= 0);
        else Assert.Equal(expected, rc);
    }

    [Fact]
    public async Task Memfd_NameIsByteLimited_AndTerminatorAtPageBoundaryDoesNotOverread()
    {
        using var env = new TestEnv();
        env.WriteString(0x10000, new string('é', 125)); // 250 UTF-8 bytes
        Assert.Equal(-(int)Errno.EINVAL, await env.Call("SysMemfdCreate", 0x10000));
        env.WriteString(0x15FFE, "x");
        Assert.True(await env.Call("SysMemfdCreate", 0x15FFE) >= 0);
    }

    [Fact]
    public async Task ProcSelfMounts_UsesActualNamespaceAndIsEnumerated()
    {
        using var env = new TestEnv();
        env.Syscalls.MountStandardProc();
        var dir = env.Syscalls.PathWalk($"/proc/{env.Process.TGID}").Dentry!;
        Assert.Contains(((IContextualDirectoryInode)dir.Inode!).GetEntries(env.Task), entry => entry.Name == "mounts");
        env.WriteString(0x10000, "/proc/self/mounts");
        var fd = (uint)await env.Call("SysOpen", 0x10000);
        var count = await env.Call("SysRead", fd, 0x12000, Page);
        Assert.True(count > 0);
        Assert.Equal(Fiberish.Syscalls.ProcFsManager.GenerateMounts(env.Syscalls),
            System.Text.Encoding.UTF8.GetString(env.Read(0x12000, count)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MemoryFault_ProtNoneMustNotBeReportedHandled(bool shared)
    {
        using var env = new TestEnv();
        env.Vma.Mmap(MemoryBase, Page, Protection.None,
            (shared ? MapFlags.Shared : MapFlags.Private) | MapFlags.Anonymous | MapFlags.Fixed,
            null, 0, "[no-access]", env.Engine);
        Assert.Equal(FaultResult.Segv, env.Vma.HandleFaultDetailed(MemoryBase, false, env.Engine));
        Assert.Equal(FaultResult.Segv, env.Vma.HandleFaultDetailed(MemoryBase, true, env.Engine));
    }

    [Theory]
    [InlineData(4096u)]
    [InlineData(8192u)]
    public async Task Mremap_FixedMustMoveEvenWhenNotGrowing(uint newLength)
    {
        using var env = new TestEnv();
        MapAnonymous(env, MemoryBase, 2 * Page);
        MapAnonymous(env, MemoryTarget, 2 * Page);
        Assert.True(env.Engine.CopyToUser(MemoryBase, new byte[] { 0xA5 }));
        Assert.Equal(MemoryTarget,
            (uint)await env.Call("SysMremap", MemoryBase, 2 * Page, newLength, 3, MemoryTarget));
        Assert.Null(env.Vma.FindVmArea(MemoryBase));
        Assert.Equal((byte)0xA5, env.Read(MemoryTarget, 1)[0]);
    }

    [Fact]
    public async Task Mremap_OverlappingFixedRangesFailBeforeAnyUnmapping()
    {
        using var env = new TestEnv();
        MapAnonymous(env, MemoryBase, 3 * Page);
        Assert.Equal(-(int)Errno.EINVAL,
            await env.Call("SysMremap", MemoryBase, 2 * Page, 2 * Page, 3, MemoryBase + Page));
        Assert.Equal(MemoryBase + 3 * Page, env.Vma.FindVmArea(MemoryBase)!.End);
    }

    [Fact]
    public async Task Mremap_RejectsFixedNullTargetAndPrivateZeroSizeClone()
    {
        using var env = new TestEnv();
        MapAnonymous(env, MemoryBase, Page);
        Assert.Equal(-(int)Errno.EPERM, await env.Call("SysMremap", MemoryBase, Page, Page, 3, 0));
        Assert.Equal(-(int)Errno.EINVAL, await env.Call("SysMremap", MemoryBase, 0, Page, 1));
        Assert.NotNull(env.Vma.FindVmArea(MemoryBase));
    }

    [Fact]
    public async Task Mprotect_SharedReadOnlyFileCannotGainWritePermission()
    {
        using var env = new TestEnv();
        var fd = (uint)await env.CreateFile();
        Assert.Equal(0, await env.Call("SysFtruncate", fd, Page));
        fd = (uint)await env.Call("SysOpen", 0x10000, (uint)FileFlags.O_RDONLY);
        Assert.Equal(MemoryBase, (uint)await env.Call("SysMmap2", MemoryBase, Page, 1, 0x11, fd));
        Assert.Equal(-(int)Errno.EACCES, await env.Call("SysMprotect", MemoryBase, Page, 3));
        Assert.Equal(Protection.Read, env.Vma.FindVmArea(MemoryBase)!.Perms);
    }

    [Fact]
    public async Task Munmap_SplittingMiddleAtMaxMapCountFailsWithEnomem()
    {
        using var env = new TestEnv();
        var initialVmas = env.Vma.VMAs.Count;
        env.Syscalls.MemoryContext.MaxMapCount = initialVmas + 9;
        for (uint i = 0; i < 9; i++)
        {
            var addr = 0x10000000u + i * 3 * Page;
            Assert.Equal(addr, (uint)await env.Call("SysMmap2", addr, 3 * Page, 0, 0x32, uint.MaxValue));
        }

        // At max_map_count: unmapping middle page splits 1 VMA into 2, exceeding limit
        Assert.Equal(-(int)Errno.ENOMEM, await env.Call("SysMunmap", 0x10000000u + Page, Page));

        // Full removal does not split and succeeds
        Assert.Equal(0, await env.Call("SysMunmap", 0x10000000u, 3 * Page));

        // Now we are at initialVmas + 8: middle split is allowed
        Assert.Equal(0, await env.Call("SysMunmap", 0x10000000u + 3 * Page + Page, Page));
    }

    [Fact]
    public async Task RemapFilePages_ReordersSharedFileOffset()
    {
        using var env = new TestEnv();
        var fd = (uint)await env.CreateFile();
        Assert.Equal(0, await env.Call("SysFtruncate", fd, 3 * Page));
        Assert.True(env.Engine.CopyToUser(0x10000, new byte[] { 0x11, 0x22, 0x33 }));
        Assert.Equal(1, await env.Call("SysPWrite", fd, 0x10000, 1, 0));
        env.Engine.CopyToUser(0x10000, new byte[] { 0x44 });
        Assert.Equal(1, await env.Call("SysPWrite", fd, 0x10000, 1, Page));
        env.Engine.CopyToUser(0x10000, new byte[] { 0x77 });
        Assert.Equal(1, await env.Call("SysPWrite", fd, 0x10000, 1, 2 * Page));

        var mapped = (uint)await env.Call("SysMmap2", MemoryBase, 3 * Page, 3, 1, fd);
        Assert.Equal(MemoryBase, mapped);

        // Access page 0 -> should read 0x11
        Assert.Equal((byte)0x11, env.Read(MemoryBase, 1)[0]);
        // Access page 1 -> should read 0x44
        Assert.Equal((byte)0x44, env.Read(MemoryBase + Page, 1)[0]);

        // Remap page 0 to file pgoff 2 (0x77)
        Assert.Equal(0, await env.Call("SysRemapFilePages", MemoryBase, Page, 0, 2, 0));
        Assert.Equal((byte)0x77, env.Read(MemoryBase, 1)[0]);

        // Remap page 1 to file pgoff 0 (0x11)
        Assert.Equal(0, await env.Call("SysRemapFilePages", MemoryBase + Page, Page, 0, 0, 0));
        Assert.Equal((byte)0x11, env.Read(MemoryBase + Page, 1)[0]);
    }

    [Fact]
    public async Task Mremap_ProtNoneRangeMovesWithoutReadingOrEfault()
    {
        using var env = new TestEnv();
        var mapped = (uint)await env.Call("SysMmap2", MemoryBase, Page, 0, 0x32, uint.MaxValue);
        Assert.Equal(MemoryBase, mapped);

        // Moving PROT_NONE mapping with MREMAP_FIXED | MREMAP_MAYMOVE must not fail with EFAULT
        var remapped = (uint)await env.Call("SysMremap", MemoryBase, Page, Page, 3, MemoryTarget);
        Assert.Equal(MemoryTarget, remapped);
        Assert.Null(env.Vma.FindVmArea(MemoryBase));
        var targetVma = env.Vma.FindVmArea(remapped);
        Assert.NotNull(targetVma);
        Assert.Equal(Protection.None, targetVma!.Perms);
    }

    [Fact]
    public async Task Mremap_SparseLazyAnonymousMovesWithoutAllocatingUntouchedPages()
    {
        using var env = new TestEnv();
        const uint numPages = 64;
        var mapped = (uint)await env.Call("SysMmap2", MemoryBase, numPages * Page, 3, 0x32, uint.MaxValue);
        Assert.Equal(MemoryBase, mapped);

        // Touch only page 0 and page 63
        Assert.True(env.Engine.CopyToUser(MemoryBase, new byte[] { 0x55 }));
        Assert.True(env.Engine.CopyToUser(MemoryBase + 63 * Page, new byte[] { 0xAA }));

        var beforeCow = env.Syscalls.MemoryContext.GetAllocationClassStats().Single(s => s.Class == AllocationClass.Cow).AllocatedPages;
        var beforeAnon = env.Syscalls.MemoryContext.GetAllocationClassStats().Single(s => s.Class == AllocationClass.Anonymous).AllocatedPages;

        // Move the sparse 64-page mapping to MemoryTarget
        var remapped = (uint)await env.Call("SysMremap", MemoryBase, numPages * Page, numPages * Page, 3, MemoryTarget);
        Assert.Equal(MemoryTarget, remapped);

        // Verified touched pages have their data
        Assert.Equal((byte)0x55, env.Read(remapped, 1)[0]);
        Assert.Equal((byte)0xAA, env.Read(remapped + 63 * Page, 1)[0]);

        // Verified untouched pages did not cause 62 new page allocations
        var afterCow = env.Syscalls.MemoryContext.GetAllocationClassStats().Single(s => s.Class == AllocationClass.Cow).AllocatedPages;
        var afterAnon = env.Syscalls.MemoryContext.GetAllocationClassStats().Single(s => s.Class == AllocationClass.Anonymous).AllocatedPages;
        Assert.True((afterCow - beforeCow) + (afterAnon - beforeAnon) <= 4);
    }

    [Fact]
    public async Task Mincore_UntouchedAnonymousReportsNonResident()
    {
        using var env = new TestEnv();
        var addr = (uint)await env.Call("SysMmap2", MemoryBase, 3 * Page, 3, 0x32, uint.MaxValue);
        Assert.Equal(MemoryBase, addr);
        var vma = env.Vma.FindVmArea(addr);
        Assert.NotNull(vma);
        Assert.False(vma!.IsFileBacked);
        Assert.Null(vma.VmAnonVma);

        var vecAddr = 0x14000u;
        var rc = await env.Call("SysMincore", addr, 3 * Page, vecAddr);
        Assert.Equal(0, rc);
        var vec = env.Read(vecAddr, 3);
        Assert.Equal(0, vec[0]);
        Assert.Equal(0, vec[1]);
        Assert.Equal(0, vec[2]);
    }

    [Fact]
    public async Task Mremap_GrowingIntoOwnVmaTailWithoutMayMoveFails()
    {
        using var env = new TestEnv();
        MapAnonymous(env, MemoryBase, 2 * Page);
        Assert.Equal(-(int)Errno.ENOMEM, await env.Call("SysMremap", MemoryBase, Page, 2 * Page));
    }

    [Fact]
    public async Task Mremap_GrowsAnonymousMappingAfterRestoringProtectionOnASplit()
    {
        using var env = new TestEnv();
        MapAnonymous(env, MemoryBase, 2 * Page);
        MapAnonymous(env, MemoryBase + 2 * Page, Page);
        Assert.True(env.Engine.CopyToUser(MemoryBase, new byte[] { 0x41 }));
        Assert.True(env.Engine.CopyToUser(MemoryBase + Page, new byte[] { 0x42 }));

        Assert.Equal(0, await env.Call("SysMprotect", MemoryBase + Page, Page, 1));
        Assert.Equal(-(int)Errno.EFAULT,
            await env.Call("SysMremap", MemoryBase, 2 * Page, 4 * Page, 1));
        Assert.Equal(0, await env.Call("SysMprotect", MemoryBase, 2 * Page, 3));
        Assert.Equal(-(int)Errno.EFAULT,
            await env.Call("SysMremap", MemoryBase, 3 * Page, 4 * Page, 1));

        using var childCpu = env.Engine.Clone(false);
        var childMemory = env.Vma.Clone();
        var childSyscalls = new SyscallManager(childCpu, childMemory, 0);
        try
        {
            childMemory.RebuildPageBindingsFromNative(childCpu, childMemory.VMAs);
            childCpu.PageFaultResolver = (fault, write) => childMemory.HandleFault(fault, write, childCpu);
            var mremap = typeof(SyscallManager).GetMethod("SysMremap", BindingFlags.Instance | BindingFlags.NonPublic)!;
            Assert.Equal(MemoryTarget, (uint)await (ValueTask<int>)mremap.Invoke(childSyscalls,
                [childCpu, MemoryBase, 2 * Page, 4 * Page, 3u, MemoryTarget, 0u])!);
            var bytes = new byte[1];
            Assert.True(childCpu.CopyFromUser(MemoryTarget, bytes));
            Assert.Equal(0x41, bytes[0]);
            Assert.True(childCpu.CopyFromUser(MemoryTarget + Page, bytes));
            Assert.Equal(0x42, bytes[0]);
            Assert.Null(childMemory.FindVmArea(MemoryBase));
        }
        finally
        {
            childSyscalls.Close();
            childMemory.Clear(childCpu);
        }

        // The neighboring mapping forces relocation, including migration of both split pages.
        var address = await env.Call("SysMremap", MemoryBase, 2 * Page, 4 * Page, 1);
        var remapped = unchecked((uint)address);
        Assert.True(env.Vma.FindVmArea(remapped) != null, $"mremap returned {address}");
        Assert.Null(env.Vma.FindVmArea(MemoryBase));
        Assert.NotNull(env.Vma.FindVmArea(MemoryBase + 2 * Page));
        Assert.Equal(0x41, env.Read(remapped, 1)[0]);
        Assert.Equal(0x42, env.Read(remapped + Page, 1)[0]);
        Assert.Equal(0, env.Read(remapped + 3 * Page, 1)[0]);
    }

    [Fact]
    public async Task Mremap_FileBackedMiddleSliceMovesWithCorrectOffset()
    {
        using var env = new TestEnv();
        var fd = (uint)await env.CreateFile();
        Assert.Equal(0, await env.Call("SysFtruncate", fd, 3 * Page));
        Assert.Equal(MemoryBase, (uint)await env.Call("SysMmap2", MemoryBase, 3 * Page, 3, 0x11, fd));
        Assert.True(env.Engine.CopyToUser(MemoryBase + Page, new byte[] { 0x5A }));
        Assert.Equal(MemoryTarget,
            (uint)await env.Call("SysMremap", MemoryBase + Page, Page, Page, 3, MemoryTarget));
        Assert.Equal((byte)0x5A, env.Read(MemoryTarget, 1)[0]);
        Assert.Null(env.Vma.FindVmArea(MemoryBase + Page));
        Assert.NotNull(env.Vma.FindVmArea(MemoryBase));
        Assert.NotNull(env.Vma.FindVmArea(MemoryBase + 2 * Page));
    }

    private static void MapAnonymous(TestEnv env, uint address, uint length)
    {
        env.Vma.Mmap(address, length, Protection.Read | Protection.Write,
            MapFlags.Private | MapFlags.Anonymous | MapFlags.Fixed, null, 0, "[memory-ltp]", env.Engine);
    }

    [Fact]
    public async Task FilePastEof_QueuesOnlySigbusWhenCpuReportsSameFault()
    {
        using var env = new TestEnv();
        var fd = (uint)await env.CreateFile();
        Assert.Equal(MemoryBase, (uint)await env.Call("SysMmap2", MemoryBase, Page, 3, 0x11, fd));
        var memoryFault = typeof(FiberTask).GetMethod("HandlePageFault", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var cpuFault = typeof(FiberTask).GetMethod("HandleCpuFault", BindingFlags.NonPublic | BindingFlags.Instance)!;
        Assert.True((bool)memoryFault.Invoke(env.Task, [MemoryBase, true])!);
        cpuFault.Invoke(env.Task, null);
        Assert.Equal(1UL << ((int)Signal.SIGBUS - 1), env.Task.PendingSignals);
        Assert.False(env.Task.Exited);
    }

    [Theory]
    [InlineData(100u)]
    [InlineData(101u)]
    public async Task Madvise_UnsupportedHardwarePoisonDoesNotPretendSuccess(uint advice)
    {
        using var env = new TestEnv();
        MapAnonymous(env, MemoryBase, Page);
        Assert.Equal(-(int)Errno.EINVAL, await env.Call("SysMadvise", MemoryBase, Page, advice));
    }

    [Theory]
    [InlineData("SysWrite")]
    [InlineData("SysPWrite")]
    [InlineData("SysWriteV")]
    [InlineData("SysPWriteV")]
    public async Task Memfd_WriteSealAppliesToMappedIoFastPath(string syscall)
    {
        using var env = new TestEnv();
        env.WriteString(0x10000, "sealed");
        var fd = (uint)await env.Call("SysMemfdCreate", 0x10000, 2);
        Assert.Equal(0, await env.Call("SysFtruncate", fd, Page));
        Assert.Equal(0, await env.Call("SysFcntl64", fd, 1033, 8));
        env.WriteString(0x12000, "test");
        env.WriteIovec(0x11000, 0x12000, 4);
        var pointer = syscall.EndsWith('V') ? 0x11000u : 0x12000u;
        var count = syscall.EndsWith('V') ? 1u : 4u;
        Assert.Equal(-(int)Errno.EPERM, await env.Call(syscall, fd, pointer, count));
        Assert.Equal(0, env.Syscalls.GetFD((int)fd)!.Position);
    }

    [Theory]
    [InlineData(1u)]
    [InlineData(3u)]
    public async Task Memfd_CannotAddWriteSealWhileSharedWritableCapableMappingExists(uint prot)
    {
        using var env = new TestEnv();
        env.WriteString(0x10000, "mapped");
        var fd = (uint)await env.Call("SysMemfdCreate", 0x10000, 2);
        Assert.Equal(0, await env.Call("SysFtruncate", fd, Page));
        Assert.Equal(MemoryBase, (uint)await env.Call("SysMmap2", MemoryBase, Page, prot, 0x11, fd));
        Assert.Equal(-(int)Errno.EBUSY, await env.Call("SysFcntl64", fd, 1033, 8));
        Assert.Equal(0, await env.Call("SysFcntl64", fd, 1034));
        Assert.Equal(0, await env.Call("SysMunmap", MemoryBase, Page));
        Assert.Equal(0, await env.Call("SysFcntl64", fd, 1033, 8));
        Assert.Equal(-(int)Errno.EPERM, await env.Call("SysMmap2", MemoryBase, Page, 3, 0x11, fd));
    }

    [Fact]
    public async Task RemapFilePages_RejectsNonZeroProt_AndDoesNotEscalateReadOnlyFd()
    {
        using var env = new TestEnv();
        var fd = (uint)await env.CreateFile();
        Assert.Equal(0, await env.Call("SysFtruncate", fd, Page));
        Assert.Equal(0, await env.Call("SysClose", fd));

        var roFd = (uint)await env.Call("SysOpen", 0x10000, (uint)FileFlags.O_RDONLY);
        Assert.Equal(MemoryBase, (uint)await env.Call("SysMmap2", MemoryBase, Page, 1, 0x11, roFd));
        Assert.Equal(-(int)Errno.EINVAL, await env.Call("SysRemapFilePages", MemoryBase, Page, 3, 0, 0));
        Assert.Equal(Protection.Read, env.Vma.FindVmArea(MemoryBase)!.Perms);
        Assert.False(env.Engine.CopyToUser(MemoryBase, new byte[] { 0xAA }));
    }

    [Fact]
    public async Task Madvise_Remove_ZeroesTmpfsSharedMapping()
    {
        using var env = new TestEnv();
        var fd = (uint)await env.CreateFile();
        Assert.Equal(0, await env.Call("SysFtruncate", fd, Page));
        Assert.True(env.Engine.CopyToUser(0x10000, new byte[] { 0x2F }));
        Assert.Equal(1, await env.Call("SysWrite", fd, 0x10000, 1));
        Assert.Equal(MemoryBase, (uint)await env.Call("SysMmap2", MemoryBase, Page, 3, 0x11, fd));
        Assert.Equal((byte)0x2F, env.Read(MemoryBase, 1)[0]);

        const uint MADV_REMOVE = 9;
        Assert.Equal(0, await env.Call("SysMadvise", MemoryBase, Page, MADV_REMOVE));
        Assert.Equal((byte)0x00, env.Read(MemoryBase, 1)[0]);
    }

    [Fact]
    public async Task Madvise_WipeOnFork_PartialSplitAndMprotectPreservesPolicy()
    {
        using var env = new TestEnv();
        MapAnonymous(env, MemoryBase, 3 * Page);

        const uint MADV_WIPEONFORK = 18;
        Assert.Equal(0, await env.Call("SysMadvise", MemoryBase + Page, Page, MADV_WIPEONFORK));
        Assert.False(env.Vma.FindVmArea(MemoryBase)!.WipeOnFork);
        Assert.True(env.Vma.FindVmArea(MemoryBase + Page)!.WipeOnFork);
        Assert.False(env.Vma.FindVmArea(MemoryBase + 2 * Page)!.WipeOnFork);

        Assert.Equal(0, await env.Call("SysMadvise", MemoryBase, 3 * Page, MADV_WIPEONFORK));
        Assert.Equal(0, await env.Call("SysMprotect", MemoryBase + Page, Page, 1));
        Assert.True(env.Vma.FindVmArea(MemoryBase)!.WipeOnFork);
        Assert.True(env.Vma.FindVmArea(MemoryBase + Page)!.WipeOnFork);
        Assert.True(env.Vma.FindVmArea(MemoryBase + 2 * Page)!.WipeOnFork);
    }

    [Fact]
    public async Task Mlock_PartialRangeSplitsVma_AndMclFutureLocksNewMappings()
    {
        using var env = new TestEnv();
        MapAnonymous(env, MemoryBase, 3 * Page);

        Assert.Equal(0, await env.Call("SysMlock", MemoryBase + Page, Page));
        Assert.Equal((MapFlags)0, env.Vma.FindVmArea(MemoryBase)!.Flags & MapFlags.Locked);
        Assert.NotEqual((MapFlags)0, env.Vma.FindVmArea(MemoryBase + Page)!.Flags & MapFlags.Locked);
        Assert.Equal((MapFlags)0, env.Vma.FindVmArea(MemoryBase + 2 * Page)!.Flags & MapFlags.Locked);

        Assert.Equal(0, await env.Call("SysMunlock", MemoryBase, Page));
        Assert.NotEqual((MapFlags)0, env.Vma.FindVmArea(MemoryBase + Page)!.Flags & MapFlags.Locked);

        const uint MCL_FUTURE = 2;
        Assert.Equal(0, await env.Call("SysMlockall", MCL_FUTURE));
        Assert.Equal(MemoryTarget, (uint)await env.Call("SysMmap2", MemoryTarget, Page, 3, 0x32, uint.MaxValue));
        Assert.NotEqual((MapFlags)0, env.Vma.FindVmArea(MemoryTarget)!.Flags & MapFlags.Locked);

        Assert.Equal(0, await env.Call("SysMunlockall"));
        Assert.False(env.Vma.LockFutureMappings);
    }

    [Fact]
    public async Task Mlock2_OnFault_DoesNotPopulateUntouchedPages_AndProcfsReportsZeroRss()
    {
        using var env = new TestEnv();
        MapAnonymous(env, MemoryBase, 3 * Page);

        var smapsBefore = Fiberish.Syscalls.ProcFsManager.GenerateSmaps(env.Process);
        var sectionBefore = smapsBefore.Split($"{MemoryBase:x8}-")[1].Split("VmFlags")[0];
        Assert.Contains("Rss:                       0 kB", sectionBefore);
        Assert.Contains("Locked:                    0 kB", sectionBefore);

        var pagemap = Fiberish.Syscalls.ProcFsManager.ReadPagemap(env.Process, (long)(MemoryBase / Page) * 8, 24);
        Assert.All(Enumerable.Range(0, 3), idx => Assert.Equal(0UL, BitConverter.ToUInt64(pagemap, idx * 8) >> 63));

        const uint MLOCK_ONFAULT = 1;
        Assert.Equal(0, await env.Call("SysMlock2", MemoryBase, 3 * Page, MLOCK_ONFAULT));
        Assert.False(env.Vma.PageMapping.TryGet(MemoryBase, out _));
        var smapsAfter = Fiberish.Syscalls.ProcFsManager.GenerateSmaps(env.Process);
        var sectionAfter = smapsAfter.Split($"{MemoryBase:x8}-")[1].Split("VmFlags")[0];
        Assert.Contains("Rss:                       0 kB", sectionAfter);
        Assert.Contains("Locked:                    0 kB", sectionAfter);
    }

    [Fact]
    public async Task Mremap_ProtNoneWrittenPage_PreservesData()
    {
        using var env = new TestEnv();
        MapAnonymous(env, MemoryBase, Page);
        Assert.True(env.Engine.CopyToUser(MemoryBase, new byte[] { 0x77 }));
        Assert.Equal(0, await env.Call("SysMprotect", MemoryBase, Page, 0));
        Assert.Equal(MemoryTarget, (uint)await env.Call("SysMremap", MemoryBase, Page, Page, 3, MemoryTarget));
        Assert.Equal(0, await env.Call("SysMprotect", MemoryTarget, Page, 3));
        Assert.Equal((byte)0x77, env.Read(MemoryTarget, 1)[0]);
    }

    [Fact]
    public async Task Mremap_CleanPrivateFileMapping_PreservesCowIsolation()
    {
        using var env = new TestEnv();
        var fd = (uint)await env.CreateFile();
        Assert.Equal(0, await env.Call("SysFtruncate", fd, Page));
        Assert.True(env.Engine.CopyToUser(0x10000, new byte[] { 0x2F }));
        Assert.Equal(1, await env.Call("SysPWrite", fd, 0x10000, 1, 0));

        Assert.Equal(MemoryBase, (uint)await env.Call("SysMmap2", MemoryBase, Page, 3, 0x12, fd));
        Assert.Equal((byte)0x2F, env.Read(MemoryBase, 1)[0]); // clean read

        Assert.Equal(MemoryTarget, (uint)await env.Call("SysMremap", MemoryBase, Page, Page, 3, MemoryTarget));
        Assert.True(env.Engine.CopyToUser(MemoryTarget, new byte[] { 0xBB }));

        Assert.Equal(MemoryBase, (uint)await env.Call("SysMmap2", MemoryBase, Page, 1, 0x11, fd));
        Assert.Equal((byte)0x2F, env.Read(MemoryBase, 1)[0]);
    }

    [Fact]
    public async Task Mremap_ForkSharedPrivatePage_MovesWithoutExceptionOrCorruptingChild()
    {
        using var env = new TestEnv();
        MapAnonymous(env, MemoryBase, 2 * Page);
        Assert.True(env.Engine.CopyToUser(MemoryBase, new byte[] { 0x55 }));

        using var childCpu = env.Engine.Clone(false);
        var childMem = env.Vma.Clone();
        try
        {
            childMem.RebuildPageBindingsFromNative(childCpu, childMem.VMAs);
            env.Vma.ReprotectNativeMappings(env.Engine, MemoryBase, 2 * Page, Protection.Read, false);
            childMem.ReprotectNativeMappings(childCpu, MemoryBase, 2 * Page, Protection.Read, false);

            Assert.Equal(MemoryTarget,
                (uint)await env.Call("SysMremap", MemoryBase, 2 * Page, 2 * Page, 3, MemoryTarget));
            Assert.True(env.Engine.CopyToUser(MemoryTarget, new byte[] { 0x99 }));

            var childBytes = new byte[1];
            Assert.True(childCpu.CopyFromUser(MemoryBase, childBytes));
            Assert.Equal((byte)0x55, childBytes[0]);
            Assert.Equal((byte)0x99, env.Read(MemoryTarget, 1)[0]);
        }
        finally
        {
            childMem.Clear(childCpu);
        }
    }

    [Fact]
    public async Task Mremap_DoesNotExtendPrefixNamedRegularFile_AndSharedAnonTailBusErrors()
    {
        using var env = new TestEnv();
        env.WriteString(0x10000, "/.map_shared_anon.user");
        var rwFd = (uint)await env.Call("SysOpen", 0x10000, (uint)(FileFlags.O_RDWR | FileFlags.O_CREAT), 0x1A4);
        Assert.Equal(0, await env.Call("SysFtruncate", rwFd, Page));
        Assert.Equal(0, await env.Call("SysClose", rwFd));

        var roFd = (uint)await env.Call("SysOpen", 0x10000, (uint)FileFlags.O_RDONLY);
        Assert.Equal(MemoryBase, (uint)await env.Call("SysMmap2", MemoryBase, Page, 1, 0x12, roFd));
        Assert.Equal(MemoryBase, (uint)await env.Call("SysMremap", MemoryBase, Page, 2 * Page, 1));
        Assert.Equal(Page, env.Vma.FindVmArea(MemoryBase)!.LogicalInode!.Size);

        Assert.Equal(MemoryTarget, (uint)await env.Call("SysMmap2", MemoryTarget, Page, 3, 0x31, uint.MaxValue));
        Assert.Equal(MemoryTarget, (uint)await env.Call("SysMremap", MemoryTarget, Page, 2 * Page, 1));
        Assert.Equal(FaultResult.BusError, env.Vma.HandleFaultDetailed(MemoryTarget + Page, true, env.Engine));
    }

    [Fact]
    public async Task Mprotect_MiddleSplitOfSingleVma_PreservesWipeOnForkAndLockOnFaultOnRightTail()
    {
        using var env = new TestEnv();
        MapAnonymous(env, MemoryBase, 3 * Page);

        const uint MADV_WIPEONFORK = 18;
        const uint MLOCK_ONFAULT = 1;
        Assert.Equal(0, await env.Call("SysMadvise", MemoryBase, 3 * Page, MADV_WIPEONFORK));
        Assert.Equal(0, await env.Call("SysMlock2", MemoryBase, 3 * Page, MLOCK_ONFAULT));
        Assert.Equal(0, await env.Call("SysMprotect", MemoryBase + Page, Page, 1));

        for (uint i = 0; i < 3; i++)
        {
            var vma = env.Vma.FindVmArea(MemoryBase + i * Page)!;
            Assert.True(vma.WipeOnFork);
            Assert.True(vma.LockOnFault);
        }
    }

    [Fact]
    public async Task Mlockall_CurrentOnlyClearsPreviousMclFuture()
    {
        using var env = new TestEnv();
        const uint MCL_CURRENT = 1;
        const uint MCL_FUTURE = 2;

        Assert.Equal(0, await env.Call("SysMlockall", MCL_FUTURE));
        Assert.True(env.Vma.LockFutureMappings);

        Assert.Equal(0, await env.Call("SysMlockall", MCL_CURRENT));
        Assert.False(env.Vma.LockFutureMappings);
        Assert.False(env.Vma.LockFutureOnFault);

        Assert.Equal(MemoryTarget, (uint)await env.Call("SysMmap2", MemoryTarget, Page, 3, 0x32, uint.MaxValue));
        Assert.Equal((MapFlags)0, env.Vma.FindVmArea(MemoryTarget)!.Flags & MapFlags.Locked);
    }

    [Fact]
    public async Task ProcFs_SplitAnonymousRangeCountsUnboundPagesAndDoesNotDoubleCountBindings()
    {
        using var env = new TestEnv();
        MapAnonymous(env, MemoryBase, 1024 * Page);
        var middle = MemoryBase + 512 * Page;
        var last = MemoryBase + 1023 * Page;
        long Rss() => long.Parse(ProcFsManager.GenerateStatus(env.Process)
            .Split("VmRSS:")[1].Split("kB")[0]);
        var initial = Rss();
        foreach (var address in new[] { last, MemoryBase, middle })
            Assert.True(env.Engine.CopyToUser(address, new byte[] { 1 }));
        Assert.Equal(0, await env.Call("SysMprotect", middle, Page, 1));
        env.Vma.PageMapping.Release(last, preserveOwnerBinding: true);
        Assert.False(env.Vma.PageMapping.TryGet(last, out _));

        var smaps = ProcFsManager.GenerateSmaps(env.Process);
        foreach (var start in new[] { MemoryBase, middle, middle + Page })
            Assert.Contains("Rss:                       4 kB", smaps.Split($"{start:x8}-")[1].Split("VmFlags")[0]);
        Assert.Equal(initial + 12, Rss());
    }

    [Fact]
    public async Task CaptureDirtySharedPages_OnlyMarksWrittenPagesInRange()
    {
        using var env = new TestEnv();
        var fd = (uint)await env.CreateFile();
        Assert.Equal(0, await env.Call("SysFtruncate", fd, 3 * Page));
        Assert.Equal(MemoryBase, (uint)await env.Call("SysMmap2", MemoryBase, 3 * Page, 3, 0x11, fd));
        var mapping = env.Vma.FindVmArea(MemoryBase)!.VmMapping!;
        Assert.Single(env.Read(MemoryBase, 1));
        Assert.True(env.Engine.CopyToUser(MemoryBase + Page, new byte[] { 1 }));
        Assert.True(env.Engine.CopyToUser(MemoryBase + 2 * Page, new byte[] { 2 }));
        Assert.False(mapping.IsDirty(1));
        env.Vma.CaptureDirtySharedPages(env.Engine, MemoryBase, MemoryBase + 2 * Page);
        Assert.False(mapping.IsDirty(0));
        Assert.True(mapping.IsDirty(1));
        Assert.False(mapping.IsDirty(2));
    }

    [Fact]
    public async Task ProcFs_StatusReportsVmLckForOnFault_AndUntouchedFileAliasDoesNotInheritGlobalCache()
    {
        using var env = new TestEnv();
        MapAnonymous(env, MemoryBase, 3 * Page);
        const uint MLOCK_ONFAULT = 1;
        Assert.Equal(0, await env.Call("SysMlock2", MemoryBase, 3 * Page, MLOCK_ONFAULT));

        var status = Fiberish.Syscalls.ProcFsManager.GenerateStatus(env.Process);
        Assert.Contains("VmLck:\t      12 kB", status);

        var fd = (uint)await env.CreateFile();
        Assert.Equal(0, await env.Call("SysFtruncate", fd, Page));
        Assert.Equal(MemoryTarget, (uint)await env.Call("SysMmap2", MemoryTarget, Page, 1, 0x11, fd));
        var aliasAddr = MemoryTarget + 2 * Page;
        Assert.Equal(aliasAddr, (uint)await env.Call("SysMmap2", aliasAddr, Page, 1, 0x11, fd));
        Assert.Single(env.Read(MemoryTarget, 1));

        var smapsAlias = Fiberish.Syscalls.ProcFsManager.GenerateSmaps(env.Process)
            .Split($"{aliasAddr:x8}-")[1].Split("VmFlags")[0];
        Assert.Contains("Rss:                       0 kB", smapsAlias);

        var pmAlias = Fiberish.Syscalls.ProcFsManager.ReadPagemap(env.Process, (long)(aliasAddr / Page) * 8, 8);
        Assert.Equal(0UL, BitConverter.ToUInt64(pmAlias, 0) >> 63);
    }

#if FIBER_NATIVE_KERNEL
    [Fact]
    public void Brk_FollowsTheAddressSpaceAcrossSharedAndPrivateClones()
    {
        using var env = new TestEnv();
        env.Syscalls.BrkAddr = MemoryBase;
        var shared = env.Syscalls.Clone(env.Vma, shareFiles: false, shareFs: true);
        using var otherEngine = new Engine(env.Vma.MemoryContext);
        var forkMm = env.Vma.Clone();
        var fork = env.Syscalls.Clone(forkMm, shareFiles: false, shareFs: true);
        try
        {
            Assert.Equal(MemoryBase, fork.BrkAddr);
            shared.BrkAddr = MemoryBase + Page;
            Assert.Equal(MemoryBase + Page, env.Syscalls.BrkAddr);
            Assert.Equal(MemoryBase, fork.BrkAddr);
            fork.BrkAddr += 2 * Page;
            Assert.Equal(MemoryBase + Page, shared.BrkAddr);
        }
        finally
        {
            shared.Close();
            fork.Close();
            forkMm.Clear(otherEngine);
        }
    }
#endif

    [Fact]
    public async Task Brk_CollisionWithExistingMapping_ReturnsOldBrkWithoutRelocatingOrReplacing()
    {
        using var env = new TestEnv();
        env.Syscalls.BrkAddr = MemoryBase;

        // Place a PROT_NONE reservation one page above BrkAddr (like V8's random hint mmap).
        var reservation = MemoryBase + Page;
        Assert.Equal(reservation,
            (uint)await env.Call("SysMmap2", reservation, 4 * Page, 0, 0x22, uint.MaxValue));

        // Growing past the reservation must fail and return the old BrkAddr without
        // relocating HEAP elsewhere or replacing the reservation.
        var grown = (uint)await env.Call("SysBrk", MemoryBase + 2 * Page);
        Assert.Equal(MemoryBase, grown);
        Assert.Equal(MemoryBase, env.Syscalls.BrkAddr);
        Assert.NotNull(env.Vma.FindVmArea(reservation));
        Assert.Equal(Protection.None, env.Vma.FindVmArea(reservation)!.Perms);
    }

    [Fact]
    public async Task Brk_ConsecutiveGrowthsCoalesceIntoSingleHeapVma_AndShrinkUnmapsTail()
    {
        using var env = new TestEnv();
        env.Syscalls.BrkAddr = MemoryBase;

        for (uint i = 1; i <= 8; i++)
        {
            var target = MemoryBase + i * Page;
            Assert.Equal(target, (uint)await env.Call("SysBrk", target));
        }

        var heapVmas = env.Vma.VMAs.Where(v => v.Name == "HEAP").ToList();
        Assert.Single(heapVmas);
        Assert.Equal(MemoryBase, heapVmas[0].Start);
        Assert.Equal(MemoryBase + 8 * Page, heapVmas[0].End);
        Assert.True(env.Engine.CopyToUser(MemoryBase + 7 * Page, new byte[] { 0x42 }));

        Assert.Equal(MemoryBase + 2 * Page, (uint)await env.Call("SysBrk", MemoryBase + 2 * Page));
        Assert.Null(env.Vma.FindVmArea(MemoryBase + 7 * Page));
        Assert.NotNull(env.Vma.FindVmArea(MemoryBase + Page));
    }
}
