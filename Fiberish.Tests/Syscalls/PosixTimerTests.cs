using System.Buffers.Binary;
using System.Reflection;
using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.Syscalls;
using Xunit;

namespace Fiberish.Tests.Syscalls;

public class PosixTimerTests
{
    // Call private static SyscallHandlers via reflection for testing
    private static void WriteSigEvent(TestEnv env, uint ptr, int notify, int signo = 0, uint value = 0, int tid = 0)
    {
        var buf = new byte[64];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), value);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4, 4), signo);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(8, 4), notify);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(12, 4), tid);
        env.Engine.CopyToUser(ptr, buf);
    }

    private static void WriteItimerSpec64(TestEnv env, uint ptr, long intervalSec, long intervalNsec, long valueSec,
        long valueNsec)
    {
        var buf = new byte[32];
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(0, 8), intervalSec);
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(8, 8), intervalNsec);
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(16, 8), valueSec);
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(24, 8), valueNsec);
        env.Engine.CopyToUser(ptr, buf);
    }

    private ValueTask<int> CallSysTimerCreate(TestEnv env, uint clockId, uint sevpPtr, uint timerIdPtr)
    {
        var method = typeof(SyscallManager).GetMethod("SysTimerCreate", BindingFlags.NonPublic | BindingFlags.Instance);
        var previous = env.Engine.CurrentSyscallManager;
        env.Engine.CurrentSyscallManager = env.SyscallManager;
        try
        {
            return (ValueTask<int>)method!.Invoke(env.SyscallManager,
                [env.Engine, clockId, sevpPtr, timerIdPtr, 0u, 0u, 0u])!;
        }
        finally
        {
            env.Engine.CurrentSyscallManager = previous;
        }
    }

    private ValueTask<int> CallSysTimerSetTime64(TestEnv env, uint timerId, uint flags, uint newPtr, uint oldPtr)
    {
        var method =
            typeof(SyscallManager).GetMethod("SysTimerSetTime64", BindingFlags.NonPublic | BindingFlags.Instance);
        var previous = env.Engine.CurrentSyscallManager;
        env.Engine.CurrentSyscallManager = env.SyscallManager;
        try
        {
            return (ValueTask<int>)method!.Invoke(env.SyscallManager,
                [env.Engine, timerId, flags, newPtr, oldPtr, 0u, 0u])!;
        }
        finally
        {
            env.Engine.CurrentSyscallManager = previous;
        }
    }

    private ValueTask<int> CallSysTimerGetTime64(TestEnv env, uint timerId, uint currPtr)
    {
        var method =
            typeof(SyscallManager).GetMethod("SysTimerGetTime64", BindingFlags.NonPublic | BindingFlags.Instance);
        var previous = env.Engine.CurrentSyscallManager;
        env.Engine.CurrentSyscallManager = env.SyscallManager;
        try
        {
            return (ValueTask<int>)method!.Invoke(env.SyscallManager,
                [env.Engine, timerId, currPtr, 0u, 0u, 0u, 0u])!;
        }
        finally
        {
            env.Engine.CurrentSyscallManager = previous;
        }
    }

    private static void WriteItimerSpec32(TestEnv env, uint ptr, int intervalSec, int intervalNsec, int valueSec,
        int valueNsec)
    {
        var buf = new byte[16];
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(0, 4), intervalSec);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4, 4), intervalNsec);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(8, 4), valueSec);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(12, 4), valueNsec);
        env.Engine.CopyToUser(ptr, buf);
    }

    private ValueTask<int> CallSysTimerSetTime32(TestEnv env, uint timerId, uint flags, uint newPtr, uint oldPtr)
    {
        var method =
            typeof(SyscallManager).GetMethod("SysTimerSetTime32", BindingFlags.NonPublic | BindingFlags.Instance);
        var previous = env.Engine.CurrentSyscallManager;
        env.Engine.CurrentSyscallManager = env.SyscallManager;
        try
        {
            return (ValueTask<int>)method!.Invoke(env.SyscallManager,
                [env.Engine, timerId, flags, newPtr, oldPtr, 0u, 0u])!;
        }
        finally
        {
            env.Engine.CurrentSyscallManager = previous;
        }
    }

    private ValueTask<int> CallSysTimerGetTime32(TestEnv env, uint timerId, uint currPtr)
    {
        var method =
            typeof(SyscallManager).GetMethod("SysTimerGetTime32", BindingFlags.NonPublic | BindingFlags.Instance);
        var previous = env.Engine.CurrentSyscallManager;
        env.Engine.CurrentSyscallManager = env.SyscallManager;
        try
        {
            return (ValueTask<int>)method!.Invoke(env.SyscallManager,
                [env.Engine, timerId, currPtr, 0u, 0u, 0u, 0u])!;
        }
        finally
        {
            env.Engine.CurrentSyscallManager = previous;
        }
    }

    private static (long IntervalMs, long ValueMs) ReadItimerSpec(TestEnv env, uint ptr, bool time64)
    {
        var buf = new byte[time64 ? 32 : 16];
        Assert.True(env.Engine.CopyFromUser(ptr, buf));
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

    private static async Task RunSchedulerOnce(TestEnv env)
    {
        var ownerField = typeof(KernelScheduler).GetField("_ownerThreadId",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        env.Task.Status = FiberTaskStatus.Waiting;
        env.Task.Continuation = () =>
        {
            try
            {
                done.TrySetResult();
            }
            finally
            {
                env.Scheduler.Running = false;
                env.Scheduler.WakeUp();
            }
        };
        env.Scheduler.Running = true;
        env.Scheduler.Schedule(env.Task);
        try
        {
            env.Scheduler.Run();
        }
        finally
        {
            ownerField.SetValue(env.Scheduler, 0);
        }

        await done.Task;
    }

    private ValueTask<int> CallSysTimerDelete(TestEnv env, uint timerId)
    {
        var method = typeof(SyscallManager).GetMethod("SysTimerDelete", BindingFlags.NonPublic | BindingFlags.Instance);
        return (ValueTask<int>)method!.Invoke(env.SyscallManager, [env.Engine, timerId, 0u, 0u, 0u, 0u, 0u])!;
    }

    [Fact]
    public async Task TimerCreate_Valid_Succeeds()
    {
        using var env = new TestEnv();
        uint timerIdPtr = 0x10000;
        env.MapUserPage(timerIdPtr);

        var result = await CallSysTimerCreate(env, LinuxConstants.CLOCK_REALTIME, 0, timerIdPtr);
        Assert.Equal(0, result);

        var idBuf = new byte[4];
        env.Engine.CopyFromUser(timerIdPtr, idBuf);
        var timerId = BitConverter.ToInt32(idBuf);

        Assert.Equal(0, timerId); // First timer should be ID 0
        Assert.True(env.Process.PosixTimers.ContainsKey(timerId));

        var timer = env.Process.PosixTimers[timerId];
        Assert.Equal(LinuxConstants.CLOCK_REALTIME, timer.ClockId);
    }

    [Fact]
    public async Task TimerSetTime64_AbsoluteMonotonicDeadline_UsesMonotonicClock()
    {
        using var env = new TestEnv();
        env.MapUserPage(0x10000);
        env.MapUserPage(0x11000);
        env.MapUserPage(0x12000);
        await CallSysTimerCreate(env, LinuxConstants.CLOCK_MONOTONIC, 0, 0x10000);

        var idBuf = new byte[4];
        env.Engine.CopyFromUser(0x10000, idBuf);
        var timerId = (uint)BitConverter.ToInt32(idBuf);

        var targetMs = env.Scheduler.GuestMonotonicMilliseconds + 50;
        WriteItimerSpec64(env, 0x11000, 0, 0, targetMs / 1000, targetMs % 1000 * 1_000_000);
        Assert.Equal(0, await CallSysTimerSetTime64(env, timerId, 1, 0x11000, 0));

        // Anchor the readback to guest monotonic time around the syscall. A
        // preempted test thread can consume the whole interval; zero is then
        // correct, while a non-zero value must still match the deadline.
        var beforeReadNs = env.Scheduler.GuestMonotonicNanoseconds;
        Assert.Equal(0, await CallSysTimerGetTime64(env, timerId, 0x12000));
        var afterReadNs = env.Scheduler.GuestMonotonicNanoseconds;
        var current = new byte[32];
        Assert.True(env.Engine.CopyFromUser(0x12000, current));
        var remainingMs = BinaryPrimitives.ReadInt64LittleEndian(current.AsSpan(16, 8)) * 1000L +
                          BinaryPrimitives.ReadInt64LittleEndian(current.AsSpan(24, 8)) / 1_000_000L;
        var earliestRemainingMs = Math.Max(0L, targetMs - afterReadNs / 1_000_000L - 2);
        var latestRemainingMs = Math.Max(0L, targetMs - beforeReadNs / 1_000_000L + 2);
        Assert.InRange(remainingMs, earliestRemainingMs, latestRemainingMs);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TimerSetTime_SubMillisecondSpec_RoundsUpAndDisarms(bool time64)
    {
        using var env = new TestEnv();
        env.MapUserPage(0x10000);
        env.MapUserPage(0x11000);
        env.MapUserPage(0x12000);
        env.MapUserPage(0x13000);
        await CallSysTimerCreate(env, LinuxConstants.CLOCK_MONOTONIC, 0, 0x10000);
        var idBuf = new byte[4];
        Assert.True(env.Engine.CopyFromUser(0x10000, idBuf));
        var timerId = (uint)BitConverter.ToInt32(idBuf);

        async Task<int> Set(long intervalNsec, long valueNsec, uint oldPtr = 0)
        {
            if (time64)
            {
                WriteItimerSpec64(env, 0x11000, 0, intervalNsec, 0, valueNsec);
                return await CallSysTimerSetTime64(env, timerId, 0, 0x11000, oldPtr);
            }

            WriteItimerSpec32(env, 0x11000, 0, (int)intervalNsec, 0, (int)valueNsec);
            return await CallSysTimerSetTime32(env, timerId, 0, 0x11000, oldPtr);
        }

        async Task<int> Get()
        {
            return time64
                ? await CallSysTimerGetTime64(env, timerId, 0x12000)
                : await CallSysTimerGetTime32(env, timerId, 0x12000);
        }

        Assert.Equal(0, await Set(1_000_001, 1));
        var timer = env.Process.PosixTimers[(int)timerId];
        Assert.Equal(2UL, timer.IntervalMs);
        Assert.Equal(1UL, timer.ValueMs);
        Assert.NotNull(timer.ActiveTimer);
        Assert.NotNull(env.Scheduler.TimerSystem.GetNextExpiration());

        Assert.Equal(0, await Get());
        var armedReadback = ReadItimerSpec(env, 0x12000, time64);
        Assert.Equal(2L, armedReadback.IntervalMs);

        // POSIX timer_settime clears it_interval when it_value is zero, while
        // old_value still reports the timer state from before the disarm.
        Assert.Equal(0, await Set(1_000_001, 0, 0x13000));
        var oldReadback = ReadItimerSpec(env, 0x13000, time64);
        Assert.Equal(2L, oldReadback.IntervalMs);
        Assert.Null(timer.ActiveTimer);
        Assert.Equal(0UL, timer.IntervalMs);
        Assert.Equal(0UL, timer.ValueMs);
        Assert.Null(env.Scheduler.TimerSystem.GetNextExpiration());
        Assert.Equal(0, await Get());
        var disarmedReadback = ReadItimerSpec(env, 0x12000, time64);
        Assert.Equal(0L, disarmedReadback.IntervalMs);
        Assert.Equal(0L, disarmedReadback.ValueMs);

        Assert.Equal(0, await Set(0, 0));
        Assert.Equal(0UL, timer.IntervalMs);
        Assert.Equal(0, await Get());
        Assert.Equal(0L, ReadItimerSpec(env, 0x12000, time64).IntervalMs);
    }

    [Fact]
    public async Task TimerSetTime64_RejectsOverflowingTimespecWithoutClobberingState()
    {
        using var env = new TestEnv();
        env.MapUserPage(0x10000);
        env.MapUserPage(0x11000);
        env.MapUserPage(0x12000);
        env.MapUserPage(0x13000);
        await CallSysTimerCreate(env, LinuxConstants.CLOCK_MONOTONIC, 0, 0x10000);
        var idBuf = new byte[4];
        Assert.True(env.Engine.CopyFromUser(0x10000, idBuf));
        var timerId = (uint)BitConverter.ToInt32(idBuf);

        WriteItimerSpec64(env, 0x11000, 60, 0, 120, 0);
        Assert.Equal(0, await CallSysTimerSetTime64(env, timerId, 0, 0x11000, 0));
        var timer = env.Process.PosixTimers[(int)timerId];
        var originalTimer = timer.ActiveTimer;
        Assert.NotNull(originalTimer);
        var originalDeadline = originalTimer!.ExpirationTick;
        var originalNext = env.Scheduler.TimerSystem.GetNextExpiration();
        Assert.NotNull(originalNext);

        var sentinel = Enumerable.Repeat((byte)0xA5, 32).ToArray();
        var overflowingSeconds = long.MaxValue / 1000;
        var invalidSpecs = new (long IntervalSec, long IntervalNsec, long ValueSec, long ValueNsec)[]
        {
            (0, 0, overflowingSeconds, 999_999_999),
            (overflowingSeconds, 999_999_999, 0, 1)
        };
        foreach (var invalid in invalidSpecs)
        {
            Assert.True(env.Engine.CopyToUser(0x13000, sentinel));
            WriteItimerSpec64(env, 0x11000, invalid.IntervalSec, invalid.IntervalNsec, invalid.ValueSec,
                invalid.ValueNsec);
            Assert.Equal(-(int)Errno.EINVAL,
                await CallSysTimerSetTime64(env, timerId, 0, 0x11000, 0x13000));
            var oldRead = new byte[32];
            Assert.True(env.Engine.CopyFromUser(0x13000, oldRead));
            Assert.True(sentinel.SequenceEqual(oldRead));
            Assert.Same(originalTimer, timer.ActiveTimer);
            Assert.Equal(60_000UL, timer.IntervalMs);
            Assert.Equal(120_000UL, timer.ValueMs);
            Assert.Equal(originalDeadline, originalTimer.ExpirationTick);
            Assert.Equal(originalNext, env.Scheduler.TimerSystem.GetNextExpiration());
        }
    }

    [Fact]
    public async Task TimerSetTime64_LongMaxMillisecondsDoesNotWrapToImmediateWake()
    {
        using var env = new TestEnv();
        env.MapUserPage(0x10000);
        env.MapUserPage(0x11000);
        env.MapUserPage(0x12000);
        await CallSysTimerCreate(env, LinuxConstants.CLOCK_MONOTONIC, 0, 0x10000);
        var idBuf = new byte[4];
        Assert.True(env.Engine.CopyFromUser(0x10000, idBuf));
        var timerId = (uint)BitConverter.ToInt32(idBuf);

        env.Scheduler.TimerSystem.Advance(env.Scheduler.CurrentTick + 1_000_000);
        await RunSchedulerOnce(env);

        // 9223372036854775s + 807ms is exactly long.MaxValue milliseconds.
        WriteItimerSpec64(env, 0x11000, 0, 0, long.MaxValue / 1000, 807_000_000);
        Assert.Equal(0, await CallSysTimerSetTime64(env, timerId, 0, 0x11000, 0));
        var timer = env.Process.PosixTimers[(int)timerId];
        Assert.NotNull(timer.ActiveTimer);
        Assert.Equal(long.MaxValue, timer.ActiveTimer!.ExpirationTick);
        Assert.Equal(long.MaxValue, env.Scheduler.TimerSystem.GetNextExpiration());
        Assert.False(env.Scheduler.TimerSystem.HasLiveTimerDueWithinTwoTicks());

        Assert.Equal(0, await CallSysTimerGetTime64(env, timerId, 0x12000));
        var readback = ReadItimerSpec(env, 0x12000, time64: true);
        Assert.Equal(0L, readback.IntervalMs);
        Assert.True(readback.ValueMs > long.MaxValue / 2000,
            $"Expected a far-future remaining time, got {readback.ValueMs} ms.");
    }

    [Fact]
    public async Task TimerSetTime_ParsesValues_Correctly()
    {
        using var env = new TestEnv();
        uint ptrsPage = 0x10000;
        env.MapUserPage(ptrsPage);

        var timerIdPtr = ptrsPage;
        await CallSysTimerCreate(env, LinuxConstants.CLOCK_REALTIME, 0, timerIdPtr);

        var idBuf = new byte[4];
        env.Engine.CopyFromUser(timerIdPtr, idBuf);
        var timerId = (uint)BitConverter.ToInt32(idBuf);

        var valuePtr = ptrsPage + 0x100;
        var valueBuf = new byte[32];

        // set interval to 2 seconds, 500 ms (2000 + 500 = 2500 ms)
        BinaryPrimitives.WriteInt64LittleEndian(valueBuf.AsSpan(0, 8), 2); // intervalSec = 2
        BinaryPrimitives.WriteInt64LittleEndian(valueBuf.AsSpan(8, 8), 500000000); // intervalNsec = 500M

        // set value to 1 sec, 0 nsec (1000 ms)
        BinaryPrimitives.WriteInt64LittleEndian(valueBuf.AsSpan(16, 8), 1); // valueSec = 1
        BinaryPrimitives.WriteInt64LittleEndian(valueBuf.AsSpan(24, 8), 0); // valueNsec = 0
        env.Engine.CopyToUser(valuePtr, valueBuf);

        var result = await CallSysTimerSetTime64(env, timerId, 0, valuePtr, 0);
        Assert.Equal(0, result);

        var timer = env.Process.PosixTimers[(int)timerId];
        Assert.Equal(2500ul, timer.IntervalMs);
        Assert.Equal(1000ul, timer.ValueMs);
        Assert.NotNull(timer.ActiveTimer);
    }

    [Fact]
    public async Task TimerDelete_RemovesTimer_Correctly()
    {
        using var env = new TestEnv();
        uint timerIdPtr = 0x10000;
        env.MapUserPage(timerIdPtr);

        await CallSysTimerCreate(env, LinuxConstants.CLOCK_REALTIME, 0, timerIdPtr);

        var idBuf = new byte[4];
        env.Engine.CopyFromUser(timerIdPtr, idBuf);
        var timerId = (uint)BitConverter.ToInt32(idBuf);

        Assert.True(env.Process.PosixTimers.ContainsKey((int)timerId));

        var result = await CallSysTimerDelete(env, timerId);
        Assert.Equal(0, result);
        Assert.False(env.Process.PosixTimers.ContainsKey((int)timerId));
    }

    [Fact]
    public async Task TimerCreate_SigEvNone_DoesNotQueueSignalOnExpiration()
    {
        using var env = new TestEnv();
        uint page = 0x10000;
        env.MapUserPage(page);

        var sevpPtr = page;
        var timerIdPtr = page + 0x100;
        var valuePtr = page + 0x200;

        WriteSigEvent(env, sevpPtr, LinuxConstants.SIGEV_NONE);

        var createRc = await CallSysTimerCreate(env, LinuxConstants.CLOCK_REALTIME, sevpPtr, timerIdPtr);
        Assert.Equal(0, createRc);

        var idBuf = new byte[4];
        env.Engine.CopyFromUser(timerIdPtr, idBuf);
        var timerId = (uint)BitConverter.ToInt32(idBuf);

        WriteItimerSpec64(env, valuePtr, 0, 0, 1, 0);
        var setRc = await CallSysTimerSetTime64(env, timerId, 0, valuePtr, 0);
        Assert.Equal(0, setRc);

        var timer = env.Process.PosixTimers[(int)timerId];
        Assert.Equal(LinuxConstants.SIGEV_NONE, timer.SigEvent.Notify);
        Assert.NotNull(timer.ActiveTimer?.Callback);

        timer.ActiveTimer!.Callback!();

        Assert.Equal(0UL, env.Task.PendingSignals);
        Assert.Empty(env.Task.PendingSignalQueue.Snapshot());
    }

    [Fact]
    public async Task TimerCreate_SigEvThread_IsRejected()
    {
        using var env = new TestEnv();
        uint page = 0x10000;
        env.MapUserPage(page);

        var sevpPtr = page;
        var timerIdPtr = page + 0x100;
        WriteSigEvent(env, sevpPtr, LinuxConstants.SIGEV_THREAD, (int)Signal.SIGALRM, 123);

        var result = await CallSysTimerCreate(env, LinuxConstants.CLOCK_REALTIME, sevpPtr, timerIdPtr);

        Assert.Equal(-(int)Errno.EINVAL, result);
        Assert.Empty(env.Process.PosixTimers);
    }

    [Fact]
    public async Task TimerCreate_SigEvThreadId_TargetsSpecifiedThread()
    {
        using var env = new TestEnv();
        uint page = 0x10000;
        env.MapUserPage(page);

        var sevpPtr = page;
        var timerIdPtr = page + 0x100;
        var valuePtr = page + 0x200;
        WriteSigEvent(env, sevpPtr, LinuxConstants.SIGEV_THREAD_ID, (int)Signal.SIGUSR1, 77u, env.Task.TID);

        var createRc = await CallSysTimerCreate(env, LinuxConstants.CLOCK_REALTIME, sevpPtr, timerIdPtr);
        Assert.Equal(0, createRc);

        var idBuf = new byte[4];
        env.Engine.CopyFromUser(timerIdPtr, idBuf);
        var timerId = (uint)BitConverter.ToInt32(idBuf);

        WriteItimerSpec64(env, valuePtr, 0, 0, 1, 0);
        var setRc = await CallSysTimerSetTime64(env, timerId, 0, valuePtr, 0);
        Assert.Equal(0, setRc);

        env.Task.PendingSignals = 0;

        var timer = env.Process.PosixTimers[(int)timerId];
        timer.ActiveTimer!.Callback!();

        Assert.NotEqual(0UL, env.Task.PendingSignals & (1UL << ((int)Signal.SIGUSR1 - 1)));
        var signal = Assert.Single(env.Task.PendingSignalQueue.Snapshot());
        Assert.Equal((int)Signal.SIGUSR1, signal.Signo);
        Assert.Equal((ulong)77, signal.Value);
        Assert.Equal((int)timerId, signal.TimerId);
    }

    private sealed class TestEnv : IDisposable
    {
        private readonly TestRuntimeFactory _runtime = new();

        public TestEnv()
        {
            Engine = _runtime.CreateEngine();
            Vma = _runtime.CreateAddressSpace();
            Process = new Process(100, Vma, null!);
            Scheduler = new KernelScheduler();
            Task = new FiberTask(100, Process, Engine, Scheduler);
            Engine.Owner = Task;

            SyscallManager = new SyscallManager(Engine, Vma, 0);
            SyscallManager.MountRootHostfs(".");
            Manager = new PosixTimerManager();

            // Set static current for tests
        }

        public Engine Engine { get; }
        public VMAManager Vma { get; }
        public FiberTask Task { get; }
        public Process Process { get; }
        public PosixTimerManager Manager { get; }
        public SyscallManager SyscallManager { get; }
        public KernelScheduler Scheduler { get; }

        public void Dispose()
        {
            GC.KeepAlive(Task);
        }

        public void MapUserPage(uint addr)
        {
            Vma.Mmap(addr, LinuxConstants.PageSize, Protection.Read | Protection.Write,
                MapFlags.Private | MapFlags.Fixed | MapFlags.Anonymous, null, 0, "[test]",
                Engine);
            Assert.True(Vma.HandleFault(addr, true, Engine));
        }
    }
}