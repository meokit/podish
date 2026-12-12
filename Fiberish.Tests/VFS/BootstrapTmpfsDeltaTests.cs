using Fiberish.Core;
using Fiberish.Tests.Syscalls;
using Fiberish.VFS;
using Xunit;

namespace Fiberish.Tests.VFS;

public sealed class BootstrapTmpfsDeltaTests
{
    private static (TmpfsSuperBlock Sb, BootstrapTmpfsBaseline Baseline) Setup(SyscallTestEnv env)
    {
        env.Sm.MountStandardDev(); env.Sm.RegisterGuestKmsg();
        var dev = env.Sm.PathWalk("/dev"); var sb = Assert.IsType<TmpfsSuperBlock>(dev.Mount!.SB);
        return (sb, BootstrapTmpfsDelta.CaptureBaseline(sb));
    }
    private static Dentry Mkdir(Dentry parent, string name)
    {
        var entry = new Dentry(FsName.FromString(name), null, parent, parent.SuperBlock);
        Assert.Equal(0, parent.Inode!.Mkdir(entry, 493, 0, 0)); return entry;
    }

    [Fact]
    public void RestoresAddedSubtreesWithoutReplacingDevicesOrMountpoints()
    {
        using var source = new SyscallTestEnv(); var (sb, baseline) = Setup(source);
        var socketDir = Mkdir(sb.Root, "socket");
        var socket = new Dentry(FsName.FromString("zygote"), null, socketDir, sb);
        Assert.Equal(0, socketDir.Inode!.Mknod(socket, 0x1ed, 1000, 1001, InodeType.Socket, 0));
        var file = new Dentry(FsName.FromString("state"), null, socketDir, sb);
        Assert.Equal(0, socketDir.Inode.Create(file, 420, 1, 2));
        Assert.Equal(3, file.Inode!.WriteFromHost(null, null!, "abc"u8, 0));
        var alias = new Dentry(FsName.FromString("alias"), null, socketDir, sb);
        Assert.Equal(0, socketDir.Inode.Link(alias, file.Inode));
        var state = BootstrapTmpfsDelta.Capture(baseline);
        state = System.Text.Json.JsonSerializer.Deserialize<BootstrapTmpfsDeltaSnapshot>(System.Text.Json.JsonSerializer.Serialize(state))!;
        using var target = new SyscallTestEnv(); var (targetSb, targetBaseline) = Setup(target);
        var nullInode = targetSb.Root.Inode!.Lookup("null")!.Inode;
        var kmsg = targetSb.Root.Inode.Lookup("kmsg")!.Inode;
        var pts = targetSb.Root.Inode.Lookup("pts")!;
        var ptsMount = target.Sm.PathWalk("/dev/pts").Mount;
        using var restored = BootstrapTmpfsDelta.Restore(targetBaseline, state, FileSystemRegistry.Get("tmpfs")!, target.Sm.DeviceNumbers, target.Sm.MemoryContext);
        Assert.Same(nullInode, targetSb.Root.Inode.Lookup("null")!.Inode);
        Assert.Same(kmsg, targetSb.Root.Inode.Lookup("kmsg")!.Inode);
        Assert.Same(pts, targetSb.Root.Inode.Lookup("pts"));
        Assert.Same(ptsMount, target.Sm.PathWalk("/dev/pts").Mount);
        var targetDir = targetSb.Root.Inode.Lookup("socket")!;
        var targetSocket = targetDir.Inode!.Lookup("zygote")!.Inode!;
        Assert.Equal(InodeType.Socket, targetSocket.Type); Assert.Equal(1000, targetSocket.Uid);
        Assert.Same(targetSocket, restored.Inodes[socket.Inode!.Ino]);
        Assert.Same(targetDir.Inode.Lookup("state")!.Inode, targetDir.Inode.Lookup("alias")!.Inode);
        var data = new byte[3]; Assert.Equal(3, targetDir.Inode.Lookup("state")!.Inode!.ReadToHost(null, null!, data, 0));
        Assert.Equal("abc"u8.ToArray(), data);
        restored.Dispose();
        Assert.Null(targetSb.Root.Inode.Lookup("socket"));
        Assert.Same(nullInode, targetSb.Root.Inode.Lookup("null")!.Inode);
        Assert.Same(ptsMount, target.Sm.PathWalk("/dev/pts").Mount);
        using (var committed = BootstrapTmpfsDelta.Restore(targetBaseline, state, FileSystemRegistry.Get("tmpfs")!, target.Sm.DeviceNumbers, target.Sm.MemoryContext))
            committed.Commit();
        Assert.NotNull(targetSb.Root.Inode.Lookup("socket"));
    }

