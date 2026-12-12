using System.Reflection;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.Syscalls;
using Fiberish.Tests.Syscalls;
using Xunit;

namespace Fiberish.Tests.Core;

public sealed class ProcessTimerLifetimeTests
{
    [Fact]
    public async Task LastThreadExitCancelsOwnedTimersButLeaderExitPreservesThem()
    {
        using var env = new SyscallTestEnv(); env.Scheduler.RegisterProcess(env.Process);
        var peer = await env.Task.Clone((int)(LinuxConstants.CLONE_VM | LinuxConstants.CLONE_THREAD | LinuxConstants.CLONE_FILES), 0, 0, 0, 0);
        var arm = typeof(SyscallManager).GetMethod("ArmItimerReal", BindingFlags.NonPublic | BindingFlags.Static)!;
        arm.Invoke(null, [env.Process, env.Scheduler, 60000L, 30000L]);
        var alarm = Assert.IsType<Fiberish.Core.Timer>(env.Process.AlarmTimer);
        var staleFire = alarm.Callback!;
        var posixTimer = new PosixTimer(7, LinuxConstants.CLOCK_MONOTONIC, new SigEvent(), env.Process);
        var posixWheel = env.Scheduler.ScheduleTimer(60000, () => throw new InvalidOperationException("Exited timer fired"));
        posixTimer.ActiveTimer = posixWheel; env.Process.PosixTimers.Add(posixTimer.Id, posixTimer);
        env.Process.CpuItimers[0] = new CpuItimerState { ValueMs = 10, IntervalMs = 10, NextFireCpuMs = 10 };
        Assert.Throws<NotSupportedException>(() => env.Process.CaptureCheckpoint());
        var exit = typeof(SyscallManager).GetMethod("SysExit", BindingFlags.NonPublic | BindingFlags.Instance)!;
        Assert.Equal(0, await (ValueTask<int>)exit.Invoke(env.Sm, [env.Engine, 0u, 0u, 0u, 0u, 0u, 0u])!);
        Assert.Equal(ProcessState.Running, env.Process.State);
        Assert.Same(alarm, env.Process.AlarmTimer); Assert.False(alarm.Canceled); Assert.False(posixWheel.Canceled);
        Assert.Single(env.Process.PosixTimers); Assert.NotNull(env.Process.CpuItimers[0]);
        Assert.Throws<NotSupportedException>(() => env.Process.CaptureCheckpoint());
        Assert.Equal(0, await (ValueTask<int>)exit.Invoke(env.Sm, [peer.CPU, 0u, 0u, 0u, 0u, 0u, 0u])!);
        Assert.True(alarm.Canceled); Assert.Null(alarm.Callback); Assert.Null(env.Process.AlarmTimer);
        Assert.Equal(0, env.Process.ItimerRealIntervalMs); Assert.True(posixWheel.Canceled); Assert.Null(posixWheel.Callback);
        Assert.Empty(env.Process.PosixTimers); Assert.Null(env.Process.CpuItimers[0]);
        staleFire(); // A callback already dequeued before exit cannot signal or rearm.
        Assert.Null(env.Process.AlarmTimer);
        Assert.DoesNotContain(alarm, env.Scheduler.CaptureCheckpointTimers([], env.Scheduler.CheckpointTimerNow));
        Assert.True(peer.TryFinalizeTaskRetirement());
    }

    [Fact]
    public void LivePeriodicAlarmStillSignalsAndRearms()
    {
        using var env = new SyscallTestEnv(); env.Scheduler.RegisterProcess(env.Process);
        var arm = typeof(SyscallManager).GetMethod("ArmItimerReal", BindingFlags.NonPublic | BindingFlags.Static)!;
        arm.Invoke(null, [env.Process, env.Scheduler, 1L, 50L]);
        var first = env.Process.AlarmTimer!;
        env.Scheduler.TimerSystem.Advance(first.ExpirationTick + 1);
        Assert.NotNull(env.Process.AlarmTimer); Assert.NotSame(first, env.Process.AlarmTimer);
        Assert.Equal(50, env.Process.ItimerRealIntervalMs);
        Assert.NotEqual(0UL, env.Process.PendingProcessSignals & (1UL << ((int)Signal.SIGALRM - 1)));
        arm.Invoke(null, [env.Process, env.Scheduler, 0L, 0L]);
        Assert.Null(env.Process.AlarmTimer);
    }

    [Fact]
    public void ReplacedAlarmCannotBeResurrectedByOldCallback()
    {
        using var env = new SyscallTestEnv(); env.Scheduler.RegisterProcess(env.Process);
        var arm = typeof(SyscallManager).GetMethod("ArmItimerReal", BindingFlags.NonPublic | BindingFlags.Static)!;
        arm.Invoke(null, [env.Process, env.Scheduler, 60000L, 1000L]);
        var old = env.Process.AlarmTimer!; var staleFire = old.Callback!;
        arm.Invoke(null, [env.Process, env.Scheduler, 90000L, 0L]);
        var current = env.Process.AlarmTimer!;
        Assert.True(old.Canceled); Assert.Null(old.Callback); staleFire();
        Assert.Same(current, env.Process.AlarmTimer); Assert.False(current.Canceled);
        Assert.Equal(0UL, env.Process.PendingProcessSignals);
        SyscallManager.CancelExitedProcessTimers(env.Process);
    }
}
