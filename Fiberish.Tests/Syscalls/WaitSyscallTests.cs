using System.Buffers.Binary;
using Stopwatch = System.Diagnostics.Stopwatch;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Fiberish.Core;
using Fiberish.Core.Net;
using Fiberish.Core.VFS.TTY;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.Syscalls;
using Fiberish.VFS;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Fiberish.Tests.Syscalls;

public class WaitSyscallTests
{
    private static ValueTask<int> InvokeSplice(TestEnv env, uint fdIn, uint offInPtr, uint fdOut, uint offOutPtr,
        uint len, uint flags)
    {
        var method = typeof(SyscallManager).GetMethod("SysSplice", BindingFlags.NonPublic | BindingFlags.Instance);
        var previous = env.Engine.CurrentSyscallManager;
        env.Engine.CurrentSyscallManager = env.SyscallManager;
        try
        {
            return (ValueTask<int>)method!.Invoke(env.SyscallManager,
                [env.Engine, fdIn, offInPtr, fdOut, offOutPtr, len, flags])!;
        }
        finally
        {
            env.Engine.CurrentSyscallManager = previous;
        }
    }

    private static ValueTask<int> InvokeTee(TestEnv env, uint fdIn, uint fdOut, uint len, uint flags)
    {
        var method = typeof(SyscallManager).GetMethod("SysTee", BindingFlags.NonPublic | BindingFlags.Instance);
        var previous = env.Engine.CurrentSyscallManager;
        env.Engine.CurrentSyscallManager = env.SyscallManager;
        try
        {
            return (ValueTask<int>)method!.Invoke(env.SyscallManager, [env.Engine, fdIn, fdOut, len, flags, 0u, 0u])!;
        }
        finally
        {
            env.Engine.CurrentSyscallManager = previous;
        }
    }

    private static ValueTask<int> Invoke(TestEnv env, string methodName, uint a1, uint a2, uint a3, uint a4, uint a5,
        uint a6)
    {
        return env.Invoke(methodName, a1, a2, a3, a4, a5, a6);
    }

    [Fact]
    public async Task Pselect6_ZeroTimeout_NoFds_ReturnsZero()
    {
        using var env = new TestEnv();
        const uint tsPtr = 0x10000;
        env.MapUserPage(tsPtr);
        env.Write(tsPtr, new byte[8]); // timespec{0,0}

        var rc = await Invoke(env, "SysPselect6", 0, 0, 0, 0, tsPtr, 0);
        Assert.Equal(0, rc);
    }

    [Fact]
    public async Task EventFd_SysRead_BlocksUntilWriterArrives()
    {
        using var env = new TestEnv();
        const uint bufPtr = 0x37000;
        env.MapUserPage(bufPtr);

        var eventFd = new EventFdInode(20, env.SyscallManager.MemfdSuperBlock, env.Task.CommonKernel, 0,
            FileFlags.O_RDWR);
        var file = new LinuxFile(new Dentry(FsName.FromString("eventfd"), eventFd, null, env.SyscallManager.MemfdSuperBlock),
            FileFlags.O_RDWR, env.SyscallManager.AnonMount);
        var fd = env.SyscallManager.AllocFD(file);

        var pending = env.StartOnScheduler(() => env.Invoke("SysRead", (uint)fd, bufPtr, 8, 0, 0, 0));
        Assert.False(pending.IsCompleted);

        var payload = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(payload, 7);
        await env.WaitForBackgroundSchedulerAsync();
        await env.InvokeOnSchedulerAsync(() => Assert.Equal(8, eventFd.WriteFromHost(null, file, payload, 0)));

        var rc = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(8, rc);
        Assert.Equal(7UL, BinaryPrimitives.ReadUInt64LittleEndian(env.Read(bufPtr, 8)));
    }

    [Fact]
    public async Task EventFd_SysWrite_BlocksUntilReaderMakesRoom()
    {
        using var env = new TestEnv();
        const uint writeBufPtr = 0x38000;
        env.MapUserPage(writeBufPtr);

        var eventFd = new EventFdInode(21, env.SyscallManager.MemfdSuperBlock, env.Task.CommonKernel,
            ulong.MaxValue - 1, FileFlags.O_RDWR);
        var file = new LinuxFile(new Dentry(FsName.FromString("eventfd"), eventFd, null, env.SyscallManager.MemfdSuperBlock),
            FileFlags.O_RDWR, env.SyscallManager.AnonMount);
        var fd = env.SyscallManager.AllocFD(file);

        var payload = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(payload, 1);
        env.Write(writeBufPtr, payload);

        var pending = env.StartOnScheduler(() => env.Invoke("SysWrite", (uint)fd, writeBufPtr, 8, 0, 0, 0));
        Assert.False(pending.IsCompleted);

        await env.WaitForBackgroundSchedulerAsync();
        await env.InvokeOnSchedulerAsync(() =>
        {
            var readBuf = new byte[8];
            Assert.Equal(8, eventFd.ReadToHost(null, file, readBuf, 0));
        });

        var rc = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(8, rc);
    }

    [Fact]
    public async Task SysRead_TtyRaw_MinZero_TimePositive_TimesOutToZero()
    {
        using var env = new TestEnv();
        const uint bufPtr = 0x3A000;
        env.MapUserPage(bufPtr);

        var (fd, _) = CreateTty(env, 0, 1);

        var pending = env.StartOnScheduler(() => env.Invoke("SysRead", (uint)fd, bufPtr, 8, 0, 0, 0));
        var rc = await pending.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(0, rc);
    }

