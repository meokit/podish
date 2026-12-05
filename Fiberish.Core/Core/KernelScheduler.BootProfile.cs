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
            // Android changes task names through prctl. The executable path
            // identifies the zygote and its forked Java services even after that.
            var servicePids = kernel._processes.Values.Where(p =>
            {
                var name = Path.GetFileName(p.ExecutablePath);
                return name is "app_process64" or "app_process32" or "surfaceflinger" or "bootanimation"
                    or "servicemanager" or "hwservicemanager";
            }).Select(p => p.TGID).ToHashSet();
            var services = string.Join(",", kernel._tasks.Values
                .Where(t => servicePids.Contains(t.PID))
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
            foreach (var task in kernel._tasks.Values.Where(t => servicePids.Contains(t.PID) && !t.Exited &&
                (t.TID == t.PID || t.Status == FiberTaskStatus.Ready || t.BootProfileBinderWait != null)))
            {
                var pc = task.CPU.InstructionPointer;
                var area = task.Process.Mem.FindVmArea(pc);
                var location = area == null ? $"0x{pc:x}" :
                    $"{area.Name}+0x{pc - area.Start + (ulong)area.Offset:x}";
                Logger.LogWarning("[boot profile service] pid={Pid} tid={Tid} name={Name} status={Status}/{Mode} syscall={Syscall} pc={Location} binder={Binder}",
                    task.PID, task.TID, task.Process.Comm, task.Status, task.ExecutionMode,
                    task.ExecutionMode == TaskExecutionMode.WaitingAsyncSyscall ? task.SyscallNr : 0,
                    location, task.BootProfileBinderWait?.Invoke() ?? "-");
            }
            _byProcess.Clear();
            _idle = _slices = 0;
            _last = Stopwatch.GetTimestamp();
        }
    }
}

public partial class FiberTask
{
    internal Func<string>? BootProfileBinderWait { get; set; }
}
#endif
