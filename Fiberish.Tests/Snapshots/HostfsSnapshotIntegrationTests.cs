using System.Buffers.Binary;
using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.Syscalls;
using Fiberish.VFS;
using Fiberish.Tests.Syscalls;
using Xunit;

namespace Fiberish.Tests.Snapshots;

public sealed class HostfsSnapshotIntegrationTests
{
    private const uint Mapping = 0x40000000;
    private const uint Buffer = 0x10000;
    private const uint Page = LinuxConstants.PageSize;

    [Theory]
    [InlineData("unchanged")]
    [InlineData("renamed")]
    [InlineData("replaced")]
    [InlineData("deleted")]
    [InlineData("generation-mismatch")]
    public async Task ReopenByIdentityOrKeepAnErrorReturningOpenDescription(string change)
    {
        var root = Path.Combine(Path.GetTempPath(), $"hostfs-snapshot-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "original");
        try
        {
            File.WriteAllText(path, "abcdef");
            var record = CaptureTable(root);
            // The original runtime and file handles have been disposed.
            switch (change)
            {
                case "renamed": File.Move(path, Path.Combine(root, "new-name")); break;
                case "replaced":
                    File.Move(path, root + "-outside");
                    File.WriteAllText(path, "decoy");
                    break;
                case "deleted": File.Delete(path); break;
                case "generation-mismatch":
                    // Simulate reuse of an inode number with a different birth token.
                    var description = Assert.Single(record.Descriptions);
                    description.Hostfs = description.Hostfs! with { HostGeneration = "test:mismatched-generation" };
                    break;
            }
            using var target = new SyscallTestEnv();
            target.Sm.MountRootHostfs(root);
            var location = target.Sm.PathWalkWithFlags("/original", LookupFlags.FollowSymlink);
            var available = change is "unchanged" or "renamed";
            target.Sm.RestoreFileTable(record, entry =>
            {
                Assert.Equal("/original", entry.GuestPath);
                return location.IsValid ? location : target.Sm.PathWalkWithFlags("/", LookupFlags.FollowSymlink);
            });
            const int fd = 7, alias = 9;
            var original = target.Sm.FDs[fd];
            Assert.Equal(2L, original.Position);
            Assert.Equal(Assert.Single(record.Descriptions).Flags, original.Flags);
            Assert.Same(original, target.Sm.FDs[alias]);
            Assert.False(target.Sm.IsFdCloseOnExec(fd));
            Assert.True(target.Sm.IsFdCloseOnExec(alias));
            var rc = await target.Sm.SysRead(target.Engine, (uint)fd, Buffer, 2, 0, 0, 0);
            if (available)
            {
                Assert.IsType<HostInode>(original.OpenedInode);
                Assert.Equal(2, rc);
                Assert.Equal("cd"u8.ToArray(), ReadBuffer(target, 2));
                Assert.Equal(4L, target.Sm.FDs[alias].Position);
                Assert.Equal(2, await target.Sm.SysRead(target.Engine, (uint)alias, Buffer, 2, 0, 0, 0));
                Assert.Equal("ef"u8.ToArray(), ReadBuffer(target, 2));
            }
            else
            {
                Assert.IsType<StaleSnapshotInode>(original.OpenedInode);
                Assert.Equal(-(int)Errno.EIO, rc);
                Assert.Equal(-(int)Errno.EIO, await target.Sm.SysWrite(target.Engine, (uint)alias, Buffer, 1, 0, 0, 0));
                Assert.Equal(2L, original.Position);
            }
            Assert.Equal(0, target.Invoke("SysClose", (uint)fd));
            Assert.Equal(0, target.Invoke("SysClose", (uint)alias));
            if (change is "deleted" or "renamed")
            {
                target.PutString(Buffer, "/original");
                Assert.Equal(-(int)Errno.ENOENT, target.Invoke("SysOpen", Buffer, (uint)FileFlags.O_RDONLY));
            }
            if (change == "replaced") Assert.Equal("decoy", File.ReadAllText(path));
            if (change is "unchanged" or "generation-mismatch") Assert.Equal("abcdef", File.ReadAllText(path));
        }
        finally
        {
            Directory.Delete(root, true);
            if (File.Exists(root + "-outside")) File.Delete(root + "-outside");
        }
    }

    [Theory]
#if FIBER_GUEST_I386
    [InlineData(GuestArchitecture.I386, "read")]
    [InlineData(GuestArchitecture.I386, "exec")]
    [InlineData(GuestArchitecture.I386, "exec-protected")]
#endif
#if FIBER_GUEST_AARCH64
    [InlineData(GuestArchitecture.AArch64, "read")]
    [InlineData(GuestArchitecture.AArch64, "exec")]
    [InlineData(GuestArchitecture.AArch64, "exec-protected")]
#endif
    public void DeletedBackingDistinguishesBusErrorFromProtectionFault(GuestArchitecture architecture, string access)
    {
        ulong mapping = architecture == GuestArchitecture.AArch64 ? 1UL << 32 : Mapping;
        var root = Path.Combine(Path.GetTempPath(), $"hostfs-snapshot-map-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "original");
        try
        {
            File.WriteAllBytes(path, new byte[2 * Page]);
            var record = Capture(root);
            File.Delete(path);

            using var target = new SyscallTestEnv(architecture: architecture);
            target.Sm.MountRootHostfs(root);
            var location = target.Sm.PathWalkWithFlags("/", LookupFlags.FollowSymlink);
            using var file = HostfsSnapshotCodec.Restore(record, location);
            file.Get(); // VMA owns its own open-description reference.
            var permissions = Protection.Read | (access == "exec" ? Protection.Exec : Protection.None);
            Assert.Equal(mapping, target.Mem.Mmap(mapping, 2 * Page, permissions,
                MapFlags.Private | MapFlags.Fixed, file, 0, "lost-backing", target.Engine));

            Assert.Equal(0UL, target.Task.PendingSignals); // no eager signal at restore
            Assert.Equal(FaultResult.Segv, target.Mem.HandleFaultDetailed(mapping, true, target.Engine));
            Assert.Equal(FaultResult.Segv, target.Mem.HandleFaultDetailed(mapping - Page, false, target.Engine));
            Assert.Equal(FaultResult.BusError, target.Mem.HandleFaultDetailed(mapping + Page + 7, false, target.Engine));

            // Trigger a real load or instruction-fetch fault in the native guest CPU.
            ulong faultAddress = mapping + Page + (access == "read" ? 7UL : 16UL);
            if (access == "read")
            {
                byte[] instruction;
                if (architecture == GuestArchitecture.AArch64)
                {
                    instruction = [0x20, 0x00, 0x40, 0xb9]; // LDR W0, [X1]
                    target.Engine.WriteArmRegister(1, faultAddress);
                }
                else
                {
                    instruction = [0xa1, 0, 0, 0, 0]; // MOV EAX, moffs32
                    BinaryPrimitives.WriteUInt32LittleEndian(instruction.AsSpan(1), (uint)faultAddress);
                }
                Assert.True(target.Engine.CopyToUser(Buffer, instruction));
                Assert.Equal(0, target.Mem.Mprotect(Buffer, Page, Protection.Read | Protection.Exec, target.Engine, out _));
                target.Engine.InstructionPointer = Buffer;
                target.Engine.Run(Buffer + (uint)instruction.Length, 1);
            }
            else
            {
                target.Engine.InstructionPointer = faultAddress;
                target.Engine.Run(faultAddress + 4, 1);
            }

            var signal = access == "exec-protected" ? Signal.SIGSEGV : Signal.SIGBUS;
            Assert.Equal(1UL << ((int)signal - 1), target.Task.PendingSignals);
            var info = target.Task.DequeueSignalUnsafe((int)signal);
            Assert.True(info.HasValue);
            Assert.Equal((int)signal, info.Value.Signo);
            Assert.Equal(2, info.Value.Code); // SEGV_ACCERR or BUS_ADRERR
            Assert.True(info.Value.HasAddr);
            Assert.Equal(faultAddress, info.Value.ArmFaultAddress ?? info.Value.Addr);
            Assert.Equal(0, target.Mem.Munmap(mapping, 2 * Page, target.Engine));
        }
        finally { Directory.Delete(root, true); }
    }

    private static FileTableSnapshot CaptureTable(string root)
    {
        using var source = new SyscallTestEnv();
        source.Sm.MountRootHostfs(root);
        var loc = source.Sm.PathWalkWithFlags("/original", LookupFlags.FollowSymlink);
        Assert.True(loc.IsValid);
        var file = new LinuxFile(loc, FileFlags.O_RDWR) { Position = 2 };
        file.Flags |= FileFlags.O_TRUNC; // Restore must not repeat the original open action.
        Assert.Equal(7, source.Sm.AllocFD(file, 7));
        file.Get();
        Assert.Equal(9, source.Sm.AllocFD(file, 9, closeOnExec: true));
        using var image = new MemoryStream();
        source.Sm.CaptureFileTable(_ => "/original").Write(image);
        image.Position = 0;
        return FileTableSnapshot.Read(image);
    }

    private static HostfsFileSnapshot Capture(string root)
    {
        using var source = new SyscallTestEnv();
        source.Sm.MountRootHostfs(root);
        var loc = source.Sm.PathWalkWithFlags("/original", LookupFlags.FollowSymlink);
        Assert.True(loc.IsValid);
        using var original = new LinuxFile(loc, FileFlags.O_RDWR) { Position = 2 };
        using var image = new MemoryStream();
        HostfsSnapshotCodec.Write(image, HostfsSnapshotCodec.Capture(original));
        image.Position = 0;
        return HostfsSnapshotCodec.Read(image);
    }

    private static byte[] ReadBuffer(SyscallTestEnv env, int length)
    {
        var bytes = new byte[length];
        Assert.True(env.Engine.CopyFromUser(Buffer, bytes));
        return bytes;
    }
}
