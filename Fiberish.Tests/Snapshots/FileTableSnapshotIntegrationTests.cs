using Fiberish.Core;
using Fiberish.Syscalls;
using Fiberish.Tests.Syscalls;
using Fiberish.VFS;
using Xunit;

namespace Fiberish.Tests.Snapshots;

public sealed class FileTableSnapshotIntegrationTests
{
    [Fact]
    public void RestoresDevicePrivateRecordsExactlyOnceForAliasedDescriptors()
    {
        using var image = new MemoryStream();
        using (var origin = new SyscallTestEnv())
        {
            var (device, location) = MountDevice(origin, "first");
            var file = new LinuxFile(location, FileFlags.O_RDWR) { Position = 5 };
            Assert.Equal(7, origin.Sm.AllocFD(file, 7));
            file.Get();
            Assert.Equal(12, origin.Sm.AllocFD(file, 12, closeOnExec: true));
            origin.Sm.CaptureFileTable(_ => "/dev/first").Write(image);
            Assert.Equal(1, device.Captures);
        }

        using var destination = new SyscallTestEnv();
        var (restored, path) = MountDevice(destination, "first");
        image.Position = 0;
        destination.Sm.RestoreFileTable(FileTableSnapshot.Read(image), _ => path);
        Assert.Equal(1, restored.Restores);
        Assert.Same(destination.Sm.FDs[7], destination.Sm.FDs[12]);
        Assert.Equal(5L, destination.Sm.FDs[7].Position);
        Assert.Equal(0x42, destination.Sm.FDs[7].PrivateData);
        Assert.True(destination.Sm.IsFdCloseOnExec(12));
    }

    [Fact]
    public void FailedDeviceRestoreClosesStagedFilesAndKeepsDestinationTableEmpty()
    {
        using var origin = new SyscallTestEnv();
        var (_, first) = MountDevice(origin, "first");
        var (_, second) = MountDevice(origin, "second", mountDev: false);
        Assert.Equal(10, origin.Sm.AllocFD(new LinuxFile(first, FileFlags.O_RDWR), 10));
        Assert.Equal(11, origin.Sm.AllocFD(new LinuxFile(second, FileFlags.O_RDWR), 11));
        var state = origin.Sm.CaptureFileTable(file => ReferenceEquals(file.Dentry, first.Dentry) ? "/dev/first" : "/dev/second");
        state.Descriptions[1].PrivateData = [0xff];

        using var destination = new SyscallTestEnv();
        var (firstDevice, firstPath) = MountDevice(destination, "first");
        var (secondDevice, secondPath) = MountDevice(destination, "second", mountDev: false);
        Assert.Throws<InvalidDataException>(() => destination.Sm.RestoreFileTable(
            state, entry => entry.GuestPath == "/dev/first" ? firstPath : secondPath));
        Assert.Empty(destination.Sm.FDs);
        Assert.Equal(1, firstDevice.Releases);
        Assert.Equal(1, secondDevice.Releases);
    }

    private static (TestDevice Device, PathLocation Path) MountDevice(SyscallTestEnv env, string name, bool mountDev = true)
    {
        if (mountDev)
        {
            env.Sm.MountStandardDev();
            // Standard dev mounting attaches synthetic stdio, which is not a v1
            // checkpointable device. Give the fixture only the tested device FDs.
            foreach (var fd in env.Sm.FDs.Keys.ToArray())
                Assert.Equal(0, env.Invoke("SysClose", (uint)fd));
        }
        TestDevice? device = null;
        env.Sm.RegisterVirtualCharacterDevice(name, sb => device = new TestDevice(sb));
        var path = env.Sm.PathWalkWithFlags("/dev/" + name, LookupFlags.FollowSymlink);
        Assert.True(path.IsValid);
        return (device!, path);
    }

    private sealed class TestDevice : Inode, IFilePrivateSnapshot
    {
        internal TestDevice(SuperBlock sb)
        {
            SuperBlock = sb;
            Type = InodeType.CharDev;
            Mode = 0x1b6;
            SetInitialLinkCount(1, "snapshot test device");
        }

        public string SnapshotKind => "tests.private-file.v1";
        internal int Captures, Restores, Releases;

        public override void Open(LinuxFile file)
        {
            base.Open(file);
            file.PrivateData = 0x11;
        }

        public override void Release(LinuxFile file)
        {
            Releases++;
            base.Release(file);
        }

        public byte[] CaptureFilePrivateSnapshot(LinuxFile file)
        {
            Assert.Equal(0x11, file.PrivateData);
            Captures++;
            return [1, 0x42];
        }

        public void RestoreFilePrivateSnapshot(LinuxFile file, ReadOnlySpan<byte> record)
        {
            Assert.Equal(0x11, file.PrivateData);
            if (record.Length != 2 || record[0] != 1)
                throw new InvalidDataException("Invalid test device record.");
            file.PrivateData = (int)record[1];
            Restores++;
        }
    }
}
