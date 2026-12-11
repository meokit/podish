using System.Runtime.InteropServices;
using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Syscalls;
using Fiberish.VFS;
using Podish.Core.Graphics;
using Xunit;

namespace Fiberish.Tests.Podish;

/// <summary>
///     Verifies that <see cref="SharedGpuMappedInode" /> keeps its host backing mapped across repeated
///     <see cref="LinuxFile.ReferenceKind.MmapHold" /> map/unmap cycles while the owning open-file
///     reference remains alive, and finalizes only after both the open-file owner and every mapping hold
///     are released.
/// </summary>
public sealed class SharedGpuMappedInodeTests
{
    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "mmap")]
    private static extern nint MmapHost(nint address, nuint length, int protection, int flags, int fd, long offset);

    private sealed class Env : IDisposable
    {
        public MemoryRuntimeContext Context { get; } = new();
        public Engine Engine { get; }
        public VMAManager Mm { get; }
        public SyscallManager Syscalls { get; }
        public TmpfsSuperBlock Sb => (TmpfsSuperBlock)Syscalls.MemfdSuperBlock;

        public Env()
        {
            Engine = new Engine(Context);
            Mm = new VMAManager(Context);
            Syscalls = new SyscallManager(Engine, Mm, 0);
            Engine.PageFaultResolver = (addr, isWrite) => Mm.HandleFault(addr, isWrite, Engine);
        }

        public void Dispose() => Engine.Dispose();
    }

    private static (SharedGpuMappedInode Inode, LinuxFile OwnerFile) CreateBacking(Env env, ulong size)
    {
        nint backing = MmapHost(0, (nuint)size, 3, 0x1001, -1, 0);
        Assert.NotEqual((nint)(-1), backing);
        Assert.NotEqual(0, backing);

        var inode = new SharedGpuMappedInode(env.Sb, env.Sb.AllocateInodeNumber(), size, backing);
        var ownerFile = new LinuxFile(new Dentry("anon_inode:[vulkan-memory]", inode, null, env.Sb),
            FileFlags.O_RDWR, env.Syscalls.AnonMount);
        return (inode, ownerFile);
    }

    private static ulong MapHold(Env env, LinuxFile ownerFile, ulong size)
    {
        var mmapFile = new LinuxFile(ownerFile.LivePath, ownerFile.Flags,
            LinuxFile.ReferenceKind.MmapHold, ownerFile.OpenedInode);
        try
        {
            using var scope = ProcessAddressSpaceSync.EnterAddressSpaceScope(env.Engine);
            ulong gap = env.Mm.FindFreeRegion(size, env.Mm.GetTaskSize(env.Engine));
            Assert.NotEqual(0ul, gap);
            ulong address = env.Mm.Mmap(gap, size, Protection.Read | Protection.Write,
                MapFlags.Shared | MapFlags.FixedNoReplace, mmapFile, 0, "Vulkan imported host memory", env.Engine);
            mmapFile = null;
            return address;
        }
        finally
        {
            mmapFile?.Close();
        }
    }

    [Fact]
    public void RepeatedMapUnmapRemap_KeepsBackingLiveUntilOwnerFileCloses()
    {
        if (!OperatingSystem.IsMacOS()) return;

        using var env = new Env();
        ulong size = (ulong)Environment.SystemPageSize;
        var (inode, ownerFile) = CreateBacking(env, size);
        try
        {
            ulong firstAddr = MapHold(env, ownerFile, size);
            byte[] payload = [0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88];
            Assert.True(env.Engine.CopyToUser(firstAddr + 0x40, payload));

            Assert.Equal(0, ProcessAddressSpaceSync.Munmap(env.Mm, env.Engine, firstAddr, size));
            Assert.False(ownerFile.IsClosed);
            Assert.False(inode.IsFinalized);
            Assert.Equal(1, inode.LinkCount);
            Assert.Equal(1, inode.FileOpenRefCount);
            Assert.Equal(0, inode.FileMmapRefCount);

            // Second map/fault cycle against the same backing must observe the live host pages.
            ulong secondAddr = MapHold(env, ownerFile, size);
            byte[] readBack = new byte[payload.Length];
            Assert.True(env.Engine.CopyFromUser(secondAddr + 0x40, readBack));
            Assert.Equal(payload, readBack);

            byte[] updated = [0xaa, 0xbb, 0xcc, 0xdd, 0xee, 0xff, 0x01, 0x02];
            Assert.True(env.Engine.CopyToUser(secondAddr + 0x40, updated));

            Assert.Equal(0, ProcessAddressSpaceSync.Munmap(env.Mm, env.Engine, secondAddr, size));
            Assert.False(inode.IsFinalized);

            byte[] hostVerify = new byte[updated.Length];
            Assert.Equal(updated.Length, inode.ReadToHost(null, ownerFile, hostVerify, 0x40));
            Assert.Equal(updated, hostVerify);
        }
        finally
        {
            ownerFile.Close();
        }

        Assert.True(ownerFile.IsClosed);
        Assert.True(inode.IsFinalized);
        Assert.Equal(0, inode.RefCount);
    }

    [Fact]
    public void ClosingOwnerFileBeforeMmapHold_KeepsBackingAliveUntilUnmapped()
    {
        if (!OperatingSystem.IsMacOS()) return;

        using var env = new Env();
        ulong size = (ulong)Environment.SystemPageSize;
        var (inode, ownerFile) = CreateBacking(env, size);
        ulong addr = MapHold(env, ownerFile, size);
        bool unmapped = false;
        try
        {
            byte[] payload = [1, 2, 3, 4, 5, 6, 7, 8];
            Assert.True(env.Engine.CopyToUser(addr + 0x40, payload));

            ownerFile.Close();
            Assert.True(ownerFile.IsClosed);
            Assert.False(inode.IsFinalized);
            Assert.Equal(0, inode.FileOpenRefCount);
            Assert.Equal(1, inode.FileMmapRefCount);

            byte[] readBack = new byte[payload.Length];
            Assert.True(env.Engine.CopyFromUser(addr + 0x40, readBack));
            Assert.Equal(payload, readBack);

            Assert.Equal(0, ProcessAddressSpaceSync.Munmap(env.Mm, env.Engine, addr, size));
            unmapped = true;
            Assert.True(inode.IsFinalized);
            Assert.Equal(0, inode.RefCount);
        }
        finally
        {
            if (!unmapped)
                _ = ProcessAddressSpaceSync.Munmap(env.Mm, env.Engine, addr, size);
            if (!ownerFile.IsClosed)
                ownerFile.Close();
        }
    }
}
