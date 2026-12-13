using System.Buffers.Binary;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.VFS;
using Xunit;

namespace Fiberish.Tests.VFS;

public class VirtualDisplayClockTests
{
    [Fact]
    public void SlowReaderGetsOnlyLatestEdgeAndCanRearm()
    {
        using var rig = new TmpfsTestRig();
        using var scheduler = new KernelScheduler();
        var clock = new VirtualDisplayClock.ClockInode(rig.SuperBlock, scheduler);
        using var file = new LinuxFile(new Dentry("podish-vsync", clock, null, rig.SuperBlock),
            FileFlags.O_RDONLY | FileFlags.O_NONBLOCK, null);
        var bytes = new byte[8];
        Assert.Equal(0, clock.Poll(file, LinuxConstants.POLLIN));
        clock.Publish(123);
        clock.Publish(9876543210);
        Assert.Equal(LinuxConstants.POLLIN, clock.Poll(file, LinuxConstants.POLLIN));
        Assert.Equal(-(int)Errno.EINVAL, clock.ReadToHost(null, file, bytes.AsSpan(0, 4), 0));
        Assert.Equal(8, clock.ReadToHost(null, file, bytes, 0));
        Assert.Equal(9876543210, BinaryPrimitives.ReadInt64LittleEndian(bytes));
        Assert.Equal(0, clock.Poll(file, LinuxConstants.POLLIN));
        Assert.Equal(-(int)Errno.EAGAIN, clock.ReadToHost(null, file, bytes, 0));
        clock.Publish(9876543211);
        Assert.Equal(8, clock.ReadToHost(null, file, bytes, 0));
        Assert.Equal(9876543211, BinaryPrimitives.ReadInt64LittleEndian(bytes));
    }
}