    [Fact]
    public void RejectsBaselineReplacementAndInvalidImageWithoutAddingNodes()
    {
        using var source = new SyscallTestEnv(); var (sb, baseline) = Setup(source);
        Mkdir(sb.Root, "socket");
        var state = BootstrapTmpfsDelta.Capture(baseline);
        var nullInode = sb.Root.Inode!.Lookup("null")!.Inode!;
        nullInode.Rdev ^= 1;
        var error = Assert.Throws<NotSupportedException>(() => BootstrapTmpfsDelta.Capture(baseline));
        Assert.Contains("/null", error.Message); Assert.Contains("metadata", error.Message);
        using var target = new SyscallTestEnv(); var (targetSb, targetBaseline) = Setup(target);
        state.Tree.Entries.Add(new TmpfsCheckpointEntry { ParentId = state.Tree.RootId, InodeId = ulong.MaxValue, Name = "evil"u8.ToArray() });
        Assert.Throws<InvalidDataException>(() => BootstrapTmpfsDelta.Restore(targetBaseline, state, FileSystemRegistry.Get("tmpfs")!, target.Sm.DeviceNumbers, target.Sm.MemoryContext));
        Assert.Null(targetSb.Root.Inode!.Lookup("socket")); Assert.Null(targetSb.Root.Inode.Lookup("evil"));
    }
    [Fact]
    public void SameDeviceModeAndOwnershipRoundTripAndRollbackTransactionally()
    {
        using var source = new SyscallTestEnv(); var (sb, baseline) = Setup(source);
        var device = sb.Root.Inode!.Lookup("null")!.Inode!;
        device.Mode = 0x1b6; device.Uid = 1000; device.Gid = 1001;
        device.CTime = new DateTime(2025, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        var socketDir = Mkdir(sb.Root, "socket");
        var socket = new Dentry(FsName.FromString("zygote"), null, socketDir, sb);
        Assert.Equal(0, socketDir.Inode!.Mknod(socket, 0x1ed, 1000, 1001, InodeType.Socket, 0));
        var snapshot = BootstrapTmpfsDelta.Capture(baseline);
        snapshot = System.Text.Json.JsonSerializer.Deserialize<BootstrapTmpfsDeltaSnapshot>(System.Text.Json.JsonSerializer.Serialize(snapshot))!;
        Assert.Single(snapshot.MetadataChanges);
        using var target = new SyscallTestEnv(); var (targetSb, targetBaseline) = Setup(target);
        var existing = targetSb.Root.Inode!.Lookup("null")!.Inode!;
        int oldMode = existing.Mode, oldUid = existing.Uid, oldGid = existing.Gid; var oldTime = existing.CTime;
        using (var restored = BootstrapTmpfsDelta.Restore(targetBaseline, snapshot, FileSystemRegistry.Get("tmpfs")!, target.Sm.DeviceNumbers, target.Sm.MemoryContext))
        {
            Assert.Same(existing, targetSb.Root.Inode.Lookup("null")!.Inode);
            Assert.Equal(0x1b6, existing.Mode); Assert.Equal(1000, existing.Uid); Assert.Equal(1001, existing.Gid);
            Assert.Equal(device.CTime, existing.CTime); Assert.NotNull(targetSb.Root.Inode.Lookup("socket"));
        }
        Assert.Equal(oldMode, existing.Mode); Assert.Equal(oldUid, existing.Uid); Assert.Equal(oldGid, existing.Gid);
        Assert.Equal(oldTime, existing.CTime); Assert.Null(targetSb.Root.Inode.Lookup("socket"));
        using (var restored = BootstrapTmpfsDelta.Restore(targetBaseline, snapshot, FileSystemRegistry.Get("tmpfs")!, target.Sm.DeviceNumbers, target.Sm.MemoryContext))
            restored.Commit();
        Assert.Equal(0x1b6, existing.Mode); Assert.Equal(1000, existing.Uid); Assert.NotNull(targetSb.Root.Inode.Lookup("socket"));
    }

    [Fact]
    public void ReportsExactRemovedPathAndSameSizeContentMutation()
    {
        using (var env = new SyscallTestEnv())
        {
            var (sb, baseline) = Setup(env);
            Assert.Equal(0, sb.Root.Inode!.Unlink("null"u8));
            var error = Assert.Throws<NotSupportedException>(() => BootstrapTmpfsDelta.Capture(baseline));
            Assert.Contains("/null", error.Message); Assert.Contains("disappeared", error.Message);
        }
        using (var env = new SyscallTestEnv())
        {
            var (sb, _) = Setup(env);
            var file = new Dentry(FsName.FromString("baseline"), null, sb.Root, sb);
            Assert.Equal(0, sb.Root.Inode!.Create(file, 420, 0, 0));
            Assert.Equal(3, file.Inode!.WriteFromHost(null, null!, "abc"u8, 0));
            var baseline = BootstrapTmpfsDelta.CaptureBaseline(sb);
            Assert.Equal(3, file.Inode.WriteFromHost(null, null!, "xyz"u8, 0));
            var error = Assert.Throws<NotSupportedException>(() => BootstrapTmpfsDelta.Capture(baseline));
            Assert.Contains("/baseline", error.Message); Assert.Contains("contents", error.Message);
        }
    }

    [Fact]
    public void ExistingTmpfsFileAndDirectoryMetadataMustMatchStagedRecords()
    {
        using var source = new SyscallTestEnv(); var (sb, _) = Setup(source);
        var sourceFile = new Dentry(FsName.FromString("original"), null, sb.Root, sb);
        Assert.Equal(0, sb.Root.Inode!.Create(sourceFile, 420, 0, 0));
        Assert.Equal(3, sourceFile.Inode!.WriteFromHost(null, null!, "abc"u8, 0));
        var baseline = BootstrapTmpfsDelta.CaptureBaseline(sb);
        sourceFile.Inode.Mode = 384; sourceFile.Inode.Uid = 1000;
        sourceFile.Inode.CTime = new DateTime(2025, 2, 1, 0, 0, 0, DateTimeKind.Utc);
        sb.Root.Inode.Mode = 448; sb.Root.Inode.Gid = 1001;
        Mkdir(sb.Root, "socket");
        var state = BootstrapTmpfsDelta.Capture(baseline);
        using var target = new SyscallTestEnv(); var (targetSb, _) = Setup(target);
        var targetFile = new Dentry(FsName.FromString("original"), null, targetSb.Root, targetSb);
        Assert.Equal(0, targetSb.Root.Inode!.Create(targetFile, 420, 0, 0));
        Assert.Equal(3, targetFile.Inode!.WriteFromHost(null, null!, "abc"u8, 0));
        var targetBaseline = BootstrapTmpfsDelta.CaptureBaseline(targetSb);
        var fileChange = state.MetadataChanges.Single(x => x.Path.Count == 1 && x.Path[0].AsSpan().SequenceEqual("original"u8));
        fileChange.Mode = 511;
        Assert.Throws<InvalidDataException>(() => BootstrapTmpfsDelta.Restore(targetBaseline, state, FileSystemRegistry.Get("tmpfs")!, target.Sm.DeviceNumbers, target.Sm.MemoryContext));
        Assert.Equal(420, targetFile.Inode.Mode); Assert.Null(targetSb.Root.Inode.Lookup("socket"));
        fileChange.Mode = 384;
        using var restored = BootstrapTmpfsDelta.Restore(targetBaseline, state, FileSystemRegistry.Get("tmpfs")!, target.Sm.DeviceNumbers, target.Sm.MemoryContext);
        Assert.Equal(384, targetFile.Inode.Mode); Assert.Equal(1000, targetFile.Inode.Uid);
        Assert.Equal(448, targetSb.Root.Inode.Mode); Assert.Equal(1001, targetSb.Root.Inode.Gid);
        restored.Dispose();
        Assert.Equal(420, targetFile.Inode.Mode); Assert.Equal(0, targetFile.Inode.Uid);
        Assert.NotEqual(448, targetSb.Root.Inode.Mode); Assert.Null(targetSb.Root.Inode.Lookup("socket"));
    }

    [Fact]
    public void TimestampOnlyChangesPreserveDeviceAndFileTimesAndRollback()
    {
        using var source = new SyscallTestEnv(); var (sb, _) = Setup(source);
        var baselineFile = new Dentry(FsName.FromString("baseline-file"), null, sb.Root, sb);
        Assert.Equal(0, sb.Root.Inode!.Create(baselineFile, 420, 0, 0));
        Assert.Equal(3, baselineFile.Inode!.WriteFromHost(null, null!, "abc"u8, 0));
        var baseline = BootstrapTmpfsDelta.CaptureBaseline(sb);
        var device = sb.Root.Inode.Lookup("null")!.Inode!;
        var beforeDeviceMode = device.Mode; var beforeFileMode = baselineFile.Inode.Mode;
        var stamp = new DateTime(2024, 3, 4, 5, 6, 7, DateTimeKind.Utc);
        device.ATime = stamp; device.MTime = stamp.AddSeconds(1); device.CTime = stamp.AddSeconds(2);
        baselineFile.Inode.ATime = stamp.AddSeconds(3);
        baselineFile.Inode.MTime = stamp.AddSeconds(4);
        baselineFile.Inode.CTime = stamp.AddSeconds(5);
        var state = BootstrapTmpfsDelta.Capture(baseline);
        Assert.Equal(2, state.MetadataChanges.Count);
        state = System.Text.Json.JsonSerializer.Deserialize<BootstrapTmpfsDeltaSnapshot>(System.Text.Json.JsonSerializer.Serialize(state))!;
        using var target = new SyscallTestEnv(); var (targetSb, _) = Setup(target);
        var targetFile = new Dentry(FsName.FromString("baseline-file"), null, targetSb.Root, targetSb);
        Assert.Equal(0, targetSb.Root.Inode!.Create(targetFile, 420, 0, 0));
        Assert.Equal(3, targetFile.Inode!.WriteFromHost(null, null!, "abc"u8, 0));
        var targetBaseline = BootstrapTmpfsDelta.CaptureBaseline(targetSb);
        var targetDevice = targetSb.Root.Inode.Lookup("null")!.Inode!;
        var originalDeviceTimes = (targetDevice.ATime, targetDevice.MTime, targetDevice.CTime);
        var originalFileTimes = (targetFile.Inode.ATime, targetFile.Inode.MTime, targetFile.Inode.CTime);
        using (var restored = BootstrapTmpfsDelta.Restore(targetBaseline, state, FileSystemRegistry.Get("tmpfs")!, target.Sm.DeviceNumbers, target.Sm.MemoryContext))
        {
            Assert.Equal((device.ATime, device.MTime, device.CTime), (targetDevice.ATime, targetDevice.MTime, targetDevice.CTime));
            Assert.Equal((baselineFile.Inode.ATime, baselineFile.Inode.MTime, baselineFile.Inode.CTime), (targetFile.Inode.ATime, targetFile.Inode.MTime, targetFile.Inode.CTime));
            Assert.Equal(beforeDeviceMode, targetDevice.Mode); Assert.Equal(beforeFileMode, targetFile.Inode.Mode);
        }
        Assert.Equal(originalDeviceTimes, (targetDevice.ATime, targetDevice.MTime, targetDevice.CTime));
        Assert.Equal(originalFileTimes, (targetFile.Inode.ATime, targetFile.Inode.MTime, targetFile.Inode.CTime));
    }

}
