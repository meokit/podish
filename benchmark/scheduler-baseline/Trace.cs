// Only compiled into the external diagnostic copy, never into the production project.
namespace Fiberish.Core;

public static class SchedulerBaselineTrace
{
    public static Action<FiberTask>? OnReady;
    public static Action<FiberTask, int>? OnBegin;
    public static Action<FiberTask>? OnGuest, OnEnd;
    public static Action<FiberTask, int>? OnFutexWake;
    public static Action<long, long>? OnHostYield, OnIdleWait;
    internal static void Ready(FiberTask task) => OnReady?.Invoke(task);
    internal static void Begin(FiberTask task, int quota) => OnBegin?.Invoke(task, quota);
    internal static void Guest(FiberTask task) => OnGuest?.Invoke(task);
    internal static void FutexWake(FiberTask task, int count) => OnFutexWake?.Invoke(task, count);
    internal static void End(FiberTask task) => OnEnd?.Invoke(task);
    internal static void HostYield(long begin, long end) => OnHostYield?.Invoke(begin, end);
    internal static void IdleWait(long begin, long end) => OnIdleWait?.Invoke(begin, end);
}
