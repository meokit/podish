using Fiberish.Syscalls;
using Fiberish.Tests.Syscalls;
using Fiberish.VFS;
using Xunit;

namespace Fiberish.Tests.Snapshots;

public sealed class GuestKmsgCheckpointTests
{
    private static PathLocation Prepare(SyscallTestEnv env, string name)
    {
        env.Sm.MountStandardDev();
        foreach (var fd in env.Sm.FDs.Keys.ToArray()) Assert.Equal(0, env.Invoke("SysClose", (uint)fd));
        env.Sm.RegisterGuestKmsg();
        return env.Sm.PathWalkWithFlags("/dev/" + name, LookupFlags.FollowSymlink);
    }

    [Fact]
    public void FileTableRetainsIndependentDescriptionsAliasesFlagsAndOffsets()
    {
        using var source = new SyscallTestEnv();
        var path = Prepare(source, "kmsg");
        var file = new LinuxFile(path, FileFlags.O_RDWR | FileFlags.O_NONBLOCK) { Position = 17 };
        var another = new LinuxFile(path, FileFlags.O_WRONLY) { Position = 23 };
        Assert.Equal(7, source.Sm.AllocFD(file, 7)); file.Get();
        Assert.Equal(8, source.Sm.AllocFD(file, 8, closeOnExec: true));
        Assert.Equal(9, source.Sm.AllocFD(another, 9));
        var state = source.Sm.CaptureFileTable(_ => "/dev/kmsg");
        Assert.Equal(2, state.Descriptions.Count);
        using var image = new MemoryStream(); state.Write(image); image.Position = 0;
        using var target = new SyscallTestEnv();
        var restoredPath = Prepare(target, "kmsg");
        target.Sm.RestoreFileTable(FileTableSnapshot.Read(image), _ => restoredPath);
        var restored = target.Sm.FDs[7]; var restoredOther = target.Sm.FDs[9];
        Assert.Same(restored, target.Sm.FDs[8]); Assert.NotSame(restored, restoredOther);
        Assert.Equal(17, restored.Position); Assert.Equal(23, restoredOther.Position);
        Assert.True((restored.Flags & FileFlags.O_NONBLOCK) != 0); Assert.True(target.Sm.IsFdCloseOnExec(8));
        Assert.Equal(0, restored.OpenedInode!.ReadToHost(null, restored, new byte[8], 0));
        Assert.Equal(3, restored.OpenedInode.WriteFromHost(null, restored, "abc"u8, 0));
        Assert.Equal((short)5, restored.OpenedInode.Poll(restored, 5));
    }

    [Fact]
    public void RejectsCorruptVersionAndWrongDeviceVariant()
    {
        using var source = new SyscallTestEnv(); var path = Prepare(source, "kmsg");
        Assert.Equal(7, source.Sm.AllocFD(new LinuxFile(path, FileFlags.O_WRONLY), 7));
        var state = source.Sm.CaptureFileTable(_ => "/dev/kmsg");
        using var target = new SyscallTestEnv(); var debug = Prepare(target, "kmsg_debug");
        Assert.Throws<InvalidDataException>(() => target.Sm.RestoreFileTable(state, _ => debug));
        Assert.Empty(target.Sm.FDs);
        var targetPath = target.Sm.PathWalkWithFlags("/dev/kmsg", LookupFlags.FollowSymlink);
        state.Descriptions[0].PrivateData = [2];
        Assert.Throws<InvalidDataException>(() => target.Sm.RestoreFileTable(state, _ => targetPath));
        Assert.Empty(target.Sm.FDs);
    }
}
