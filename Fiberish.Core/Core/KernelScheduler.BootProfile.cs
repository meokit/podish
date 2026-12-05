#if PODISH_BOOT_PROFILE
using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Fiberish.Core;

public partial class KernelScheduler
{
    // Diagnostic build only; sample on the owner thread, never modify guest scheduling.
    private sealed class BootProfile
    {
        private readonly long _start = Stopwatch.GetTimestamp();
        private long _last = Stopwatch.GetTimestamp();
        private long _idle;
        private long _slices;
        private readonly Dictionary<(int Pid, string Name), long> _byProcess = new();

        private static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

        public void RecordIdle(long start) => _idle += Stopwatch.GetTimestamp() - start;

        public void RecordSlice(Process process, long start)
        {
            var delta = Stopwatch.GetTimestamp() - start;
            _slices += delta;
            var key = (process.TGID, process.Comm);
            _byProcess[key] = _byProcess.GetValueOrDefault(key) + delta;
        }

        public void ReportIfDue(KernelScheduler kernel)
        {
            var now = Stopwatch.GetTimestamp();
            if (Ms(now - _last) < 20000) return;
            var processes = string.Join(",", _byProcess.OrderByDescending(p => p.Value).Take(12)
                .Select(p => $"{p.Key.Pid}:{p.Key.Name}={Ms(p.Value):F0}"));
            var waits = string.Join(",", kernel._tasks.Values.GroupBy(t => (t.Status, t.ExecutionMode))
                .Select(g => $"{g.Key.Status}/{g.Key.ExecutionMode}={g.Count()}"));
            var services = string.Join(",", kernel._tasks.Values
                .Where(t => t.Process.Comm == "system_server" || t.Process.Comm.StartsWith("zygote"))
                .GroupBy(t => (t.PID, t.Status, t.ExecutionMode, Syscall: t.ExecutionMode == TaskExecutionMode.WaitingAsyncSyscall ? t.SyscallNr : 0))
                .Select(g => $"{g.Key.PID}:{g.Key.Status}/{g.Key.ExecutionMode}/{g.Key.Syscall}={g.Count()}"));
            var memory = kernel.Runtime?.MemoryContext;
            Logger.LogWarning("[boot profile] elapsed_ms={Elapsed:F0} interval_ms={Interval:F0} slice_ms={Slice:F0} idle_ms={Idle:F0} other_ms={Other:F0} allocated={Allocated} cached={Cached} quota={Quota} processes_ms={Processes} task_snapshot={Waits} service_snapshot={Services}",
                Ms(now - _start), Ms(now - _last), Ms(_slices), Ms(_idle), Ms(now - _last - _slices - _idle),
                memory?.GetAllocatedBytes(), memory?.GetCachedBytes(), memory?.MemoryQuotaBytes, processes, waits, services);
            foreach (var p in _byProcess.OrderByDescending(p => p.Value).Take(3))
            {
                var task = kernel._tasks.Values.FirstOrDefault(t => t.PID == p.Key.Pid && !t.Exited);
                if (task != null)
                    Logger.LogWarning("[boot profile cache] pid={Pid} name={Name} {Stats}", p.Key.Pid, p.Key.Name, task.CPU.DumpStats());
            }
            _byProcess.Clear();
            _idle = _slices = 0;
            _last = Stopwatch.GetTimestamp();
        }
    }
}

#endif
