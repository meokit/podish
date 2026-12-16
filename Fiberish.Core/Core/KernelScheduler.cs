using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;
using Fiberish.Core.VFS.TTY;
using Fiberish.Diagnostics;
using Fiberish.Memory;
using Fiberish.Native;
#if PODISH_BROWSER_SYNC && FIBER_GUEST_AARCH64
using Fiberish.Cpu.Native;
#endif
using Fiberish.VFS;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Fiberish.Core;

public partial class KernelScheduler : IDisposable
{
    private const int DefaultInstructionLimit = 10_000_000;
    // The single browser worker also services timers and HTTP/SAB completions.
    // Bound the instruction interval before other runnable tasks get a turn.
    private const int BrowserAArch64InstructionLimit = 1_000_000;
    private const int InteractiveBurstBudget = 3;
    private const int InteractiveInstructionLimit = 250_000;
    private const int LatencySensitiveInstructionLimit = 1_000_000;
    private const long ForegroundLatencyGraceMs = 50;
    private const int RunQueueDrainEventBudget = 64;
    private static readonly ILogger Logger = Logging.CreateLogger<KernelScheduler>();
    private readonly Stack<AsyncWaitQueue> _asyncWaitQueuePool = new();

    // Global instance (or dependency injected)
    // public static KernelScheduler Instance { get; set; } = new();


    private readonly Channel<SchedulerWorkItem> _events =
        Channel.CreateUnbounded<SchedulerWorkItem>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });
    private readonly Channel<SchedulerWorkItem> _urgentEvents =
        Channel.CreateUnbounded<SchedulerWorkItem>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });

    // Process Management
    private readonly NativeExitCoordinator _exit = new();
    private readonly NativeRegistry<Process> _processes = new();
    // Scratch holds only integer candidate records. Selected tasks are looked
    // up through the live registry so exits and retirement remain collectible.
    private NativeSignalTarget[] _signalTargets = [];

    private readonly NativeReadyQueue _runQueue = new();
    // Before Run binds the owner, several producers may all observe
    // IsSchedulerThread == true. Serialize their admissions with the bind.
    private readonly Lock _readyStartupGate = new();

    // At most one guest slice can request this cooperative handoff.
    private FiberTask? _deferredFutexWaker;
    private readonly Stopwatch _sw = Stopwatch.StartNew();
    private readonly KernelSyncContext _synchronizationContext;
    private readonly NativeRegistry<FiberTask> _tasks = new();
    private readonly TimeWheel _timerSystem = new();
    private readonly AutoResetEvent _wakeSignal = new(false);
    private readonly HighResolutionWait _preciseWait = new();
    private int _engineInitReaperEnabled;
    private int _initPid;
    private bool _isInsideRunLoop = true;
    private int _synchronousRunDepth;
#if PODISH_BROWSER_SYNC
    private bool _synchronousBrowserHostRun;
#endif
    private int _cooperativeHostOperations;
    private int _nextTaskId { get => _tasks.LastId; set => _tasks.LastId = value; }
    private int _ownerThreadId;
    // Maps scheduler wall elapsed milliseconds onto the timer wheel tick axis.
    // Rebased only when an external/manual advance puts the wheel ahead of wall time.
    private long _timerTickOffset;
    private int _waitingForWake;

    private long _foregroundLatencyGraceUntilTick;
    private int _wakePending;
    private long _wakeSetCount;
    private int _running = 1;
    private volatile bool _disposed;

    public KernelScheduler()
    {
        MonotonicClock.Initialize();
        _synchronizationContext = new KernelSyncContext(this);
    }

    public KernelScheduler(int aarch64VirtualCpuCount) : this()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(aarch64VirtualCpuCount, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(aarch64VirtualCpuCount, MaxVirtualCpuCount);
#if FIBER_AARCH64_SMP || FIBER_I386_SMP
        _configuredVirtualCpuCount = aarch64VirtualCpuCount;
#endif
    }

#if FIBER_AARCH64_SMP || FIBER_I386_SMP
#if PODISH_BROWSER_SYNC
    public const int MaxVirtualCpuCount = 4;
#else
    public const int MaxVirtualCpuCount = 64;
#endif
    private readonly int _configuredVirtualCpuCount = 1;
#else
    public const int MaxVirtualCpuCount = 1;
#endif
#if FIBER_AARCH64_SMP
    public const int MaxAArch64VirtualCpuCount = MaxVirtualCpuCount;
    public int AArch64VirtualCpuCount => _configuredVirtualCpuCount;
#else
    public const int MaxAArch64VirtualCpuCount = 1;
    public int AArch64VirtualCpuCount => 1;
#endif
#if FIBER_I386_SMP
    public const int MaxI386VirtualCpuCount = 64;
    public int I386VirtualCpuCount => _configuredVirtualCpuCount;
#else
    public const int MaxI386VirtualCpuCount = 1;
    public int I386VirtualCpuCount => 1;
#endif

    public int GetVirtualCpuCount(bool isAArch64) => isAArch64 ? AArch64VirtualCpuCount : I386VirtualCpuCount;

    /// <summary>
    ///     Releases the wake event and the native high-resolution timer. Call this after
    ///     <see cref="Run" /> returns, when no wait is in progress on the scheduler thread.
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        if (OwnsBrowserHostOperations || _cooperativeHostOperations != 0)
            throw new InvalidOperationException("Stop and await cooperative host operations before disposing the scheduler.");
        ShutdownHostDriverQueue();
        _disposed = true;
#if FIBER_AARCH64_SMP || FIBER_I386_SMP
        ReleaseGuestRoundStop();
#endif
        _runQueue.Dispose();
        _preciseWait.Dispose();
        _wakeSignal.Dispose();
        _exit.Dispose();
        GC.SuppressFinalize(this);
    }

    public KernelRuntime? Runtime { get; set; }

    public long CurrentTick => _timerSystem.CurrentTick;

    internal long CurrentSchedulerTick => Math.Max(_timerSystem.CurrentTick,
        TickMath.SaturatingAddTick(_timerTickOffset, _sw.ElapsedMilliseconds));

    /// <summary>Milliseconds since scheduler start; matches the reference used by timer deadlines.</summary>
    public long CurrentRealTick => _sw.ElapsedMilliseconds;

    /// <summary>Number of native wait-handle Set calls issued by the scheduler.</summary>
    internal long WakeSetCount => Interlocked.Read(ref _wakeSetCount);

    private long _guestRenewalAdvances;

    /// <summary>
    /// Mode-3 owner visits whose Advance returned 3 after consuming one tracked
    /// completion with jobs still outstanding. This counts permitted renew calls,
    /// not a guarantee that a lane actually renewed.
    /// </summary>
    internal long GuestRenewalAdvances => Interlocked.Read(ref _guestRenewalAdvances);

    private void RecordGuestRenewalAdvance() => Interlocked.Increment(ref _guestRenewalAdvances);
    internal TimeWheel TimerSystem => _timerSystem;
#if FIBER_NATIVE_KERNEL
    internal NativePipeBudget PipeBudget { get; } = new();
    public int PipeMaxSize { get => PipeBudget.Get(0); set => PipeBudget.Set(0, value); }
    public int PipeUserPagesSoft { get => PipeBudget.Get(1); set => PipeBudget.Set(1, value); }
    public int PipeUserPagesHard { get => PipeBudget.Get(2); set => PipeBudget.Set(2, value); }
    public int ReservePipePages(int uid, int requestedPages)
    {
        var granted = PipeBudget.Charge(uid, requestedPages, 1);
        if (granted < 0 && requestedPages > 0) throw new PipeQuotaExceededException();
        return granted;
    }
    public bool TryReservePipePages(int uid, int pages) => pages <= 0 || PipeBudget.Charge(uid, pages, 0) >= 0;
    public void ReleasePipePages(int uid, int pages) => PipeBudget.Charge(uid, pages, -1);
#else
    public int PipeMaxSize { get; set; } = 1048576;
    public int PipeUserPagesSoft { get; set; } = 16384;
    public int PipeUserPagesHard { get; set; }
    private readonly object _pipeUserPageGate = new();
    private readonly Dictionary<int, long> _pipeUserPages = [];

    public int ReservePipePages(int uid, int requestedPages)
    {
        if (uid < 0 || requestedPages <= 0) return requestedPages;

        lock (_pipeUserPageGate)
        {
            _pipeUserPages.TryGetValue(uid, out var current);
            var hard = PipeUserPagesHard;
            var soft = PipeUserPagesSoft;
            var granted = requestedPages;

            // A hard limit rejects the new pipe even if the soft limit would
            // otherwise shrink it to a single page.
            if (hard > 0 && current + 1 > hard)
                throw new PipeQuotaExceededException();

            if (soft > 0 && current + granted > soft)
                granted = 1;
            if (hard > 0 && current + granted > hard)
                throw new PipeQuotaExceededException();

            _pipeUserPages[uid] = current + granted;
            return granted;
        }
    }

    public bool TryReservePipePages(int uid, int pages)
    {
        if (uid < 0 || pages <= 0) return true;

        lock (_pipeUserPageGate)
        {
            _pipeUserPages.TryGetValue(uid, out var current);
            var hard = PipeUserPagesHard;
            if (hard > 0 && current + pages > hard)
                return false;

            _pipeUserPages[uid] = current + pages;
            return true;
        }
    }

    public void ReleasePipePages(int uid, int pages)
    {
        if (uid < 0 || pages <= 0) return;

        lock (_pipeUserPageGate)
        {
            if (!_pipeUserPages.TryGetValue(uid, out var current)) return;
            var remaining = current - pages;
            if (remaining <= 0)
                _pipeUserPages.Remove(uid);
            else
                _pipeUserPages[uid] = remaining;
        }
    }
#endif
    public bool Running
    {
        get => Volatile.Read(ref _running) != 0;
        set
        {
            var previous = Interlocked.Exchange(ref _running, value ? 1 : 0);
            if (!value && previous != 0) SignalIdleOwner();
        }
    }

    public ILoggerFactory LoggerFactory { get; set; } = new NullLoggerFactory();

#if !FIBER_AARCH64_SMP
    public FiberTask? CurrentTask { get; internal set; }
