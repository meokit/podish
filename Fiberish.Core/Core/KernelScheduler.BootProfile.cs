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
#if PODISH_AARCH64_HOT_PROFILE && FIBER_GUEST_AARCH64
        private readonly Dictionary<int, long> _byThread = new();
#endif
        private readonly Dictionary<int, DispatchStats> _dispatch = new();
        private readonly Dictionary<int, DispatchStats> _probeDispatch = new();
        private bool _probeSeen;
        private long _probeLast;
        private int _probeReports;

        private struct DispatchStats
        {
            public long Slices, SliceTicks, MaxSliceTicks, ReadyTicks, MaxReadyTicks;
        }

        private static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

        public void RecordIdle(long start) => _idle += Stopwatch.GetTimestamp() - start;

#if PODISH_BROWSER_SYNC && FIBER_AARCH64_SMP
        // The normal RecordSlice path is bypassed on SMP dispatch. Count elapsed
        // time once per dispatch, including preparation and deferred services.
        private long _roundTicks, _poolTicks, _longestUs, _laneUs, _installLaneUs;
        private long _dispatches, _rounds, _shortRounds, _interrupts, _faults, _installs, _peer, _localReuses, _evictions;

        public void RecordRound(long start)
        {
            var elapsed = Stopwatch.GetTimestamp() - start;
            _slices += elapsed;
            _roundTicks += elapsed;
            ++_dispatches;
        }

        public void RecordPool(long start, ReadOnlySpan<Fiberish.Cpu.Native.AArch64Native.BrowserSlice> lanes)
        {
            _poolTicks += Stopwatch.GetTimestamp() - start;
            ++_rounds;
            uint longest = 0;
            foreach (ref readonly var lane in lanes)
            {
                if (lane.State == 0) continue;
                longest = Math.Max(longest, lane.ElapsedUs);
                _laneUs += lane.ElapsedUs;
                if (lane.Service == 1) ++_interrupts;
                if (lane.Service == 2) ++_faults;
                // Upper bound only. A lane that installs a module also runs guest code.
                if (lane.JitInstalls != 0) _installLaneUs += lane.ElapsedUs;
                _installs += lane.JitInstalls;
                _peer += lane.JitPeerReuses;
                _localReuses += lane.JitLocalReuses;
                _evictions += lane.JitEvictions;
            }
            _longestUs += longest;
            if (longest < 50) ++_shortRounds;
        }

        private void ReportRounds()
        {
            if (_dispatches == 0) return;
            Logger.LogWarning("[boot profile smp] dispatches={Dispatches} dispatch_ms={DispatchMs:F1} rounds={Rounds} pool_ms={PoolMs:F1} longest_lane_ms={LongestMs:F1} total_lane_ms={LaneMs:F1} installing_lane_ms={InstallingMs:F1} under_50us={Short} svc={Svc} replay={Replay} installs={Installs} peer={Peer} local_reuses={LocalReuses} evictions={Evictions}",
                _dispatches, Ms(_roundTicks), _rounds, Ms(_poolTicks), _longestUs / 1000.0, _laneUs / 1000.0,
                _installLaneUs / 1000.0, _shortRounds, _interrupts, _faults, _installs, _peer, _localReuses, _evictions);
            _roundTicks = _poolTicks = _longestUs = _laneUs = _installLaneUs = 0;
            _dispatches = _rounds = _shortRounds = _interrupts = _faults = _installs = _peer = _localReuses = _evictions = 0;
        }