    [Fact]
    public async Task SysRead_TtyRaw_MinPositive_TimePositive_TimeoutAfterFirstByte_ReturnsBufferedByte()
    {
        using var env = new TestEnv();
        const uint bufPtr = 0x3B000;
        env.MapUserPage(bufPtr);

        var (fd, tty) = CreateTty(env, 2, 1);

        var pending = env.StartOnScheduler(() => env.Invoke("SysRead", (uint)fd, bufPtr, 8, 0, 0, 0));
        Assert.False(pending.IsCompleted);

        await env.WaitForBackgroundSchedulerAsync();
        await env.InvokeOnSchedulerAsync(() => tty.Input([(byte)'a']));

        var rc = await pending.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, rc);
        Assert.Equal("a", Encoding.ASCII.GetString(env.Read(bufPtr, 1)));
    }

    [Fact]
    public async Task SysRead_TtyRaw_MinPositive_TimePositive_CompletesWhenMinimumArrivesBeforeTimeout()
    {
        using var env = new TestEnv();
        const uint bufPtr = 0x3C000;
        env.MapUserPage(bufPtr);

        var (fd, tty) = CreateTty(env, 2, 1);

        var pending = env.StartOnScheduler(() => env.Invoke("SysRead", (uint)fd, bufPtr, 8, 0, 0, 0));
        Assert.False(pending.IsCompleted);

        await env.WaitForBackgroundSchedulerAsync();
        await env.InvokeOnSchedulerAsync(() => tty.Input([(byte)'a']));
        await env.InvokeOnSchedulerAsync(() => tty.Input([(byte)'b']));

        var rc = await pending.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(2, rc);
        Assert.Equal("ab", Encoding.ASCII.GetString(env.Read(bufPtr, 2)));
    }

    [Fact]
    public async Task TimerFd_SysRead_BlocksUntilExpiration()
    {
        using var env = new TestEnv();
        const uint bufPtr = 0x39000;
        env.MapUserPage(bufPtr);

        var timerFd = new TimerFdInode(22, env.SyscallManager.MemfdSuperBlock);
        var file = new LinuxFile(new Dentry(FsName.FromString("timerfd"), timerFd, null, env.SyscallManager.MemfdSuperBlock),
            FileFlags.O_RDWR, env.SyscallManager.AnonMount);
        var fd = env.SyscallManager.AllocFD(file);

        var pending = env.StartOnScheduler(() => env.Invoke("SysRead", (uint)fd, bufPtr, 8, 0, 0, 0));
        Assert.False(pending.IsCompleted);

        var method = typeof(TimerFdInode).GetMethod("TimerCallback", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(method);

        await env.WaitForBackgroundSchedulerAsync();
        await env.InvokeOnSchedulerAsync(() => method!.Invoke(timerFd, null));

        var rc = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(8, rc);
        Assert.Equal(1UL, BinaryPrimitives.ReadUInt64LittleEndian(env.Read(bufPtr, 8)));
    }

    [Fact]
    public async Task Nanosleep_Interrupted_WritesRemainingTime()
    {
        using var env = new TestEnv();
        const uint reqPtr = 0x3A000;
        const uint remPtr = 0x3B000;
        env.MapUserPage(reqPtr);
        env.MapUserPage(remPtr);

        WriteTimespecSec(env, reqPtr, 1);
        env.Write(remPtr, new byte[8]);

        var pending = env.StartOnScheduler(() => env.Invoke("SysNanosleep", reqPtr, remPtr, 0, 0, 0, 0));
        Assert.False(pending.IsCompleted);

        await env.WaitForBackgroundSchedulerAsync();
        await env.PostSignalAsync((int)Signal.SIGUSR1);

        var rc = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(-(int)Errno.ERESTARTSYS, rc);

        var rem = env.Read(remPtr, 8);
        var sec = BinaryPrimitives.ReadInt32LittleEndian(rem.AsSpan(0, 4));
        var nsec = BinaryPrimitives.ReadInt32LittleEndian(rem.AsSpan(4, 4));
        Assert.True(sec > 0 || nsec > 0);
        Assert.True(sec < 1 || (sec == 1 && nsec == 0));
    }

    [Fact]
    public async Task ClockNanosleepTime64_AbsolutePastDeadline_ReturnsImmediately()
    {
        using var env = new TestEnv();
        const uint reqPtr = 0x3C000;
        env.MapUserPage(reqPtr);

        var nowRc = await env.Invoke("SysClockGetTime64", LinuxConstants.CLOCK_MONOTONIC, reqPtr, 0, 0, 0, 0);
        Assert.Equal(0, nowRc);

        var ts = env.Read(reqPtr, 16);
        var sec = BinaryPrimitives.ReadInt64LittleEndian(ts.AsSpan(0, 8));
        var nsec = BinaryPrimitives.ReadInt64LittleEndian(ts.AsSpan(8, 8));
        if (nsec > 0)
            nsec--;
        else
            sec--;

        BinaryPrimitives.WriteInt64LittleEndian(ts.AsSpan(0, 8), sec);
        BinaryPrimitives.WriteInt64LittleEndian(ts.AsSpan(8, 8), nsec < 0 ? 999_999_999 : nsec);
        env.Write(reqPtr, ts);

        var rc = await env.Invoke("SysClockNanosleepTime64", LinuxConstants.CLOCK_MONOTONIC, 1, reqPtr, 0, 0, 0);
        Assert.Equal(0, rc);
    }

    private static async Task<long> ReadClockNs(TestEnv env, uint clock, uint ptr)
    {
        Assert.Equal(0, await env.Invoke("SysClockGetTime64", clock, ptr, 0, 0, 0, 0));
        var ts = env.Read(ptr, 16);
        return BinaryPrimitives.ReadInt64LittleEndian(ts.AsSpan(0, 8)) * 1_000_000_000L
               + BinaryPrimitives.ReadInt64LittleEndian(ts.AsSpan(8, 8));
    }

    private static void WriteDeadline64(TestEnv env, uint ptr, long ns)
    {
        var ts = new byte[16];
        BinaryPrimitives.WriteInt64LittleEndian(ts.AsSpan(0, 8), ns / 1_000_000_000L);
        BinaryPrimitives.WriteInt64LittleEndian(ts.AsSpan(8, 8), ns % 1_000_000_000L);
        env.Write(ptr, ts);
    }

    private static void WriteTimerFdSpec(TestEnv env, uint ptr, bool time64,
        long intervalSec, long intervalNsec, long valueSec, long valueNsec)
    {
        if (time64)
        {
            var spec = new byte[32];
            BinaryPrimitives.WriteInt64LittleEndian(spec.AsSpan(0, 8), intervalSec);
            BinaryPrimitives.WriteInt64LittleEndian(spec.AsSpan(8, 8), intervalNsec);
            BinaryPrimitives.WriteInt64LittleEndian(spec.AsSpan(16, 8), valueSec);
            BinaryPrimitives.WriteInt64LittleEndian(spec.AsSpan(24, 8), valueNsec);
            env.Write(ptr, spec);
            return;
        }

        var spec32 = new byte[16];
        BinaryPrimitives.WriteInt32LittleEndian(spec32.AsSpan(0, 4), checked((int)intervalSec));
        BinaryPrimitives.WriteInt32LittleEndian(spec32.AsSpan(4, 4), checked((int)intervalNsec));
        BinaryPrimitives.WriteInt32LittleEndian(spec32.AsSpan(8, 4), checked((int)valueSec));
        BinaryPrimitives.WriteInt32LittleEndian(spec32.AsSpan(12, 4), checked((int)valueNsec));
        env.Write(ptr, spec32);
    }

    private static (long IntervalMs, long ValueMs) ReadTimerFdSpec(TestEnv env, uint ptr, bool time64)
    {
        var buf = env.Read(ptr, time64 ? 32 : 16);
        long intervalSec, intervalNsec, valueSec, valueNsec;
        if (time64)
        {
            intervalSec = BinaryPrimitives.ReadInt64LittleEndian(buf.AsSpan(0, 8));
            intervalNsec = BinaryPrimitives.ReadInt64LittleEndian(buf.AsSpan(8, 8));
            valueSec = BinaryPrimitives.ReadInt64LittleEndian(buf.AsSpan(16, 8));
            valueNsec = BinaryPrimitives.ReadInt64LittleEndian(buf.AsSpan(24, 8));
        }
        else
        {
            intervalSec = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(0, 4));
            intervalNsec = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(4, 4));
            valueSec = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(8, 4));
            valueNsec = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(12, 4));
        }

        return (intervalSec * 1000 + intervalNsec / 1_000_000,
            valueSec * 1000 + valueNsec / 1_000_000);
    }

    [Fact]
    public async Task GuestClocks_MonotonicBootRelativeAndRealtimeEpoch()
    {
        using var env = new TestEnv();
        const uint ptr = 0x43000;
        env.MapUserPage(ptr);
        var before = await ReadClockNs(env, LinuxConstants.CLOCK_MONOTONIC, ptr);
        await Task.Delay(10);
        var after = await ReadClockNs(env, LinuxConstants.CLOCK_MONOTONIC, ptr);
        Assert.InRange(before, 0, 10_000_000L * 1_000_000_000L);
        Assert.True(after > before);
        foreach (var clock in new[] { LinuxConstants.CLOCK_MONOTONIC_RAW,
                     LinuxConstants.CLOCK_MONOTONIC_COARSE, LinuxConstants.CLOCK_BOOTTIME })
        {
            var value = await ReadClockNs(env, (uint)clock, ptr);
            Assert.InRange(value, after, MonotonicClock.Nanoseconds);
        }

        var realtime = await ReadClockNs(env, LinuxConstants.CLOCK_REALTIME, ptr);
        Assert.InRange(realtime / 1_000_000_000L,
            DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 2,
            DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 2);
    }

    [Theory]
    [InlineData(LinuxConstants.CLOCK_MONOTONIC)]
    [InlineData(LinuxConstants.CLOCK_REALTIME)]
    public async Task GuestClocks_AbsoluteClockNanosleepUsesGuestDeadline(uint clock)
    {
        using var env = new TestEnv();
        const uint ptr = 0x43000;
        env.MapUserPage(ptr);
        var sw = Stopwatch.StartNew();
        var now = await ReadClockNs(env, clock, ptr);
        var deadline = now + 50_000_000;
        WriteDeadline64(env, ptr, deadline);
        var (rc, finished) = await env.InvokeThenReadClockNs("SysClockNanosleepTime64", clock, 1, ptr, 0, 0, 0,
            clock, ptr);
        Assert.Equal(0, rc);
        Assert.True(finished >= deadline,
            $"Clock nanosleep returned at guest time {finished} before deadline {deadline}.");
        Assert.InRange(sw.ElapsedMilliseconds, 35L, 500L);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GuestClocks_AbsoluteFutexWaitUsesGuestDeadline(bool realtime)
    {
        using var env = new TestEnv();
        const uint futex = 0x43000, ptr = 0x44000;
        env.MapUserPage(futex);
        env.MapUserPage(ptr);
        env.Write(futex, BitConverter.GetBytes(1u));
        var clock = realtime ? LinuxConstants.CLOCK_REALTIME : LinuxConstants.CLOCK_MONOTONIC;
        var sw = Stopwatch.StartNew();
        var now = await ReadClockNs(env, (uint)clock, ptr);
        var deadline = now + 50_000_000;
        WriteDeadline64(env, ptr, deadline);
        var op = (uint)(LinuxConstants.FUTEX_WAIT_BITSET | (realtime ? LinuxConstants.FUTEX_CLOCK_REALTIME : 0));
        var (rc, finished) = await env.InvokeThenReadClockNs("SysFutexTime64", futex, op, 1, ptr, 0,
            LinuxConstants.FUTEX_BITSET_MATCH_ANY, (uint)clock, ptr);
        Assert.Equal(-(int)Errno.ETIMEDOUT, rc);
        Assert.True(finished >= deadline,
            $"Futex wait returned at guest time {finished} before deadline {deadline}.");
        Assert.InRange(sw.ElapsedMilliseconds, 35L, 500L);
    }

    [Theory]
    [InlineData(LinuxConstants.CLOCK_MONOTONIC)]
    [InlineData(LinuxConstants.CLOCK_BOOTTIME)]
    [InlineData(LinuxConstants.CLOCK_REALTIME)]
    public async Task GuestClocks_AbsoluteTimerFdExpiresAtGuestDeadline(uint clock)
    {
        using var env = new TestEnv();
        const uint ptr = 0x43000, clockPtr = 0x43100;
        env.MapUserPage(ptr);
        var fd = await env.Invoke("SysTimerFdCreate", clock, 0, 0, 0, 0, 0);
        Assert.True(fd >= 0);
        var sw = Stopwatch.StartNew();
        var now = await ReadClockNs(env, clock, ptr);
        var deadline = now + 50_000_000;
        var it = new byte[16];
        BinaryPrimitives.WriteInt32LittleEndian(it.AsSpan(8, 4), checked((int)(deadline / 1_000_000_000L)));
        BinaryPrimitives.WriteInt32LittleEndian(it.AsSpan(12, 4), (int)(deadline % 1_000_000_000L));
        env.Write(ptr, it);
        Assert.Equal(0, await env.Invoke("SysTimerFdSetTime", (uint)fd, LinuxConstants.TFD_TIMER_ABSTIME, ptr, 0, 0, 0));
        var (readRc, finished) = await env.InvokeThenReadClockNs("SysRead", (uint)fd, ptr, 8, 0, 0, 0,
            clock, clockPtr);
        Assert.Equal(8, readRc);
        Assert.Equal(1UL, BinaryPrimitives.ReadUInt64LittleEndian(env.Read(ptr, 8)));
        Assert.True(finished >= deadline,
            $"timerfd read returned at guest time {finished} before deadline {deadline}.");
        Assert.InRange(sw.ElapsedMilliseconds, 35L, 500L);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TimerFd_SubMillisecondSpec_RoundsUpAndDisarms(bool time64)
    {
        using var env = new TestEnv();
        const uint specPtr = 0x45000, outPtr = 0x45500;
        env.MapUserPage(specPtr);
        var fd = await env.Invoke("SysTimerFdCreate", LinuxConstants.CLOCK_MONOTONIC, 0, 0, 0, 0, 0);
        Assert.True(fd >= 0);
        var setMethod = time64 ? "SysTimerFdSetTime64" : "SysTimerFdSetTime";
        var getMethod = time64 ? "SysTimerFdGetTime64" : "SysTimerFdGetTime";

        WriteTimerFdSpec(env, specPtr, time64, 0, 1_000_001, 0, 1);
        Assert.Equal(0, await env.Invoke(setMethod, (uint)fd, 0, specPtr, 0, 0, 0));

        var file = env.SyscallManager.FDs[fd];
        var inode = Assert.IsType<TimerFdInode>(file.OpenedInode);
        var armed = inode.InspectCheckpointInventory(file);
        Assert.True(armed.Armed, "A positive nanosecond first delay must arm the timerfd.");
        Assert.False(armed.Absolute);
        Assert.Equal(2L, armed.IntervalMs);
        Assert.NotNull(env.Scheduler.TimerSystem.GetNextExpiration());

        Assert.Equal(0, await env.Invoke(getMethod, (uint)fd, outPtr, 0, 0, 0, 0));
        var armedReadback = ReadTimerFdSpec(env, outPtr, time64);
        Assert.Equal(2L, armedReadback.IntervalMs);

        WriteTimerFdSpec(env, specPtr, time64, 0, 1_000_001, 0, 0);
        Assert.Equal(0, await env.Invoke(setMethod, (uint)fd, 0, specPtr, 0, 0, 0));
        var disarmed = inode.InspectCheckpointInventory(file);
        Assert.False(disarmed.Armed);
        Assert.Equal(2L, disarmed.IntervalMs);
        Assert.Null(env.Scheduler.TimerSystem.GetNextExpiration());
        Assert.Equal(0, await env.Invoke(getMethod, (uint)fd, outPtr, 0, 0, 0, 0));
        var disarmedReadback = ReadTimerFdSpec(env, outPtr, time64);
        Assert.Equal(2L, disarmedReadback.IntervalMs);
        Assert.Equal(0L, disarmedReadback.ValueMs);

        WriteTimerFdSpec(env, specPtr, time64, 0, 0, 0, 0);
        Assert.Equal(0, await env.Invoke(setMethod, (uint)fd, 0, specPtr, 0, 0, 0));
        Assert.Equal(0L, inode.InspectCheckpointInventory(file).IntervalMs);
    }

    [Fact]
    public async Task TimerFd_SetTime64_RejectsOverflowingTimespecWithoutClobberingState()
    {
        using var env = new TestEnv();
        const uint specPtr = 0x46000, oldPtr = 0x46300;
        env.MapUserPage(specPtr);
        var fd = await env.Invoke("SysTimerFdCreate", LinuxConstants.CLOCK_MONOTONIC, 0, 0, 0, 0, 0);
        Assert.True(fd >= 0);

        WriteTimerFdSpec(env, specPtr, true, 60, 0, 120, 0);
        Assert.Equal(0, await env.Invoke("SysTimerFdSetTime64", (uint)fd, 0, specPtr, 0, 0, 0));
        var file = env.SyscallManager.FDs[fd];
        var inode = Assert.IsType<TimerFdInode>(file.OpenedInode);
        var before = inode.InspectCheckpointInventory(file);
        var beforeNext = env.Scheduler.TimerSystem.GetNextExpiration();
        Assert.True(before.Armed);
        Assert.Equal(60_000L, before.IntervalMs);
        Assert.NotNull(beforeNext);

        var sentinel = Enumerable.Repeat((byte)0xA5, 32).ToArray();
        var overflowingSeconds = long.MaxValue / 1000;
        var invalidSpecs = new (long IntervalSec, long IntervalNsec, long ValueSec, long ValueNsec)[]
        {
            (0, 0, overflowingSeconds, 999_999_999),
            (overflowingSeconds, 999_999_999, 0, 1)
        };
        foreach (var invalid in invalidSpecs)
        {
            env.Write(oldPtr, sentinel);
            WriteTimerFdSpec(env, specPtr, true, invalid.IntervalSec, invalid.IntervalNsec, invalid.ValueSec,
                invalid.ValueNsec);
            Assert.Equal(-(int)Errno.EINVAL,
                await env.Invoke("SysTimerFdSetTime64", (uint)fd, 0, specPtr, oldPtr, 0, 0));
            Assert.True(sentinel.SequenceEqual(env.Read(oldPtr, 32)));

            var after = inode.InspectCheckpointInventory(file);
            Assert.True(after.Armed);
            Assert.Equal(before.IntervalMs, after.IntervalMs);
            Assert.Equal(before.SchedulerDeadlineTick, after.SchedulerDeadlineTick);
            Assert.Equal(beforeNext, env.Scheduler.TimerSystem.GetNextExpiration());
        }
    }

    [Fact]
    public async Task TimerFd_LongMaxMillisecondsDoesNotWrapToImmediateWake()
    {
        using var env = new TestEnv();
        const uint specPtr = 0x47000;
        env.MapUserPage(specPtr);
        env.Scheduler.TimerSystem.Advance(env.Scheduler.CurrentTick + 1_000_000);
        var fd = await env.Invoke("SysTimerFdCreate", LinuxConstants.CLOCK_MONOTONIC, 0, 0, 0, 0, 0);
        Assert.True(fd >= 0);

        // 9223372036854775s + 807ms is exactly long.MaxValue milliseconds.
        WriteTimerFdSpec(env, specPtr, true, 0, 0, long.MaxValue / 1000, 807_000_000);
        Assert.Equal(0, await env.Invoke("SysTimerFdSetTime64", (uint)fd, 0, specPtr, 0, 0, 0));

        var file = env.SyscallManager.FDs[fd];
        var inode = Assert.IsType<TimerFdInode>(file.OpenedInode);
        var inventory = inode.InspectCheckpointInventory(file);
        Assert.True(inventory.Armed);
        Assert.Equal(long.MaxValue, inventory.SchedulerDeadlineTick);
        Assert.Equal(long.MaxValue, env.Scheduler.TimerSystem.GetNextExpiration());
        Assert.False(env.Scheduler.TimerSystem.HasLiveTimerDueWithinTwoTicks());
    }

    [Fact]
    public async Task ClockGetTime64_SupportedApproximateClocks_ReturnSuccessAndValidTimespec()
    {
        using var env = new TestEnv();
        const uint tsPtr = 0x43000;
        env.MapUserPage(tsPtr);

        foreach (var clockId in new[]
                 {
                     LinuxConstants.CLOCK_REALTIME_COARSE,
                     LinuxConstants.CLOCK_MONOTONIC_RAW,
                     LinuxConstants.CLOCK_MONOTONIC_COARSE,
                     LinuxConstants.CLOCK_BOOTTIME
                 })
        {
            var rc = await env.Invoke("SysClockGetTime64", (uint)clockId, tsPtr, 0, 0, 0, 0);
            Assert.Equal(0, rc);

            var ts = env.Read(tsPtr, 16);
            var sec = BinaryPrimitives.ReadInt64LittleEndian(ts.AsSpan(0, 8));
            var nsec = BinaryPrimitives.ReadInt64LittleEndian(ts.AsSpan(8, 8));
            Assert.True(sec >= 0);
            Assert.InRange(nsec, 0, 999_999_999);
        }
    }

    [Fact]
    public async Task ClockGetTime64_CpuAccountingClocks_ReturnAccountingSnapshots()
    {
        using var env = new TestEnv();
        const uint tsPtr = 0x44000;
        env.MapUserPage(tsPtr);
        env.Task.AddCpuTime(9_000_000);
        env.Process.AccumulateExitedThreadCpuTime(new CpuTimeSnapshot(4_000_000, 0));

        Assert.Equal(0,
            await env.Invoke("SysClockGetTime64", LinuxConstants.CLOCK_PROCESS_CPUTIME_ID, tsPtr, 0, 0, 0, 0));
        var processTs = env.Read(tsPtr, 16);
        Assert.Equal(0L, BinaryPrimitives.ReadInt64LittleEndian(processTs.AsSpan(0, 8)));
        Assert.Equal(13_000_000L, BinaryPrimitives.ReadInt64LittleEndian(processTs.AsSpan(8, 8)));

        Assert.Equal(0,
            await env.Invoke("SysClockGetTime64", LinuxConstants.CLOCK_THREAD_CPUTIME_ID, tsPtr, 0, 0, 0, 0));
        var threadTs = env.Read(tsPtr, 16);
        Assert.Equal(0L, BinaryPrimitives.ReadInt64LittleEndian(threadTs.AsSpan(0, 8)));
        Assert.Equal(9_000_000L, BinaryPrimitives.ReadInt64LittleEndian(threadTs.AsSpan(8, 8)));
    }

    [Fact]
    public async Task FutexWait_Timeout_ReturnsEtimedout()
    {
        using var env = new TestEnv();
        const uint futexPtr = 0x3D000;
        const uint timeoutPtr = 0x3E000;
        env.MapUserPage(futexPtr);
        env.MapUserPage(timeoutPtr);
        env.Write(futexPtr, BitConverter.GetBytes(1u));

        var ts = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(ts.AsSpan(0, 4), 0);
        BinaryPrimitives.WriteInt32LittleEndian(ts.AsSpan(4, 4), 50_000_000);
        env.Write(timeoutPtr, ts);

        var rc = await env.Invoke("SysFutex", futexPtr, LinuxConstants.FUTEX_WAIT, 1, timeoutPtr, 0, 0);
        Assert.Equal(-(int)Errno.ETIMEDOUT, rc);
    }

    [Fact]
    public async Task SemTimedOpTime64_Timeout_ReturnsEagain()
    {
        using var env = new TestEnv();
        const uint sopsPtr = 0x3F000;
        const uint timeoutPtr = 0x40000;
        env.MapUserPage(sopsPtr);
        env.MapUserPage(timeoutPtr);

        var semid = await env.Invoke("SysSemGet", LinuxConstants.IPC_PRIVATE, 1, LinuxConstants.IPC_CREAT | 0x1FF, 0, 0,
            0);
        Assert.True(semid >= 0);

        var sops = new byte[6];
        BinaryPrimitives.WriteInt16LittleEndian(sops.AsSpan(0, 2), 0);
        BinaryPrimitives.WriteInt16LittleEndian(sops.AsSpan(2, 2), -1);
        BinaryPrimitives.WriteInt16LittleEndian(sops.AsSpan(4, 2), 0);
        env.Write(sopsPtr, sops);

        var timeout = new byte[16];
        BinaryPrimitives.WriteInt64LittleEndian(timeout.AsSpan(0, 8), 0);
        BinaryPrimitives.WriteInt64LittleEndian(timeout.AsSpan(8, 8), 50_000_000);
        env.Write(timeoutPtr, timeout);

        var rc = await env.Invoke("SysSemTimedOpTime64", (uint)semid, sopsPtr, 1, timeoutPtr, 0, 0);
        Assert.Equal(-(int)Errno.EAGAIN, rc);
    }

    [Fact]
    public void FutexWait_IsInNeverRestartList()
    {
        using var env = new TestEnv();
        var method = typeof(FiberTask).GetMethod("IsSyscallNeverRestart",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);

        var restartNever = (bool)method!.Invoke(null,
            [env.Task, (uint)X86SyscallNumbers.futex, 0u, (uint)LinuxConstants.FUTEX_WAIT])!;

        Assert.True(restartNever);
    }

    [Fact]
    public async Task Splice_BlockingWaitInterrupted_ReturnsErestartsys()
    {
        using var env = new TestEnv();
        const uint inPipeAddr = 0x41000;
        const uint outPipeAddr = 0x42000;
        env.MapUserPage(inPipeAddr);
        env.MapUserPage(outPipeAddr);

        Assert.Equal(0, await Invoke(env, "SysPipe", inPipeAddr, 0, 0, 0, 0, 0));
        Assert.Equal(0, await Invoke(env, "SysPipe", outPipeAddr, 0, 0, 0, 0, 0));
        var (rfd, _) = ReadPipeFds(env, inPipeAddr);
        var (_, wfd) = ReadPipeFds(env, outPipeAddr);

        var pending = env.StartOnScheduler(() => InvokeSplice(env, (uint)rfd, 0, (uint)wfd, 0, 1, 0));
        Assert.False(pending.IsCompleted);

        await env.WaitForBackgroundSchedulerAsync();
        await env.PostSignalAsync((int)Signal.SIGUSR1);

        var rc = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(-(int)Errno.ERESTARTSYS, rc);
    }

#if FIBER_NATIVE_KERNEL
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Splice_InterruptedWhileDestinationFullPreservesSourceForAnotherReader(bool readBeforeInterrupt)
    {
        using var env = new TestEnv();
        const uint inAddr = 0x41000, outAddr = 0x42000;
        env.MapUserPage(inAddr);
        env.MapUserPage(outAddr);
        Assert.Equal(0, await Invoke(env, "SysPipe", inAddr, 0, 0, 0, 0, 0));
        Assert.Equal(0, await Invoke(env, "SysPipe", outAddr, 0, 0, 0, 0, 0));
        var (rfd, inWriter) = ReadPipeFds(env, inAddr);
        var (_, outWriter) = ReadPipeFds(env, outAddr);
        var inputFile = env.SyscallManager.GetFD(rfd)!;
        var inputWrite = env.SyscallManager.GetFD(inWriter)!;
        var outputFile = env.SyscallManager.GetFD(outWriter)!;
        var input = Assert.IsType<PipeInode>(inputFile.IoInode);
        var output = Assert.IsType<PipeInode>(outputFile.IoInode);
        Assert.Equal(4, input.WriteFromHost(env.Task, inputWrite, "data"u8, 0));
        Assert.Equal(output.Capacity, output.WriteFromHost(env.Task, outputFile, new byte[output.Capacity], 0));
        var pending = env.StartOnScheduler(() => InvokeSplice(env, (uint)rfd, 0, (uint)outWriter, 0, 4, 0));
        Assert.False(pending.IsCompleted);
        await env.WaitForBackgroundSchedulerAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var bytes = new byte[4];
        if (readBeforeInterrupt)
            await env.InvokeOnSchedulerAsync(() => Assert.Equal(4, input.ReadToHost(env.Task, inputFile, bytes, 0)))
                .WaitAsync(TimeSpan.FromSeconds(5));
        await env.PostSignalAsync((int)Signal.SIGUSR1).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(-(int)Errno.ERESTARTSYS, await pending.WaitAsync(TimeSpan.FromSeconds(5)));
        if (!readBeforeInterrupt)
            Assert.Equal(4, await env.StartOnScheduler(() =>
                ValueTask.FromResult(input.ReadToHost(env.Task, inputFile, bytes, 0))).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("data"u8.ToArray(), bytes);
    }
#endif

    [Fact]
    public async Task Tee_BlockingWaitInterrupted_ReturnsErestartsys()
    {
        using var env = new TestEnv();
        const uint inPipeAddr = 0x43000;
        const uint outPipeAddr = 0x44000;
        env.MapUserPage(inPipeAddr);
        env.MapUserPage(outPipeAddr);

        Assert.Equal(0, await Invoke(env, "SysPipe", inPipeAddr, 0, 0, 0, 0, 0));
        Assert.Equal(0, await Invoke(env, "SysPipe", outPipeAddr, 0, 0, 0, 0, 0));
        var (rfd, _) = ReadPipeFds(env, inPipeAddr);
        var (_, wfd) = ReadPipeFds(env, outPipeAddr);

        var pending = env.StartOnScheduler(() => InvokeTee(env, (uint)rfd, (uint)wfd, 1, 0));
        Assert.False(pending.IsCompleted);

        await env.WaitForBackgroundSchedulerAsync();
        await env.PostSignalAsync((int)Signal.SIGUSR1);

        var rc = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(-(int)Errno.ERESTARTSYS, rc);
    }

    [Fact]
    public async Task Pselect6_InvalidSigsetSize_ReturnsEinval()
    {
        using var env = new TestEnv();
        const uint tsPtr = 0x11000;
        const uint sigArgPtr = 0x12000;
        const uint sigMaskPtr = 0x13000;
        env.MapUserPage(tsPtr);
        env.MapUserPage(sigArgPtr);
        env.MapUserPage(sigMaskPtr);
        env.Write(tsPtr, new byte[8]); // zero timeout
        env.Write(sigMaskPtr, new byte[8]);

        var sigArg = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(sigArg.AsSpan(0, 4), sigMaskPtr);
        BinaryPrimitives.WriteUInt32LittleEndian(sigArg.AsSpan(4, 4), 4); // invalid, expected 8
        env.Write(sigArgPtr, sigArg);

        var rc = await Invoke(env, "SysPselect6", 0, 0, 0, 0, tsPtr, sigArgPtr);
        Assert.Equal(-(int)Errno.EINVAL, rc);
    }

    [Fact]
    public async Task Ppoll_InvalidSigsetSize_ReturnsEinval()
    {
        using var env = new TestEnv();
        const uint sigMaskPtr = 0x14000;
        env.MapUserPage(sigMaskPtr);
        env.Write(sigMaskPtr, new byte[8]);

        var rc = await Invoke(env, "SysPpoll", 0, 0, 0, sigMaskPtr, 4, 0);
        Assert.Equal(-(int)Errno.EINVAL, rc);
    }

    [Fact]
    public async Task PpollTime64_InvalidNsec_ReturnsEinval()
    {
        using var env = new TestEnv();
        const uint ts64Ptr = 0x15000;
        env.MapUserPage(ts64Ptr);
        var ts = new byte[16];
        BinaryPrimitives.WriteInt64LittleEndian(ts.AsSpan(0, 8), 0);
        BinaryPrimitives.WriteInt64LittleEndian(ts.AsSpan(8, 8), 1_000_000_000); // invalid nsec
        env.Write(ts64Ptr, ts);

        var rc = await Invoke(env, "SysPpollTime64", 0, 0, ts64Ptr, 0, 0, 0);
        Assert.Equal(-(int)Errno.EINVAL, rc);
    }

    [Fact]
    public async Task EpollPwait2_ZeroTimeout_ReturnsZero()
    {
        using var env = new TestEnv();
        const uint eventsPtr = 0x16000;
        const uint ts64Ptr = 0x17000;
        env.MapUserPage(eventsPtr);
        env.MapUserPage(ts64Ptr);
        env.Write(ts64Ptr, new byte[16]); // timespec64 {0,0}

        var epfd = await Invoke(env, "SysEpollCreate1", 0, 0, 0, 0, 0, 0);
        Assert.True(epfd >= 0);

        var rc = await Invoke(env, "SysEpollPwait2", (uint)epfd, eventsPtr, 1, ts64Ptr, 0, 0);
        Assert.Equal(0, rc);
    }

    [Fact]
    public async Task Ppoll_EventFdWake_CompletesAndSetsRevents()
    {
        using var env = new TestEnv();
        const uint pollfdPtr = 0x18000;
        const uint tsPtr = 0x19000;
        env.MapUserPage(pollfdPtr);
        env.MapUserPage(tsPtr);

        var eventFd = new EventFdInode(10, env.SyscallManager.MemfdSuperBlock, env.Task.CommonKernel, 0,
            FileFlags.O_RDWR);
        var file = new LinuxFile(new Dentry(FsName.FromString("eventfd"), eventFd, null, env.SyscallManager.MemfdSuperBlock),
            FileFlags.O_RDWR, env.SyscallManager.AnonMount);
        var fd = env.SyscallManager.AllocFD(file);

        env.WriteStruct(pollfdPtr, new PollFd
        {
            Fd = fd,
            Events = LinuxConstants.POLLIN,
            Revents = 0
        });

        var ts = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(ts.AsSpan(0, 4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(ts.AsSpan(4, 4), 0);
        env.Write(tsPtr, ts);

        var pending = env.StartOnScheduler(() => env.Invoke("SysPpoll", pollfdPtr, 1, tsPtr, 0, 0, 0));
        Assert.False(pending.IsCompleted);

        var payload = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(payload, 1);
        await env.WaitForBackgroundSchedulerAsync();
        await env.InvokeOnSchedulerAsync(() => Assert.Equal(8, eventFd.WriteFromHost(null, file, payload, 0)));

        var rc = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, rc);

        var pfd = env.ReadStruct<PollFd>(pollfdPtr);
        Assert.Equal(LinuxConstants.POLLIN, pfd.Revents);
    }

    [Fact]
    public async Task Ppoll_ControllingTtyWithoutBackingTty_ReportsHupAndErrImmediately()
    {
        using var env = new TestEnv();
        const uint pollfdPtr = 0x181000;
        env.MapUserPage(pollfdPtr);

        var inode = new ControllingTtyInode(env.SyscallManager.MemfdSuperBlock);
        var file = new LinuxFile(new Dentry(FsName.FromString("tty"), inode, null, env.SyscallManager.MemfdSuperBlock),
            FileFlags.O_RDWR, env.SyscallManager.AnonMount);
        var fd = env.SyscallManager.AllocFD(file);

        env.WriteStruct(pollfdPtr, new PollFd { Fd = fd, Events = LinuxConstants.POLLIN, Revents = 0 });

        var rc = await env.Invoke("SysPpoll", pollfdPtr, 1, 0, 0, 0, 0);
        Assert.Equal(1, rc);

        var pfd = env.ReadStruct<PollFd>(pollfdPtr);
        Assert.Equal((short)(PollEvents.POLLHUP | PollEvents.POLLERR), pfd.Revents);
    }

    [Fact]
    public async Task EpollPwait2_ReadyEvent_ReturnsOneAndWritesEvent()
    {
        using var env = new TestEnv();
        const uint eventsPtr = 0x1A000;
        const uint epollEventPtr = 0x1B000;
        env.MapUserPage(eventsPtr);
        env.MapUserPage(epollEventPtr);

        var epfd = await Invoke(env, "SysEpollCreate1", 0, 0, 0, 0, 0, 0);
        Assert.True(epfd >= 0);

        var eventFd = new EventFdInode(11, env.SyscallManager.MemfdSuperBlock, env.Task.CommonKernel, 0,
            FileFlags.O_RDWR);
        var file = new LinuxFile(new Dentry(FsName.FromString("eventfd"), eventFd, null, env.SyscallManager.MemfdSuperBlock),
            FileFlags.O_RDWR, env.SyscallManager.AnonMount);
        var fd = env.SyscallManager.AllocFD(file);

        var epollEvent = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(epollEvent.AsSpan(0, 4), LinuxConstants.EPOLLIN);
        BinaryPrimitives.WriteUInt64LittleEndian(epollEvent.AsSpan(4, 8), 0x1122334455667788UL);
        env.Write(epollEventPtr, epollEvent);

        var ctl = await Invoke(env, "SysEpollCtl", (uint)epfd, LinuxConstants.EPOLL_CTL_ADD, (uint)fd, epollEventPtr, 0,
            0);
        Assert.Equal(0, ctl);

        var payload = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(payload, 1);
        Assert.Equal(8, eventFd.WriteFromHost(null, file, payload, 0));

        var rc = await Invoke(env, "SysEpollPwait2", (uint)epfd, eventsPtr, 1, 0, 0, 0);
        Assert.Equal(1, rc);
        Assert.Equal(LinuxConstants.EPOLLIN,
            BinaryPrimitives.ReadUInt32LittleEndian(env.Read(eventsPtr, 12).AsSpan(0, 4)));
        Assert.Equal(0x1122334455667788UL,
            BinaryPrimitives.ReadUInt64LittleEndian(env.Read(eventsPtr, 12).AsSpan(4, 8)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EpollPwait2_SignalFdWakesForBlockedSignals(bool edgeTriggered)
    {
        using var env = new TestEnv();
        const uint eventsPtr = 0x1A000, watchPtr = 0x1B000, bufferPtr = 0x1C000;
        env.MapUserPage(eventsPtr);
        env.MapUserPage(watchPtr);
        env.MapUserPage(bufferPtr);
        const Signal signal = Signal.SIGTERM;
        var mask = 1UL << ((int)signal - 1);
        env.Task.SignalMask = mask;
        var inode = new SignalFdInode(11, env.SyscallManager.MemfdSuperBlock, mask);
        var file = new LinuxFile(new Dentry(FsName.FromString("signalfd"), inode, null,
            env.SyscallManager.MemfdSuperBlock), FileFlags.O_NONBLOCK, env.SyscallManager.AnonMount);
        var fd = env.SyscallManager.AllocFD(file);
        var epfd = await Invoke(env, "SysEpollCreate1", 0, 0, 0, 0, 0, 0);

        var watch = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(watch, LinuxConstants.EPOLLIN |
            (edgeTriggered ? LinuxConstants.EPOLLET : 0));
        env.Write(watchPtr, watch);
        Assert.Equal(0, await Invoke(env, "SysEpollCtl", (uint)epfd, LinuxConstants.EPOLL_CTL_ADD,
            (uint)fd, watchPtr, 0, 0));

        for (var i = 0; i < 2; i++)
        {
            var wait = env.StartOnScheduler(() =>
                env.Invoke("SysEpollPwait2", (uint)epfd, eventsPtr, 1, 0, 0, 0));
            Assert.False(wait.IsCompleted);
            await env.WaitForBackgroundSchedulerAsync();
            await env.PostSignalAsync((int)signal);

            Assert.Equal(1, await wait.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(LinuxConstants.EPOLLIN, BinaryPrimitives.ReadUInt32LittleEndian(env.Read(eventsPtr, 12)));
            Assert.Equal(128, await Invoke(env, "SysRead", (uint)fd, bufferPtr, 128, 0, 0, 0));
            Assert.Equal((uint)signal, BinaryPrimitives.ReadUInt32LittleEndian(env.Read(bufferPtr, 128)));
        }
    }

    [Fact]
    public async Task EpollPwait2_TtyEdgeTriggeredRead_RearmsAfterRead()
    {
        using var env = new TestEnv();
        const uint eventsPtr = 0x1C000;
        const uint epollEventPtr = 0x1D000;
        const uint readBufPtr = 0x1E000;
        env.MapUserPage(eventsPtr);
        env.MapUserPage(epollEventPtr);
        env.MapUserPage(readBufPtr);

        var epfd = await Invoke(env, "SysEpollCreate1", 0, 0, 0, 0, 0, 0);
        Assert.True(epfd >= 0);

        var (fd, tty) = CreateTty(env, 1, 0);

        var epollEvent = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(epollEvent.AsSpan(0, 4),
            LinuxConstants.EPOLLIN | LinuxConstants.EPOLLET);
        BinaryPrimitives.WriteUInt64LittleEndian(epollEvent.AsSpan(4, 8), 0x8877665544332211UL);
        env.Write(epollEventPtr, epollEvent);

        Assert.Equal(0, await Invoke(env, "SysEpollCtl", (uint)epfd, LinuxConstants.EPOLL_CTL_ADD, (uint)fd,
            epollEventPtr, 0, 0));

        var firstWait = env.StartOnScheduler(() => env.Invoke("SysEpollPwait2", (uint)epfd, eventsPtr, 1, 0, 0, 0));
        Assert.False(firstWait.IsCompleted);

        await env.WaitForBackgroundSchedulerAsync();
        await env.InvokeOnSchedulerAsync(() => tty.Input([(byte)'a']));

        Assert.Equal(1, await firstWait.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(LinuxConstants.EPOLLIN,
            BinaryPrimitives.ReadUInt32LittleEndian(env.Read(eventsPtr, 12).AsSpan(0, 4)));
        Assert.Equal(1, await Invoke(env, "SysRead", (uint)fd, readBufPtr, 1, 0, 0, 0));
        Assert.Equal((byte)'a', env.Read(readBufPtr, 1)[0]);

        var secondWait = env.StartOnScheduler(() => env.Invoke("SysEpollPwait2", (uint)epfd, eventsPtr, 1, 0, 0, 0));
        Assert.False(secondWait.IsCompleted);

        await env.WaitForBackgroundSchedulerAsync();
        await env.InvokeOnSchedulerAsync(() => tty.Input([(byte)'b']));

        Assert.Equal(1, await secondWait.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(LinuxConstants.EPOLLIN,
            BinaryPrimitives.ReadUInt32LittleEndian(env.Read(eventsPtr, 12).AsSpan(0, 4)));
        Assert.Equal(1, await Invoke(env, "SysRead", (uint)fd, readBufPtr, 1, 0, 0, 0));
        Assert.Equal((byte)'b', env.Read(readBufPtr, 1)[0]);
    }

    [Fact]
    public async Task EpollCtl_EpollWakeup_IsAcceptedAsNoOpHint()
    {
        using var env = new TestEnv();
        const uint eventsPtr = 0x2A000;
        const uint epollEventPtr = 0x2B000;
        env.MapUserPage(eventsPtr);
        env.MapUserPage(epollEventPtr);

        var epfd = await Invoke(env, "SysEpollCreate1", 0, 0, 0, 0, 0, 0);
        Assert.True(epfd >= 0);

        var eventFd = new EventFdInode(111, env.SyscallManager.MemfdSuperBlock, env.Task.CommonKernel, 0,
            FileFlags.O_RDWR);
        var file = new LinuxFile(new Dentry(FsName.FromString("eventfd"), eventFd, null, env.SyscallManager.MemfdSuperBlock),
            FileFlags.O_RDWR, env.SyscallManager.AnonMount);
        var fd = env.SyscallManager.AllocFD(file);

        var epollEvent = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(epollEvent.AsSpan(0, 4),
            LinuxConstants.EPOLLIN | LinuxConstants.EPOLLWAKEUP);
        BinaryPrimitives.WriteUInt64LittleEndian(epollEvent.AsSpan(4, 8), 0xABCDEF0123456789UL);
        env.Write(epollEventPtr, epollEvent);

        Assert.Equal(0, await Invoke(env, "SysEpollCtl", (uint)epfd, LinuxConstants.EPOLL_CTL_ADD, (uint)fd,
            epollEventPtr, 0, 0));

        var payload = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(payload, 1);
        Assert.Equal(8, eventFd.WriteFromHost(null, file, payload, 0));

        var rc = await Invoke(env, "SysEpollPwait2", (uint)epfd, eventsPtr, 1, 0, 0, 0);
        Assert.Equal(1, rc);
        Assert.Equal(LinuxConstants.EPOLLIN,
            BinaryPrimitives.ReadUInt32LittleEndian(env.Read(eventsPtr, 12).AsSpan(0, 4)));
    }

    [Fact]
    public async Task EpollCtl_EpollExclusive_ReturnsEinval()
    {
        using var env = new TestEnv();
        const uint epollEventPtr = 0x2C000;
        env.MapUserPage(epollEventPtr);

        var epfd = await Invoke(env, "SysEpollCreate1", 0, 0, 0, 0, 0, 0);
        Assert.True(epfd >= 0);

        var eventFd = new EventFdInode(112, env.SyscallManager.MemfdSuperBlock, env.Task.CommonKernel, 0,
            FileFlags.O_RDWR);
        var file = new LinuxFile(new Dentry(FsName.FromString("eventfd"), eventFd, null, env.SyscallManager.MemfdSuperBlock),
            FileFlags.O_RDWR, env.SyscallManager.AnonMount);
        var fd = env.SyscallManager.AllocFD(file);

        var epollEvent = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(epollEvent.AsSpan(0, 4),
            LinuxConstants.EPOLLIN | LinuxConstants.EPOLLEXCLUSIVE);
        env.Write(epollEventPtr, epollEvent);

        var rc = await Invoke(env, "SysEpollCtl", (uint)epfd, LinuxConstants.EPOLL_CTL_ADD, (uint)fd, epollEventPtr, 0,
            0);
        Assert.Equal(-(int)Errno.EINVAL, rc);
    }

    [Fact]
    public async Task Pause_DefaultIgnoredSignal_MustNotReturnUntilInterruptingSignalArrives()
    {
        using var env = new TestEnv();

        var pending = env.StartOnScheduler(() => env.Invoke("SysPause", 0, 0, 0, 0, 0, 0));
        Assert.False(pending.IsCompleted);

        await env.WaitForBackgroundSchedulerAsync();
        await env.PostSignalAsync((int)Signal.SIGWINCH);
        Assert.False(pending.IsCompleted);

        await env.PostSignalAsync((int)Signal.SIGUSR1);

        var rc = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(-(int)Errno.ERESTARTSYS, rc);
    }

    [Fact]
    public async Task Ppoll_DefaultIgnoredSignal_MustNotInterruptWait()
    {
        using var env = new TestEnv();
        const uint pollfdPtr = 0x23000;
        const uint tsPtr = 0x24000;
        env.MapUserPage(pollfdPtr);
        env.MapUserPage(tsPtr);

        var eventFd = new EventFdInode(12, env.SyscallManager.MemfdSuperBlock, env.Task.CommonKernel, 0,
            FileFlags.O_RDWR);
        var file = new LinuxFile(new Dentry(FsName.FromString("eventfd"), eventFd, null, env.SyscallManager.MemfdSuperBlock),
            FileFlags.O_RDWR, env.SyscallManager.AnonMount);
        var fd = env.SyscallManager.AllocFD(file);

        env.WriteStruct(pollfdPtr, new PollFd { Fd = fd, Events = LinuxConstants.POLLIN, Revents = 0 });
        WriteTimespecSec(env, tsPtr, 1);

        var pending = env.StartOnScheduler(() => env.Invoke("SysPpoll", pollfdPtr, 1, tsPtr, 0, 0, 0));
        Assert.False(pending.IsCompleted);

        await env.WaitForBackgroundSchedulerAsync();
        await env.PostSignalAsync((int)Signal.SIGWINCH);
        Assert.False(pending.IsCompleted);

        var payload = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(payload, 1);
        await env.InvokeOnSchedulerAsync(() => Assert.Equal(8, eventFd.WriteFromHost(null, file, payload, 0)));

        var rc = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, rc);
    }

    [Fact]
    public async Task Ppoll_InterruptingSignal_MustReturnErestartsys()
    {
        using var env = new TestEnv();
        const uint pollfdPtr = 0x25000;
        const uint tsPtr = 0x26000;
        env.MapUserPage(pollfdPtr);
        env.MapUserPage(tsPtr);

        var eventFd = new EventFdInode(13, env.SyscallManager.MemfdSuperBlock, env.Task.CommonKernel, 0,
            FileFlags.O_RDWR);
        var file = new LinuxFile(new Dentry(FsName.FromString("eventfd"), eventFd, null, env.SyscallManager.MemfdSuperBlock),
            FileFlags.O_RDWR, env.SyscallManager.AnonMount);
        var fd = env.SyscallManager.AllocFD(file);

        env.WriteStruct(pollfdPtr, new PollFd { Fd = fd, Events = LinuxConstants.POLLIN, Revents = 0 });
        WriteTimespecSec(env, tsPtr, 1);

        var pending = env.StartOnScheduler(() => env.Invoke("SysPpoll", pollfdPtr, 1, tsPtr, 0, 0, 0));
        Assert.False(pending.IsCompleted);

        await env.WaitForBackgroundSchedulerAsync();
        await env.PostSignalAsync((int)Signal.SIGUSR1);

        var rc = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(-(int)Errno.ERESTARTSYS, rc);
    }

    [Fact]
    public async Task EpollPwait2_DefaultIgnoredSignal_MustNotInterruptWait()
    {
        using var env = new TestEnv();
        const uint eventsPtr = 0x27000;
        const uint epollEventPtr = 0x28000;
        const uint ts64Ptr = 0x29000;
        env.MapUserPage(eventsPtr);
        env.MapUserPage(epollEventPtr);
        env.MapUserPage(ts64Ptr);

        var epfd = await Invoke(env, "SysEpollCreate1", 0, 0, 0, 0, 0, 0);
        Assert.True(epfd >= 0);

        var eventFd = new EventFdInode(14, env.SyscallManager.MemfdSuperBlock, env.Task.CommonKernel, 0,
            FileFlags.O_RDWR);
        var file = new LinuxFile(new Dentry(FsName.FromString("eventfd"), eventFd, null, env.SyscallManager.MemfdSuperBlock),
            FileFlags.O_RDWR, env.SyscallManager.AnonMount);
        var fd = env.SyscallManager.AllocFD(file);

        var epollEvent = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(epollEvent.AsSpan(0, 4), LinuxConstants.EPOLLIN);
        BinaryPrimitives.WriteUInt64LittleEndian(epollEvent.AsSpan(4, 8), 0x9988776655443322UL);
        env.Write(epollEventPtr, epollEvent);

        Assert.Equal(0, await Invoke(env, "SysEpollCtl", (uint)epfd, LinuxConstants.EPOLL_CTL_ADD, (uint)fd,
            epollEventPtr, 0, 0));

        var ts = new byte[16];
        BinaryPrimitives.WriteInt64LittleEndian(ts.AsSpan(0, 8), 1);
        BinaryPrimitives.WriteInt64LittleEndian(ts.AsSpan(8, 8), 0);
        env.Write(ts64Ptr, ts);

        var pending = env.StartOnScheduler(() => env.Invoke("SysEpollPwait2", (uint)epfd, eventsPtr, 1, ts64Ptr, 0, 0));
        Assert.False(pending.IsCompleted);

        await env.WaitForBackgroundSchedulerAsync();
        await env.PostSignalAsync((int)Signal.SIGWINCH);
        Assert.False(pending.IsCompleted);

        var payload = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(payload, 1);
        await env.InvokeOnSchedulerAsync(() => Assert.Equal(8, eventFd.WriteFromHost(null, file, payload, 0)));

        var rc = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, rc);
    }

    [Fact]
    public async Task Ppoll_HostListeningSocket_WakesOnIncomingConnection()
    {
        using var env = new TestEnv();
        const uint pollfdPtr = 0x1C000;
        const uint tsPtr = 0x1D000;
        env.MapUserPage(pollfdPtr);
        env.MapUserPage(tsPtr);

        var inode = new HostSocketInode(200, env.SyscallManager.MemfdSuperBlock, AddressFamily.InterNetwork,
            SocketType.Stream, ProtocolType.Tcp);
        inode.NativeSocket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        inode.NativeSocket.Listen(16);
        var listenEp = (IPEndPoint)inode.NativeSocket.LocalEndPoint!;

        var file = new LinuxFile(new Dentry(FsName.FromString("host-listen"), inode, null, env.SyscallManager.MemfdSuperBlock),
            FileFlags.O_RDWR, env.SyscallManager.AnonMount);
        var fd = env.SyscallManager.AllocFD(file);

        env.WriteStruct(pollfdPtr, new PollFd { Fd = fd, Events = LinuxConstants.POLLIN, Revents = 0 });
        WriteTimespecSec(env, tsPtr, 1);

        var pending = env.StartOnScheduler(() => env.Invoke("SysPpoll", pollfdPtr, 1, tsPtr, 0, 0, 0));
        Assert.False(pending.IsCompleted);

        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client.Connect(listenEp);

        var rc = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, rc);
        var pfd = env.ReadStruct<PollFd>(pollfdPtr);
        Assert.True((pfd.Revents & LinuxConstants.POLLIN) != 0);
    }

    [Fact]
    public async Task Ppoll_HostConnectedSocket_WakesOnReadableData()
    {
        using var env = new TestEnv();
        const uint pollfdPtr = 0x1E000;
        const uint tsPtr = 0x1F000;
        env.MapUserPage(pollfdPtr);
        env.MapUserPage(tsPtr);

        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);
        var ep = (IPEndPoint)listener.LocalEndPoint!;

        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client.Connect(ep);
        using var server = listener.Accept();
        server.Blocking = false;

        var inode = new HostSocketInode(201, env.SyscallManager.MemfdSuperBlock, server);
        var file = new LinuxFile(new Dentry(FsName.FromString("host-connected"), inode, null, env.SyscallManager.MemfdSuperBlock),
            FileFlags.O_RDWR, env.SyscallManager.AnonMount);
        var fd = env.SyscallManager.AllocFD(file);

        env.WriteStruct(pollfdPtr, new PollFd { Fd = fd, Events = LinuxConstants.POLLIN, Revents = 0 });
        WriteTimespecSec(env, tsPtr, 1);

        var pending = env.StartOnScheduler(() => env.Invoke("SysPpoll", pollfdPtr, 1, tsPtr, 0, 0, 0));
        Assert.False(pending.IsCompleted);

        var payload = new byte[] { 0x41 };
        _ = client.Send(payload);

        var rc = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, rc);
        var pfd = env.ReadStruct<PollFd>(pollfdPtr);
        Assert.True((pfd.Revents & LinuxConstants.POLLIN) != 0);
    }

    [Fact]
    public async Task Ppoll_HostNonBlockingConnect_WakesWithPollOutWithoutPollErr()
    {
        using var env = new TestEnv();
        const uint pollfdPtr = 0x21000;
        const uint tsPtr = 0x22000;
        env.MapUserPage(pollfdPtr);
        env.MapUserPage(tsPtr);

        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(16);
        var ep = (IPEndPoint)listener.LocalEndPoint!;

        var inode = new HostSocketInode(202, env.SyscallManager.MemfdSuperBlock, AddressFamily.InterNetwork,
            SocketType.Stream, ProtocolType.Tcp);
        var file = new LinuxFile(new Dentry(FsName.FromString("host-connect"), inode, null, env.SyscallManager.MemfdSuperBlock),
            FileFlags.O_RDWR | FileFlags.O_NONBLOCK, env.SyscallManager.AnonMount);
        var fd = env.SyscallManager.AllocFD(file);

        try
        {
            inode.NativeSocket.Connect(ep);
        }
        catch (SocketException ex)
        {
            Assert.True(ex.SocketErrorCode is SocketError.WouldBlock or SocketError.IOPending or SocketError.InProgress
                or SocketError.AlreadyInProgress);
        }

        env.WriteStruct(pollfdPtr, new PollFd { Fd = fd, Events = LinuxConstants.POLLOUT, Revents = 0 });
        WriteTimespecSec(env, tsPtr, 1);

        var pending = env.StartOnScheduler(() => env.Invoke("SysPpoll", pollfdPtr, 1, tsPtr, 0, 0, 0));

        var rc = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, rc);

        var pfd = env.ReadStruct<PollFd>(pollfdPtr);
        Assert.True((pfd.Revents & LinuxConstants.POLLOUT) != 0);
        Assert.True((pfd.Revents & PollEvents.POLLERR) == 0);
    }

    private static void WriteSockaddrIn(TestEnv env, uint addr, uint ipv4Be, ushort port)
    {
        Span<byte> buf = stackalloc byte[16];
        BinaryPrimitives.WriteUInt16LittleEndian(buf[..2], LinuxConstants.AF_INET);
        BinaryPrimitives.WriteUInt16BigEndian(buf[2..4], port);
        BinaryPrimitives.WriteUInt32BigEndian(buf[4..8], ipv4Be);
        env.Write(addr, buf);
    }

    [Fact]
    public async Task Socket_Host_RecvTimeout_Interrupted_ReturnsEintr()
    {
        using var env = new TestEnv();
        const uint optvalPtr = 0x30000;
        const uint bufPtr = 0x31000;
        env.MapUserPage(optvalPtr);
        env.MapUserPage(bufPtr);

        // Create Host socket
        var fd = await env.Invoke("SysSocket", LinuxConstants.AF_INET, LinuxConstants.SOCK_DGRAM, 0, 0, 0, 0);
        Assert.True(fd >= 0);

        // Set SO_RCVTIMEO
        var ts = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(ts.AsSpan(0, 4), 10); // 10 seconds
        BinaryPrimitives.WriteInt32LittleEndian(ts.AsSpan(4, 4), 0);
        env.Write(optvalPtr, ts);
        Assert.Equal(0,
            await env.Invoke("SysSetSockOpt", (uint)fd, LinuxConstants.SOL_SOCKET, LinuxConstants.SO_RCVTIMEO,
                optvalPtr, 8, 0));

        // Bind to any port so ReceiveFrom doesn't throw InvalidOperationException
        const uint bindAddrPtr = 0x34000;
        env.MapUserPage(bindAddrPtr);
        WriteSockaddrIn(env, bindAddrPtr, 0, 0); // INADDR_ANY:0
        Assert.Equal(0, await env.Invoke("SysBind", (uint)fd, bindAddrPtr, 16, 0, 0, 0));

        var pending = env.StartOnScheduler(() => env.Invoke("SysRecvFrom", (uint)fd, bufPtr, 64, 0, 0, 0));
        Assert.False(pending.IsCompleted);

        await env.WaitForBackgroundSchedulerAsync();
        await env.PostSignalAsync((int)Signal.SIGUSR1);

        var rc = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(-(int)Errno.EINTR, rc);
    }

    [Fact]
    public async Task Socket_Netstack_RecvTimeout_Interrupted_ReturnsEintr()
    {
        using var env = new TestEnv();
        env.SyscallManager.NetworkMode = NetworkMode.Private;
        const uint optvalPtr = 0x32000;
        const uint bufPtr = 0x33000;
        env.MapUserPage(optvalPtr);
        env.MapUserPage(bufPtr);

        // Create Netstack socket
        var fd = await env.Invoke("SysSocket", LinuxConstants.AF_INET, LinuxConstants.SOCK_DGRAM, 0, 0, 0, 0);
        Assert.True(fd >= 0);

        // Set SO_RCVTIMEO
        var ts = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(ts.AsSpan(0, 4), 10); // 10 seconds
        BinaryPrimitives.WriteInt32LittleEndian(ts.AsSpan(4, 4), 0);
        env.Write(optvalPtr, ts);
        Assert.Equal(0,
            await env.Invoke("SysSetSockOpt", (uint)fd, LinuxConstants.SOL_SOCKET, LinuxConstants.SO_RCVTIMEO,
                optvalPtr, 8, 0));

        // Bind to any port
        const uint bindAddrPtr = 0x35000;
        env.MapUserPage(bindAddrPtr);
        WriteSockaddrIn(env, bindAddrPtr, 0, 0);
        Assert.Equal(0, await env.Invoke("SysBind", (uint)fd, bindAddrPtr, 16, 0, 0, 0));

        var pending = env.StartOnScheduler(() => env.Invoke("SysRecvFrom", (uint)fd, bufPtr, 64, 0, 0, 0));
        Assert.False(pending.IsCompleted);

        await env.WaitForBackgroundSchedulerAsync();
        await env.PostSignalAsync((int)Signal.SIGUSR1);

        var rc = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(-(int)Errno.EINTR, rc);
    }

    [Fact]
    public async Task RecvTimeoutSocket_IsInNeverRestartList()
    {
        using var env = new TestEnv();
        const uint optvalPtr = 0x36000;
        env.MapUserPage(optvalPtr);
        env.Process.Syscalls = env.SyscallManager;

        var fd = await env.Invoke("SysSocket", LinuxConstants.AF_INET, LinuxConstants.SOCK_DGRAM, 0, 0, 0, 0);
        Assert.True(fd >= 0);

        var ts = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(ts.AsSpan(0, 4), 10);
        BinaryPrimitives.WriteInt32LittleEndian(ts.AsSpan(4, 4), 0);
        env.Write(optvalPtr, ts);
        Assert.Equal(0,
            await env.Invoke("SysSetSockOpt", (uint)fd, LinuxConstants.SOL_SOCKET, LinuxConstants.SO_RCVTIMEO,
                optvalPtr, 8, 0));

        var method = typeof(FiberTask).GetMethod("IsSyscallNeverRestart",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);

        var restartNever = (bool)method!.Invoke(null,
            [env.Task, (uint)X86SyscallNumbers.recvfrom, (uint)fd, 0u])!;

        Assert.True(restartNever);
    }

    [Fact]
    public void EpollWait_IsInStopSignalEintrList()
    {
        using var env = new TestEnv();
        var method = typeof(FiberTask).GetMethod("IsSyscallInterruptedByStopSignal",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);

        var stopInterrupted = (bool)method!.Invoke(null,
            [env.Task, (uint)X86SyscallNumbers.epoll_wait, 0u])!;

        Assert.True(stopInterrupted);
    }

    private static void WriteTimespecSec(TestEnv env, uint tsPtr, int seconds)
    {
        var ts = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(ts.AsSpan(0, 4), seconds);
        BinaryPrimitives.WriteInt32LittleEndian(ts.AsSpan(4, 4), 0);
        env.Write(tsPtr, ts);
    }

    private static (int rfd, int wfd) ReadPipeFds(TestEnv env, uint fdsAddr)
    {
        var buf = env.Read(fdsAddr, 8);
        var rfd = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(0, 4));
        var wfd = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(4, 4));
        return (rfd, wfd);
    }

    private static (int fd, TtyDiscipline tty) CreateTty(TestEnv env, byte vmin, byte vtime)
    {
        env.Process.PGID = 100;
        env.Process.SID = 100;

        var tty = new TtyDiscipline(new TestTtyDriver(), new TestSignalBroadcaster(), NullLogger.Instance,
            env.Scheduler)
        {
            ForegroundPgrp = 100,
            SessionId = 100
        };
        env.Process.ControllingTty = tty;

        var termios = new byte[LinuxConstants.TERMIOS_SIZE_I386];
        tty.GetAttr(termios);
        var lflag = BitConverter.ToUInt32(termios, 12);
        lflag &= ~2u; // ICANON off
        BitConverter.GetBytes(lflag).CopyTo(termios, 12);
        termios[17 + 6] = vmin;
        termios[17 + 5] = vtime;
        tty.SetAttr(0, termios);

        var inode = new ConsoleInode(env.SyscallManager.MemfdSuperBlock, true, tty);
        var file = new LinuxFile(new Dentry(FsName.FromString("tty-stdin"), inode, null, env.SyscallManager.MemfdSuperBlock),
            FileFlags.O_RDONLY, env.SyscallManager.AnonMount);
        var fd = env.SyscallManager.AllocFD(file);
        return (fd, tty);
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct PollFd
    {
        public int Fd;
        public short Events;
        public short Revents;
    }

    private sealed class TestEnv : IDisposable
    {
        private static readonly FieldInfo OwnerThreadIdField =
            typeof(KernelScheduler).GetField("_ownerThreadId", BindingFlags.Instance | BindingFlags.NonPublic)!;

        private readonly TestRuntimeFactory _runtime = new();

        public TestEnv()
        {
            Engine = _runtime.CreateEngine();
            Vma = _runtime.CreateAddressSpace();
            Process = new Process(100, Vma, null!);
            Scheduler = new KernelScheduler();
            Task = new FiberTask(100, Process, Engine, Scheduler);
            Engine.Owner = Task;
            Task.Status = FiberTaskStatus.Waiting;

            SyscallManager = new SyscallManager(Engine, Vma, 0);
            Process.Syscalls = SyscallManager;
            SyscallManager.MountRootHostfs(".");
        }

        public Engine Engine { get; }
        public VMAManager Vma { get; }
        public Process Process { get; }
        public FiberTask Task { get; }
        public KernelScheduler Scheduler { get; }
        public SyscallManager SyscallManager { get; }

        public void Dispose()
        {
        }

        public ValueTask<int> Invoke(string methodName, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
        {
            var method = typeof(SyscallManager).GetMethod(methodName, BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.NotNull(method);

            ValueTask<int> Call() =>
                (ValueTask<int>)method!.Invoke(SyscallManager, [Engine, a1, a2, a3, a4, a5, a6])!;

            // StartOnScheduler already scheduled this task. Avoid a nested run
            // that would release its thread binding while still inside Entry.
            return Scheduler.IsSchedulerThread && Scheduler.CurrentTask == Task
                ? Call()
                : new ValueTask<int>(RunOnScheduler(Call));
        }

        public Task<(int Result, long GuestClockNs)> InvokeThenReadClockNs(
            string methodName, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6,
            uint clock, uint clockPtr)
        {
            var method = typeof(SyscallManager).GetMethod(methodName, BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.NotNull(method);
            var clockMethod = typeof(SyscallManager).GetMethod("SysClockGetTime64",
                BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.NotNull(clockMethod);

            return RunOnScheduler(async () =>
            {
                var result = await (ValueTask<int>)method!.Invoke(SyscallManager,
                    [Engine, a1, a2, a3, a4, a5, a6])!;
                var clockRc = await (ValueTask<int>)clockMethod!.Invoke(SyscallManager,
                    [Engine, clock, clockPtr, 0u, 0u, 0u, 0u])!;
                Assert.Equal(0, clockRc);
                var ts = new byte[16];
                Assert.True(Engine.CopyFromUser(clockPtr, ts));
                var guestClockNs = BinaryPrimitives.ReadInt64LittleEndian(ts.AsSpan(0, 8)) * 1_000_000_000L +
                                   BinaryPrimitives.ReadInt64LittleEndian(ts.AsSpan(8, 8));
                return (result, guestClockNs);
            });
        }

        private Task<T> RunOnScheduler<T>(Func<ValueTask<T>> action)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);

            async void Entry()
            {
                try
                {
                    tcs.TrySetResult(await action());
                }
                catch (TargetInvocationException ex) when (ex.InnerException != null)
                {
                    tcs.TrySetException(ex.InnerException);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
                finally
                {
                    Scheduler.Running = false;
                    Scheduler.WakeUp();
                }
            }

            Task.Continuation = Entry;
            Scheduler.Running = true;
            Scheduler.Schedule(Task);
            try
            {
                Scheduler.Run();
            }
            finally
            {
                ResetSchedulerThreadBinding();
            }
            return tcs.Task;
        }

        public void MapUserPage(uint addr)
        {
            Vma.Mmap(addr, LinuxConstants.PageSize, Protection.Read | Protection.Write,
                MapFlags.Private | MapFlags.Fixed | MapFlags.Anonymous, null, 0, "[test]",
                Engine);
            Assert.True(Vma.HandleFault(addr, true, Engine));
        }

        public void Write(uint addr, ReadOnlySpan<byte> data)
        {
            Assert.True(Engine.CopyToUser(addr, data));
        }

        public byte[] Read(uint addr, int count)
        {
            var buffer = new byte[count];
            Assert.True(Engine.CopyFromUser(addr, buffer));
            return buffer;
        }

        public void WriteStruct<T>(uint addr, T value) where T : struct
        {
            var size = Marshal.SizeOf<T>();
            var buffer = new byte[size];
            var handle = GCHandle.Alloc(buffer, GCHandleType.Pinned);
            try
            {
                Marshal.StructureToPtr(value, handle.AddrOfPinnedObject(), false);
            }
            finally
            {
                handle.Free();
            }

            Write(addr, buffer);
        }

        public T ReadStruct<T>(uint addr) where T : struct
        {
            var buffer = Read(addr, Marshal.SizeOf<T>());
            var handle = GCHandle.Alloc(buffer, GCHandleType.Pinned);
            try
            {
                return Marshal.PtrToStructure<T>(handle.AddrOfPinnedObject());
            }
            finally
            {
                handle.Free();
            }
        }

        public Task<T> StartOnScheduler<T>(Func<ValueTask<T>> action)
        {
            // Publish completion only after Run has unwound. The next syscall
            // may immediately reuse the same task and scheduler on another thread.
            return System.Threading.Tasks.Task.Run(() => RunOnScheduler(action));
        }

        public Task InvokeOnSchedulerAsync(Action action)
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            Scheduler.ScheduleFromAnyThread(() =>
            {
                try
                {
                    action();
                    tcs.TrySetResult();
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            });

            return tcs.Task;
        }

        public Task<T> InvokeOnSchedulerAsync<T>(Func<T> action)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);

            Scheduler.ScheduleFromAnyThread(() =>
            {
                try
                {
                    tcs.TrySetResult(action());
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            });

            return tcs.Task;
        }

        public Task PostSignalAsync(int signal)
        {
            return InvokeOnSchedulerAsync(() => Task.PostSignal(signal));
        }

        public async Task WaitForBackgroundSchedulerAsync(int maxIterations = 50)
        {
            for (var i = 0; i < maxIterations && Scheduler.OwnerThreadId == 0; i++)
                await System.Threading.Tasks.Task.Delay(5);

            Assert.NotEqual(0, Scheduler.OwnerThreadId);

            await InvokeOnSchedulerAsync(() => { });
        }

        private void ResetSchedulerThreadBinding()
        {
            OwnerThreadIdField.SetValue(Scheduler, 0);
        }
    }

    private sealed class TestSignalBroadcaster : ISignalBroadcaster
    {
        public void SignalProcessGroup(FiberTask? task, int pgid, int signal)
        {
            _ = task;
            _ = pgid;
            _ = signal;
        }

        public void SignalForegroundTask(FiberTask? task, int signal)
        {
            _ = task;
            _ = signal;
        }
    }

    private sealed class TestTtyDriver : ITtyDriver
    {
        public int Write(TtyEndpointKind kind, ReadOnlySpan<byte> buffer)
        {
            _ = kind;
            return buffer.Length;
        }

        public bool CanWrite => true;

        public bool RegisterWriteWait(Action callback, KernelScheduler scheduler)
        {
            _ = callback;
            _ = scheduler;
            return false;
        }

        public void Flush()
        {
        }
    }
}