#endif
    public int InitPid => Volatile.Read(ref _initPid);
    public bool EngineInitReaperEnabled => Volatile.Read(ref _engineInitReaperEnabled) != 0;
    public int ProcessCount
    {
        get
        {
            AssertSchedulerThread();
            return _processes.Count;
        }
    }


    public int OwnerThreadId => Volatile.Read(ref _ownerThreadId);

    public bool IsSchedulerThread
    {
        get
        {
            var owner = OwnerThreadId;
            return (owner == 0 || owner == Environment.CurrentManagedThreadId) && _isInsideRunLoop;
        }
    }

    private void BindOwnerThreadIfNeeded()
    {
        var currentThreadId = Environment.CurrentManagedThreadId;
        if (OwnerThreadId == currentThreadId) return;
        using var startup = _readyStartupGate.EnterScope();
        var previous = Interlocked.CompareExchange(ref _ownerThreadId, currentThreadId, 0);
        if (previous != 0 && previous != currentThreadId)
            throw new InvalidOperationException(
                $"KernelScheduler is already bound to thread {previous}, current thread is {currentThreadId}.");
    }

    public void AssertSchedulerThread([CallerMemberName] string? caller = null)
    {
        var owner = OwnerThreadId;
        if (owner == 0) return;
        if (owner == Environment.CurrentManagedThreadId) return;
        throw new InvalidOperationException(
            $"KernelScheduler.{caller ?? "<unknown>"} must run on scheduler thread {owner}, current thread is {Environment.CurrentManagedThreadId}. Use ScheduleFromAnyThread.");
    }

    public void WakeUp()
    {
        EnqueueWake();
    }

    public void RegisterProcess(Process p)
    {
        AssertSchedulerThread();
        if (!TryRegisterProcess(p))
            throw new InvalidOperationException(
                $"Process TGID={p?.TGID} registration rejected: invalid, stale, or occupied lifecycle.");
    }

    internal bool TryRegisterProcess(Process p)
    {
        AssertSchedulerThread();
        if (p is null || p.TGID <= 0) return false;
        var epoch = p.LifecycleEpoch;
        var allocatedGroup = false;
        if (epoch == 0)
        {
            if (_processes.TryGetValue(p.TGID, out _)) return false;
            epoch = _exit.RegisterGroup(p.TGID);
            if (epoch == 0) return false;
            allocatedGroup = true;
        }
        else
        {
            if (!_exit.GroupValid(p.TGID, epoch)) return false;
            if (_processes.TryGetValue(p.TGID, out var occupied) && !ReferenceEquals(occupied, p))
                return false;
        }

        try { p.BindScheduler(this); }
        catch
        {
            if (allocatedGroup) _exit.CloseGroup(p.TGID, epoch);
            throw;
        }
        p.LifecycleEpoch = epoch;
        _processes[p.TGID] = p;
        return true;
    }

    public void RegisterTask(FiberTask t)
    {
        AssertSchedulerThread();
        _ = TryRegisterTask(t);
    }

    internal bool TryRegisterTask(FiberTask t, bool schedule = true)
    {
        AssertSchedulerThread();
        var process = t.Process;
        if (t.Exited || t.IsRetiring || t.Status == FiberTaskStatus.Terminated ||
            process.TGID <= 0 || t.TID <= 0 || t.PID != process.TGID)
            return false;
        if (_tasks.TryGetValue(t.TID, out var existing))
        {
            if (!ReferenceEquals(existing, t)) return false;
            if (t.LifecycleEpoch == 0 || !_exit.TaskValid(t.TID, t.LifecycleEpoch) ||
                process.LifecycleEpoch == 0 || !_exit.GroupValid(process.TGID, process.LifecycleEpoch))
                return false;
            if (schedule) ScheduleLocal(t);
            return true;
        }
        var groupEpoch = process.LifecycleEpoch;
        if (groupEpoch == 0)
        {
            // Unregistered test processes allocate or join a live group once.
            groupEpoch = _exit.EnsureGroup(process.TGID);
            if (groupEpoch == 0)
                return false;
        }
        else if (!_exit.GroupValid(process.TGID, groupEpoch))
        {
            // Never rebind a stale process to a recycled group or reopen it.
            return false;
        }

        var epoch = _exit.RegisterTask(t.TID, process.TGID, groupEpoch, t.NativeState);
        if (epoch == 0)
            return false;

        process.LifecycleEpoch = groupEpoch;
        t.LifecycleEpoch = epoch;
        _tasks[t.TID] = t;
        if (schedule) ScheduleLocal(t);
        return true;
    }

    internal bool TryScheduleRegisteredTask(FiberTask t)
    {
        AssertSchedulerThread();
        if (!_tasks.TryGetValue(t.TID, out var current) || !ReferenceEquals(current, t) ||
            t.Exited || t.IsRetiring || !ValidateTaskLifecycle(t))
            return false;
        ScheduleLocal(t);
        return true;
    }

    internal void RollbackTaskRegistration(FiberTask task)
    {
        AssertSchedulerThread();
        if (!_tasks.TryGetValue(task.TID, out var current) || !ReferenceEquals(current, task))
            return;
        if (task.LifecycleEpoch != 0)
            _exit.CloseTask(task.TID, task.LifecycleEpoch);
        _tasks.Remove(task.TID);
        task.LifecycleEpoch = 0;
    }

    internal bool TryClaimReady(FiberTask task)
    {
        if (_disposed) return false;
        return _exit.TryClaimReady(task.LifecycleEpoch, task.NativeState);
    }

    internal bool ValidateProcessLifecycle(Process process) =>
        process.LifecycleEpoch != 0 && _exit.GroupValid(process.TGID, process.LifecycleEpoch);

    internal bool ValidateTaskLifecycle(FiberTask task) =>
        task.LifecycleEpoch != 0 && _exit.TaskValid(task.TID, task.LifecycleEpoch);

    public Process? GetProcess(int pid)
    {
#if FIBER_AARCH64_SMP
        if (ParallelSyscallTask != null) return _processes.TryGetValue(pid, out var entry) ? entry : null;
#endif
        AssertSchedulerThread();
        return _processes.TryGetValue(pid, out var p) ? p : null;
    }

    internal IEnumerable<FiberTask> RegisteredThreads => _tasks.Values;

    public List<Process> GetProcessesSnapshot()
    {
        AssertSchedulerThread();
        return _processes.Values.ToList();
    }

    // Called at the outer scheduler dispatch boundary, after any previous
    // parallel round has joined. Never reclaim from a running syscall/decoder.
    internal void ReclaimGlobalCodeCacheIfNeeded(FiberTask next)
    {
        var memory = next.CPU.MemoryContext;
        if (!memory.TryGetGlobalBlockCacheBudget(out var used, out var limit, out var denied, takePressure: true) ||
            denied == 0 || used <= limit - Math.Min(denied, limit))
            return;

        // Merge per-engine coldest-first streams. Enumerate the shared
        // serial and lane caches only once for threads using the same MMU.
        var target = limit - Math.Min(limit, Math.Max(denied, limit / 8));
        var nextMmu = next.CPU.CurrentMmuIdentity;
        var selective = Environment.GetEnvironmentVariable("PODISH_ARENA_RECLAIM") == "1";
        var seen = new HashSet<nuint>();
        var victims = new PriorityQueue<(FiberTask Task, bool Shared), (bool Protected, ulong Stamp)>();
        void EnqueueOldest(FiberTask task, bool shared)
        {
            var stamp = selective ? task.CPU.OldestBlockCacheAtSafePoint(shared) : task.CPU.BlockCacheUseStamp;
            if (!selective || stamp != 0)
                victims.Enqueue((task, shared), (task.CPU.CurrentMmuIdentity == nextMmu, stamp));
        }
        foreach (var task in _tasks.Values)
        {
            if (!task.Exited && task.CPU.State != IntPtr.Zero && ReferenceEquals(task.CPU.MemoryContext, memory))
                EnqueueOldest(task, seen.Add(task.CPU.CurrentMmuIdentity));
        }

#if PODISH_BROWSER_SYNC && PODISH_BOOT_PROFILE
        var reclaimStart = Stopwatch.GetTimestamp();
        var details = new System.Text.StringBuilder();
#endif
        ulong reclaimed = 0;
        while (reclaimed < used - target && victims.TryDequeue(out var victim, out var priority))
        {
            var task = victim.Task;
            var bytes = selective
                ? task.CPU.OldestBlockCacheAtSafePoint(victim.Shared, priority.Stamp)
                : task.CPU.ReclaimBlockCacheAtSafePoint();
            if (bytes == 0) continue;
            reclaimed += bytes;
#if PODISH_BROWSER_SYNC && PODISH_BOOT_PROFILE
            details.Append($" {task.CPU.CurrentMmuIdentity:x}/{task.PID}/{bytes}/{task.Process.Comm}");
#endif
            if (selective && reclaimed < used - target) EnqueueOldest(task, victim.Shared);
        }
#if PODISH_BROWSER_SYNC && PODISH_BOOT_PROFILE
        Logger.LogWarning("[boot profile reclaim] release_ms={Elapsed:F2} victims={Victims}",
            Stopwatch.GetElapsedTime(reclaimStart).TotalMilliseconds, details.ToString());
#endif
        if (reclaimed > 0)
            Logger.LogWarning("[GlobalCodeCacheReclaimed] budget={Budget} bytes_before={Used} reclaimed={Reclaimed} denied={Denied}",
                limit, used, reclaimed, denied);
    }

    internal long GetPendingSignalCountForUser(int uid)
    {
        AssertSchedulerThread();
        long count = 0;
        foreach (var process in _processes.Values)
            count += process.GetPendingSignalCount(uid);
        return count;
    }

    // Compatibility overload for tests that only hold an ID. Production callers
    // should pass the Process instance so a stale handle cannot close a replacement.
    public bool UnregisterProcess(int pid)
    {
        AssertSchedulerThread();
        return _processes.TryGetValue(pid, out var process) && UnregisterProcess(process);
    }

    public bool UnregisterProcess(Process process)
    {
        AssertSchedulerThread();
        if (process is null || !_processes.TryGetValue(process.TGID, out var registered) ||
            !ReferenceEquals(registered, process))
            return false;
        if (process.LifecycleEpoch != 0)
            _exit.CloseGroup(process.TGID, process.LifecycleEpoch);
        process.ClearPendingProcessSignals();
        return _processes.Remove(process.TGID);
    }

    public void CleanupDeadProcess(Process process)
    {
        AssertSchedulerThread();
        var mem = process.Mem;
        var engine = process.Syscalls?.CurrentSyscallEngine;
        if (mem != null && engine != null)
            TryReleaseProcessMemory(process, engine);
        else
            process.MemoryReleased = true;
        DetachProcessTasks(process);
    }

    // Called after the run loop stops, before container syscall namespaces close.
    public void ReleaseStoppedProcessMemory(IReadOnlyList<Process> processes)
    {
#if FIBER_NATIVE_KERNEL
        AssertSchedulerThread();
        foreach (var process in processes)
        {
            var engine = process.Threads.FirstOrDefault()?.CPU ?? process.Syscalls?.CurrentSyscallEngine;
            DetachProcessTasks(process);
            if (!process.MemoryReleased && engine != null)
                TryReleaseProcessMemory(process, engine);
        }
#endif
    }

    public bool TryReleaseProcessMemory(Process process, Engine engine)
    {
        AssertSchedulerThread();
        if (process.MemoryReleased) return true;

        // The before/after diagnostic must snapshot across the release, so keep
        // one guard around its preparation rather than computing it unconditionally.
        if (!Logger.IsEnabled(LogLevel.Debug))
        {
            process.Mem.ReleaseSharedRef(engine);
            process.MemoryReleased = true;
            return true;
        }

        var beforeBytes = process.Mem.MemoryContext.GetTotalTrackedBytes();
        var beforeByClass = process.Mem.MemoryContext.GetAllocationClassStatsSummary();
        var (cowFirstBefore, cowReplaceBefore) = VMAManager.GetCowAllocationCounters();
        var refsBefore = process.Mem.GetSharedRefCount();
        var refsAfter = process.Mem.ReleaseSharedRef(engine);
        process.MemoryReleased = true;
        var afterBytes = process.Mem.MemoryContext.GetTotalTrackedBytes();
        var afterByClass = process.Mem.MemoryContext.GetAllocationClassStatsSummary();
        var (cowFirstAfter, cowReplaceAfter) = VMAManager.GetCowAllocationCounters();
        Logger.LogDebugDeferred(
            "[MemRelease] PID={Pid} released VM pages bytesBefore={BeforeBytes} bytesAfter={AfterBytes} " +
            "classesBefore=[{BeforeByClass}] classesAfter=[{AfterByClass}] " +
            "refsBefore={RefsBefore} refsAfter={RefsAfter} " +
            "cowCountersBefore=first:{CowFirstBefore},replace:{CowReplaceBefore} " +
            "cowCountersAfter=first:{CowFirstAfter},replace:{CowReplaceAfter}",
            $"{process.TGID}{beforeBytes}{afterBytes}{beforeByClass}{afterByClass}{refsBefore}{refsAfter}{cowFirstBefore}{cowReplaceBefore}{cowFirstAfter}{cowReplaceAfter}");
        return true;
    }

    // Compatibility overload for tests that only hold an ID. Production callers
    // should pass the Process instance so stale cleanup cannot touch a replacement.
    public void DetachProcessTasks(int pid)
    {
        AssertSchedulerThread();
        if (_processes.TryGetValue(pid, out var process))
        {
            DetachProcessTasks(process);
            return;
        }

        var tasksToRemove = _tasks.Values.Where(t => t.PID == pid).ToList();
        foreach (var task in tasksToRemove)
        {
            task.Exited = true;
            task.DiscardPendingSignals();
            RemoveRegisteredTask(task);
        }

        foreach (var task in tasksToRemove) ReleaseDetachedTask(task);
    }

    public void DetachProcessTasks(Process process)
    {
        ArgumentNullException.ThrowIfNull(process);
        AssertSchedulerThread();
        var registered = _processes.TryGetValue(process.TGID, out var current) && ReferenceEquals(current, process);
        if (registered && process.LifecycleEpoch != 0)
            _exit.CloseGroup(process.TGID, process.LifecycleEpoch);
        process.ClearPendingProcessSignals();

        var tasksToRemove = _tasks.Values.Where(t => ReferenceEquals(t.Process, process)).ToList();
        foreach (var task in tasksToRemove)
        {
            task.Exited = true;
            if (process.State is ProcessState.Zombie or ProcessState.Dead)
                task.ExitStatus = process.ExitStatus;
            task.DiscardPendingSignals();
            RemoveRegisteredTask(task);
        }

        foreach (var task in tasksToRemove) ReleaseDetachedTask(task);
    }

    // Terminal guard for exit_group and fatal signals: close the whole group
    // and every member before cleanup side effects can interleave with ingress.
    internal void BeginThreadGroupExit(FiberTask task, int exitCode)
    {
        AssertSchedulerThread();
        var process = task.Process;
        if (process.LifecycleEpoch != 0)
            _exit.CloseGroup(process.TGID, process.LifecycleEpoch);
        process.ClearPendingProcessSignals();
        foreach (var thread in process.Threads)
        {
            thread.Exited = true;
            thread.ExitStatus = exitCode;
            thread.DiscardPendingSignals();
        }
    }

    /// <summary>
    ///     Linux de_thread(): successful execve keeps the caller and removes every other
    ///     task in the thread group before the new image starts.
    /// </summary>
    public int DetachSiblingThreads(FiberTask current)
    {
        AssertSchedulerThread();
        var threads = current.Process.Threads;
        if (threads.Count <= 1) return threads.Count;

        var siblings = new List<FiberTask>(threads.Count - 1);
        foreach (var thread in threads)
            if (!ReferenceEquals(thread, current))
                siblings.Add(thread);

        foreach (var sibling in siblings)
        {
            // Linux delivers these through do_exit() for every thread zapped by de_thread().
            sibling.ExitRobustList();
            sibling.RobustListHead = 0;
            sibling.RobustListSize = 0;
            sibling.ClearChildTidAndWake();
            sibling.Exited = true;
            sibling.ExitStatus = 0;
            DetachTask(sibling);
        }

        return current.Process.Threads.Count;
    }

    public int DetachTask(FiberTask task)
    {
        AssertSchedulerThread();
        if (!RemoveRegisteredTask(task))
            return task.Process.Threads.Count;

        ReleaseDetachedTask(task);
        return task.Process.Threads.Count;
    }

    private void ReleaseDetachedTask(FiberTask task)
    {
        task.Exited = true;
        if (task.LifecycleEpoch != 0)
            _exit.CloseTask(task.TID, task.LifecycleEpoch);
        task.DiscardPendingSignals();
        task.EndGuestCpuAccounting();
        var cpu = task.SnapshotThreadCpuTime();
        // The task's slices are already in the live bucket; move them to the exited bucket.
        task.Process.RemoveAccumulatedLiveCpuTime(cpu);
        task.Process.AccumulateExitedThreadCpuTime(cpu);
        task.PtraceRetire();
        task.CancelAsyncSyscallForRetirement();
        task.BeginTaskRetirement();
        if (task.Process.Threads.Count == 1)
            task.Process.Syscalls?.ReleasePosixLocksForProcess(task.Process);
        task.Process.Syscalls?.ReleaseTaskFileDescriptors(task);
        task.Process.Syscalls?.UnregisterEngine(task.CPU);
        task.Status = FiberTaskStatus.Terminated;
        task.ExecutionMode = TaskExecutionMode.Terminated;
        task.Process.Threads.Remove(task);
    }

    public FiberTask? GetTask(int tid)
    {
#if FIBER_AARCH64_SMP
        if (ParallelSyscallTask != null) return _tasks.TryGetValue(tid, out var entry) ? entry : null;
#endif
        AssertSchedulerThread();
        return _tasks.TryGetValue(tid, out var t) ? t : null;
    }

    private bool RemoveRegisteredTask(FiberTask task)
    {
        if (!_tasks.TryGetValue(task.TID, out var current) || !ReferenceEquals(current, task))
            return false;
        return _tasks.Remove(task.TID);
    }

    public int AllocateTaskId()
    {
        AssertSchedulerThread();
        return _tasks.Allocate();
    }

    public void SetInitPid(int pid)
    {
        AssertSchedulerThread();
        if (pid <= 0) return;
        Interlocked.CompareExchange(ref _initPid, pid, 0);
    }

    internal AsyncWaitQueue RentAsyncWaitQueue()
    {
        AssertSchedulerThread();
        if (_asyncWaitQueuePool.Count > 0)
        {
            var queue = _asyncWaitQueuePool.Pop();
            queue.ResetForReuse(this);
            return queue;
        }

        return new AsyncWaitQueue(this);
    }

    internal void ReturnAsyncWaitQueue(AsyncWaitQueue queue)
    {
        AssertSchedulerThread();
        queue.ResetForReuse(this);
        _asyncWaitQueuePool.Push(queue);
    }

    public void SetEngineInitReaperEnabled(bool enabled)
    {
        AssertSchedulerThread();
        Volatile.Write(ref _engineInitReaperEnabled, enabled ? 1 : 0);
    }

    public int ReparentChildrenToInit(int exitingPid)
    {
        var initPid = InitPid;
        if (initPid <= 0 || exitingPid <= 0 || exitingPid == initPid) return 0;

        foreach (var proc in _processes.Values)
        {
            if (proc.PPID == exitingPid && proc.ParentDeathSignal > 0 &&
                proc.State is not ProcessState.Zombie and not ProcessState.Dead)
            {
                SignalProcess(proc.TGID, proc.ParentDeathSignal);
            }
        }

        var targetPid = initPid;
        if (_processes.TryGetValue(exitingPid, out var exitingProc))
        {
            var cursor = exitingProc.PPID;
            var hops = 0;
            while (cursor > 0 && cursor != initPid && hops++ < 1024 && _processes.TryGetValue(cursor, out var ancestor))
            {
                if (ancestor.IsChildSubreaper && ancestor.State is not ProcessState.Zombie and not ProcessState.Dead)
                {
                    targetPid = ancestor.TGID;
                    break;
                }

                cursor = ancestor.PPID;
            }
        }

        return ReparentChildren(exitingPid, targetPid);
    }

    public int ReparentChildren(int fromPid, int toPid)
    {
        AssertSchedulerThread();
        if (fromPid <= 0 || toPid <= 0 || fromPid == toPid) return 0;

        Process? fromProc;
        Process? toProc;
        List<int> adoptedPids = [];
        HashSet<int> affectedProcessGroups = [];
        var adoptedHasZombie = false;

        _processes.TryGetValue(fromPid, out fromProc);
        if (!_processes.TryGetValue(toPid, out toProc)) return 0;

        foreach (var proc in _processes.Values)
        {
            if (proc.PPID != fromPid) continue;
            proc.PPID = toPid;
            adoptedPids.Add(proc.TGID);
            if (proc.State == ProcessState.Zombie)
                adoptedHasZombie = true;
            if (proc.PGID > 0)
                affectedProcessGroups.Add(proc.PGID);
        }

        if (adoptedPids.Count == 0) return 0;

        if (fromProc != null)
            foreach (var pid in adoptedPids)
                fromProc.Children.Remove(pid);

        foreach (var pid in adoptedPids)
            if (!toProc!.Children.Contains(pid))
                toProc.Children.Add(pid);

        var targetTask = GetTask(toPid);
        if (targetTask != null && (toPid == InitPid || adoptedHasZombie))
        {
            SignalProcess(targetTask.Process.TGID, (int)Signal.SIGCHLD);
            targetTask.TrySetActiveWaitReason(WakeReason.Event);
            Schedule(targetTask);
        }

        foreach (var pgid in affectedProcessGroups)
            NotifyNewlyOrphanedStoppedProcessGroup(pgid);

        return adoptedPids.Count;
    }

    private void NotifyNewlyOrphanedStoppedProcessGroup(int pgid)
    {
        AssertSchedulerThread();
        if (pgid <= 0) return;
        if (!IsOrphanedProcessGroup(pgid)) return;
        if (!ProcessGroupHasStoppedMembers(pgid)) return;

        _ = SignalProcessGroupWithCount(pgid, (int)Signal.SIGHUP);
        _ = SignalProcessGroupWithCount(pgid, (int)Signal.SIGCONT);
    }

    private bool IsOrphanedProcessGroup(int pgid)
    {
        AssertSchedulerThread();

        var foundMember = false;
        foreach (var process in _processes.Values)
        {
            if (process.PGID != pgid)
                continue;

            foundMember = true;

            if (process.PPID <= 0)
                continue;

            if (!_processes.TryGetValue(process.PPID, out var parent))
                continue;

            if (parent.SID == process.SID && parent.PGID != pgid)
                return false;
        }

        return foundMember;
    }

    private bool ProcessGroupHasStoppedMembers(int pgid)
    {
        AssertSchedulerThread();
        foreach (var process in _processes.Values)
            if (process.PGID == pgid && process.State == ProcessState.Stopped)
                return true;

        return false;
    }

    public bool TryAutoReapZombie(Process process)
    {
        AssertSchedulerThread();
        if (!EngineInitReaperEnabled) return false;
        if (process.State != ProcessState.Zombie || process.PtraceExit != null) return false;
        if (process.TGID == InitPid || process.PPID != InitPid) return false;

        Process? initProc;
        if (!_processes.TryGetValue(process.TGID, out var live) || !ReferenceEquals(live, process)) return false;
        if (!_processes.TryGetValue(InitPid, out initProc)) return false;
        UnregisterProcess(process);

        initProc!.AccumulateChildrenCpuTime(process.GetReapedCpuTimeSnapshot());
        initProc!.Children.Remove(process.TGID);

        process.State = ProcessState.Dead;
        CleanupDeadProcess(process);
        return true;
    }

    public int TerminateRemainingProcessesForInitExit(int exitingPid)
    {
        AssertSchedulerThread();
        if (exitingPid <= 0 || exitingPid != InitPid) return 0;

        return SignalAllProcesses((int)Signal.SIGKILL, exitingPid, false);
    }

    public int ClearControllingTerminalForSession(TtyDiscipline tty, int sessionId)
    {
        AssertSchedulerThread();
        if (sessionId <= 0) return 0;

        var cleared = 0;
        foreach (var process in _processes.Values)
        {
            if (process.SID != sessionId) continue;
            if (!ReferenceEquals(process.ControllingTty, tty)) continue;

            process.ControllingTty = null;
            cleared++;
        }

        return cleared;
    }

    private void EnqueueTask(FiberTask task)
    {
        var owner = OwnerThreadId;
        if (owner == 0)
        {
            lock (_readyStartupGate)
            {
                owner = OwnerThreadId;
                if (owner == 0)
                {
                    EnqueueOwnedTask(task);
                    return;
                }
            }
        }
        if (owner != Environment.CurrentManagedThreadId)
        {
            // The scheduler bound another thread after the producer's
            // IsSchedulerThread check. Join normal cross-thread ingress.
            EnqueueWorkItem(SchedulerWorkItem.ResumeTask(task), ShouldScheduleUrgent(task));
            return;
        }
        EnqueueOwnedTask(task);
    }

    private void EnqueueOwnedTask(FiberTask task)
    {
        if (task.IsRetiring || NativeTask.fk_task_make_ready(task.NativeState) == 0)
            return;

        // A signal or another event may encounter the just-yielded waker
        // during the ingress drain. Keep its one pending admission deferred.
        if (ReferenceEquals(_deferredFutexWaker, task)) return;

#if FIBER_AARCH64_SMP
        if (_soloAArch64Engine is { } engine && !ReferenceEquals(engine, task.CPU) && task.CPU.IsAArch64)
            engine.Yield();
#endif
        // A task may have returned to Waiting before its previous token
        // was consumed. Reuse that token and signal the owner on every wake.
        if (!_runQueue.Contains(task))
        {
#if PODISH_BOOT_PROFILE
            task.BootProfileReadySince = Stopwatch.GetTimestamp();
#endif
            StampReady(task, IsInteractiveDispatch(task));
            _runQueue.Enqueue(task);
        }

        AssertReadyQueueInvariant(task, nameof(EnqueueOwnedTask));
        EnqueueWake();
    }

    private static bool IsForegroundTask(FiberTask? task)
    {
        if (task?.Process.ControllingTty is not { } tty)
            return false;

        return tty.ForegroundPgrp > 0 && task.Process.PGID == tty.ForegroundPgrp;
    }

    private bool HasForegroundLatencyGrace
    {
        get
        {
            return Volatile.Read(ref _foregroundLatencyGraceUntilTick) > _timerSystem.CurrentTick;
        }
    }

    private bool ShouldScheduleUrgent(FiberTask? task)
    {
        return task != null && IsForegroundTask(task) && (task.HasInteractiveBurstBudget || HasForegroundLatencyGrace);
    }

    private bool IsInteractiveDispatch(FiberTask task)
    {
        return task.HasInteractiveBurstBudget || (IsForegroundTask(task) && HasForegroundLatencyGrace);
    }

    private void ExtendForegroundLatencyGrace()
    {
        var currentTick = _timerSystem.CurrentTick;
        var candidate = currentTick + ForegroundLatencyGraceMs;
        var observed = Volatile.Read(ref _foregroundLatencyGraceUntilTick);
        while (observed < candidate)
        {
            var previous = Interlocked.CompareExchange(ref _foregroundLatencyGraceUntilTick, candidate, observed);
            if (previous == observed)
                return;
            observed = previous;
        }
    }

    internal void NoteInteractiveWake(FiberTask task)
    {
        AssertSchedulerThread();
        if (IsForegroundTask(task))
        {
            task.SeedInteractiveBurst(InteractiveBurstBudget);
            ExtendForegroundLatencyGrace();
        }
        else if (task.Policy == LinuxConstants.SCHED_OTHER && task.Status == FiberTaskStatus.Waiting)
        {
            // Input, poll and device completions may have no controlling TTY.
            // Limit non-terminal boosts to one short dispatch per wait.
            task.SeedInteractiveBurst(1);
        }
        if (task.IsReadyQueued && task.HasInteractiveBurstBudget) task.InteractiveSelection = true;
    }

    public void ScheduleLocal(FiberTask task)
    {
        AssertSchedulerThread();
        EnqueueTask(task);
    }

    internal void DeferFutexWaker(FiberTask task)
    {
        AssertSchedulerThread();
        Debug.Assert(_deferredFutexWaker == null);
        _deferredFutexWaker = task;
    }

    private void AdmitDeferredFutexWaker()
    {
        var task = _deferredFutexWaker;
        _deferredFutexWaker = null;
        // Do not resurrect a thread that stopped or retired while callbacks
        // were being processed.
        if (task is { Status: FiberTaskStatus.Ready })
            EnqueueTask(task);
    }

    public void ScheduleFromAnyThread(FiberTask task)
    {
        if (IsSchedulerThread)
        {
            EnqueueTask(task);
            return;
        }

        EnqueueWorkItem(SchedulerWorkItem.ResumeTask(task), ShouldScheduleUrgent(task));
    }

    public void Schedule(FiberTask task) => ScheduleFromAnyThread(task);

    private void EnqueueWorkItem(SchedulerWorkItem item, bool urgent = false)
    {
        if (urgent)
        {
#if FIBER_AARCH64_SMP || FIBER_I386_SMP
            if (!EnqueueUrgentGuestIngress(item)) return;
#else
            _urgentEvents.Writer.TryWrite(item);
#endif
        }
        else
            _events.Writer.TryWrite(item);
        EnqueueWake();
    }

    private void EnqueueContinuation(Action continuation, FiberTask? context, bool urgent = false)
    {
        EnqueueWorkItem(SchedulerWorkItem.IngressAction(continuation, context), urgent);
    }

    public void ScheduleLocal(Action continuation, FiberTask? context = null)
    {
        AssertSchedulerThread();
        EnqueueContinuation(continuation, context);
    }

    public void ScheduleFromAnyThread(Action continuation, FiberTask? context = null)
    {
        EnqueueWorkItem(SchedulerWorkItem.IngressAction(continuation, context));
    }

    internal void ScheduleLocal(Action continuation, FiberTask? context, bool urgent)
    {
        AssertSchedulerThread();
        EnqueueContinuation(continuation, context, urgent);
    }

    internal void ScheduleFromAnyThread(Action continuation, FiberTask? context, bool urgent)
    {
        EnqueueWorkItem(SchedulerWorkItem.IngressAction(continuation, context), urgent);
    }

    internal void RunIngress(Action action, FiberTask? context = null, bool urgent = false)
    {
        if (IsSchedulerThread)
        {
            if (context == null || !context.IsRetiring)
                action();
            return;
        }

        ScheduleFromAnyThread(action, context, urgent);
    }

    internal void CompleteAsyncSyscall(FiberTask task, long generation)
    {
        if (IsSchedulerThread && CurrentTask == task)
            task.CompletePendingSyscall(generation);
        else
            EnqueueWorkItem(SchedulerWorkItem.CompleteAsyncSyscall(task, generation));
    }

    public void Schedule(Action continuation, FiberTask? context = null)
    {
        if (IsSchedulerThread)
            ScheduleLocal(continuation, context);
        else
            ScheduleFromAnyThread(continuation, context);
    }

    internal void Schedule(Action continuation, FiberTask? context, bool urgent)
    {
        if (IsSchedulerThread)
            ScheduleLocal(continuation, context, urgent);
        else
            ScheduleFromAnyThread(continuation, context, urgent);
    }

    internal void Schedule(SchedulerWorkItem item)
    {
        // ResumeTask is just another way to request "make this task runnable". If we are already
        // on the scheduler thread, collapse that directly into EnqueueTask so the same stale-entry
        // rules apply regardless of where the wake originated.
        if (IsSchedulerThread && item.Kind == SchedulerWorkItemKind.ResumeTask && item.Task != null)
            EnqueueTask(item.Task);
        else
            EnqueueWorkItem(item);
    }

    internal void WakeTask(FiberTask task, FiberTask.WaitToken token, WakeReason reason, Action continuation, bool urgent = false)
    {
        if (IsSchedulerThread)
        {
            if (task.TrySetWaitReason(token, reason, false))
            {
                NoteInteractiveWake(task);
                ScheduleContinuation(continuation, task, urgent);
            }
            return;
        }

        ScheduleFromAnyThread(() =>
        {
            if (task.TrySetWaitReason(token, reason, false))
            {
                NoteInteractiveWake(task);
                ScheduleContinuation(continuation, task, urgent);
            }
        }, task, urgent || IsForegroundTask(task));
    }

    internal void ScheduleContinuation(Action continuation, FiberTask task, bool urgent = false)
    {
        if (task.IsRetiring)
            return;

        // Wait/awaiter continuations are scheduler-thread callbacks associated with a task
        // context, not guest instruction slices. Run them through the ingress FIFO so they
        // preserve event order without mutating the task's runnable-slice state machine.
        Schedule(continuation, task, urgent || ShouldScheduleUrgent(task));
    }

    internal void PostSynchronizationContext(SendOrPostCallback callback, object? state, FiberTask? context)
    {
        Schedule(SchedulerWorkItem.DispatchSyncContextPost(context, callback, state));
    }

    internal void SendSynchronizationContext(SendOrPostCallback callback, object? state, FiberTask? context)
    {
        if (IsSchedulerThread && CurrentTask == context)
        {
            callback(state);
            return;
        }

        using var request = new SyncContextSendRequest();
        Schedule(SchedulerWorkItem.DispatchSyncContextSend(context, callback, state, request));
        request.Wait();
        if (request.Thrown != null) throw request.Thrown;
    }

    internal FiberTask? CaptureCurrentTaskContext()
    {
        return CurrentTask;
    }

    // Completion observers are lifetime bookkeeping rather than guest-task
    // continuations. The scheduler-wide context remains deliverable even
    // when the observed guest task is retiring.
    internal SynchronizationContext AsyncSyscallCompletionContext => _synchronizationContext;

    private SynchronizationContext GetSynchronizationContextFor(FiberTask? task)
    {
        return task?.GetOrCreateSynchronizationContext() ?? _synchronizationContext;
    }

    public Timer ScheduleTimer(long delayMs, Action callback)
    {
        // Map the request onto the scheduler tick axis. Advance() fires the timers of tick T
        // when it moves the clock past T, so the tick that wakes at ceil(deadline) is one less.
        // This never fires before the requested delay and does not lose a whole millisecond.
        // Saturating tick arithmetic keeps far-future requests at the end of the axis
        // instead of wrapping into the current tick (which would fire immediately).
        var elapsedMs = _sw.Elapsed.TotalMilliseconds;
        var elapsedCeil = (long)Math.Ceiling(elapsedMs);
        var targetTick = TickMath.SaturatingAddTick(_timerTickOffset, TickMath.SaturatingAddTick(elapsedCeil, delayMs));
        if (targetTick > long.MinValue) targetTick -= 1;
        // Keep the wheel's own tick axis authoritative too: a test or a caller may advance
        // the timer wheel ahead of wall time, and the delay must still be honoured there.
        var wheelTick = TickMath.SaturatingAddTick(_timerSystem.CurrentTick, delayMs);
        if (targetTick < wheelTick) targetTick = wheelTick;
        // A timer placed in the tick that Advance() is currently firing would sit in an
        // already-drained slot and only fire on the next wheel wrap (256 ticks later).
        var earliestTick = TickMath.SaturatingAddTick(_timerSystem.CurrentTick, 1);
        if (targetTick < earliestTick) targetTick = earliestTick;

        Logger.LogTraceDeferred(
            "[Scheduler] ScheduleTimer delayMs={DelayMs} currentTick={CurrentTick} elapsedMs={ElapsedMs} targetTick={TargetTick}",
            $"{delayMs}{_timerSystem.CurrentTick}{elapsedMs}{targetTick}");
        var timer = _timerSystem.ScheduleAbsolute(targetTick, callback);
        // If this timer is the new earliest one, or if we were sleeping, we should wake up
        // to re-evaluate our wait time.
        EnqueueWake();
        return timer;
    }

    public static TimerAwaiter Sleep(long ticks, KernelScheduler scheduler)
    {
        return new TimerAwaiter(ticks, scheduler);
    }

    [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static extern uint TimeBeginPeriod(uint uMilliseconds);

    [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    private static extern uint TimeEndPeriod(uint uMilliseconds);

    public void Run(long maxTicks = -1) => Run(maxTicks, OperatingSystem.IsBrowser());

    internal void Run(long maxTicks, bool pollBrowserHost)
    {
        // Preserve the established owner-thread synchronous nested runs.
        Interlocked.Increment(ref _synchronousRunDepth);
        try
        {
            RunLoop(maxTicks, pollBrowserHost);
        }
        finally
        {
            Interlocked.Decrement(ref _synchronousRunDepth);
        }
    }

#if PODISH_BROWSER_SYNC
    internal bool OwnsBrowserHostOperations => _synchronousBrowserHostRun;
#else
    internal bool OwnsBrowserHostOperations => false;
#endif
    internal void BeginCooperativeHostOperation()
    {
        AssertSchedulerThread();
        if (!OwnsBrowserHostOperations)
            throw new InvalidOperationException("No active owned browser host run.");
        Interlocked.Increment(ref _cooperativeHostOperations);
    }

    internal void EndCooperativeHostOperation()
    {
        AssertSchedulerThread();
        if (Interlocked.Decrement(ref _cooperativeHostOperations) < 0)
        {
            Interlocked.Increment(ref _cooperativeHostOperations);
            throw new InvalidOperationException("Unbalanced host operation.");
        }
    }

    private enum SliceResult { Completed, Yield, JitReceipt }

    private SliceResult RunLoop(long maxTicks, bool pollBrowserHost, int sliceMs = 0)
    {
        BindOwnerThreadIfNeeded();
        var previousSyncContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(_synchronizationContext);
        bool sliced = sliceMs > 0;
        bool resuming = false;
#if PODISH_BROWSER_SYNC
        resuming = sliced && _browserSliceStarted;
        if (sliced) _browserSliceStarted = true;
#endif
        if (!resuming)
        {
            var elapsedNow = _sw.ElapsedMilliseconds;
            var mappedNow = TickMath.SaturatingAddTick(_timerTickOffset, elapsedNow);
            if (_timerSystem.CurrentTick > mappedNow)
                _timerTickOffset = _timerSystem.CurrentTick - elapsedNow;
            Logger.LogInformation("KernelScheduler started.");
        }
        var startTick = _timerTickOffset;
        var deadline = sliced ? _sw.Elapsed.TotalMilliseconds + sliceMs : 0;
        var result = SliceResult.Completed;
        var exitReason = "running=false";
#if PODISH_BOOT_PROFILE
#if PODISH_BROWSER_SYNC
        var bootProfile = sliced ? (_browserBootProfile ??= new BootProfile()) : new BootProfile();
#else
        var bootProfile = new BootProfile();
#endif
#endif
        var winTimerActive = false;
        if (OperatingSystem.IsWindows())
        {
            try
            {
                TimeBeginPeriod(1);
                winTimerActive = true;
            }
            catch
            {
            }
        }

#if FIBER_AARCH64_SMP || FIBER_I386_SMP
#if PODISH_BROWSER_SYNC
        GuestVirtualCpus? virtualCpus = sliced ? _browserVirtualCpus : null;
#else
        GuestVirtualCpus? virtualCpus = null;
#endif
#endif
        try
        {
            while (Running || (OwnsBrowserHostOperations && _cooperativeHostOperations != 0))
            {
                _isInsideRunLoop = true;
                var elapsed = sliced ? _sw.Elapsed.TotalMilliseconds : 0;
                if (sliced && elapsed >= deadline)
                    return result = SliceResult.Yield;
#if PODISH_BROWSER_SYNC && FIBER_GUEST_AARCH64
                if (sliced && Running && AArch64Native.PollWasmJit() != 0)
                    return result = SliceResult.JitReceipt;
#endif
#if PODISH_BOOT_PROFILE
                bootProfile.ReportIfDue(this);
#endif

                // Advance timer to current physical time (in ms)
#if PODISH_BROWSER_SYNC
                bool hostWake = false;
#endif
                if (!OwnsBrowserHostOperations || Running)
                {
                    var nowMs = TickMath.SaturatingAddTick(startTick,
                        sliced ? (long)elapsed : _sw.ElapsedMilliseconds);
                    _timerSystem.Advance(nowMs);
                    // Browser SAB ingress must also make progress while guest tasks remain runnable.
                    if (pollBrowserHost && (!OwnsBrowserHostOperations || Running))
#if PODISH_BROWSER_SYNC
                        hostWake = BrowserSchedulerHostBridge.PollPendingInterrupts(_synchronousBrowserHostRun && HasSynchronousHostReplies);
#else
                        BrowserSchedulerHostBridge.PollPendingInterrupts();
#endif
                }
#if PODISH_BROWSER_SYNC
                if (_synchronousBrowserHostRun && HasSynchronousHostReplies &&
                    (hostWake || !Running || _sw.ElapsedMilliseconds >= _nextSynchronousHostPoll))
                    PollSynchronousHostReplies();
#endif

                if (maxTicks > 0 && CurrentTick >= maxTicks)
                {
                    Logger.LogWarning("KernelScheduler reached max ticks limit. Stopping.");
                    exitReason = "max-ticks";
                    if (!OwnsBrowserHostOperations || _cooperativeHostOperations == 0) break;
                    // An opted-in host operation owns resources until actual
                    // completion. Do not dispatch new guest work after stop.
                    Running = false;
                    maxTicks = -1;
                }

                if (!Running && OwnsBrowserHostOperations)
                {
                    // Drain scheduler-owned completion callbacks, but never
                    // dispatch another guest instruction after a stop.
                    DrainEventsWithBudget(int.MaxValue);
                    if (_cooperativeHostOperations == 0) break;
                    _isInsideRunLoop = false;
#if PODISH_BROWSER_SYNC
                    if (!HasPendingHostCallbackWork)
                    {
                        var waitMs = _synchronousHostWaitMs;
                        if (sliced)
                        {
                            var remaining = deadline - _sw.Elapsed.TotalMilliseconds;
                            if (remaining <= 0) return result = SliceResult.Yield;
                            waitMs = Math.Min(waitMs, (int)Math.Ceiling(remaining));
                        }
                        BrowserSchedulerHostBridge.WaitForEvent(waitMs, "host-drain");
                    }
#endif
                    continue;
                }

                // 0. Process Continuations (High Priority)
                var hadRunnableTasks = _runQueue.Count > 0 ||
                                       _deferredFutexWaker != null;
                var drainedEvents = DrainEventsWithBudget(hadRunnableTasks ? RunQueueDrainEventBudget : int.MaxValue);
                // An ingress callback may request a stop at this exact boundary.
                if (!Running && !(OwnsBrowserHostOperations && _cooperativeHostOperations != 0))
                    continue;
                // A successful futex wake posts completion callbacks before
                // the unlocker's slice ends. Admit that unlocker only after
                // the normal bounded callback drain: completed waiters get
                // normal ready-queue admission ahead of it, not a priority
                // boost or a synthetic wake.
                AdmitDeferredFutexWaker();
                RunCheckpointRequests();
#if PODISH_BROWSER_SYNC
                if (sliced && _browserCheckpointPaused) return result = SliceResult.Yield;
#endif
                if (!Running) continue;

                // 1. Process Timers & Wait
                if (_runQueue.Count == 0 && !drainedEvents)
                {
                    // Check scheduler state - this will detect actual bugs
                    ValidateSchedulerState();

                    var (anyAlive, anyWaiting) = GetTaskLiveness();
                    if (!anyAlive && _cooperativeHostOperations == 0)
                    {
                        Logger.LogInformation("No active tasks. Exiting loop.");
                        Running = false;
                        exitReason = "no-active-tasks";
                        break;
                    }

                    // Calculate wait time
                    var nextTick = _timerSystem.GetNextIdleExpiration();
                    var elapsedMs = _sw.Elapsed.TotalMilliseconds;
                    var remainingSliceMs = deadline - elapsedMs;
                    if (sliced && remainingSliceMs <= 0)
                        return result = SliceResult.Yield;
                    var infiniteWait = !nextTick.HasValue && (anyWaiting || _cooperativeHostOperations != 0);
                    var waitTimeMs = 0.5;
                    if (nextTick.HasValue)
                    {
                        // Advance processes the timer while moving past its tick.
                        waitTimeMs = nextTick.Value - (double)_timerTickOffset + 1 - elapsedMs;
                        if (waitTimeMs <= 0)
                            waitTimeMs = Math.Max(0.05, Math.Floor(elapsedMs) + 1 - elapsedMs);
                    }
                    if (maxTicks > 0)
                    {
                        var remainingLimitMs = Math.Max(0, maxTicks - (double)_timerTickOffset - elapsedMs);
                        if (infiniteWait || remainingLimitMs < waitTimeMs)
                        {
                            infiniteWait = false;
                            waitTimeMs = remainingLimitMs;
                        }
                    }

                    _isInsideRunLoop = false;
#if PODISH_BOOT_PROFILE
                    var waitStart = Stopwatch.GetTimestamp();
#endif
#if PODISH_BROWSER_SYNC
                    if (_synchronousBrowserHostRun && HasSynchronousHostReplies)
                    {
                        waitTimeMs = infiniteWait ? _synchronousHostWaitMs : Math.Min(waitTimeMs, _synchronousHostWaitMs);
                        infiniteWait = false;
                    }
#endif
                    if (sliced)
                    {
                        waitTimeMs = infiniteWait ? remainingSliceMs : Math.Min(waitTimeMs, remainingSliceMs);
                        infiniteWait = false;
                    }
                    WaitForEvent(waitTimeMs, infiniteWait);
#if PODISH_BROWSER_SYNC
                    if (_synchronousBrowserHostRun && HasSynchronousHostReplies)
                        _nextSynchronousHostPoll = 0; // idle wait may have consumed the IRQ
#endif
#if PODISH_BOOT_PROFILE
                    bootProfile.RecordIdle(waitStart);
#endif
                    continue;
                }

                // 2. Run Task
                if (TryDequeueInternal(out var task, out var foregroundDispatch) && task != null)
                {
                    // Stale queue entry: task may have transitioned to Waiting/Terminated
                    // after it was enqueued (e.g., async syscall path). Skip safely.
                    if (task.Status != FiberTaskStatus.Ready)
                        continue;

                    ReclaimGlobalCodeCacheIfNeeded(task);

#if FIBER_AARCH64_SMP
                    if (AArch64VirtualCpuCount > 1 && task.CPU.IsAArch64 && HasQueuedAArch64Task())
                    {
                        virtualCpus ??= new GuestVirtualCpus(this, AArch64VirtualCpuCount);
#if PODISH_BROWSER_SYNC && PODISH_BOOT_PROFILE
                        var roundStart = Stopwatch.GetTimestamp();
#endif
                        RunAArch64GuestRound(virtualCpus, task, foregroundDispatch, sliced, maxTicks, deadline);
#if PODISH_BROWSER_SYNC && PODISH_BOOT_PROFILE
                        bootProfile.RecordRound(roundStart);
#endif
                        continue;
                    }
#endif
                    var interactiveDispatch = foregroundDispatch || IsInteractiveDispatch(task);
#if FIBER_I386_SMP
                    if (I386VirtualCpuCount > 1 && _runQueue.Count != 0 &&
                        CanSelectI386CohortTask(task))
                    {
                        virtualCpus ??= new GuestVirtualCpus(this, I386VirtualCpuCount);
                        if (TryRunI386Cohort(virtualCpus, task, foregroundDispatch)) continue;
                    }
#endif
#if FIBER_AARCH64_SMP && FIBER_GUEST_I386 && !FIBER_I386_SMP && !PODISH_BROWSER_SYNC
                    if (AArch64VirtualCpuCount > 1 && !task.CPU.IsAArch64 && HasMixedArmCandidate())
                    {
                        virtualCpus ??= new GuestVirtualCpus(this, AArch64VirtualCpuCount);
                        if (TryRunMixedGuestRound(virtualCpus, task, interactiveDispatch)) continue;
                    }
#endif
                    if (!task.TryClaimReady()) continue;
                    if (interactiveDispatch)
                        task.ConsumeInteractiveBurstDispatch();

                    // Execute a slice
                    // We advance time based on how much work the task did
                    var previous = SynchronizationContext.Current;
                    var previousTask = CurrentTask;
                    CurrentTask = task;
                    var process = task.Process;
                    process.RunningTask = task;
                    SynchronizationContext.SetSynchronizationContext(GetSynchronizationContextFor(task));
                    try
                    {
                        var instructionLimit = interactiveDispatch || task.IsRealtime
                            ? InteractiveInstructionLimit
                            : HasForegroundLatencyGrace
                                ? LatencySensitiveInstructionLimit
                                : OperatingSystem.IsBrowser() && task.CPU.IsAArch64
                                    ? BrowserAArch64InstructionLimit
                                    : DefaultInstructionLimit;
#if PODISH_BOOT_PROFILE
                        var sliceStart = Stopwatch.GetTimestamp();
                        var readySince = task.BootProfileReadySince;
#endif
                        task.RunSlice(instructionLimit);
#if PODISH_BOOT_PROFILE
                        bootProfile.RecordSlice(task, sliceStart, readySince);
#endif
                    }
                    finally
                    {
                        if (ReferenceEquals(process.RunningTask, task))
                            process.RunningTask = null;
                        SynchronizationContext.SetSynchronizationContext(previous);
                        CurrentTask = previousTask;
                    }

                    CheckProcessCpuAccounting(task.Process);

                    // Time accounting (simplified)
                    // _timerSystem.Advance(1); // Removed: Time is driven by _sw.ElapsedMilliseconds
                }
                else if (TryFindReadyTask(out var readyTaskAfterDequeueMiss))
                {
                    EnqueueTask(readyTaskAfterDequeueMiss!);
                }
            }
        }
        catch (Exception ex)
        {
            exitReason = $"exception:{ex.GetType().Name}";
            Logger.LogError(ex, "KernelScheduler crashed.");
            throw;
        }
        finally
        {
            if (result == SliceResult.Completed) AdmitDeferredFutexWaker();
#if FIBER_AARCH64_SMP || FIBER_I386_SMP
#if PODISH_BROWSER_SYNC
            if (sliced) _browserVirtualCpus = virtualCpus;
            else
#endif
            {
                virtualCpus?.Dispose();
#if PODISH_BROWSER_SYNC && FIBER_AARCH64_SMP
                BrowserServices?.Report();
#endif
                ReleaseGuestRoundStop();
            }
#endif
            if (winTimerActive)
            {
                try
                {
                    TimeEndPeriod(1);
                }
                catch
                {
                }
            }

            SynchronizationContext.SetSynchronizationContext(previousSyncContext);
            if (sliced) _isInsideRunLoop = false;
            if (result == SliceResult.Completed)
                Logger.LogInformationDeferred("KernelScheduler stopped. reason={Reason} running={Running} tick={Tick}", $"{exitReason}{Running}{CurrentTick}");
        }
        return result;
    }

    private void CheckProcessCpuAccounting(Process process)
    {
        if (!process.NeedsCpuTimeAccounting)
            return;

        // Refreshing at most once per real millisecond keeps the rlimit (seconds) and the
        // CPU itimers (milliseconds) accurate while avoiding one O(threads) walk per slice
        // per running thread.
        var nowMs = _sw.ElapsedMilliseconds;
        if (process.CpuAccountingSnapshotMs != nowMs)
        {
            process.CpuAccountingSnapshot = process.GetSelfCpuTimeSnapshot();
            process.CpuAccountingSnapshotMs = nowMs;
        }

        var snapshot = process.CpuAccountingSnapshot;
        EnforceCpuTimeLimit(process, snapshot);
        Fiberish.Syscalls.SyscallManager.CheckCpuItimers(process, this, snapshot);
    }

    private void EnforceCpuTimeLimit(Process process, CpuTimeSnapshot snap)
    {
        if (process.State is ProcessState.Zombie or ProcessState.Dead)
            return;

        if (!process.TryGetResourceLimit(LinuxConstants.RLIMIT_CPU, out var cpuLimit))
            return;

        if (cpuLimit.Soft == LinuxConstants.RLIM64_INFINITY && cpuLimit.Hard == LinuxConstants.RLIM64_INFINITY)
            return;

        var cpuSec = (snap.UserNs + snap.SystemNs) / 1_000_000_000L;

        if (cpuLimit.Hard != LinuxConstants.RLIM64_INFINITY && (ulong)cpuSec >= cpuLimit.Hard)
        {
            SignalProcess(process.TGID, (int)Signal.SIGKILL);
            return;
        }

        if (cpuLimit.Soft != LinuxConstants.RLIM64_INFINITY && (ulong)cpuSec >= cpuLimit.Soft)
        {
            if (cpuSec > process.LastCpuSoftWarningSec)
            {
                process.LastCpuSoftWarningSec = cpuSec;
                SignalProcess(process.TGID, (int)Signal.SIGXCPU);
            }
        }
    }

    private bool DrainEventsWithBudget(int maxItems)
    {
#if FIBER_AARCH64_SMP || FIBER_I386_SMP
        var drained = DrainEventChannelWithBudget(_urgentEvents, RunQueueDrainEventBudget);
        // A burst of urgent ingress can itself make tasks runnable before we
        // drain ordinary work. Give those tasks a slice even if producers refill.
        if (maxItems > RunQueueDrainEventBudget && _runQueue.Count > 0)
            maxItems = RunQueueDrainEventBudget;
#else
        var drained = DrainEventChannelWithBudget(_urgentEvents, int.MaxValue);
#endif
        return DrainEventChannelWithBudget(_events, maxItems) | drained;
    }

    private bool DrainEventChannelWithBudget(Channel<SchedulerWorkItem> channel, int maxItems)
    {
        var drained = false;
        var drainedCount = 0;
        while (drainedCount < maxItems && channel.Reader.TryRead(out var item))
        {
            drained = true;
            drainedCount++;
            ExecuteEvent(item);
        }

        return drained;
    }

    private bool DrainEvents()
    {
        return DrainEventChannelWithBudget(_urgentEvents, int.MaxValue) |
               DrainEventChannelWithBudget(_events, int.MaxValue);
    }

    private bool TryFindReadyTask(out FiberTask? readyTask)
    {
        foreach (var task in _tasks.Values)
            if (task.Status == FiberTaskStatus.Ready)
            {
                readyTask = task;
                return true;
            }

        readyTask = null;
        return false;
    }

    private void WaitForEvent(double timeoutMs, bool infinite)
    {
        if (_disposed || !Running)
            return;

        if (OperatingSystem.IsBrowser() && BrowserSchedulerHostBridge.IsConfigured)
        {
            BrowserSchedulerHostBridge.WaitForEvent(infinite ? -1 : (int)Math.Clamp(Math.Ceiling(timeoutMs), 1, int.MaxValue), "scheduler-idle");
            return;
        }

        // Pair waiter publication with external stops and work publication.
        // A waker sees the waiter or the checks below see its request.
        Interlocked.Exchange(ref _waitingForWake, 1);
        try
        {
            if (!Running || HasPendingWakeWork())
                return;

            _preciseWait.Wait(_wakeSignal, timeoutMs, infinite);
        }
        finally
        {
            Volatile.Write(ref _waitingForWake, 0);
        }
    }

    private bool HasPendingWakeWork()
    {
        return _runQueue.Count > 0 || _deferredFutexWaker != null ||
               _events.Reader.TryPeek(out _) || _urgentEvents.Reader.TryPeek(out _);
    }

    private void ExecuteEvent(SchedulerWorkItem item)
    {
        var oldTask = CurrentTask;
        CurrentTask = item.Context;
        var previousSyncContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(GetSynchronizationContextFor(item.Context));
        try
        {
            switch (item.Kind)
            {
                case SchedulerWorkItemKind.ResumeTask:
                    if (item.Task != null && !item.Task.IsRetiring) EnqueueTask(item.Task);
                    break;
                case SchedulerWorkItemKind.IngressAction:
                    if (item.Context == null || !item.Context.IsRetiring)
                        item.Action?.Invoke();
                    break;
                case SchedulerWorkItemKind.WakeScheduler:
                    _wakePending = 0;
                    break;
                case SchedulerWorkItemKind.DispatchSyncContextPost:
                    if (item.Context == null || !item.Context.IsRetiring)
                        item.Callback?.Invoke(item.State);
                    break;
                case SchedulerWorkItemKind.DispatchSyncContextSend:
                    try
                    {
                        if (item.Context == null || !item.Context.IsRetiring)
                            item.Callback?.Invoke(item.State);
                    }
                    catch (Exception ex)
                    {
                        if (item.SendRequest != null) item.SendRequest.Thrown = ex;
                    }
                    finally
                    {
                        item.SendRequest?.SetCompleted();
                    }

                    break;
                case SchedulerWorkItemKind.CompleteAsyncSyscall:
                    item.Task?.CompletePendingSyscall(item.AsyncSyscallGeneration);
                    break;
                case SchedulerWorkItemKind.FinalizeTaskRetirement:
                    item.Task?.TryFinalizeTaskRetirement();
                    break;
                default:
                    throw new InvalidOperationException($"Unsupported work item kind {item.Kind}.");
            }
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Error in async continuation");
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previousSyncContext);
            CurrentTask = oldTask;
        }
    }

    private void EnqueueWake()
    {
        if (_disposed)
            return;

        // Publish pending work before reading the waiter flag: a waiter that already peeked
        // past this item must observe the flag and be roused by the OS signal below.
        if (Interlocked.Exchange(ref _wakePending, 1) == 0)
            _events.Writer.TryWrite(SchedulerWorkItem.WakeScheduler());

        SignalIdleOwner();
    }

    private void SignalIdleOwner()
    {
        if (_disposed) return;
        if (OperatingSystem.IsBrowser() && BrowserSchedulerHostBridge.IsConfigured)
            BrowserSchedulerHostBridge.SignalSchedulerWake();

        // Only enter the kernel when a waiter is actually blocked. The waiter rechecks
        // its stop state and work queues after publishing _waitingForWake.
        if (Volatile.Read(ref _waitingForWake) != 0)
        {
            Interlocked.Increment(ref _wakeSetCount);
            try
            {
                _wakeSignal.Set();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private (bool anyAlive, bool anyWaiting) GetTaskLiveness()
    {
        var anyWaiting = false;
        var anyAlive = false;
        foreach (var t in _tasks.Values)
            if (t.Status != FiberTaskStatus.Terminated && t.Status != FiberTaskStatus.Zombie)
            {
                anyAlive = true;
                if (t.Status == FiberTaskStatus.Waiting) anyWaiting = true;
            }

        return (anyAlive, anyWaiting);
    }

    public void Panic(string reason)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"KERNEL PANIC: {reason}");
        sb.AppendLine($"CurrentTick: {CurrentTick}");
        sb.AppendLine($"RunQueue: {_runQueue.Count}");

        sb.AppendLine("Tasks:");
        foreach (var t in _tasks.Values)
            sb.AppendLine(
                $"  TID={t.TID} PID={t.PID} Status={t.Status} Exited={t.Exited} ExitStatus={t.ExitStatus}");

        var msg = sb.ToString();
        Logger.LogCritical(msg);
        Console.Error.WriteLine(msg); // Ensure we see it in test output
        throw new KernelPanicException(msg);
    }

    /// <summary>
    ///     Validate scheduler state and detect scheduler bugs vs normal I/O waits.
    ///     This simplified version distinguishes between:
    ///     - Scheduler Bug: Task is Ready/Running but not being executed
    ///     - Normal I/O Wait: Task is Waiting (for external input like terminal, network, timer)
    /// </summary>
    private void ValidateSchedulerState()
    {
        foreach (var task in _tasks.Values)
            switch (task.Status)
            {
                case FiberTaskStatus.Ready:
                    // Ready task should be in RunQueue
                    // Note: We can't easily check if task is in queue without iterating
                    // For now, if we reach here with RunQueue empty and Ready tasks, it's a bug
                    Panic($"Scheduler Bug: Task TID={task.TID} PID={task.PID} is Ready but RunQueue is empty. " +
                          $"Task should be scheduled for execution.");
                    break;

                case FiberTaskStatus.Running:
                    // Running task should be the current task
                    if (CurrentTask != task)
                        Panic($"Scheduler Bug: Task TID={task.TID} PID={task.PID} is Running but not Current. " +
                              $"CurrentTask is {(CurrentTask != null ? $"TID={CurrentTask.TID}" : "null")}");
                    break;

                case FiberTaskStatus.Waiting:
                    // Waiting is normal - task is waiting for I/O (terminal, timer, futex, etc.)
                    // This is NOT a scheduler bug, just normal blocking
                    // Logger.LogDebug("Task TID={TID} is Waiting (normal I/O block)", task.TID);
                    break;

                case FiberTaskStatus.Zombie:
                case FiberTaskStatus.Terminated:
                    // These are fine, just need cleanup
                    break;
            }
    }

    private bool TryDequeueInternal(out FiberTask? task, out bool foregroundDispatch)
    {
        OrderReadyTasks();
        return TakeReadyTask(out task, out foregroundDispatch);
    }

    private bool TakeReadyTask(out FiberTask? task, out bool foregroundDispatch)
    {
        foregroundDispatch = false;
        if (!_runQueue.TryDequeue(out task)) return false;
        // Popping the Rust token leaves task status untouched. Callers
        // check for a stale wait or exit before running the task.
        foregroundDispatch = task.InteractiveSelection;
        return true;
    }

    private bool TryDequeue(out FiberTask? task)
    {
        return TryDequeueInternal(out task, out _);
    }

    [Conditional("DEBUG")]
    private static void AssertReadyQueueInvariant(FiberTask task, string site)
    {
        Debug.Assert(task.IsReadyQueued, $"[{site}] queued task must set IsReadyQueued.");
        Debug.Assert(task.Status == FiberTaskStatus.Ready,
            $"[{site}] queued task must be Ready after enqueue. actual={task.Status}");
    }

    public void SignalProcessGroup(int pgid, int signal)
    {
        if (IsSchedulerThread)
            _ = SignalProcessGroupWithCount(pgid, signal);
        else
            SignalProcessGroupFromAnyThread(pgid, signal);
    }

    public void SignalProcessGroupFromAnyThread(int pgid, int signal)
    {
        // Capture group members and their process epochs at post time. A
        // delayed ingress must not retarget a recycled process that later joins
        // the same PGID.
        var targets = new List<(Process Process, ulong Epoch)>();
        foreach (var (_, process) in _processes.Snapshot())
            if (process.PGID == pgid && process.LifecycleEpoch != 0)
                targets.Add((process, process.LifecycleEpoch));
        if (targets.Count == 0) return;

        RunSignalIngress(() =>
        {
            foreach (var (process, epoch) in targets)
            {
                if (!_exit.GroupValid(process.TGID, epoch) ||
                    process.LifecycleEpoch != epoch ||
                    !_processes.TryGetValue(process.TGID, out var live) ||
                    !ReferenceEquals(live, process))
                    continue;
                _ = PostProcessSignalInfo(process, new SigInfo { Signo = signal, Code = 0 });
            }
        }, signal);
    }

    // Host controllers may post before the scheduler thread is bound. Keep
    // signal application on the owner even during the startup window. The
    // captured epoch rejects a queued signal after its task or process exits
    // and its TID/TGID is reused.
    public void QueueProcessSignal(int pid, int signal)
    {
        var epoch = _exit.GroupEpoch(pid);
        if (epoch == 0) return;
        EnqueueContinuation(() =>
        {
            if (!_exit.GroupValid(pid, epoch) ||
                !_processes.TryGetValue(pid, out var process) || process.LifecycleEpoch != epoch)
                return;
            _ = SignalProcess(pid, signal);
        }, null, IsUrgentHostSignal(signal));
    }

    public void QueueTaskSignal(FiberTask task, int signal)
    {
        var epoch = task.LifecycleEpoch;
        if (epoch == 0) return;
        EnqueueContinuation(() =>
        {
            if (task.Exited || task.IsRetiring || !_exit.TaskValid(task.TID, epoch)) return;
            task.PostSignal(signal);
        }, task, IsUrgentHostSignal(signal));
    }

    public int SignalProcessGroupWithCount(int pgid, int signal)
    {
        AssertSchedulerThread();
        var count = 0;
        foreach (var p in _processes.Values)
            if (p.PGID == pgid)
                if (PostProcessSignalInfo(p, new SigInfo { Signo = signal, Code = 0 }))
                    count++;

        return count;
    }

    public bool SignalProcess(int pid, int signal)
    {
        AssertSchedulerThread();
        if (!_processes.TryGetValue(pid, out var proc)) return false;
        if (!ValidateProcessLifecycle(proc)) return false;

        if (EngineInitReaperEnabled && pid == InitPid && SelectSignalWakeTarget(proc, signal) == null)
            return ForwardSignalFromEngineInit(signal) > 0;

        if (PostProcessSignalInfo(proc, new SigInfo { Signo = signal, Code = 0 }))
            return true;

        // Engine-managed init has no FiberTask. In --init mode, forward init's signals
        // to its direct children so kill(1, sig) semantics remain usable.
        if (EngineInitReaperEnabled && pid == InitPid) return ForwardSignalFromEngineInit(signal) > 0;

        return false;
    }

    public bool SignalProcessInfo(int pid, int signal, SigInfo info)
    {
        AssertSchedulerThread();
        if (!_processes.TryGetValue(pid, out var proc)) return false;
        if (!ValidateProcessLifecycle(proc)) return false;

        if (EngineInitReaperEnabled && pid == InitPid && SelectSignalWakeTarget(proc, signal) == null)
            return ForwardSignalFromEngineInit(signal) > 0;

        if (PostProcessSignalInfo(proc, info))
            return true;

        if (EngineInitReaperEnabled && pid == InitPid) return ForwardSignalFromEngineInit(signal) > 0;

        return false;
    }

    internal bool PostProcessSignalInfo(Process process, SigInfo info)
    {
        var signal = info.Signo;
        if (signal < 1 || signal > 64) return false;
        if (!ValidateProcessLifecycle(process) ||
            process.State is ProcessState.Zombie or ProcessState.Dead)
            return false;

        if (signal != (int)Signal.SIGKILL && signal != (int)Signal.SIGSTOP)
        {
            var ignored = NativeSignalRules.IsIgnored(process, signal);

            // A blocked ignored signal remains waitable through sigwaitinfo.
            if (ignored && !process.Threads.Any(t => t.Ptrace != null || t.IsSignalMasked(signal)))
                return true;
        }

        if (!process.EnqueueProcessSignal(info)) return false;

        var target = SelectSignalWakeTarget(process, signal);
        if (target == null) return true;

        target.NotifyPendingSignal(signal);
        return true;
    }

    private FiberTask? SelectSignalWakeTarget(Process process, int signal)
    {
        var count = 0;
        foreach (var task in process.Threads)
        {
            if (task.Status == FiberTaskStatus.Terminated || task.Exited ||
                !ValidateTaskLifecycle(task))
                continue;
            if (_signalTargets.Length == count)
            {
                var size = Math.Max(8, count * 2);
                Array.Resize(ref _signalTargets, size);
            }
            var unmaskable = signal is (int)Signal.SIGKILL or (int)Signal.SIGSTOP;
            var valid = signal is >= 1 and <= 64;
            var blocked = valid && !unmaskable &&
                          (task.SignalMask & (1UL << (signal - 1))) != 0;
            _signalTargets[count] = new NativeSignalTarget
            {
                Tid = task.TID,
                Leader = task.TID == process.TGID ? 1 : 0,
                Prefers = task.PrefersSignalWake(signal) ? 1 : 0,
                Ignored = task.IsSignalIgnored(signal) ? 1 : 0,
                Blocked = blocked ? 1 : 0,
            };
            count++;
        }
        if (count == 0) return null;
        int index;
        unsafe
        {
            fixed (NativeSignalTarget* candidates = _signalTargets)
                index = NativeSignalRules.SelectTarget(candidates, count);
        }
        if (index < 0 || index >= count) return null;
        var tid = _signalTargets[index].Tid;
        var selected = GetTask(tid);
        if (selected == null || !ReferenceEquals(selected.Process, process) ||
            selected.TID != tid || selected.Exited ||
            selected.Status == FiberTaskStatus.Terminated || !ValidateTaskLifecycle(selected))
            return null;
        return selected;
    }

    public int SignalAllProcesses(int signal, int? excludePid = null, bool skipInit = true)
    {
        AssertSchedulerThread();
        List<int> pids = [];
        foreach (var p in _processes.Values)
        {
            if (excludePid.HasValue && p.TGID == excludePid.Value) continue;
            if (skipInit && p.TGID == 1) continue;
            pids.Add(p.TGID);
        }

        var count = 0;
        foreach (var pid in pids)
            if (SignalProcess(pid, signal))
                count++;

        return count;
    }

    private int ForwardSignalFromEngineInit(int signal)
    {
        AssertSchedulerThread();
        if (!_processes.TryGetValue(InitPid, out var initProc)) return 0;

        var childPids = new List<int>(initProc.Children);

        var count = 0;
        foreach (var childPid in childPids)
        {
            var child = GetProcess(childPid);
            if (child == null) continue;
            if (child.State is ProcessState.Zombie or ProcessState.Dead) continue;
            if (SignalProcess(childPid, signal)) count++;
        }

        return count;
    }

    public void SignalTaskFromAnyThread(int tid, int signal)
    {
        var epoch = _exit.TaskEpoch(tid);
        if (epoch == 0) return;
        RunSignalIngress(() =>
        {
            if (!_exit.TaskValid(tid, epoch)) return;
            var task = GetTask(tid);
            if (task == null || task.LifecycleEpoch != epoch || task.Exited || task.IsRetiring) return;
            task.PostSignal(signal);
        }, signal);
    }

    public void SignalTaskFromAnyThread(FiberTask task, int signal)
    {
        var epoch = task.LifecycleEpoch;
        if (epoch == 0) return;
        RunSignalIngress(() =>
        {
            if (!_exit.TaskValid(task.TID, epoch) || task.Exited) return;
            task.PostSignal(signal);
        }, signal, task);
    }

    internal void PostSignalInfoFromAnyThread(FiberTask task, SigInfo info)
    {
        var epoch = task.LifecycleEpoch;
        if (epoch == 0) return;
        RunSignalIngress(() =>
        {
            if (!_exit.TaskValid(task.TID, epoch) || task.Exited) return;
            task.PostSignalInfoCore(info);
        }, info.Signo, task);
    }

    private void RunSignalIngress(Action action, int signal, FiberTask? context = null)
    {
        if (OwnerThreadId != 0 && IsSchedulerThread)
        {
            if (context == null || !context.IsRetiring)
                action();
            return;
        }
        ScheduleFromAnyThread(action, context, IsUrgentHostSignal(signal));
    }

    private static bool IsUrgentHostSignal(int signal)
    {
#if FIBER_AARCH64_SMP || FIBER_I386_SMP
        return signal is >= 1 and <= 64;
#else
        return false;
#endif
    }

    public bool ProcessGroupExists(int pgid)
    {
        AssertSchedulerThread();
        foreach (var p in _processes.Values)
            if (p.PGID == pgid)
                return true;

        return false;
    }

    public readonly struct TimerAwaiter(long ticks, KernelScheduler scheduler) : INotifyCompletion
    {
        public void OnCompleted(Action continuation)
        {
            scheduler.ScheduleTimer(ticks, continuation);
        }
    }

    public class KernelPanicException : Exception
    {
        public KernelPanicException(string message) : base(message)
        {
        }
    }
}