#endif

        public void RecordSlice(FiberTask task, long start, long readySince)
        {
            var process = task.Process;
            var delta = Stopwatch.GetTimestamp() - start;
            _slices += delta;
            var key = (process.TGID, process.Comm);
            _byProcess[key] = _byProcess.GetValueOrDefault(key) + delta;
#if PODISH_AARCH64_HOT_PROFILE && FIBER_GUEST_AARCH64
            _byThread[task.TID] = _byThread.GetValueOrDefault(task.TID) + delta;
#endif
            var stats = _dispatch.GetValueOrDefault(process.TGID);
            stats.Slices++;
            stats.SliceTicks += delta;
            stats.MaxSliceTicks = Math.Max(stats.MaxSliceTicks, delta);
            if (readySince > 0 && readySince <= start)
            {
                var ready = start - readySince;
                stats.ReadyTicks += ready;
                stats.MaxReadyTicks = Math.Max(stats.MaxReadyTicks, ready);
            }
            _dispatch[process.TGID] = stats;
            if (task.IsBootProfileEglProbe && _probeReports < 120)
            {
                _probeSeen = true;
                var thread = _probeDispatch.GetValueOrDefault(task.TID);
                thread.Slices++;
                thread.SliceTicks += delta;
                thread.MaxSliceTicks = Math.Max(thread.MaxSliceTicks, delta);
                if (readySince > 0 && readySince <= start)
                {
                    var ready = start - readySince;
                    thread.ReadyTicks += ready;
                    thread.MaxReadyTicks = Math.Max(thread.MaxReadyTicks, ready);
                }
                _probeDispatch[task.TID] = thread;
            }
        }

        private void ReportProbe(KernelScheduler kernel, long now)
        {
            if (!_probeSeen || _probeReports >= 120 || Ms(now - _probeLast) < 500) return;
            var tasks = kernel._tasks.Values.Where(t => t.IsBootProfileEglProbe && !t.Exited).ToArray();
            if (tasks.Length == 0)
            {
                _probeSeen = false;
                _probeDispatch.Clear();
                return;
            }
            foreach (var t in tasks)
            {
                var stats = _probeDispatch.GetValueOrDefault(t.TID);
                Logger.LogWarning("[egl probe thread] pid={Pid} tid={Tid} name={Name} state={State}/{Mode} syscall={Syscall} pc={Pc} lr={Lr} wait={Wait} slices={Slices} slice_ms={Slice:F1} ready_ms={Ready:F1} max_ready_ms={MaxReady:F1}",
                    t.PID, t.TID, t.BootProfileThreadName ?? "-", t.Status, t.ExecutionMode,
                    t.ExecutionMode == TaskExecutionMode.WaitingAsyncSyscall ? t.SyscallNr : 0,
                    t.BootProfileLocation(t.CPU.InstructionPointer),
                    t.CPU.IsAArch64 ? t.BootProfileLocation(t.CPU.ReadArmRegister(30)) : "-",
                    t.BootProfileProbeWaitDescription, stats.Slices, Ms(stats.SliceTicks), Ms(stats.ReadyTicks), Ms(stats.MaxReadyTicks));
#if PODISH_AARCH64_HOT_PROFILE && FIBER_GUEST_AARCH64
                Logger.LogWarning("[egl probe hot profile] pid={Pid} tid={Tid} {Stats}", t.PID, t.TID, t.CPU.DumpAArch64HotProfile());
#endif
            }
            _probeDispatch.Clear();
            _probeLast = now;
            _probeReports++;
        }

        public void ReportIfDue(KernelScheduler kernel)
        {
            var now = Stopwatch.GetTimestamp();
            ReportProbe(kernel, now);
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
#if PODISH_BROWSER_SYNC && FIBER_AARCH64_SMP
            ReportRounds();
#endif
            if (OperatingSystem.IsBrowser())
                Logger.LogWarning("[boot profile host waits] source:wakebits=count/total_ms/max_ms {Waits}",
                    BrowserSchedulerHostBridge.TakeWaitProfile());
            if (memory != null && memory.TryGetGlobalBlockCacheBudget(out var used, out var limit, out var denied))
                Logger.LogWarning("[boot profile global cache] used={Used} limit={Limit} pressure={Pressure}", used, limit, denied);
#if PODISH_AARCH64_HOT_PROFILE && FIBER_GUEST_AARCH64
            // Activate per-state counters only for the hottest actual threads.
            // Reports are cumulative for a selected thread after its first sample.
            foreach (var (tid, ticks) in _byThread.OrderByDescending(p => p.Value).Take(6))
            {
                if (!kernel._tasks.TryGetValue(tid, out var task) || task.Exited || !task.CPU.IsAArch64) continue;
                Logger.LogWarning("[boot profile hot thread] pid={Pid} tid={Tid} name={Name} exe={Exe} slice_ms={Slice:F0} {Stats}",
                    task.PID, tid, task.Process.Comm, task.Process.ExecutablePath, Ms(ticks), task.CPU.DumpAArch64HotProfile());
            }
            _byThread.Clear();
#endif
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
                    $"{area.File?.GetBestEffortPath() ?? area.Name}+0x{pc - area.Start + (ulong)area.Offset:x}";
                Logger.LogWarning("[boot profile service] pid={Pid} tid={Tid} name={Name} status={Status}/{Mode} syscall={Syscall} pc={Location} binder={Binder}",
                    task.PID, task.TID, task.Process.Comm, task.Status, task.ExecutionMode,
                    task.ExecutionMode == TaskExecutionMode.WaitingAsyncSyscall ? task.SyscallNr : 0,
                    location, task.BootProfileBinderWait?.Invoke() ?? "-");
            }
            foreach (var (pid, stats) in _dispatch.OrderByDescending(p => p.Value.ReadyTicks)
                         .Where(p => servicePids.Contains(p.Key) || p.Value.SliceTicks > Stopwatch.Frequency))
            {
                Logger.LogWarning("[boot profile dispatch] pid={Pid} slices={Slices} slice_ms={Slice:F0} max_slice_ms={MaxSlice:F1} ready_ms={Ready:F0} max_ready_ms={MaxReady:F1}",
                    pid, stats.Slices, Ms(stats.SliceTicks), Ms(stats.MaxSliceTicks),
                    Ms(stats.ReadyTicks), Ms(stats.MaxReadyTicks));
            }
            _dispatch.Clear();
            _byProcess.Clear();
            _idle = _slices = 0;
            _last = Stopwatch.GetTimestamp();
        }
    }
}

