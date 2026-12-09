#if FIBER_GUEST_AARCH64
using System.Buffers.Binary;
using Stopwatch = System.Diagnostics.Stopwatch;
using System.Reflection;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.Tests.Syscalls;
using Podish.Core.Graphics;
using Xunit;

namespace Fiberish.Tests.Podish;

/// <summary>Exercise Android's two-stage sync_file ABI in the guest monotonic clock domain.</summary>
public sealed class PresentFenceTimestampTests
{
    private const ulong InfoAddress = 0x11000;
    private const ulong DetailAddress = 0x12000;
    private const ulong ClockAddress = 0x13000;
    private const ulong SignalAddress = 0x14000;
    private const uint SyncFileInfo = 0xc0383e04;

    [Fact]
    public void HostPresentationTimestampIsTranslatedToGuestClock()
    {
        using var scheduler = new KernelScheduler();
        var before = (ulong)MonotonicClock.Nanoseconds;
        var ticks = Stopwatch.GetTimestamp();
        var rawNs = (ulong)(ticks / Stopwatch.Frequency * 1_000_000_000L +
                            ticks % Stopwatch.Frequency * 1_000_000_000L / Stopwatch.Frequency);
        var translated = MonotonicClock.FromHostNanoseconds(rawNs);
        Assert.InRange(translated, before, (ulong)MonotonicClock.Nanoseconds);
        Assert.Equal(0UL, MonotonicClock.FromHostNanoseconds(0));
    }

    [Fact]
    public void GuestReleaseFenceReportsFirstSignalTimeNotQueryTime()
    {
        using var env = new SyscallTestEnv(architecture: GuestArchitecture.AArch64);
        Assert.Equal(0, VirtualGpuSyncFile.CreateGuestReleaseFence(env.Task, SignalAddress));
        int fd = BinaryPrimitives.ReadInt32LittleEndian(Read(env, SignalAddress, 4));
        Assert.Equal((0, 0UL), Query(env, fd));

        ulong before = Now(env);
        Assert.Equal(0, VirtualGpuSyncFile.SignalGuestReleaseFence(env.Task, SignalAddress));
        ulong after = Now(env);
        Thread.Sleep(2);
        var completed = Query(env, fd);
        Assert.Equal(1, completed.Status);
        Assert.InRange(completed.TimestampNs, before, after);
        Assert.Equal(0, VirtualGpuSyncFile.SignalGuestReleaseFence(env.Task, SignalAddress));
        Assert.Equal(completed, Query(env, fd));
    }

    [Fact]
    public void NativeCompletionFailureAndPreSignaledFencesRecordTheirOwnCompletion()
    {
        using var env = new SyscallTestEnv(architecture: GuestArchitecture.AArch64);
        var fence = new VirtualGpuFence(env.Scheduler);
        int fd = VirtualGpuSyncFile.CreateFenceFd(env.Task, fence);
        ulong before = Now(env);
        fence.Fail();
        ulong after = Now(env);
        var failed = Query(env, fd);
        Assert.Equal(-(int)Errno.EIO, failed.Status);
        Assert.InRange(failed.TimestampNs, before, after);
        fence.Signal();
        Assert.Equal(failed, Query(env, fd));

        before = Now(env);
        int synchronousFd = VirtualGpuSyncFile.CreateFenceFd(env.Task, null);
        after = Now(env);
        var synchronous = Query(env, synchronousFd);
        Assert.Equal(1, synchronous.Status);
        Assert.InRange(synchronous.TimestampNs, before, after);
    }

    [Fact]
    public void MergeReportsLatestRealCompletionRegardlessOfMergeOrderOrQueryDelay()
    {
        using var env = new SyscallTestEnv(architecture: GuestArchitecture.AArch64);
        var first = new VirtualGpuFence(env.Scheduler);
        var second = new VirtualGpuFence(env.Scheduler);
        int a = VirtualGpuSyncFile.CreateFenceFd(env.Task, first);
        int b = VirtualGpuSyncFile.CreateFenceFd(env.Task, second);
        int during = VirtualGpuSyncFile.CreateFenceFd(env.Task, first.Merge(second));
        first.Signal();
        var firstResult = Query(env, a);
        Assert.Equal((0, 0UL), Query(env, during));
        Thread.Sleep(2);
        second.Signal();
        var secondResult = Query(env, b);
        Assert.True(secondResult.TimestampNs > firstResult.TimestampNs);
        Thread.Sleep(2);
        Assert.Equal(secondResult, Query(env, during));
        int afterForward = VirtualGpuSyncFile.CreateFenceFd(env.Task, first.Merge(second));
        int afterReverse = VirtualGpuSyncFile.CreateFenceFd(env.Task, second.Merge(first));
        Assert.Equal(secondResult, Query(env, afterForward));
        Assert.Equal(secondResult, Query(env, afterReverse));
    }

