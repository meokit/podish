#if FIBER_GUEST_AARCH64
using System.Buffers.Binary;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.Syscalls;
using Fiberish.Tests.Syscalls;
using Podish.Core.Graphics;
using Podish.Wayland;
using Xunit;

namespace Fiberish.Tests.Podish;

public sealed class PhysicalPresentSemanticsTests
{
    private const ulong Info = 0x11000, Detail = 0x12000, Clock = 0x13000;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HwcRetirementRequiresBothOldBufferSafetyAndNextActualDisplay(bool safeFirst)
    {
        using var env = new SyscallTestEnv(architecture: GuestArchitecture.AArch64);
        var fence = new VirtualGpuFence(env.Scheduler, externallyTimestamped: true);
        int fd = VirtualGpuSyncFile.CreateFenceFd(env.Task, fence);
        var retirement = new HwcRetirement(fence);
        ulong displayed = Now(env);
        if (safeFirst)
            retirement.BufferSafe();
        else
            retirement.Replacement(displayed);
        Assert.Equal((0, 0UL), Query(env, fd));
        Thread.Sleep(2);
        if (safeFirst)
            retirement.Replacement(displayed);
        else
            retirement.BufferSafe();
        Assert.Equal((1, displayed), Query(env, fd));
        retirement.Replacement(Now(env));
        Assert.Equal((1, displayed), Query(env, fd));
    }

    [Fact]
    public void DiscardedReplacementRetiresWithoutDisplayTimestampOnlyAfterSafeReuse()
    {
        using var env = new SyscallTestEnv(architecture: GuestArchitecture.AArch64);
        var fence = new VirtualGpuFence(env.Scheduler, externallyTimestamped: true);
        int fd = VirtualGpuSyncFile.CreateFenceFd(env.Task, fence);
        var retirement = new HwcRetirement(fence);
        retirement.Replacement(0);
        Assert.Equal((0, 0UL), Query(env, fd));
        retirement.BufferSafe();
        Assert.Equal((1, 0UL), Query(env, fd));
        retirement.Replacement(Now(env));
        Assert.Equal((1, 0UL), Query(env, fd));
    }

    [Fact]
    public void ExternalTimestampMergeRetainsLaterInputAndRejectsFutureClock()
    {
        using var env = new SyscallTestEnv(architecture: GuestArchitecture.AArch64);
        var physical = new VirtualGpuFence(env.Scheduler, externallyTimestamped: true);
        ulong displayed = Now(env);
        Thread.Sleep(2);
        var copy = new VirtualGpuFence(env.Scheduler);
        copy.Signal();
        var copyResult = Query(env, VirtualGpuSyncFile.CreateFenceFd(env.Task, copy));
        int fd = VirtualGpuSyncFile.CreateFenceFd(env.Task, physical.Merge(copy));
        physical.SignalAt(displayed);
        Assert.Equal(copyResult, Query(env, fd));

        var discarded = new VirtualGpuFence(env.Scheduler, externallyTimestamped: true);
        int discardedMerge = VirtualGpuSyncFile.CreateFenceFd(env.Task, discarded.Merge(copy));
        discarded.SignalDiscardedRetirement();
        Assert.Equal(copyResult, Query(env, discardedMerge)); // safe release, not a GPU failure

        var future = new VirtualGpuFence(env.Scheduler, externallyTimestamped: true);
        future.SignalAt(Now(env) + 1_000_000_000);
        Assert.True(future.Failed);
    }

    private static (int Status, ulong TimestampNs) Query(SyscallTestEnv env, int fd)
    {
        Assert.True(env.Engine.CopyToUser(Info, new byte[56]));
        Assert.Equal(0, Invoke(env, 29, (ulong)fd, 0xc0383e04, Info));
        byte[] info = Read(env, Info, 56);
        BinaryPrimitives.WriteUInt64LittleEndian(info.AsSpan(48), Detail);
        Assert.True(env.Engine.CopyToUser(Info, info));
        Assert.Equal(0, Invoke(env, 29, (ulong)fd, 0xc0383e04, Info));
        byte[] detail = Read(env, Detail, 80);
        return (BinaryPrimitives.ReadInt32LittleEndian(detail.AsSpan(64)),
            BinaryPrimitives.ReadUInt64LittleEndian(detail.AsSpan(72)));
    }

    private static ulong Now(SyscallTestEnv env)
    {
        Assert.Equal(0, Invoke(env, 113, LinuxConstants.CLOCK_MONOTONIC, Clock));
        var time = Read(env, Clock, 16);
        return BinaryPrimitives.ReadUInt64LittleEndian(time) * 1_000_000_000UL +
            BinaryPrimitives.ReadUInt64LittleEndian(time.AsSpan(8));
    }

    private static byte[] Read(SyscallTestEnv env, ulong address, int count)
    {
        byte[] bytes = new byte[count];
        Assert.True(env.Engine.CopyFromUser(address, bytes));
        return bytes;
    }

    private static long Invoke(SyscallTestEnv env, uint number, params ulong[] args)
    {
        env.Engine.WriteArmRegister(8, number);
        for (int i = 0; i < args.Length; i++)
            env.Engine.WriteArmRegister(i, args[i]);
        Assert.True(env.Sm.Handle(env.Engine, 0x80));
        Assert.Null(env.Task.PendingSyscall);
        return (long)env.Engine.ReadArmRegister(0);
    }
}
#endif