public partial class FiberTask
{
    internal Func<string>? BootProfileBinderWait { get; set; }
    internal long BootProfileReadySince { get; set; }
    internal string? BootProfileThreadName { get; set; }
    internal bool IsBootProfileEglProbe => Process.ExecutablePathRaw.AsSpan().EndsWith("/podish-egl-fence-probe"u8);
    private (long Start, string Detail)? _bootProfileProbeWait;
    private int _bootProfileProbeEvents;
    internal string BootProfileProbeWaitDescription => _bootProfileProbeWait is { } w ?
        $"{w.Detail} age_ms={Stopwatch.GetElapsedTime(w.Start).TotalMilliseconds:F1}" : "-";
    internal string BootProfileLocation(ulong pc)
    {
        var area = Process.Mem.FindVmArea(pc);
        return area == null ? $"0x{pc:x}" :
            $"{area.File?.GetBestEffortPath() ?? area.Name}+0x{pc - area.Start + (ulong)area.Offset:x}";
    }
    internal void BeginBootProfileProbeWait(FutexKey key, uint mask, int? timeout, string op, uint expected)
    {
        var detail = $"op={op} key={key.Kind}:{key.PageValue:x}:{key.OffsetWithinPage} mask={mask:x} timeout_ms={timeout?.ToString() ?? "infinite"} expected={expected:x}";
        _bootProfileProbeWait = (Stopwatch.GetTimestamp(), detail);
        if (_bootProfileProbeEvents++ < 256)
            Logger.LogWarning("[egl probe futex begin] pid={Pid} tid={Tid} {Detail}", PID, TID, detail);
    }
    internal void BootProfileProbeWake(FutexKey key, uint mask, int count, int woken)
    {
        if (_bootProfileProbeEvents++ < 256)
            Logger.LogWarning("[egl probe futex wake] pid={Pid} tid={Tid} key={Kind}:{Page:x}:{Offset} mask={Mask:x} requested={Count} woken={Woken}",
                PID, TID, key.Kind, key.PageValue, key.OffsetWithinPage, mask, count, woken);
    }
    private void FinishBootProfileProbeWait(long result, Exception? error)
    {
        var wait = _bootProfileProbeWait;
        _bootProfileProbeWait = null;
        if (wait is not { } w || error != null) return;
        var elapsed = Stopwatch.GetElapsedTime(w.Start).TotalMilliseconds;
        if (_bootProfileProbeEvents++ < 256 || elapsed >= 500)
            Logger.LogWarning("[egl probe futex end] pid={Pid} tid={Tid} {Detail} elapsed_ms={Elapsed:F1} result={Result}", PID, TID, w.Detail, elapsed, result);
    }

    private (long Start, int Timeout, string Detail)? _bootProfileGraphicsWait;

    internal bool IsBootProfileGraphicsTask =>
        Process.ExecutablePathRaw.AsSpan().EndsWith("/surfaceflinger"u8) ||
        Process.ExecutablePathRaw.AsSpan().EndsWith("/bootanimation"u8) ||
        Process.ExecutablePathRaw.AsSpan().IndexOf("graphics.composer"u8) >= 0;

    internal void BeginBootProfileGraphicsWait(int timeout, string detail) =>
        _bootProfileGraphicsWait = (Stopwatch.GetTimestamp(), timeout, detail);

    private void FinishBootProfileGraphicsWait(long result, Exception? error)
    {
        var wait = _bootProfileGraphicsWait;
        _bootProfileGraphicsWait = null;
        if (wait is not { } w || error != null) return;
        var elapsed = Stopwatch.GetElapsedTime(w.Start).TotalMilliseconds;
        if (result == 0 && elapsed < 1000) return;
        var pc = CPU.InstructionPointer;
        var area = Process.Mem.FindVmArea(pc);
        var location = area == null ? $"0x{pc:x}" :
            $"{area.File?.GetBestEffortPath() ?? area.Name}+0x{pc - area.Start + (ulong)area.Offset:x}";
        Logger.LogWarning("[boot profile graphics wait] pid={Pid} tid={Tid} exe={Exe} pc={Pc} {Detail} timeout_ms={Timeout} elapsed_ms={Elapsed:F1} result={Result}",
            PID, TID, Process.ExecutablePath, location, w.Detail, w.Timeout,
            elapsed, result);
    }
}
#endif