    [Fact]
    public void MergeWithUndeliveredCompletionPreservesLaterSuccessfulInputTimestamp()
    {
        using var env = new SyscallTestEnv(architecture: GuestArchitecture.AArch64);
        var first = new VirtualGpuFence(env.Scheduler);
        var second = new VirtualGpuFence(env.Scheduler);
        var pending = first.Merge(second);
        first.Signal();
        // Hold the merged fence's gate while the input signals on another
        // thread. Its actual signal precedes delivery to the merged fence.
        var gate = typeof(VirtualGpuFence).GetField("_gate",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(pending)!;
        Task delivery;
        int combinedFd;
        (int Status, ulong TimestampNs) expected;
        lock (gate)
        {
            delivery = Task.Run(second.Signal);
            Assert.True(SpinWait.SpinUntil(() => second.Signaled, 5000));
            Assert.False(pending.Signaled);
            var later = new VirtualGpuFence(env.Scheduler);
            later.Signal();
            expected = Query(env, VirtualGpuSyncFile.CreateFenceFd(env.Task, later));
            combinedFd = VirtualGpuSyncFile.CreateFenceFd(env.Task, pending.Merge(later));
        }
        Assert.True(delivery.Wait(5000));
        Assert.Equal(expected, Query(env, combinedFd));
    }

    [Fact]
    public void FailedMergeKeepsFailureAndLatestCompletionTime()
    {
        using var env = new SyscallTestEnv(architecture: GuestArchitecture.AArch64);
        var first = new VirtualGpuFence(env.Scheduler);
        var second = new VirtualGpuFence(env.Scheduler);
        int combined = VirtualGpuSyncFile.CreateFenceFd(env.Task, first.Merge(second));
        first.Fail();
        Assert.Equal((0, 0UL), Query(env, combined));
        Thread.Sleep(2);
        second.Signal();
        ulong completion = Query(env, VirtualGpuSyncFile.CreateFenceFd(env.Task, second)).TimestampNs;
        var expected = (-(int)Errno.EIO, completion);
        Assert.Equal(expected, Query(env, combined));
        Assert.Equal(expected, Query(env, VirtualGpuSyncFile.CreateFenceFd(env.Task, second.Merge(first))));
    }

    private static (int Status, ulong TimestampNs) Query(SyscallTestEnv env, int fd)
    {
        Assert.True(env.Engine.CopyToUser(InfoAddress, new byte[56]));
        Assert.Equal(0, Invoke(env, 29, (ulong)fd, SyncFileInfo, InfoAddress)); // ioctl
        byte[] info = Read(env, InfoAddress, 56);
        Assert.Equal(1U, BinaryPrimitives.ReadUInt32LittleEndian(info.AsSpan(40)));
        BinaryPrimitives.WriteUInt64LittleEndian(info.AsSpan(48), DetailAddress);
        Assert.True(env.Engine.CopyToUser(InfoAddress, info));
        Assert.True(env.Engine.CopyToUser(DetailAddress, Enumerable.Repeat((byte)0xff, 80).ToArray()));
        Assert.Equal(0, Invoke(env, 29, (ulong)fd, SyncFileInfo, InfoAddress));
        info = Read(env, InfoAddress, 56);
        byte[] detail = Read(env, DetailAddress, 80);
        int status = BinaryPrimitives.ReadInt32LittleEndian(info.AsSpan(32));
        Assert.Equal(status, BinaryPrimitives.ReadInt32LittleEndian(detail.AsSpan(64)));
        return (status, BinaryPrimitives.ReadUInt64LittleEndian(detail.AsSpan(72)));
    }

    private static ulong Now(SyscallTestEnv env)
    {
        Assert.Equal(0, Invoke(env, 113, LinuxConstants.CLOCK_MONOTONIC, ClockAddress)); // clock_gettime
        byte[] time = Read(env, ClockAddress, 16);
        return BinaryPrimitives.ReadUInt64LittleEndian(time) * 1_000_000_000UL +
               BinaryPrimitives.ReadUInt64LittleEndian(time.AsSpan(8));
    }

    private static byte[] Read(SyscallTestEnv env, ulong address, int count)
    {
        byte[] bytes = new byte[count];
        Assert.True(env.Engine.CopyFromUser(address, bytes));
        return bytes;
    }

    private static long Invoke(SyscallTestEnv env, uint number, params ulong[] arguments)
    {
        env.Engine.WriteArmRegister(8, number);
        for (var i = 0; i < 6; i++)
            env.Engine.WriteArmRegister(i, i < arguments.Length ? arguments[i] : 0);
        Assert.True(env.Sm.Handle(env.Engine, 0x80));
        Assert.Null(env.Task.PendingSyscall);
        return (long)env.Engine.ReadArmRegister(0);
    }
}
#endif
