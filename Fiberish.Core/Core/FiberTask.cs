using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Fiberish.Auth.Cred;
using Fiberish.Auth.Permission;
using Fiberish.Core.Utils;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.Syscalls;
using Fiberish.VFS;
using Fiberish.X86.Native;
using Microsoft.Extensions.Logging;

namespace Fiberish.Core;

public enum FiberTaskStatus
{
    Ready,
    Running,
    Waiting,
    Zombie,
    Terminated
}

public enum AwaitResult
{
    Completed,
    Interrupted,
    TimedOut
}

public enum TaskExecutionMode
{
    RunningGuest,
    HostService,
    WaitingAsyncSyscall,
    WaitingFilePage,
    WaitingContinuation,
    Stopped,
    Terminated
}

public enum WakeReason
{
    None,
    Signal,
    Timer,
    IO,
    Event
}

internal enum PendingSignalTarget
{
    Thread,
    Process
}

public partial class FiberTask
{
    private const int FaultStackWordCount = 8;
    private const int FaultBacktraceMaxFrames = 16;
    private static int _tidCounter;
    private readonly Lock _asyncSyscallCompletionGate = new();
    private readonly Lock _waitStateGate = new();
    private Action? _activeWaitContinuation;
    private long _activeWaitId => NativeTask.fk_wait_active(NativeState);
    private WakeReason _activeWaitReason
    {
        get => NativeTask.fk_wait_reason(NativeState);
        set => NativeTask.fk_wait_set(NativeState, _activeWaitId, value, 1);
    }
    private ulong _deferredSignalMaskRestore;
    private int _engineDisposed;
    private int _faultDiagnosticsDepth;
    private bool _hasDeferredSignalMaskRestore;
    private bool _hasPendingAsyncSyscallCompletion;
    private bool _yieldAfterFutexWake;
    private int _interactiveBurstBudget;
    private int _pageFaultDepth;
    private Exception? _pendingAsyncSyscallError;
    private int _pendingAsyncSyscallResult;

    private bool _pendingFaultFromInterrupt;
    private Signal? _pendingMemoryFaultSignal;
    private long _runningGuestCpuSinceTimestamp;
    private long _signalWaitId;
    private SignalWaitKind _signalWaitKind;
    private ulong _signalWaitMask;
    private KernelSyncContext? _synchronizationContext;

    public uint SyscallArg1;
    public uint SyscallArg2;
    public uint SyscallArg3;

    // Saved Syscall Arguments for Async Tracing
    public uint SyscallNr;

    public FiberTask(int tid, Process process, Engine cpu, KernelScheduler kernel)
    {
        NativeState = new NativeTask(process.NativeState, tid);
        Process = process;
        CommonKernel = kernel;
        kernel.AssertSchedulerThread();
        Process.BindScheduler(kernel);
        Process.Threads.Add(this);
        Process.Syscalls?.PtyManager.BindScheduler(kernel);

        CPU = cpu;
        Process.Mem?.AddressSpaceHandle?.AttachEngine(CPU);
        CPU.Owner = this;
        AsyncScope = new FiberTaskAsyncScope(this);

        Logger = kernel.LoggerFactory.CreateLogger($"Fiberish.Task.{TID}");
        CPU.LogHandler = EngineLogHandler;

        kernel.RegisterTask(this);

        CPU.PageFaultResolver = HandlePageFault;

        CPU.InstallTaskInterruptHandler(HandleInterrupt);
#if FIBER_AARCH64_SMP
        CPU.InstallTaskFaultHandler(HandleNativeFault);
#else
        CPU.ExtendedFaultHandler = HandleNativeFault;
#endif
    }

    internal NativeTask NativeState { get; }
    public int TID => NativeState[NativeProcess.Field.TID];
    public int PID => NativeState[NativeProcess.Field.PID];
#if FIBER_NATIVE_KERNEL
    internal ulong FileTableKey => (ulong)(nuint)NativeState.DangerousGetHandle();
#else
    // Guest TIDs can be recycled. Keep a stable, full-width key on Wasm32.
    private static long _nextTableKey;
    internal ulong FileTableKey { get; } = (ulong)Interlocked.Increment(ref _nextTableKey);
#endif
    public Engine CPU { get; }
    public KernelScheduler CommonKernel { get; }
    public Action? Continuation { get; set; }
    internal int ReadySlot => NativeTask.fk_task_ready_slot(NativeState);
    internal bool IsReadyQueued => ReadySlot >= 0;
    internal FiberTaskAsyncScope AsyncScope { get; }
    public bool IsRetiring => AsyncScope.IsClosing;

    public FiberTaskStatus Status
    {
        get => NativeTask.fk_task_status(NativeState);
        set
        {
            if (value == FiberTaskStatus.Running) RetainRealtimePosition = IsRealtime;
            else if (value == FiberTaskStatus.Waiting) RetainRealtimePosition = false;
            NativeTask.fk_task_set_status(NativeState, value);
        }
    }

    public Process Process { get; }

    private volatile SeccompFilter? _seccompFilters;
    internal SeccompFilter? SeccompFilters
    {
        get => _seccompFilters;
        set => _seccompFilters = value;
    }

    // Signal System
#if FIBER_NATIVE_KERNEL
    public NativeSignalQueue PendingSignalQueue { get; } = new();
    public ulong SignalMask { get => PendingSignalQueue.Mask; set => PendingSignalQueue.Mask = value; }
    public ulong PendingSignals { get => PendingSignalQueue.Pending; set => PendingSignalQueue.Pending = value; }
#else
    public ulong SignalMask { get; set; }
    public ulong PendingSignals { get; set; } // Thread-directed bitmask - Access should be synchronized
    public Locked<List<SigInfo>> PendingSignalQueue { get; } = new(new List<SigInfo>());
#endif
    public ulong AltStackSp { get; set; }
    public ulong AltStackSize { get; set; }
    public int AltStackFlags { get; set; } = LinuxConstants.SS_DISABLE;

    public bool Exited { get; set; }

    public int ExitStatus { get; set; }

    internal int LastVirtualCpu { get; set; }
    public long UserCpuTimeNs { get; private set; }

    public long SystemCpuTimeNs { get; private set; }

    public ulong ChildClearTidPtr { get; set; }

    public ulong RobustListHead { get; set; }
    public uint RobustListSize { get; set; }

    // vfork support: parent awaits this event; child signals it on exec/exit
    public AsyncWaitQueue? VforkDoneEvent { get; set; }

    // vfork support: reference to the parent task that is blocked waiting for us
    public FiberTask? VforkParent { get; set; }

    public TaskExecutionMode ExecutionMode { get; set; } = TaskExecutionMode.RunningGuest;

    // Compatibility shim: now backed by current active wait token only.
    public WakeReason WakeReason
    {
        get
        {
            lock (_waitStateGate)
            {
                return _activeWaitReason;
            }
        }
        set
        {
            lock (_waitStateGate)
            {
                if (_activeWaitId != 0) _activeWaitReason = value;
            }
        }
    }

    // Signal that interrupted the current blocking syscall (if any)
    // Used by syscall handlers to determine SA_RESTART behavior
    public int? InterruptingSignal { get; private set; }

    // Syscall restart support (SA_RESTART)
    // Stores the EIP of the syscall instruction for potential restart
    public ulong SyscallEip { get; set; }

    public ILogger Logger { get; }

    // Blocking Syscall Support
    public ValueTask<int>? PendingSyscall { get; set; }
    internal ValueTask<long>? PendingWideSyscall { get; set; }
    public Timer? BlockingTimer { get; set; }

    public bool OwnsCPU { get; set; } = true;
    public event Action<int>? SignalPosted;
    internal event Action<FiberTask>? Retiring;

    internal bool HasInteractiveBurstBudget => Volatile.Read(ref _interactiveBurstBudget) > 0;

    internal void SeedInteractiveBurst(int burstBudget)
    {
        if (burstBudget <= 0)
            return;

        if (_interactiveBurstBudget < burstBudget)
            _interactiveBurstBudget = burstBudget;
    }

    internal void ConsumeInteractiveBurstDispatch()
    {
        if (_interactiveBurstBudget > 0)
            _interactiveBurstBudget--;
    }

    internal void ClearInteractiveBurst()
    {
        _interactiveBurstBudget = 0;
    }

    internal void AddCpuTime(long userCpuTimeNs, long systemCpuTimeNs = 0)
    {
        if (Policy == LinuxConstants.SCHED_RR && (RrUsedNs += userCpuTimeNs + systemCpuTimeNs) >= RoundRobinNs)
        {
            RrUsedNs = 0;
            RetainRealtimePosition = false;
        }
        UserCpuTimeNs += userCpuTimeNs;
        SystemCpuTimeNs += systemCpuTimeNs;
        Process.AccumulateLiveCpuTime(userCpuTimeNs, systemCpuTimeNs);
    }

    internal CpuTimeSnapshot SnapshotThreadCpuTime()
    {
        var live = SnapshotLiveCpuDelta();
        return new CpuTimeSnapshot(UserCpuTimeNs + live.UserNs, SystemCpuTimeNs + live.SystemNs);
    }

    internal CpuTimeSnapshot SnapshotLiveCpuDelta()
    {
        if (_runningGuestCpuSinceTimestamp == 0)
            return default;

        var elapsedTicks = Stopwatch.GetTimestamp() - _runningGuestCpuSinceTimestamp;
        return elapsedTicks > 0
            ? new CpuTimeSnapshot(ConvertStopwatchTicksToNanoseconds(elapsedTicks), 0)
            : default;
    }

    internal void BeginGuestCpuAccounting()
    {
        if (_runningGuestCpuSinceTimestamp != 0)
            return;

        _runningGuestCpuSinceTimestamp = Stopwatch.GetTimestamp();
    }

    internal void EndGuestCpuAccounting()
    {
        var startedAt = _runningGuestCpuSinceTimestamp;
        if (startedAt == 0)
            return;

        var elapsedTicks = Stopwatch.GetTimestamp() - startedAt;
        if (elapsedTicks > 0)
        {
            var delta = ConvertStopwatchTicksToNanoseconds(elapsedTicks);
            AddCpuTime(delta);
        }

        _runningGuestCpuSinceTimestamp = 0;
    }

    internal static long ConvertStopwatchTicksToNanoseconds(long elapsedTicks)
    {
        if (elapsedTicks <= 0)
            return 0;

        var wholeSeconds = elapsedTicks / Stopwatch.Frequency;
        var remainderTicks = elapsedTicks % Stopwatch.Frequency;
        return wholeSeconds * 1_000_000_000L + remainderTicks * 1_000_000_000L / Stopwatch.Frequency;
    }

    private TaskStateScope EnterTaskStateScope([CallerMemberName] string? caller = null)
    {
        CommonKernel.AssertSchedulerThread(caller);
        return default;
    }

    public WaitToken BeginWaitToken()
    {
        lock (_waitStateGate)
        {
            var waitId = NativeTask.fk_wait_begin(NativeState);
            _activeWaitContinuation = null;
            return new WaitToken(this, waitId);
        }
    }

    public WaitToken BeginWait()
    {
        return BeginWaitToken();
    }

    internal bool TryEnterAsyncOperation(WaitToken? token, out TaskAsyncOperationHandle? operation)
    {
        return AsyncScope.TryEnter(token, out operation);
    }

    public void BeginTaskRetirement()
    {
        var retiring = Retiring;
        Retiring = null;
        retiring?.Invoke(this);
        AsyncScope.Close();
    }

    internal void CancelAsyncSyscallForRetirement()
    {
        var observed = _observedAsyncSyscall;
        var simpleCanceled = _simpleSyscallWait?.CancelForRetirement() == true;
        // A canceled simple wait resets its reusable ValueTask source, so its
        // stale completion must never reach GetResult. External ValueTasks keep
        // their observer and still consume exactly once after retirement.
        if (simpleCanceled && observed != null)
        {
            NativeTask.fk_task_async_cancel(NativeState, observed.Id);
            if (ReferenceEquals(_observedAsyncSyscall, observed))
                _observedAsyncSyscall = null;
        }
        NativeTask.fk_task_async_retire(NativeState);
        PendingSyscall = null;
        PendingWideSyscall = null;
        _pendingFilePage = null;
        _failedFilePage = null;
        InterruptingSignal = null;
        Continuation = null;
        _hasPendingAsyncSyscallCompletion = false;
        _pendingAsyncSyscallError = null;
        _pendingAsyncSyscallResult = 0;
        _handlingAsyncSyscall = false;
    }

    public bool TryFinalizeTaskRetirement()
    {
        if (!AsyncScope.TryFinalizeTaskRetirement())
            return false;
        if (PendingSyscall != null || _handlingAsyncSyscall || Continuation != null)
            throw new InvalidOperationException(
                $"Task TID={TID} finalized retirement too early: pendingSyscall={PendingSyscall != null}, " +
                $"handlingAsyncSyscall={_handlingAsyncSyscall}, continuation={Continuation != null}, " +
                $"status={Status}, mode={ExecutionMode}, exited={Exited}");
        if (Interlocked.Exchange(ref _engineDisposed, 1) != 0)
            return false;
        if (OwnsCPU)
        {
            if (CommonKernel.Runtime?.EnableGuestStatsCollection == true)
                CommonKernel.Runtime.RetiredEngines.Enqueue(CPU);
            else
                CPU.Dispose();
        }

        return true;
    }

    internal KernelSyncContext GetOrCreateSynchronizationContext()
    {
        return _synchronizationContext ??= new KernelSyncContext(CommonKernel, this);
    }

    public bool TrySetWaitReason(WaitToken token, WakeReason reason)
    {
        return TrySetWaitReason(token, reason, true);
    }

    internal bool TrySetWaitReason(WaitToken token, WakeReason reason, bool scheduleStoredContinuation)
    {
        Action? continuationToRun = null;
        lock (_waitStateGate)
        {
            if (!ReferenceEquals(token.Owner, this) || NativeTask.fk_wait_set(NativeState, token.Id, reason, 0) == 0) return false;
            if (_activeWaitContinuation != null)
            {
                continuationToRun = _activeWaitContinuation;
                _activeWaitContinuation = null;
            }
        }

        if (scheduleStoredContinuation && continuationToRun != null)
            CommonKernel?.ScheduleContinuation(continuationToRun, this);

        return true;
    }

    public bool TrySetWaitReason(WaitToken? token, WakeReason reason)
    {
        return token.HasValue && TrySetWaitReason(token.Value, reason);
    }

    public bool TrySetActiveWaitReason(WakeReason reason)
    {
        Action? continuationToRun = null;
        lock (_waitStateGate)
        {
            if (NativeTask.fk_wait_set(NativeState, _activeWaitId, reason, 0) == 0) return false;
            if (_activeWaitContinuation != null)
            {
                continuationToRun = _activeWaitContinuation;
                _activeWaitContinuation = null;
            }
        }

        if (continuationToRun != null) CommonKernel?.ScheduleContinuation(continuationToRun, this);

        return true;
    }

    private void SetWaitContinuation(WaitToken token, Action continuation)
    {
        Action? runNow = null;
        lock (_waitStateGate)
        {
            if (token.Matches(this, _activeWaitId))
            {
                if (_activeWaitReason != WakeReason.None)
                    // Already completed or interrupted, run immediately
                    runNow = continuation;
                else
                    // Still waiting
                    _activeWaitContinuation = continuation;
            }
            else
            {
                // Token already inactive/completed
                runNow = continuation;
            }
        }

        if (runNow != null) CommonKernel?.ScheduleContinuation(runNow, this);
    }

    /// <summary>
    ///     Call this at the END of every awaiter's OnCompleted(), AFTER all wait registrations
    ///     (RegisterWait, timer, TCS ContinueWith, etc.) are in place.
    ///     It atomically registers <paramref name="wakeAction" /> as the signal-interruptible
    ///     continuation for this token, then re-checks whether a signal arrived in the window
    ///     between the start of the syscall and the registration. If a signal is already pending,
    ///     it immediately sets the WakeReason and schedules the action — no race possible.
    ///     This replaces the ad-hoc "HasUnblockedPendingSignal pre-check" pattern that every
    ///     awaiter previously duplicated with a TOCTOU vulnerability.
    /// </summary>
    public void ArmSignalSafetyNet(WaitToken token, Action wakeAction)
    {
        SetWaitContinuation(token, wakeAction);
        // Re-check in case a signal arrived before BeginWaitToken was called
        // (e.g. SIGWINCH sent by TTY driver during syscall entry, or SIGPIPE).
        // TrySetWaitReason is idempotent — if the token was already woken it's a no-op.
        if (HasUnblockedPendingSignal())
            TrySetWaitReason(token, WakeReason.Signal);
    }

    public void ArmInterruptingSignalSafetyNet(WaitToken token, Action wakeAction)
    {
        SetWaitContinuation(token, wakeAction);
        if (HasInterruptingPendingSignal())
            TrySetWaitReason(token, WakeReason.Signal);
    }

    public void ArmSignalSafetyNet(WaitToken? token, Action wakeAction)
    {
        if (!token.HasValue)
        {
            Continuation = wakeAction;
            CommonKernel?.Schedule(this);
            return;
        }

        ArmSignalSafetyNet(token.Value, wakeAction);
    }

    public void ArmInterruptingSignalSafetyNet(WaitToken? token, Action wakeAction)
    {
        if (!token.HasValue)
        {
            Continuation = wakeAction;
            CommonKernel?.Schedule(this);
            return;
        }

        ArmInterruptingSignalSafetyNet(token.Value, wakeAction);
    }

    public WakeReason GetWaitReason(WaitToken token)
    {
        lock (_waitStateGate)
        {
            return token.Matches(this, _activeWaitId) ? _activeWaitReason : WakeReason.None;
        }
    }

    public WakeReason GetWaitReason(WaitToken? token)
    {
        return token.HasValue ? GetWaitReason(token.Value) : WakeReason.None;
    }

    public WakeReason CompleteWaitToken(WaitToken token)
    {
        lock (_waitStateGate)
        {
            if (!token.Matches(this, _activeWaitId)) return WakeReason.None;
            if (_signalWaitId == _activeWaitId)
            {
                _signalWaitId = 0;
                _signalWaitMask = 0;
                _signalWaitKind = SignalWaitKind.None;
            }

            _activeWaitContinuation = null;
            return NativeTask.fk_wait_complete(NativeState, token.Id);
        }
    }

    public WakeReason CompleteWaitToken(WaitToken? token)
    {
        return token.HasValue ? CompleteWaitToken(token.Value) : WakeReason.None;
    }

    public WakeReason CompleteWait(WaitToken token)
    {
        return CompleteWaitToken(token);
    }

    internal void RegisterSignalWait(WaitToken token, ulong waitSet, SignalWaitKind kind)
    {
        lock (_waitStateGate)
        {
            if (!token.Matches(this, _activeWaitId))
                return;

            _signalWaitId = _activeWaitId;
            _signalWaitMask = waitSet;
            _signalWaitKind = kind;
        }
    }

    internal bool PrefersSignalWake(int signal)
    {
        if (signal < 1 || signal > 64)
            return false;

        lock (_waitStateGate)
        {
            if (_signalWaitId == 0 || _signalWaitId != _activeWaitId)
                return false;

            return _signalWaitKind switch
            {
                SignalWaitKind.WaitSet => (_signalWaitMask & (1UL << (signal - 1))) != 0,
                SignalWaitKind.Interrupting => !IsSignalIgnoredOrBlocked(signal),
                _ => false
            };
        }
    }


    public static int NextTID()
    {
        return Interlocked.Increment(ref _tidCounter);
    }

    private void EngineLogHandler(Engine engine, int level, string msg)
    {
        Logger.LogDeferred((LogLevel)level, "[Native] {Message}", $"{msg}");
    }

    private sealed record FilePageFault(VMAManager Memory, ulong Address, NativeFaultAccess Access,
        VMAManager.FilePageRead Read);

    private FilePageFault? _pendingFilePage;
    private (FilePageFault Fault, FaultResult Result)? _failedFilePage;

    private bool HandlePageFault(ulong addr, bool isWrite) => HandlePageFaultCore(addr, isWrite, null);

    private bool HandlePageFaultCore(ulong addr, bool isWrite, FaultResult? resolved)
    {
        var depth = Interlocked.Increment(ref _pageFaultDepth);
        try
        {
            if (depth > 1)
            {
                // Avoid recursive fault diagnostics causing stack overflow.
                Logger.LogWarningDeferred(
                    "Re-entrant page fault at 0x{Addr:X} ({Mode}); delivering SIGSEGV with minimal diagnostics.",
                    $"{addr}{(isWrite ? "Write" : "Read")}");
                PostSignal((int)Signal.SIGSEGV);
                _pendingMemoryFaultSignal = Signal.SIGSEGV;
                _pendingFaultFromInterrupt = true;
                CPU.Yield();
                return true;
            }

            var faultResult = resolved ?? Process.Mem.HandleFaultDetailed(addr, isWrite, CPU);
            if (faultResult == FaultResult.Handled)
                return true;
            if (faultResult == FaultResult.Oom)
            {
                Logger.LogErrorDeferred(
                    "Page Fault at 0x{Addr:X} ({Mode}) failed due to OOM. Simulating OOM killer with SIGKILL.",
                    $"{addr}{(isWrite ? "Write" : "Read")}");
                TerminateBySignal((int)Signal.SIGKILL, false);
                _pendingFaultFromInterrupt = true;
                CPU.Yield();
                return true;
            }

            var fatalSignal = faultResult == FaultResult.BusError ? Signal.SIGBUS : Signal.SIGSEGV;
            var mapped = Process.Mem.FindVmArea(addr) != null;
            Logger.LogInformationDeferred("Page Fault at 0x{Addr:X} ({Mode}) could not be resolved. Posting {Signal}.",
                $"{addr}{(isWrite ? "Write" : "Read")}{fatalSignal}");
            if (!CPU.IsAArch64) Logger.LogInformationDeferred("Segment bases: FS=0x{Fs:X} GS=0x{Gs:X}",
                $"{CPU.GetSegBase(Seg.FS)}{CPU.GetSegBase(Seg.GS)}");

            LogGuestExecutionDiagnostics($"page fault at 0x{addr:X8} ({(isWrite ? "write" : "read")})", addr);
            Process.Mem.LogVmAreas();

            // Deliver fatal signal and yield
            PostSignalInfo(new SigInfo
            {
                Signo = (int)fatalSignal,
                Code = faultResult == FaultResult.BusError ? 2 : mapped ? 2 : 1,
                Addr = CPU.IsAArch64 ? 0 : (uint)addr,
                ArmFaultAddress = CPU.IsAArch64 ? addr : null,
                HasAddr = true,
                TrapNumber = 14,
                TrapError = 4u | (isWrite ? 2u : 0u) | (mapped ? 1u : 0u),
                FaultCr2 = CPU.IsAArch64 ? 0 : (uint)addr
            });
            _pendingMemoryFaultSignal = fatalSignal;
            _pendingFaultFromInterrupt = true;
            CPU.Yield();
            return true; // Return true to C++ so it stops with Yield status instead of Fault status
        }
        finally
        {
            Interlocked.Decrement(ref _pageFaultDepth);
        }
    }

    internal unsafe bool HandleSyscallFrame(Engine engine, X86Native.SyscallFrame* frame)
    {
        FiberTaskLog.HandleInterruptVector(Logger, 0x80);
        return Process.Syscalls.HandleSyscallFrame(engine, frame);
    }

    private bool HandleInterrupt(Engine engine, uint vector)
    {
        FiberTaskLog.HandleInterruptVector(Logger, vector);

        if (vector is 3 or 0x80) return Process.Syscalls.Handle(engine, vector);

        // #DE (Divide Error) and #UD (Invalid Opcode)
        if (vector == 0 || vector == 6)
        {
            FiberTaskLog.HandleInterruptFaultYield(Logger, vector);
            _pendingFaultFromInterrupt = true;
            engine.Yield();
            return true;
        }

        return false;
    }

    private bool HandleNativeFault(Engine engine, ulong addr, NativeFaultAccess access)
    {
        var isWrite = (access & NativeFaultAccess.Write) != 0;
        var memory = Process.Mem;
        // Fault access retains the execute bit here; the generic VM fault API
        // only receives isWrite. Protection faults take priority over lost backing.
        if ((access & NativeFaultAccess.Execute) != 0 && memory.FindVmArea(addr) is { } area &&
            (area.LogicalInode is StaleSnapshotInode || area.File?.OpenedInode is StaleSnapshotInode) &&
            (area.Perms & Protection.Exec) == 0)
            return HandlePageFaultCore(addr, isWrite, FaultResult.Segv);
        if ((access & NativeFaultAccess.Restartable) == 0 ||
            !memory.TryGetFilePageRead(addr, access, out var read))
            return HandlePageFault(addr, isWrite);

        var fault = new FilePageFault(memory, addr, access, read);
        if (_failedFilePage is { } failed && failed.Fault == fault)
            return HandlePageFaultCore(addr, isWrite, failed.Result);

        _pendingFilePage = fault;
        engine.Yield();
        return true;
    }

    private async Task ReadFilePageAsync(FilePageFault fault)
    {
        var bytes = new byte[fault.Read.Length];
        var count = 0;
        try
        {
            // The helper retains the backing open description where required,
            // using managed memory only while the guest task is suspended.
            count = await fault.Memory.ReadFilePageDataAsync(this, fault.Address, fault.Access,
                fault.Read, bytes);
        }
        catch (Exception ex)
        {
            Logger.LogWarningDeferred(ex, "Could not read mapped file page at 0x{Address:x}", $"{fault.Address}");
        }

        CommonKernel.RunIngress(() =>
        {
            if (Exited || !ReferenceEquals(_pendingFilePage, fault)) return;
            _pendingFilePage = null;
            var completion = fault.Memory.FinishFileRead(this, fault.Address, fault.Access, fault.Read,
                VMAManager.ReadPurpose.Fault, count, bytes);
            if (completion == VMAManager.ReadDecision.Segv) _failedFilePage = (fault, FaultResult.Segv);
            if (completion == VMAManager.ReadDecision.Oom) _failedFilePage = (fault, FaultResult.Oom);
            if (Process.State != ProcessState.Stopped)
            {
                PrepareFreshWakeAfterAsyncWait();
                CommonKernel.Schedule(this);
            }
        }, this);
    }

    // RegisterBlockingSyscall removed

    public void PostSignal(int sig)
    {
        PostSignalInfo(new SigInfo { Signo = sig, Code = 0 /* SI_USER */, Pid = Process.TGID, Uid = 0 });
    }

    public void PostSignalInfo(SigInfo info)
    {
        var kernel = CommonKernel;
        if (kernel != null && !kernel.IsSchedulerThread)
        {
            kernel.PostSignalInfoFromAnyThread(this, info);
            return;
        }

        PostSignalInfoCore(info);
    }

    /// <summary>
    ///     Core signal enqueue logic. Must run on scheduler thread.
    /// </summary>
    internal void PostSignalInfoCore(SigInfo info)
    {
        var kernel = CommonKernel;
        kernel?.AssertSchedulerThread();
        var sig = info.Signo;
        if (sig < 1 || sig > 64) return;

        Logger.LogInformationDeferred("[PostSignalInfo] Posting signal {Sig}", $"{sig}");

        var mask = 1UL << (sig - 1);
        var isIgnored = false;
        var isBlocked = false;
        using (EnterTaskStateScope())
        {
            if (sig != 9 && sig != 19 && Ptrace == null)
            {
                if (Process.SignalActions.TryGetValue(sig, out var action))
                {
                    if (action.Handler == 1) isIgnored = true; // SIG_IGN
                }
                else
                {
                    if (GetDefaultSignalAction(sig) == DefaultSignalAction.Ignore) isIgnored = true;
                }
            }

            isBlocked = (SignalMask & mask) != 0;
            if (sig == (int)Signal.SIGKILL || sig == (int)Signal.SIGSTOP) isBlocked = false;

            // An ignored signal is discarded only when it is deliverable. If it
            // is blocked, sigwaitinfo(2)/sigtimedwait(2) can still consume it.
            if (isIgnored && !isBlocked)
            {
                Logger.LogDebugDeferred("[PostSignalInfo] Signal {Sig} is ignored. Discarding.", $"{sig}");
                return;
            }

            Logger.LogDebugDeferred("[PostSignalInfo] Setting PendingSignals to {1} from {2}", $"{PendingSignals | mask}{PendingSignals}");
#if FIBER_NATIVE_KERNEL
            info.QueueOwnerUid = Process.UID;
            PendingSignalQueue.Enqueue(info);
#else
            PendingSignals |= mask;

            info.QueueOwnerUid = Process.UID;
            PendingSignalQueue.Lock(q =>
            {
                if (info.PendingWithoutInfo) return;
                if (sig < 32)
                {
                    var found = false;
                    foreach (var s in q)
                        if (s.Signo == sig)
                        {
                            found = true;
                            break;
                        }

                    if (!found) q.Add(info);
                }
                else
                {
                    q.Add(info);
                }
            });
#endif
            // Check if we should interrupt syscall (inside lock for atomicity with PendingSignals)
            // SIGKILL(9) and SIGSTOP(19) cannot be blocked

            if (!isBlocked)
                InterruptingSignal = sig;
            else
                Logger.LogDebugDeferred(
                    "[PostSignal] Signal {Sig} received but currently masked by SignalMask (0x{Mask:X}). Added to pending.",
                    $"{sig}{SignalMask}");
        }

        SignalPosted?.Invoke(sig);

        var wokeActiveWait = false;
        if (!isBlocked && !isIgnored)
        {
            kernel?.NoteInteractiveWake(this);
            wokeActiveWait = TrySetActiveWaitReason(WakeReason.Signal);
        }

        if (!wokeActiveWait &&
            kernel != null &&
            (Status == FiberTaskStatus.Waiting || Process.State == ProcessState.Stopped))
            kernel.Schedule(this);
    }

    internal void NotifyPendingSignal(int sig)
    {
        var mask = 1UL << (sig - 1);
        var isBlocked = false;

        using (EnterTaskStateScope())
        {
            isBlocked = (SignalMask & mask) != 0;
            if (sig == (int)Signal.SIGKILL || sig == (int)Signal.SIGSTOP) isBlocked = false;
            if (!isBlocked) InterruptingSignal = sig;
        }

        SignalPosted?.Invoke(sig);

        var wokeActiveWait = false;
        if (!isBlocked)
        {
            CommonKernel.NoteInteractiveWake(this);
            wokeActiveWait = TrySetActiveWaitReason(WakeReason.Signal);
        }

        if (!wokeActiveWait &&
            (Status == FiberTaskStatus.Waiting || Process.State == ProcessState.Stopped))
            CommonKernel.Schedule(this);
    }

    private void ProcessPendingSignals()
    {
        using var scope = EnterTaskStateScope();
        if (PtraceResumeSignal is { } resume)
        {
            PtraceResumeSignal = null;
            if (IsSignalMasked(resume.Signo))
            {
                // A replacement signal can be blocked by the tracee.
                PostSignalInfoCore(resume);
            }
            else
            {
                var mask = SignalMask;
                var hasAction = Process.SignalActions.TryGetValue(resume.Signo, out var action);
                PtraceResolveInterruptedSyscall(resume.Signo, action);
                if (hasAction) ApplySignalHandlerEntryStateUnsafe(resume.Signo, action, 1UL << (resume.Signo - 1),
                    "Ptrace signal delivery");
                DeliverSignal(resume.Signo, action, hasAction, mask, resume);
                return;
            }
        }

#if FIBER_NATIVE_KERNEL
        if (PendingSignalQueue.TryTake(Process, SignalSelection.Deliver, ulong.MaxValue, out var next))
        {
            if (PtraceSignalStop(next)) return;
            var sig = next.Signo;
            var oldMask = SignalMask;
            var found = Process.SignalActions.TryGetValue(sig, out var disposition);
            PtraceResolveInterruptedSyscall(sig, disposition);
            if (found)
                ApplySignalHandlerEntryStateUnsafe(sig, disposition, 1UL << (sig - 1), "ProcessPendingSignals");
            DeliverSignal(sig, disposition, found, oldMask, next);
            return;
        }
#else
        if ((PendingSignals | Process.PendingProcessSignals) == 0)
        {
            PtraceResolveInterruptedSyscall();
            return;
        }

        for (var i = 1; i <= 64; i++)
        {
            var mask = 1UL << (i - 1);
            SigAction action = default;
            var hasAction = false;
            ulong oldMask = 0;
            PendingSignalTarget pendingTarget = default;

            SigInfo dequeuedInfo = default;

            using (EnterTaskStateScope())
            {
                if (((PendingSignals | Process.PendingProcessSignals) & mask) == 0) continue;

                // Check blocked
                if ((SignalMask & mask) != 0 && i != 9 && i != 19)
                {
                    Logger.LogDebugDeferred(
                        "[CheckPendingSignals] Signal {Sig} is currently blocked by SignalMask (0x{Mask:X})", $"{i}{SignalMask}");
                    continue;
                }

                // POP SIGNAL
                var target = ResolvePendingTargetUnsafe(i);
                if (!target.HasValue) continue;

                pendingTarget = target.Value;
                var nullableInfo = pendingTarget == PendingSignalTarget.Thread
                    ? DequeueSignalUnsafe(i)
                    : Process.DequeueProcessSignalUnsafe(i);
                if (nullableInfo.HasValue)
                {
                    dequeuedInfo = nullableInfo.Value;
                }
                else
                {
                    // Fallback if queue desynced
                    dequeuedInfo = new SigInfo { Signo = i, Code = 0 };
                    if (pendingTarget == PendingSignalTarget.Thread)
                        PendingSignals &= ~mask;
                    else
                        Process.PendingProcessSignals &= ~mask;
                }

                if (PtraceSignalStop(dequeuedInfo)) return;

                oldMask = SignalMask;
                hasAction = Process.SignalActions.TryGetValue(i, out action);
                PtraceResolveInterruptedSyscall(i, action);

                // ATOMIC MASKING: Apply mask before delivering to guest.
                // This prevents reentrancy if another signal arrives during stack setup,
                // while still honoring SA_RESETHAND one-shot semantics.
                if (hasAction)
                    ApplySignalHandlerEntryStateUnsafe(i, action, mask, "ProcessPendingSignals");
            }

            DeliverSignal(i, action, hasAction, oldMask, dequeuedInfo);
            return; // Only one per slice
        }
#endif
        PtraceResolveInterruptedSyscall();
    }

    private void ApplySignalHandlerEntryStateUnsafe(int sig, SigAction action, ulong signalBit, string source)
    {
#if FIBER_NATIVE_KERNEL
        PendingSignalQueue.Enter(Process, sig, action);
#else
        if (action.Handler <= 1) return;

        if ((action.Flags & LinuxConstants.SA_RESETHAND) != 0)
        {
            // Linux keeps the remaining action metadata (notably SA_SIGINFO) when
            // it resets only the handler on SA_RESETHAND.
            Process.SignalActions[sig] = new SigAction
            {
                Handler = 0,
                Flags = action.Flags,
                Restorer = action.Restorer,
                Mask = action.Mask
            };
            Logger.LogDebugDeferred("[{Source}] Reset handler for signal {Sig} to SIG_DFL due to SA_RESETHAND",
                $"{source}{sig}");
        }

        var handlerMask = action.Mask;
        var autoBlockSelf = (action.Flags & LinuxConstants.SA_NODEFER) == 0;
        if (autoBlockSelf)
            handlerMask |= signalBit;

        Logger.LogDebugDeferred("[{Source}] Setting SignalMask to {Mask} from {SignalMask}",
            $"{source}{SignalMask}{SignalMask | handlerMask}");
        SignalMask |= handlerMask;
#endif
    }

    public bool HasUnblockedPendingSignal()
    {
        using var scope = EnterTaskStateScope();
#if FIBER_NATIVE_KERNEL
        return PendingSignalQueue.Visible(Process, SignalSelection.Deliver) != 0;
#else
        // SIGKILL (9) and SIGSTOP (19) are never blocked
        var pending = PendingSignals | Process.PendingProcessSignals;
        var unblocked = pending & ~SignalMask;
        var hasUnmaskable = (pending & (1UL << 8)) != 0 || (pending & (1UL << 18)) != 0;
        return unblocked != 0 || hasUnmaskable;
#endif
    }

    public bool HasInterruptingPendingSignal()
    {
        using var scope = EnterTaskStateScope();
#if FIBER_NATIVE_KERNEL
        return PendingSignalQueue.Visible(Process, SignalSelection.Interrupt) != 0;
#else
        var pending = PendingSignals | Process.PendingProcessSignals;
        var unblocked = pending & ~SignalMask;

        // SIGKILL/SIGSTOP are unmaskable.
        var unmaskable = (1UL << ((int)Signal.SIGKILL - 1)) | (1UL << ((int)Signal.SIGSTOP - 1));
        unblocked |= pending & unmaskable;

        if (unblocked == 0) return false;

        for (var sig = 1; sig <= 64; sig++)
        {
            var mask = 1UL << (sig - 1);
            if ((unblocked & mask) == 0) continue;

            if (Process.SignalActions.TryGetValue(sig, out var action))
            {
                if (action.Handler == 1) continue; // SIG_IGN
                if (action.Handler == 0 && IsDefaultIgnoredSignal(sig)) continue;
                return true;
            }

            if (!IsDefaultIgnoredSignal(sig)) return true;
        }

        return false;
#endif
    }

    public ulong GetVisiblePendingSignals()
    {
        using var scope = EnterTaskStateScope();
#if FIBER_NATIVE_KERNEL
        return PendingSignalQueue.Visible(Process, SignalSelection.Visible);
#else
        return PendingSignals | Process.PendingProcessSignals;
#endif
    }

    public void DeferSignalMaskRestore(ulong oldMask)
    {
        _hasDeferredSignalMaskRestore = true;
        _deferredSignalMaskRestore = oldMask;
    }

    public void RestoreDeferredSignalMaskIfAny()
    {
        if (!_hasDeferredSignalMaskRestore) return;

        SignalMask = _deferredSignalMaskRestore;
        _deferredSignalMaskRestore = 0;
        _hasDeferredSignalMaskRestore = false;
    }

    public bool IsSignalIgnoredOrBlocked(int sig)
    {
        if (sig < 1 || sig > 64) return false;
        // SIGKILL(9) and SIGSTOP(19) cannot be caught, blocked, or ignored
        if (sig == 9 || sig == 19) return false;

        var mask = 1UL << (sig - 1);
        using (EnterTaskStateScope())
        {
            if ((SignalMask & mask) != 0) return true; // Blocked
            if (Process.SignalActions.TryGetValue(sig, out var action))
            {
                if (action.Handler == 1) // SIG_IGN
                    return true;
            }
            else
            {
                if (GetDefaultSignalAction(sig) == DefaultSignalAction.Ignore)
                    return true;
            }
        }

        return false;
    }

    public bool IsSignalMasked(int sig)
    {
        if (sig < 1 || sig > 64) return false;
        using var scope = EnterTaskStateScope();
        return (SignalMask & (1UL << (sig - 1))) != 0;
    }

    private static bool IsDefaultIgnoredSignal(int sig)
    {
        return sig == (int)Signal.SIGCHLD ||
               sig == (int)Signal.SIGURG ||
               sig == (int)Signal.SIGWINCH;
    }

    /// <summary>
    ///     Must be called within task state scope to maintain atomic mask sync.
    /// </summary>
    public SigInfo? DequeueSignalUnsafe(int sig)
    {
#if FIBER_NATIVE_KERNEL
        return PendingSignalQueue.Dequeue(sig);
#else
        return PendingSignalQueue.Lock(list =>
        {
            for (var i = 0; i < list.Count; i++)
                if (list[i].Signo == sig)
                {
                    var info = list[i];
                    list.RemoveAt(i);

                    // Update PendingSignals mask if no more RT signals of this type
                    if (sig >= 32)
                    {
                        var stillPending = false;
                        foreach (var s in list)
                            if (s.Signo == sig)
                            {
                                stillPending = true;
                                break;
                            }

                        if (!stillPending) PendingSignals &= ~(1UL << (sig - 1));
                    }
                    else
                    {
                        PendingSignals &= ~(1UL << (sig - 1));
                    }

                    return (SigInfo?)info;
                }

            var mask = 1UL << (sig - 1);
            if ((PendingSignals & mask) != 0)
            {
                PendingSignals &= ~mask;
                return new SigInfo { Signo = sig, Code = 0 };
            }

            return null;
        });
#endif
    }

    internal PendingSignalTarget? ResolvePendingTargetUnsafe(int sig)
    {
        var mask = 1UL << (sig - 1);
        if ((PendingSignals & mask) != 0) return PendingSignalTarget.Thread;
        if ((Process.PendingProcessSignals & mask) != 0) return PendingSignalTarget.Process;
        return null;
    }

    public bool HasVisiblePendingSignalForSignalfd(ulong signalfdMask)
    {
        using var scope = EnterTaskStateScope();
#if FIBER_NATIVE_KERNEL
        return PendingSignalQueue.Visible(Process, SignalSelection.SignalFd, signalfdMask) != 0;
#else
        var visible = PendingSignals | Process.PendingProcessSignals;
        var eligible = visible & signalfdMask;
        eligible &= ~((1UL << ((int)Signal.SIGKILL - 1)) | (1UL << ((int)Signal.SIGSTOP - 1)));
        eligible &= ~((1UL << ((int)Signal.SIGBUS - 1)) |
                      (1UL << ((int)Signal.SIGFPE - 1)) |
                      (1UL << ((int)Signal.SIGILL - 1)) |
                      (1UL << ((int)Signal.SIGSEGV - 1)));
        return eligible != 0;
#endif
    }

    public bool TryTakeVisibleSignalForSignalfd(ulong signalfdMask, out SigInfo info)
    {
        using var scope = EnterTaskStateScope();
#if FIBER_NATIVE_KERNEL
        return PendingSignalQueue.TryTake(Process, SignalSelection.SignalFd, signalfdMask, out info);
#else
        for (var sig = 1; sig <= 64; sig++)
        {
            var mask = 1UL << (sig - 1);
            if ((signalfdMask & mask) == 0) continue;
            if (sig == (int)Signal.SIGKILL || sig == (int)Signal.SIGSTOP) continue;
            if (IsSynchronousOnlySignal(sig)) continue;

            var target = ResolvePendingTargetUnsafe(sig);
            if (!target.HasValue) continue;

            var dequeued = target == PendingSignalTarget.Thread
                ? DequeueSignalUnsafe(sig)
                : Process.DequeueProcessSignalUnsafe(sig);
            if (!dequeued.HasValue) continue;

            info = dequeued.Value;
            return true;
        }

        info = default;
        return false;
#endif
    }

    // SS_ONSTACK is derived from the current user SP, not stored handler nesting state.
    // AUTODISARM deliberately makes a configured stack appear inactive until delivery.
    public bool IsOnAltStack(ulong sp)
    {
        return ((uint)AltStackFlags & LinuxConstants.SS_AUTODISARM) == 0 &&
               AltStackSize != 0 && sp > AltStackSp && sp - AltStackSp <= AltStackSize;
    }

    public int GetAltStackFlags(ulong sp)
    {
        var mode = AltStackSize == 0 ? LinuxConstants.SS_DISABLE
            : IsOnAltStack(sp) ? LinuxConstants.SS_ONSTACK : 0;
        return mode | (AltStackFlags & unchecked((int)LinuxConstants.SS_AUTODISARM));
    }

    internal int SetAltStack(ulong sp, ulong size, uint flags)
    {
        if (IsOnAltStack(CPU.StackPointer)) return -(int)Errno.EPERM;
        var mode = flags & ~LinuxConstants.SS_AUTODISARM;
        if (mode != 0 && mode != LinuxConstants.SS_ONSTACK && mode != LinuxConstants.SS_DISABLE)
            return -(int)Errno.EINVAL;
        if (mode != LinuxConstants.SS_DISABLE)
        {
            if (size < (CPU.IsAArch64 ? 5120UL : (ulong)LinuxConstants.MINSIGSTKSZ)) return -(int)Errno.ENOMEM;
            if (CPU.IsAArch64 && !CPU.IsUserRange(sp, size)) return -(int)Errno.EFAULT;
        }

        AltStackSp = mode == LinuxConstants.SS_DISABLE ? 0 : sp;
        AltStackSize = mode == LinuxConstants.SS_DISABLE ? 0 : size;
        AltStackFlags = (int)(flags & (LinuxConstants.SS_AUTODISARM | LinuxConstants.SS_DISABLE));
        return 0;
    }

    internal void ResetAltStack()
    {
        AltStackSp = 0;
        AltStackSize = 0;
        AltStackFlags = LinuxConstants.SS_DISABLE;
    }

    // Prepare stack frame for signal handler
    private void DeliverSignal(int sig, SigAction action, bool hasAction, ulong oldMask, SigInfo info)
    {
        Logger.LogInformationDeferred("[DeliverSignal] Delivering Signal {Sig}, EIP=0x{Eip:X}, ESP=0x{Esp:X}", $"{sig}{CPU.InstructionPointer}{CPU.StackPointer}");

        // 1. Check if ignored
        if (hasAction)
        {
            if (action.Handler == 1) // SIG_IGN
            {
                Logger.LogInformationDeferred("[DeliverSignal] Signal {Sig} is ignored (SIG_IGN)", $"{sig}");
                return;
            }

            if (action.Handler == 0) // SIG_DFL
            {
                ApplyDefaultSignalAction(sig, GetDefaultSignalAction(sig));
                return;
            }

            // 2. Setup frame for handler
            Logger.LogInformationDeferred("[DeliverSignal] Setting up signal frame for signal {Sig}, handler=0x{Handler:X}",
                $"{sig}{action.Handler}");

            // Push SigContext/StackFrame
            if (CPU.IsAArch64)
            {
                if (!DeliverAArch64Signal(sig, action, oldMask, info)) FailSignalFrame();
                return;
            }
            var sp = CPU.RegRead(Reg.ESP);

            // Check altstack
            if (AltStackSize != 0 && (action.Flags & LinuxConstants.SA_ONSTACK) != 0 && !IsOnAltStack(sp))
            {
                Logger.LogInformationDeferred("[DeliverSignal] Using altstack: sp=0x{AltStackSp:X}+0x{AltStackSize:X}",
                    $"{AltStackSp}{AltStackSize}");
                sp = (uint)(AltStackSp + AltStackSize);
            }
            // If SA_ONSTACK is requested but sigaltstack(2) has not installed an alternate
            // stack, Linux falls back to the current user stack. Leaving sp unchanged matches that.

            // Return address (restorer or some trampoline)
            var retAddr = Process.Syscalls.RtSigReturnAddr;
            if ((action.Flags & LinuxConstants.SA_RESTORER) != 0 && action.Restorer != 0)
                retAddr = (uint)action.Restorer;

            var frameEsp = sp;

            // SignalMask already updated in ProcessPendingSignals

            // Setup Stack based on SA_SIGINFO
            bool frameWritten;
            if ((action.Flags & LinuxConstants.SA_SIGINFO) != 0)
            {
                if ((action.Flags & LinuxConstants.SA_RESTORER) == 0 || action.Restorer == 0)
                    retAddr = Process.Syscalls.RtSigReturnAddr;
                frameWritten = SetupSigContext(sp, ref frameEsp, sig, action, retAddr, oldMask, info);
            }
            else
            {
                if ((action.Flags & LinuxConstants.SA_RESTORER) == 0 || action.Restorer == 0)
                    retAddr = Process.Syscalls.SigReturnAddr;
                frameWritten = SetupOldSigFrame(sp, ref frameEsp, sig, action, retAddr, oldMask, info);
            }
            if (!frameWritten)
            {
                FailSignalFrame();
                return;
            }

            // RT frames saved the configuration in uc_stack. Legacy i386 frames
            // do not restore it, matching Linux's sigreturn versus rt_sigreturn.
            if (((uint)AltStackFlags & LinuxConstants.SS_AUTODISARM) != 0)
                ResetAltStack();

            Logger.LogTraceDeferred(
                "[DeliverSignal] flags=0x{Flags:X} restorer=0x{Restorer:X} retAddr=0x{RetAddr:X} sigreturn=0x{SigRet:X} rtsigreturn=0x{RtSigRet:X}",
                $"{action.Flags}{action.Restorer}{retAddr}{Process.Syscalls.SigReturnAddr}{Process.Syscalls.RtSigReturnAddr}");

            Logger.LogInformationDeferred(
                "[DeliverSignal] Signal frame setup complete: ESP changed from 0x{OldSp:X} to 0x{NewSp:X}, EIP set to 0x{Handler:X}",
                $"{sp}{frameEsp}{action.Handler}");
            CPU.RegWrite(Reg.ESP, frameEsp);
            CPU.Eip = (uint)action.Handler;
        }
        else
        {
            // No action registered = SIG_DFL
            Logger.LogInformationDeferred("[DeliverSignal] Signal {Sig} has no registered action (SIG_DFL)", $"{sig}");
            ApplyDefaultSignalAction(sig, GetDefaultSignalAction(sig));
        }
    }

    /// <summary>
    ///     Consume a pending signal and deliver it. Used by HandleAsyncSyscall to
    ///     deliver signals atomically with -ERESTARTSYS processing, mirroring Linux's
    ///     do_signal(). Registers should already be adjusted (EIP rewound, EAX set)
    ///     BEFORE calling this method, so the sigcontext captures the restart-ready state.
    /// </summary>
    private void DeliverSignalForRestart(int sig, SigAction action)
    {
        var mask = 1UL << (sig - 1);
        ulong oldMask;
        SigInfo info;

        using (EnterTaskStateScope())
        {
            oldMask = _hasDeferredSignalMaskRestore ? _deferredSignalMaskRestore : SignalMask;
            _hasDeferredSignalMaskRestore = false;
            _deferredSignalMaskRestore = 0;

            // Dequeue from pending queue (prevents ProcessPendingSignals from re-delivering)
            var target = ResolvePendingTargetUnsafe(sig);
            var dequeued = target == PendingSignalTarget.Process
                ? Process.DequeueProcessSignalUnsafe(sig)
                : DequeueSignalUnsafe(sig);
            info = dequeued ?? new SigInfo { Signo = sig };

            ApplySignalHandlerEntryStateUnsafe(sig, action, mask, "DeliverSignalForRestart");
        }

        DeliverSignal(sig, action, true, oldMask, info);
    }

    // Kept for compatibility if called externally (removed HandleSignal method name to avoid confusion, 
    // but KernelScheduler currently calls HandleSignal. We will update KernelScheduler next.)
    // Note: I renamed HandleSignal to DeliverSignal and made it private.
    // I added Signal(sig) as the public API.

    private static DefaultSignalAction GetDefaultSignalAction(int sig)
    {
        return sig switch
        {
            (int)Signal.SIGCHLD or (int)Signal.SIGURG or (int)Signal.SIGWINCH => DefaultSignalAction.Ignore,
            (int)Signal.SIGSTOP or (int)Signal.SIGTSTP or (int)Signal.SIGTTIN or (int)Signal.SIGTTOU =>
                DefaultSignalAction.Stop,
            (int)Signal.SIGCONT => DefaultSignalAction.Continue,
            (int)Signal.SIGQUIT or (int)Signal.SIGILL or (int)Signal.SIGTRAP or
                (int)Signal.SIGABRT or (int)Signal.SIGBUS or (int)Signal.SIGFPE or
                (int)Signal.SIGSEGV or (int)Signal.SIGXCPU or (int)Signal.SIGXFSZ or
                (int)Signal.SIGSYS => DefaultSignalAction.Core,
            _ => DefaultSignalAction.Terminate
        };
    }

    private static bool IsSynchronousOnlySignal(int sig)
    {
        return sig == (int)Signal.SIGBUS ||
               sig == (int)Signal.SIGFPE ||
               sig == (int)Signal.SIGILL ||
               sig == (int)Signal.SIGSEGV;
    }

    private void ApplyDefaultSignalAction(int sig, DefaultSignalAction action)
    {
        switch (action)
        {
            case DefaultSignalAction.Ignore:
                Logger.LogInformationDeferred("[DeliverSignal] Signal {Sig} default action: ignore", $"{sig}");
                break;
            case DefaultSignalAction.Terminate:
                Logger.LogInformationDeferred("[DeliverSignal] Signal {Sig} default action: terminate", $"{sig}");
                TerminateBySignal(sig, false);
                break;
            case DefaultSignalAction.Core:
                Logger.LogInformationDeferred("[DeliverSignal] Signal {Sig} default action: core/terminate", $"{sig}");
                LogGuestExecutionDiagnostics($"default action for fatal signal {sig}");
                var canDumpCore = Process.Dumpable != 0 &&
                                  Process.TryGetResourceLimit(LinuxConstants.RLIMIT_CORE, out var coreLim) &&
                                  coreLim.Soft > 0;
                TerminateBySignal(sig, canDumpCore);
                break;
            case DefaultSignalAction.Stop:
                Logger.LogInformationDeferred("[DeliverSignal] Signal {Sig} default action: stop", $"{sig}");
                StopBySignal(sig);
                break;
            case DefaultSignalAction.Continue:
                Logger.LogInformationDeferred("[DeliverSignal] Signal {Sig} default action: continue", $"{sig}");
                ContinueBySignal();
                break;
        }
    }

    internal void TerminateFailedExec()
    {
        if (Exited) return;
        // Publish non-runnable state first, even if a cleanup invariant also fails.
        // Unlike Signal(SIGSEGV), this cannot be blocked, caught, or ignored.
        Exited = true;
        ExitStatus = 128 + (int)Signal.SIGSEGV;
        Status = FiberTaskStatus.Terminated;
        ExecutionMode = TaskExecutionMode.Terminated;
        SignalVforkDone();
        try
        {
            ExitRobustList();
            ClearChildTidAndWake();
        }
        finally
        {
            SyscallManager.FinalizeProcessExit(this, ExitStatus, true, (int)Signal.SIGSEGV, false);
        }
    }

    // Seccomp kill actions cannot be blocked, caught, ignored or suppressed by ptrace.
    internal void SeccompKill(bool wholeProcess)
    {
        if (Exited) return;
        CPU.Stop();
        if (wholeProcess || Process.Threads.Count <= 1)
        {
            TerminateBySignal((int)Signal.SIGSYS, false, reportPtraceEvent: false);
            return;
        }

        SignalVforkDone();
        ExitRobustList();
        ClearChildTidAndWake();
        Exited = true;
        ExitStatus = 128 + (int)Signal.SIGSYS;
        CommonKernel.DetachTask(this);
    }

    internal void SeccompTrap(uint number, uint architecture, int data)
    {
        int sig = (int)Signal.SIGSYS;
        // A synchronous SIGSYS must not be ignored or left blocked.
        if ((SignalMask & (1UL << (sig - 1))) != 0 ||
            (Process.SignalActions.TryGetValue(sig, out var action) && action.Handler == 1))
        {
            SeccompKill(wholeProcess: true);
            return;
        }
        PostSignalInfo(new SigInfo
        {
            Signo = sig, Code = 1, Errno = data, Addr = (uint)SyscallEip,
            ArmFaultAddress = SyscallEip,
            Pid = unchecked((int)number), Uid = architecture
        });
        CPU.Yield();
    }

    private void TerminateBySignal(int sig, bool coreDumped, bool reportPtraceEvent = true)
    {
        if (Exited) return;
        if (reportPtraceEvent && Ptrace is { } state && (state.Options & PtraceOptions.Exit) != 0)
        {
            _ptraceFatalExit = sig;
            _ptraceCoreDumped = coreDumped;
            state.Stop(PtraceStop.Event, (int)Signal.SIGTRAP, PtraceEvent.Exit,
                (uint)(sig | (coreDumped ? 0x80 : 0)));
            return;
        }

        SignalVforkDone();
        ExitRobustList();
        ClearChildTidAndWake();
        Exited = true;
        ExitStatus = 128 + sig;
        Status = FiberTaskStatus.Terminated;
        ExecutionMode = TaskExecutionMode.Terminated;
        SyscallManager.FinalizeProcessExit(this, ExitStatus, true, sig, coreDumped);
    }

    private void StopBySignal(int sig)
    {
        if (Process.State == ProcessState.Zombie || Process.State == ProcessState.Stopped) return;

        Process.State = ProcessState.Stopped;
        Process.HasWaitableStop = true;
        Process.StopSignal = sig;
        Process.HasWaitableContinue = false;
        Process.StateChangeEvent.Set();

        // Put the task in stopped state
        ExecutionMode = TaskExecutionMode.Stopped;
        Status = FiberTaskStatus.Waiting;

        if (Ptrace is { Seized: true } trace)
            trace.Stop(PtraceStop.Event, sig, PtraceEvent.Stop);

        // Wake up parent's wait4
        var ppid = Process.PPID;
        var parentProc = ppid > 0 ? CommonKernel.GetProcess(ppid) : null;
        if (ppid > 0 && SyscallManager.ShouldNotifyParentOfChildStateChange(parentProc))
            CommonKernel.SignalProcessInfo(ppid, (int)Signal.SIGCHLD, new SigInfo
            {
                Signo = (int)Signal.SIGCHLD,
                Pid = Process.TGID,
                Status = sig,
                Code = 5 // CLD_STOPPED
            });
    }

    private void ContinueBySignal()
    {
        // Even if not fully stopped, we might need to clear pending stop signals
        // Clear pending stop signals (SIGSTOP, SIGTSTP, SIGTTIN, SIGTTOU)
        var stopMask = (1UL << 18) | (1UL << 19) | (1UL << 20) | (1UL << 21);
        using (EnterTaskStateScope())
        {
            PendingSignals &= ~stopMask;
            Process.PendingProcessSignals &= ~stopMask;
        }

        if (Process.State != ProcessState.Stopped) return;

        Process.State = ProcessState.Running;
        Process.HasWaitableContinue = true;
        Process.HasWaitableStop = false;
        Process.StateChangeEvent.Set();

        // Restore execution mode
        ExecutionMode = TaskExecutionMode.RunningGuest;

        var ppid = Process.PPID;
        var parentProc = ppid > 0 ? CommonKernel.GetProcess(ppid) : null;
        if (ppid > 0 && SyscallManager.ShouldNotifyParentOfChildStateChange(parentProc))
            CommonKernel.SignalProcessInfo(ppid, (int)Signal.SIGCHLD, new SigInfo
            {
                Signo = (int)Signal.SIGCHLD,
                Pid = Process.TGID,
                Status = (int)Signal.SIGCONT,
                Code = 6 // CLD_CONTINUED
            });

        // Reschedule task
        CommonKernel.Schedule(this);
    }

    internal void FailSignalFrame() => TerminateBySignal((int)Signal.SIGSEGV, false);

    private bool SetupOldSigFrame(uint sp, ref uint esp, int sig, SigAction action, uint retAddr, ulong oldMask,
        SigInfo info)
    {
        // Traditional sigframe:
        // esp+0: retAddr
        // esp+4: sig
        // esp+8: sigcontext
        // sizeof(sigframe) = 732
        // The sigcontext carries a pointer to the FP/SIMD state, which lives
        // below the frame.

        esp = (esp - FpStateSize) & ~0xFu;
        var fpstateAddr = esp;
        if (!WriteFpState(fpstateAddr)) return false;

        esp = ((esp - 736u + 4) & ~0xFu) - 4;
        var sigcontextAddr = esp + 8;

        // Zero out the frame
        if (!CPU.CopyToUser(esp, new byte[736])) return false;

        if (!WriteSigContext(sigcontextAddr, oldMask, fpstateAddr, info)) return false;
        // Linux's old i386 sigframe keeps the high mask word in extramask,
        // after the legacy 624-byte fpstate slot, not in sigcontext.cr2.
        if (!CPU.CopyToUser(esp + 720, BitConverter.GetBytes((uint)(oldMask >> 32)))) return false;

        if (!CPU.CopyToUser(esp + 4, BitConverter.GetBytes(sig))) return false;
        return CPU.CopyToUser(esp, BitConverter.GetBytes(retAddr));
    }

    private const int FpStateSize = 640;
    private const int FpStateLegacyStOffset = 28;   // _st[8], 10 bytes each
    private const int FpStateMagicOffset = 110;     // 0xffff marks a populated area
    private const int FpStateMxcsrOffset = 136;
    private const int FpStateFxsrStOffset = 144;    // _fxsr_st[8], 16 bytes each
    private const int FpStateXmmOffset = 272;       // _xmm[8], 16 bytes each

    private unsafe bool WriteFpState(uint addr)
    {
        var buf = new byte[FpStateSize];
        var s = buf.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(s, X86Native.GetFCW(CPU.State));
        BinaryPrimitives.WriteUInt32LittleEndian(s[4..], X86Native.GetFSW(CPU.State));
        BinaryPrimitives.WriteUInt32LittleEndian(s[8..], X86Native.GetFTW(CPU.State));
        BinaryPrimitives.WriteUInt32LittleEndian(s[FpStateMxcsrOffset..], X86Native.GetMXCSR(CPU.State));
        BinaryPrimitives.WriteUInt16LittleEndian(s[FpStateMagicOffset..], 0xFFFF);

        for (var i = 0; i < 8; i++)
        {
            fixed (byte* legacy = s.Slice(FpStateLegacyStOffset + i * 10, 10))
            {
                X86Native.ReadFPUReg(CPU.State, i, legacy);
            }
            fixed (byte* fxsr = s.Slice(FpStateFxsrStOffset + i * 16, 10))
            {
                X86Native.ReadFPUReg(CPU.State, i, fxsr);
            }
            fixed (byte* xmm = s.Slice(FpStateXmmOffset + i * 16, 16))
            {
                X86Native.ReadXMM(CPU.State, i, xmm);
            }
        }

        return CPU.CopyToUser(addr, buf);
    }

    private unsafe bool ReadFpState(uint addr)
    {
        var buf = new byte[FpStateSize];
        if (!CPU.CopyFromUser(addr, buf)) return false;
        var s = buf.AsSpan();
        if (BinaryPrimitives.ReadUInt16LittleEndian(s[FpStateMagicOffset..]) != 0xFFFF) return true;

        X86Native.SetFCW(CPU.State, (ushort)BinaryPrimitives.ReadUInt32LittleEndian(s));
        X86Native.SetFSW(CPU.State, (ushort)BinaryPrimitives.ReadUInt32LittleEndian(s[4..]));
        X86Native.SetFTW(CPU.State, (ushort)BinaryPrimitives.ReadUInt32LittleEndian(s[8..]));
        X86Native.SetMXCSR(CPU.State, BinaryPrimitives.ReadUInt32LittleEndian(s[FpStateMxcsrOffset..]));

        for (var i = 0; i < 8; i++)
        {
            fixed (byte* fxsr = s.Slice(FpStateFxsrStOffset + i * 16, 10))
            {
                X86Native.WriteFPUReg(CPU.State, i, fxsr);
            }
            fixed (byte* xmm = s.Slice(FpStateXmmOffset + i * 16, 16))
            {
                X86Native.WriteXMM(CPU.State, i, xmm);
            }
        }
        return true;
    }

    /// <summary>
    /// Serializes the guest-visible siginfo_t (128 bytes). Kept separate so the
    /// union layout is testable without delivering a signal.
    /// </summary>
    internal static void WriteSigInfo(byte[] siBuf, SigInfo info)
    {
        BinaryPrimitives.WriteInt32LittleEndian(siBuf.AsSpan(0, 4), info.Signo);
        BinaryPrimitives.WriteInt32LittleEndian(siBuf.AsSpan(4, 4), info.Errno);
        BinaryPrimitives.WriteInt32LittleEndian(siBuf.AsSpan(8, 4), info.Code);

        if (info.Signo == (int)Signal.SIGSYS && info.Code == 1)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(siBuf.AsSpan(12, 4), info.Addr);
            BinaryPrimitives.WriteInt32LittleEndian(siBuf.AsSpan(16, 4), info.Pid);
            BinaryPrimitives.WriteUInt32LittleEndian(siBuf.AsSpan(20, 4), info.Uid);
            return;
        }
        if (info.HasAddr)
        {
            // Fault signals: si_addr shares the union at offset 12. Offset 16 is
            // si_addr_lsb on newer kernels; the emulator reports no low bits.
            BinaryPrimitives.WriteUInt32LittleEndian(siBuf.AsSpan(12, 4), info.Addr);
            BinaryPrimitives.WriteUInt32LittleEndian(siBuf.AsSpan(16, 4), 0);
        }
        else if (info.HasFdPayload)
        {
            // SIGPOLL/SIGIO: si_band (long, 4 bytes) then si_fd.
            BinaryPrimitives.WriteInt32LittleEndian(siBuf.AsSpan(12, 4), (int)info.Band);
            BinaryPrimitives.WriteInt32LittleEndian(siBuf.AsSpan(16, 4), info.Fd);
        }
        else
        {
            BinaryPrimitives.WriteInt32LittleEndian(siBuf.AsSpan(12, 4), info.Pid);
            BinaryPrimitives.WriteUInt32LittleEndian(siBuf.AsSpan(16, 4), info.Uid);
        }

        BinaryPrimitives.WriteUInt64LittleEndian(siBuf.AsSpan(20, 8), info.Value);
    }

    private bool SetupSigContext(uint sp, ref uint esp, int sig, SigAction action, uint retAddr, ulong oldMask,
        SigInfo info)
    {
        // Reserve the floating-point state area first; sigcontext.fpstate points
        // at it and the guest signal handler is free to modify it.
        esp = (esp - FpStateSize) & ~0xFu;
        var fpstateAddr = esp;
        if (!WriteFpState(fpstateAddr)) return false;

        // Linux i386 rt_sigframe: ret/sig/pinfo/puc (16), siginfo (128),
        // ucontext (116), retcode (8). Handler entry ESP is 12 mod 16.
        esp = ((esp - 268u + 4) & ~0xFu) - 4;
        if (!CPU.CopyToUser(esp, new byte[268])) return false;
        var siginfoAddr = esp + 16;
        var ucontextAddr = esp + 144;
        uint mcontextOffset = 4 + 4 + 12;

        var header = new byte[20]; // uc_flags, uc_link, uc_stack (i386 stack_t)
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), (uint)AltStackSp);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(12), AltStackFlags);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(16), (uint)AltStackSize);
        if (!CPU.CopyToUser(ucontextAddr, header)) return false;

        if (!WriteSigContext(ucontextAddr + mcontextOffset, oldMask, fpstateAddr, info)) return false;

        // Populate SigInfo (128 bytes)
        var siBuf = new byte[128];
        WriteSigInfo(siBuf, info);
        if (!CPU.CopyToUser(siginfoAddr, siBuf)) return false;

        // Populate UContext uc_sigmask (offset 108)
        var maskBuf = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(maskBuf, oldMask);
        if (!CPU.CopyToUser(ucontextAddr + 108, maskBuf)) return false;

        if (!CPU.CopyToUser(esp + 12, BitConverter.GetBytes(ucontextAddr))) return false;
        if (!CPU.CopyToUser(esp + 8, BitConverter.GetBytes(siginfoAddr))) return false;
        if (!CPU.CopyToUser(esp + 4, BitConverter.GetBytes(sig))) return false;
        return CPU.CopyToUser(esp, BitConverter.GetBytes(retAddr));
    }

    public bool RestoreSigContext(uint addr)
    {
        /*
         * Reference: struct sigcontext_32 from Linux UAPI (arch/x86/include/uapi/asm/sigcontext.h)
         *
         * struct sigcontext_32 {
         *    __u16 gs, __gsh;          // 0
         *    __u16 fs, __fsh;          // 4
         *    __u16 es, __esh;          // 8
         *    __u16 ds, __dsh;          // 12
         *    __u32 di;                 // 16
         *    __u32 si;                 // 20
         *    __u32 bp;                 // 24
         *    __u32 sp;                 // 28
         *    __u32 bx;                 // 32
         *    __u32 dx;                 // 36
         *    __u32 cx;                 // 40
         *    __u32 ax;                 // 44
         *    __u32 trapno;             // 48
         *    __u32 err;                // 52
         *    __u32 ip;                 // 56
         *    __u16 cs, __csh;          // 60
         *    __u32 flags;              // 64
         *    __u32 sp_at_signal;       // 68 (UESP)
         *    __u16 ss, __ssh;          // 72
         *    __u32 fpstate;            // 76
         *    __u32 oldmask;            // 80
         *    __u32 cr2;                // 84
         * };
         */
        var buf = new byte[88];
        if (!CPU.CopyFromUser(addr, buf)) return false;
        var s = new ReadOnlySpan<byte>(buf);
        var fpstate = BinaryPrimitives.ReadUInt32LittleEndian(s[76..]);
        if (fpstate != 0 && !ReadFpState(fpstate)) return false;

        // General Registers
        CPU.RegWrite(Reg.EDI, BinaryPrimitives.ReadUInt32LittleEndian(s[16..]));
        CPU.RegWrite(Reg.ESI, BinaryPrimitives.ReadUInt32LittleEndian(s[20..]));
        CPU.RegWrite(Reg.EBP, BinaryPrimitives.ReadUInt32LittleEndian(s[24..]));
        CPU.RegWrite(Reg.EBX, BinaryPrimitives.ReadUInt32LittleEndian(s[32..]));
        CPU.RegWrite(Reg.EDX, BinaryPrimitives.ReadUInt32LittleEndian(s[36..]));
        CPU.RegWrite(Reg.ECX, BinaryPrimitives.ReadUInt32LittleEndian(s[40..]));
        CPU.RegWrite(Reg.EAX, BinaryPrimitives.ReadUInt32LittleEndian(s[44..]));
        Logger.LogInformationDeferred("[RestoreSigContext] addr=0x{Addr:x} EAX=0x{EAX:X}", $"{addr}{CPU.RegRead(Reg.EAX)}");

        // IP, Flags, SP
        CPU.Eip = BinaryPrimitives.ReadUInt32LittleEndian(s[56..]);
        CPU.Eflags = BinaryPrimitives.ReadUInt32LittleEndian(s[64..]);
        CPU.RegWrite(Reg.ESP, BinaryPrimitives.ReadUInt32LittleEndian(s[68..])); // UESP

        // Restore signal mask
        if (buf.Length >= 88)
        {
            // The caller restores the high word from extramask (old frame) or
            // uc_sigmask (RT frame). cr2 is a fault address, never mask storage.
            var oldSignalMask = SignalMask;
            SignalMask = BinaryPrimitives.ReadUInt32LittleEndian(s[80..]);
            Logger.LogDebugDeferred("[RestoreSigContext] Restored SignalMask {SignalMask}, before {OldSignalMask}", $"{SignalMask}{oldSignalMask}");
        }

        return true;
    }

    private bool WriteSigContext(uint addr, ulong oldMask, uint fpstateAddr, SigInfo info)
    {
        /*
         * Reference: struct sigcontext_32 from Linux UAPI (arch/x86/include/uapi/asm/sigcontext.h)
         * (See documentation in RestoreSigContext for full layout)
         */
        try
        {
            var buf = new byte[88];
            var s = buf.AsSpan();

            // Segments (dummy for now)
            BinaryPrimitives.WriteUInt32LittleEndian(s[..], 0); // GS
            BinaryPrimitives.WriteUInt32LittleEndian(s[4..], 0); // FS
            BinaryPrimitives.WriteUInt32LittleEndian(s[8..], 0); // ES
            BinaryPrimitives.WriteUInt32LittleEndian(s[12..], 0x2B); // DS (user data)

            BinaryPrimitives.WriteUInt32LittleEndian(s[16..], CPU.RegRead(Reg.EDI));
            BinaryPrimitives.WriteUInt32LittleEndian(s[20..], CPU.RegRead(Reg.ESI));
            BinaryPrimitives.WriteUInt32LittleEndian(s[24..], CPU.RegRead(Reg.EBP));
            BinaryPrimitives.WriteUInt32LittleEndian(s[28..], CPU.RegRead(Reg.ESP));
            BinaryPrimitives.WriteUInt32LittleEndian(s[32..], CPU.RegRead(Reg.EBX));
            BinaryPrimitives.WriteUInt32LittleEndian(s[36..], CPU.RegRead(Reg.EDX));
            BinaryPrimitives.WriteUInt32LittleEndian(s[40..], CPU.RegRead(Reg.ECX));
            BinaryPrimitives.WriteUInt32LittleEndian(s[44..], CPU.RegRead(Reg.EAX));
            Logger.LogInformationDeferred("[WriteSigContext] addr=0x{Addr:x} EAX=0x{EAX:X}", $"{addr}{CPU.RegRead(Reg.EAX)}");

            BinaryPrimitives.WriteUInt32LittleEndian(s[48..], info.TrapNumber);
            BinaryPrimitives.WriteUInt32LittleEndian(s[52..], info.TrapError);
            BinaryPrimitives.WriteUInt32LittleEndian(s[56..], CPU.Eip);
            BinaryPrimitives.WriteUInt32LittleEndian(s[60..], 0x23); // CS (user code)
            BinaryPrimitives.WriteUInt32LittleEndian(s[64..], CPU.Eflags);
            BinaryPrimitives.WriteUInt32LittleEndian(s[68..], CPU.RegRead(Reg.ESP)); // sp_at_signal (UESP)
            BinaryPrimitives.WriteUInt32LittleEndian(s[72..], 0x2B); // SS
            BinaryPrimitives.WriteUInt32LittleEndian(s[76..], fpstateAddr); // fpstate

            BinaryPrimitives.WriteUInt32LittleEndian(s[80..], (uint)oldMask);
            BinaryPrimitives.WriteUInt32LittleEndian(s[84..], info.FaultCr2);

            return CPU.CopyToUser(addr, buf);
        }
        catch
        {
            return false;
        }
    }

    public bool TryEnterGuestRun()
    {
        return !Exited &&
               Process.State != ProcessState.Stopped &&
               PendingSyscall == null &&
               !_hasPendingAsyncSyscallCompletion &&
               Continuation == null &&
               ExecutionMode == TaskExecutionMode.RunningGuest;
    }

    // On a cooperative CPU, an unlocker can otherwise run straight from a
    // successful FUTEX_WAKE into reacquiring the word before its waiter gets
    // any guest instructions. End this slice, without changing futex results.
    internal void YieldAfterFutexWake()
    {
        if (CommonKernel.AArch64VirtualCpuCount != 1 || CommonKernel.I386VirtualCpuCount != 1 ||
            !ReferenceEquals(Process.RunningTask, this))
            return;

        _yieldAfterFutexWake = true;
        CPU.Yield();
    }

    // Called by KernelScheduler once per time-slice.
    //
    // Design invariant: every path that sets task.Continuation or task.PendingSyscall
    // MUST eventually call CommonKernel.Schedule(this) to re-queue the task when it wants
    // to resume. RunSlice itself never re-queues — it just arranges state and returns.
    //
    // RunSlice is always called with Status == Running (enforced by the scheduler).
    // When it returns, the task must be in one of: Waiting, Ready, or Terminated.
    public void RunSlice(int instructionLimit = 10_000_000)
    {
        CommonKernel.CurrentTask = this;
        try
        {
#if FIBER_AARCH64_SMP || FIBER_I386_SMP
            PrepareGuestSlice(out var ready, out var stepping);
            if (ready) RunPreparedGuestSlice(instructionLimit, stepping);
        }
        finally
        {
            CommonKernel.CurrentTask = null;
        }
    }

    // The SMP scheduler prepares and completes tasks on the owner thread around a parallel run.
    // An SMP-disabled build compiles these phases into RunSlice.
    internal void PrepareGuestSlice(out bool ready, out bool stepping)
    {
        ready = false;
        stepping = false;
#endif
            if (PtraceParked()) return;
            ProcessAddressSpaceSync.SyncEngineBeforeRun(Process.Mem, CPU, Process);

            // We must NOT process pending signals if we are in the middle of waiting
            // for an async syscall to finish its C# awaiter (or its continuation).
            // If we deliver the signal now, it will save the PRE-SYSCALL completion EAX (SyscallNr)
            // and then HandleAsyncSyscall will deliver it AGAIN with the POST-SYSCALL EAX (-EINTR)
            // creating a nested sigreturn that restores SyscallNr and causes userspace to read the
            // wrong return value (like returning 240 instead of -4).
            if (PendingSyscall == null && Continuation == null && !HasPendingAsyncSyscallCompletion())
            {
                if (PtraceReportSyscallCompletion() || PtraceBeforeGuestRun()) return;
                ProcessPendingSignals();
            }
            if (Exited || PtraceParked()) return;

            if (_pendingFilePage != null)
            {
                ExecutionMode = TaskExecutionMode.WaitingFilePage;
                Status = FiberTaskStatus.Waiting;
                return;
            }

            // ── Phase 1: Resume a stored continuation ────────────────────────────────
            // A Continuation is set when an awaiter (e.g. EpollAwaiter, PollAwaiter)
            // has completed an async wait and wants the task to advance its syscall
            // state machine by one step. The continuation itself is responsible for
            // deciding what happens next:
            //   • If the syscall is done → it calls CommonKernel.Schedule(this)
            //     which sets Status = Ready and re-queues us.
            //   • If the syscall needs to wait again → it leaves Status = Waiting.
            // Either way we just return after invoking it.
            if (Continuation != null)
            {
                var c = Continuation;
                Continuation = null;
                ExecutionMode = TaskExecutionMode.WaitingContinuation;
                try
                {
                    c?.Invoke();
                }
                catch (Exception ex)
                {
                    Logger.LogErrorDeferred(ex,
                        "[RunSlice] Continuation crashed. Terminating task TID={Tid} PID={Pid} mode={Mode}",
                        $"{TID}{PID}{ExecutionMode}");
                    TerminateBySignal((int)Signal.SIGSEGV, false);
                    return;
                }

                // Ensure we are not left in Running state — the continuation should
                // have set us to Ready (via Schedule) or Waiting. If it forgot, park.
                if (Status == FiberTaskStatus.Running)
                    Status = FiberTaskStatus.Waiting;
                return;
            }

            // ── Phase 1.5: Consume a completed async syscall on the task itself ─────────
            if (TryTakePendingAsyncSyscallCompletion(out var asyncResult, out var asyncError))
            {
                ExecutionMode = TaskExecutionMode.WaitingAsyncSyscall;
                FinalizeAsyncSyscall(asyncResult, asyncError);
                if (Status == FiberTaskStatus.Running)
                    Status = FiberTaskStatus.Waiting;
                return;
            }

            // ── Phase 2: Kick off a pending async syscall ─────────────────────────────
            // PendingSyscall is the ValueTask<int> installed by the syscall handler
            // (via Engine.Yield) before the CPU yields. HandleAsyncSyscall() drives it
            // to completion on the scheduler thread, then calls
            // CommonKernel.Schedule(this). Until that happens the task stays Waiting.
            //
            // NOTE: HandleAsyncSyscall handles -ERESTARTSYS + signal delivery internally
            // (mirroring Linux's do_signal), so there is no race with ProcessPendingSignals.
            if (PendingSyscall != null)
            {
                ExecutionMode = TaskExecutionMode.WaitingAsyncSyscall;
                Status = FiberTaskStatus.Waiting;
                FiberTaskLog.RunSlicePendingSyscall(Logger, TID, _handlingAsyncSyscall, Status, ExecutionMode);
                if (!_handlingAsyncSyscall)
                {
                    FiberTaskLog.RunSliceStartHandleAsyncPhase2(Logger, TID);
                    HandleAsyncSyscall();
                }
                else
                {
                    FiberTaskLog.RunSliceSkipHandleAsyncPhase2(Logger, TID);
                }

                return;
            }

            // ── Phase 3: Guard — verify we can actually run guest code ─────────────────
            if (!TryEnterGuestRun())
            {
                // TryEnterGuestRun returns false if any of the following holds:
                //   • task has exited
                //   • process is SIGSTOP-stopped
                //   • ExecutionMode != RunningGuest
                // Park appropriately; the something external (signal, resume) will
                // re-queue us when conditions change.
                if (Exited)
                {
                    Status = FiberTaskStatus.Terminated;
                    ExecutionMode = TaskExecutionMode.Terminated;
                }
                else if (Process.State == ProcessState.Stopped)
                {
                    Status = FiberTaskStatus.Waiting;
                    ExecutionMode = TaskExecutionMode.Stopped;
                }
                else if (Status == FiberTaskStatus.Running)
                {
                    Status = FiberTaskStatus.Waiting;
                }

                return;
            }

#if FIBER_AARCH64_SMP || FIBER_I386_SMP
        stepping = Ptrace?.SingleStep == true;
        PtraceInSyscall = false;
        ready = true;
    }

    internal void RunPreparedGuestSlice(int instructionLimit, bool stepping, Action? afterNativeRun = null)
    {
#endif
            // ── Phase 4: Execute guest instructions ───────────────────────────────────
            if (Process.Syscalls?.Strace == true)
                Logger.LogTraceDeferred("[RunSlice] Enter Run, PC=0x{Pc:X} result=0x{Result:X}", $"{CPU.InstructionPointer}{CPU.ReturnValue}");

#if !FIBER_AARCH64_SMP && !FIBER_I386_SMP
            var stepping = Ptrace?.SingleStep == true;
            PtraceInSyscall = false;
#endif
            BeginGuestCpuAccounting();
            try
            {
#if FIBER_AARCH64_SMP || FIBER_I386_SMP
#if FIBER_AARCH64_SMP
                if (CPU.IsAArch64) CommonKernel.RunSoloAArch64Slice(this, (ulong)instructionLimit, stepping);
                else
#endif
                {
                    LastVirtualCpu = System.Numerics.BitOperations.TrailingZeroCount(AllowedCpus);
                    LastGuestHostThreadId = Environment.CurrentManagedThreadId;
#if FIBER_I386_SMP
                    CPU.SetI386VirtualCpuTopology((uint)LastVirtualCpu, (uint)CommonKernel.I386VirtualCpuCount);
                    if (Ptrace != null) CPU.ClearI386OwnerWindow();
#endif
                    if (stepping) CPU.Step();
#if FIBER_I386_SMP
                    else if (!CommonKernel.TryRunI386OwnerWindow(this, (ulong)instructionLimit))
#else
                    else
#endif
                        CPU.RunSlice((ulong)instructionLimit);
                }
#else
                if (stepping) CPU.Step();
                else CPU.RunSlice((ulong)instructionLimit);
#endif
            }
            finally
            {
                EndGuestCpuAccounting();
                _failedFilePage = null;
#if FIBER_AARCH64_SMP && FIBER_GUEST_I386
                afterNativeRun?.Invoke();
#endif
            }

#if FIBER_AARCH64_SMP || FIBER_I386_SMP
        CompleteGuestSlice(stepping);
    }

    // Worker preference is independent of the guest CPU and its affinity mask.
#if FIBER_AARCH64_SMP
    internal int PreferredVirtualCpu { get; set; } = -1;
#endif
    internal int LastGuestHostThreadId { get; set; }

#if FIBER_I386_SMP
    internal void CompleteParallelI386Slice()
    {
        if (CPU.CompleteDeferredI386Service())
        {
            if (Status != FiberTaskStatus.Running || PtraceParked())
            {
                CPU.ClearI386OwnerWindow();
                return;
            }
            if (!TryEnterGuestRun())
            {
                CPU.ClearI386OwnerWindow();
                CommonKernel.Schedule(this);
                return;
            }

            ProcessAddressSpaceSync.SyncEngineBeforeRun(Process.Mem, CPU, Process);
            BeginGuestCpuAccounting();
            try
            {
                CPU.RetryI386InstructionOnOwner(Process.Mem);
            }
            finally
            {
                EndGuestCpuAccounting();
            }
        }
        _failedFilePage = null;
        CompleteGuestSlice(false);
    }
#endif

#if FIBER_AARCH64_SMP
    internal void CompleteParallelGuestSlice(bool stepping)
    {
        try
        {
            if (CPU.CompleteDeferredGuestService())
            {
                if (Status != FiberTaskStatus.Running || PtraceParked()) return;
                if (!TryEnterGuestRun())
                {
                    CommonKernel.Schedule(this);
                    return;
                }

                // Write protection for another address space's executable mapping
                // is rearmed between slices. Resolve the fault and retry the transfer
                // in one owner-thread slice so it can retire before rearming.
                ProcessAddressSpaceSync.SyncEngineBeforeRun(Process.Mem, CPU, Process);
                RunPreparedGuestSlice(1, stepping);
                return;
            }

            _failedFilePage = null;
            CompleteGuestSlice(stepping);
        }
        finally
        {
            CPU.DiscardPreparedDemandZeroPage();
        }
    }
#endif

    private void CompleteGuestSlice(bool stepping)
    {
#endif
            var yieldAfterFutexWake = _yieldAfterFutexWake;
            _yieldAfterFutexWake = false;
            if (Process.Syscalls?.Strace == true)
                Logger.LogTraceDeferred("[RunSlice] Exit Run, PC=0x{Pc:X} result=0x{Result:X}", $"{CPU.InstructionPointer}{CPU.ReturnValue}");

            if (Exited)
            {
                Status = FiberTaskStatus.Terminated;
                ExecutionMode = TaskExecutionMode.Terminated;
                return;
            }

            if (_pendingFilePage is { } fault)
            {
                ExecutionMode = TaskExecutionMode.WaitingFilePage;
                Status = FiberTaskStatus.Waiting;
                _ = ReadFilePageAsync(fault);
                return;
            }

            if (PtraceParked()) return;
            if (stepping && Ptrace is { SingleStep: true } trace &&
                CPU.Status is EmuStatus.Running or EmuStatus.Stopped or EmuStatus.Yield &&
                PendingSyscall == null && !_pendingFaultFromInterrupt &&
                (GetVisiblePendingSignals() & ~SignalMask) == 0)
            {
                PtraceStepComplete(trace);
                return;
            }

            // ── Phase 5: Dispatch on CPU exit reason ──────────────────────────────────
            // CPU.Status tells us WHY Run() returned:
            //   Yield   — guest executed INT 0x80 (syscall) or called sched_yield.
            //   Running — instruction quota exhausted; yield to other tasks.
            //   Fault   — unrecoverable CPU exception.
            switch (CPU.Status)
            {
                case EmuStatus.Yield when PendingSyscall != null:
                    // Syscall handler installed a PendingSyscall before yielding.
                    // Start driving it asynchronously; task parks until done.
                    ExecutionMode = TaskExecutionMode.WaitingAsyncSyscall;
                    Status = FiberTaskStatus.Waiting;
                    FiberTaskLog.RunSliceYieldedWithPendingSyscall(Logger, TID, _handlingAsyncSyscall);
                    if (!_handlingAsyncSyscall)
                    {
                        FiberTaskLog.RunSliceStartHandleAsyncYield(Logger, TID);
                        HandleAsyncSyscall();
                    }
                    else
                    {
                        FiberTaskLog.RunSliceSkipHandleAsyncYield(Logger, TID);
                    }

                    break;

                case EmuStatus.Yield when _pendingFaultFromInterrupt:
                    // Yielded due to a #UD or other fault interrupt handled in C#
                    _pendingFaultFromInterrupt = false;
                    HandleCpuFault();
                    break;

                case EmuStatus.Yield:
                case EmuStatus.CachePressure:
                case EmuStatus.Running: // instruction quota exhausted
                    // Normal yield (quota or explicit sched_yield if implemented)
                    // Re-queue so other tasks get a turn
                    ClearInteractiveBurst();
                    Status = FiberTaskStatus.Ready;
                    if (yieldAfterFutexWake)
                        CommonKernel.DeferFutexWaker(this);
                    else
                        CommonKernel.Schedule(this);
                    break;

                case EmuStatus.Fault:
                    HandleCpuFault();
                    break;

                default:
                    // Unknown status — re-queue defensively so we don't livelock.
                    CommonKernel.Schedule(this);
                    break;
            }
#if !FIBER_AARCH64_SMP && !FIBER_I386_SMP
        }
        finally
        {
            CommonKernel.CurrentTask = null;
        }
#endif
    }

    // Handles an unrecoverable CPU fault (e.g. unmapped page, illegal memory access).
    // Logs register state, delivers SIGSEGV, and marks the task Terminated.
    private void HandleCpuFault()
    {
        if (_pendingMemoryFaultSignal is { } postedSignal)
        {
            // The memory fault callback already selected SIGBUS or SIGSEGV.
            // A subsequent native #PF/Yield is the same fault, not a second
            // SIGSEGV that should be delivered inside the SIGBUS handler.
            _pendingMemoryFaultSignal = null;
            _pendingFaultFromInterrupt = false;
            if (ForceDefaultForSynchronousFault((int)postedSignal)) return;
            Status = FiberTaskStatus.Ready;
            CommonKernel.Schedule(this);
            return;
        }

        var vector = CPU.FaultVector;
        var sig = vector switch
        {
            0 => Signal.SIGFPE,
            3 => Signal.SIGTRAP,
            6 => Signal.SIGILL,
            11 => Signal.SIGBUS,
            12 => Signal.SIGBUS,
            13 => Signal.SIGSEGV,
            14 => Signal.SIGSEGV,
            _ => Signal.SIGILL
        };

        var faultName = CPU.IsAArch64 ? vector switch
        {
            3 => "BRK", 6 => "undefined instruction", 11 => "alignment fault",
            14 => "memory fault", _ => $"exception {vector}"
        } : vector switch
        {
            0 => "#DE (Divide Error)",
            6 => "#UD (Invalid Opcode)",
            13 => "#GP (General Protection Fault)",
            14 => "#PF (Page Fault)",
            _ => $"Vector {vector}"
        };

        Logger.LogWarningDeferred("CPU Fault detected: {FaultName} at PC=0x{EIP:X}. Delivering {Sig}.",
            $"{faultName}{CPU.InstructionPointer}{sig}");
        LogGuestExecutionDiagnostics($"cpu fault {faultName}");

        if (ForceDefaultForSynchronousFault((int)sig)) return;

        if (vector == 6 && CPU.InstructionPointer <= uint.MaxValue)
        {
            var ip = (uint)CPU.InstructionPointer;
            var bytes = new byte[16];
            if (CPU.CopyFromUser(ip, bytes))
            {
                var hex = BitConverter.ToString(bytes).Replace("-", " ");
                var vma = Process.Mem.FindVmArea(ip);
                Logger.LogInformationDeferred("#UD bytes @0x{EIP:X}: {Bytes} (VMA={Vma}, range=0x{Start:X}-0x{End:X})",
                    $"{ip}{hex}{vma?.Name ?? "<unknown>"}{vma?.Start ?? 0}{vma?.End ?? 0}");
            }
            else
            {
                Logger.LogInformationDeferred("#UD bytes @0x{EIP:X}: <unreadable>", $"{ip}");
            }
        }

        // Deliver the signal!
        PostSignalInfo(new SigInfo
        {
            Signo = (int)sig,
            Code = CPU.IsAArch64 ? 1 : vector switch { 0 => 1, 6 => 2, 13 => 128, _ => 2 },
            HasAddr = true,
            Addr = CPU.IsAArch64 ? 0 : vector is 0 or 6 ? CPU.Eip : vector == 14 ? X86Native.GetFaultAddress(CPU.State) : 0,
            ArmFaultAddress = CPU.IsAArch64 ? (vector is 11 or 14 ? CPU.ReadArmRegister(37) : CPU.InstructionPointer) : null,
            TrapNumber = (uint)vector,
            FaultCr2 = vector == 14 ? X86Native.GetFaultAddress(CPU.State) : 0
        });

        // Re-schedule to allow signal processing (either handler or default action)
        Status = FiberTaskStatus.Ready;
        CommonKernel.Schedule(this);
    }

    private bool ForceDefaultForSynchronousFault(int signal)
    {
        if (!MustForceDefaultForSynchronousFault(signal)) return false;

        if (Ptrace != null)
        {
            // Synchronous faults remain visible to a tracer even if the guest masked or ignored them.
            SignalMask &= ~(1UL << (signal - 1));
            Process.SignalActions.Remove(signal);
            return false;
        }

        Logger.LogWarningDeferred("Synchronous fault signal {Sig} is blocked or ignored; forcing default action.", $"{signal}");
        ApplyDefaultSignalAction(signal, GetDefaultSignalAction(signal));
        return true;
    }

    private bool MustForceDefaultForSynchronousFault(int sig)
    {
        if (sig != (int)Signal.SIGBUS &&
            sig != (int)Signal.SIGFPE &&
            sig != (int)Signal.SIGILL &&
            sig != (int)Signal.SIGSEGV)
            return false;

        var mask = 1UL << (sig - 1);
        using (EnterTaskStateScope())
        {
            if ((SignalMask & mask) != 0) return true;
            if (Process.SignalActions.TryGetValue(sig, out var action) && action.Handler == 1) return true;
        }

        return false;
    }

    internal void LogGuestExecutionDiagnostics(string reason, ulong? focusAddr = null)
    {
        var depth = Interlocked.Increment(ref _faultDiagnosticsDepth);
        try
        {
            if (depth > 1)
            {
                Logger.LogWarningDeferred("[FaultDiag] Re-entrant guest fault diagnostics suppressed for TID={Tid}", $"{TID}");
                return;
            }

            if (CPU.IsAArch64)
            {
                Logger.LogInformationDeferred("[FaultDiag] TID={Tid} {Reason} PC={Pc:X} SP={Sp:X} LR={Lr:X}",
                    $"{TID}{reason}{CPU.InstructionPointer}{CPU.StackPointer}{CPU.ReadArmRegister(30)}");
                LogInstructionBytes(CPU.InstructionPointer);
                return;
            }
            var eip = CPU.Eip;
            var esp = CPU.RegRead(Reg.ESP);
            var ebp = CPU.RegRead(Reg.EBP);
            Logger.LogInformationDeferred("[FaultDiag] TID={Tid} PID={Pid} reason={Reason}", $"{TID}{PID}{reason}");
            if (focusAddr.HasValue)
                Logger.LogInformationDeferred("[FaultDiag] Focus address: 0x{Addr:X8}", $"{focusAddr.Value}");

            Logger.LogInformationDeferred("CPU State: {CPU}", $"{CPU.ToString()}");
            var stats = CPU.DumpStats();
            if (!string.IsNullOrEmpty(stats))
                Logger.LogInformationDeferred("Native Stats:\n{Stats}", $"{stats}");

            LogAddressContext("EIP", eip);
            LogAddressContext("ESP", esp);
            LogAddressContext("EBP", ebp);
            LogInstructionBytes(eip);
            LogStackWords(esp);
            LogStackReturnCandidates(esp);
            LogFramePointerBacktrace(ebp);
        }
        finally
        {
            Interlocked.Decrement(ref _faultDiagnosticsDepth);
        }
    }

    private void LogInstructionBytes(ulong eip)
    {
        var bytes = new byte[16];
        var copied = CPU.CopyFromUserNoFault(eip, bytes);
        if (copied <= 0)
        {
            Logger.LogInformationDeferred("[FaultDiag] Code bytes @EIP=0x{Eip:X8}: <unreadable>", $"{eip}");
            return;
        }

        var hex = BitConverter.ToString(bytes, 0, copied).Replace("-", " ");
        Logger.LogInformationDeferred("[FaultDiag] Code bytes @EIP=0x{Eip:X8}: {Bytes}", $"{eip}{hex}");
    }

    private void LogStackWords(uint esp)
    {
        var stackBuf = new byte[FaultStackWordCount * sizeof(uint)];
        var copied = CPU.CopyFromUserNoFault(esp, stackBuf);
        if (copied <= 0)
        {
            Logger.LogInformationDeferred("[FaultDiag] Stack words @ESP=0x{Esp:X8}: <unreadable>", $"{esp}");
            return;
        }

        var wordCount = copied / sizeof(uint);
        var parts = new string[wordCount];
        for (var i = 0; i < wordCount; i++)
        {
            var value = BinaryPrimitives.ReadUInt32LittleEndian(stackBuf.AsSpan(i * sizeof(uint), sizeof(uint)));
            parts[i] = $"[{i}]={value:X8}";
        }

        Logger.LogInformationDeferred("[FaultDiag] Stack words @ESP=0x{Esp:X8}: {Words}", $"{esp}{string.Join(", ", parts)}");
    }

    private void LogStackReturnCandidates(uint esp)
    {
        var stackBuf = new byte[FaultStackWordCount * sizeof(uint)];
        var copied = CPU.CopyFromUserNoFault(esp, stackBuf);
        var wordCount = copied / sizeof(uint);
        for (var i = 0; i < wordCount; i++)
        {
            var candidate = BinaryPrimitives.ReadUInt32LittleEndian(stackBuf.AsSpan(i * sizeof(uint), sizeof(uint)));
            var vma = Process.Mem.FindVmArea(candidate);
            if (vma == null || (vma.Perms & Protection.Exec) == 0)
                continue;

            Logger.LogInformationDeferred(
                "[FaultDiag] Stack return candidate #{Index}: 0x{Addr:X8} -> {VmaName} [0x{Start:X8}-0x{End:X8}) perms={Perms}",
                $"{i}{candidate}{FormatVmaName(vma)}{vma.Start}{vma.End}{vma.Perms}");
        }
    }

    private void LogFramePointerBacktrace(uint ebp)
    {
        if (ebp == 0)
        {
            Logger.LogInformation("[FaultDiag] Frame-pointer backtrace: <EBP is zero>");
            return;
        }

        var previousEbp = 0u;
        for (var frame = 0; frame < FaultBacktraceMaxFrames; frame++)
        {
            var buf = new byte[8];
            var copied = CPU.CopyFromUserNoFault(ebp, buf);
            if (copied < buf.Length)
            {
                Logger.LogInformationDeferred(
                    "[FaultDiag] Frame #{Frame}: EBP=0x{Ebp:X8} <unreadable {Copied}/{Total} bytes>",
                    $"{frame}{ebp}{copied}{buf.Length}");
                break;
            }

            var nextEbp = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(0, 4));
            var returnAddress = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(4, 4));
            var vma = Process.Mem.FindVmArea(returnAddress);
            Logger.LogInformationDeferred(
                "[FaultDiag] Frame #{Frame}: EBP=0x{Ebp:X8} RET=0x{Ret:X8} -> {Location}",
                $"{frame}{ebp}{returnAddress}{FormatAddressLocation(vma, returnAddress)}");

            if (nextEbp == 0)
            {
                Logger.LogInformationDeferred("[FaultDiag] Frame #{Frame}: end of EBP chain", $"{frame}");
                break;
            }

            if (nextEbp <= ebp || nextEbp == previousEbp)
            {
                Logger.LogInformationDeferred(
                    "[FaultDiag] Frame #{Frame}: invalid next EBP 0x{NextEbp:X8}, stopping unwind",
                    $"{frame}{nextEbp}");
                break;
            }

            previousEbp = ebp;
            ebp = nextEbp;
        }
    }

    private void LogAddressContext(string label, uint address)
    {
        var vma = Process.Mem.FindVmArea(address);
        Logger.LogInformationDeferred("[FaultDiag] {Label}=0x{Addr:X8} -> {Location}",
            $"{label}{address}{FormatAddressLocation(vma, address)}");
    }

    private static string FormatAddressLocation(VmArea? vma, uint address)
    {
        if (vma == null)
            return "<unmapped>";

        var filePath = vma.File != null ? $" path={vma.File.GetBestEffortPath()}" : string.Empty;
        return
            $"{FormatVmaName(vma)} [0x{vma.Start:X8}-0x{vma.End:X8}) perms={vma.Perms} offset=0x{address - vma.Start:X}{filePath}";
    }

    private static string FormatVmaName(VmArea vma)
    {
        return string.IsNullOrWhiteSpace(vma.Name) ? "<anonymous>" : vma.Name;
    }

    internal enum SignalWaitKind
    {
        None,
        WaitSet,
        Interrupting
    }

    public readonly struct WaitToken
    {
        internal WaitToken(FiberTask owner, long id)
        {
            Owner = owner;
            Id = id;
        }

        public FiberTask? Owner { get; }
        public long Id { get; }

        internal bool Matches(FiberTask task, long activeWaitId)
        {
            return ReferenceEquals(Owner, task) && Id != 0 && Id == activeWaitId;
        }
    }

    private enum DefaultSignalAction
    {
        Ignore,
        Terminate,
        Core,
        Stop,
        Continue
    }

    // Single-thread scheduling model: keep using-scope syntax so future locking
    // can be introduced centrally without changing call sites.
    private readonly struct TaskStateScope : IDisposable
    {
        public void Dispose()
        {
        }
    }

#pragma warning disable CS1998 // Async method lacks await operators
    public async ValueTask<FiberTask> Clone(int flags, ulong stackPtr, ulong ptidPtr, ulong tlsPtr, ulong ctidPtr)
    {
        const int CLONE_VM = 0x00000100;
        const int CLONE_FS = (int)LinuxConstants.CLONE_FS;
        const int CLONE_FILES = 0x00000400;
        const int CLONE_VFORK = 0x00004000;
        const int CLONE_PARENT = (int)LinuxConstants.CLONE_PARENT;
        const int CLONE_THREAD = 0x00010000;
        const int CLONE_SETTLS = 0x00080000;
        const int CLONE_PARENT_SETTID = (int)LinuxConstants.CLONE_PARENT_SETTID;
        const int CLONE_CHILD_CLEARTID = 0x00200000;
        const int CLONE_CHILD_SETTID = 0x01000000;

        var cloneVm = (flags & CLONE_VM) != 0;
        var cloneFs = (flags & CLONE_FS) != 0;
        var cloneFiles = (flags & CLONE_FILES) != 0;
        var cloneVfork = (flags & CLONE_VFORK) != 0;
        var cloneParent = (flags & CLONE_PARENT) != 0;
        var cloneThread = (flags & CLONE_THREAD) != 0;
        var cloneSetTls = (flags & CLONE_SETTLS) != 0;
        var cloneParentSetTid = (flags & CLONE_PARENT_SETTID) != 0;
        var cloneChildClearTid = (flags & CLONE_CHILD_CLEARTID) != 0;
        var cloneChildSetTid = (flags & CLONE_CHILD_SETTID) != 0;

        Engine? newCpu = null;
        FiberTask? child = null;
        Process? createdProcess = null;
        Process? parentChildrenOwner = null;
        List<VMAManager.NativeRange>? skippedDontForkRanges = null;
        var linkedToParentChildren = false;

        try
        {
            if (!cloneVm)
                Process.Mem.CaptureDirtyPrivatePages(CPU);

            // 1. Clone CPU
            // For fork/clone without CLONE_VM, copy the MMU mappings into the child.
            // We immediately re-protect MAP_PRIVATE ranges to read-only below to enforce COW semantics.
            newCpu = CPU.Clone(cloneVm);

            // 2. Resource Management
            Process newProc;
            if (cloneThread)
            {
                newProc = Process; // Shared process
            }
            else
            {
                var newMem = cloneVm ? Process.Mem : Process.Mem.Clone(out skippedDontForkRanges);
                if (cloneVm) newMem.AddSharedRef();

                if (!cloneVm)
                {
                    if (skippedDontForkRanges != null)
                        foreach (var range in skippedDontForkRanges)
                            newCpu.MemUnmap(range.Start, range.Length);

                    newMem.RebuildPageBindingsFromNative(newCpu, newMem.VMAs);

                    foreach (var vma in Process.Mem.VMAs)
                    {
                        if ((vma.Flags & MapFlags.Private) == 0 || vma.Length == 0) continue;
                        var reprotectPerms = vma.Perms & ~Protection.Write;
                        Process.Mem.ReprotectNativeMappings(CPU, vma.Start, vma.Length, reprotectPerms,
                            false);
                    }

                    foreach (var vma in newMem.VMAs)
                    {
                        if ((vma.Flags & MapFlags.Private) == 0 || vma.Length == 0) continue;
                        var reprotectPerms = vma.Perms & ~Protection.Write;
                        newMem.ReprotectNativeMappings(newCpu, vma.Start, vma.Length, reprotectPerms,
                            false);
                    }
                }

                var newSys = Process.Syscalls.Clone(newMem, cloneFiles, cloneFs, this);
                var targetParent = cloneParent
                    ? CommonKernel.GetProcess(Process.PPID) ?? Process
                    : Process;
                parentChildrenOwner = targetParent;
                // UTS namespace is shared by default in fork/clone unless CLONE_NEWUTS
                newProc = new Process(CommonKernel.AllocateTaskId(), newMem, newSys, Process.UTS)
                {
                    PPID = targetParent.TGID,
                    PGID = Process.PGID,
                    SID = Process.SID,
                    ControllingTty = Process.ControllingTty, // Inherit controlling tty
                    NoNewPrivs = Process.NoNewPrivs,
                    Dumpable = Process.Dumpable,
                    TscMode = Process.TscMode,
                    ThpDisabled = Process.ThpDisabled,
                    TimerSlackNs = Process.TimerSlackNs,
                    DefaultTimerSlackNs = Process.TimerSlackNs
                };
                createdProcess = newProc;
                newProc.CopyImageFrom(Process);
                newProc.CopyResourceLimitsFrom(Process);
                CredentialService.CopyCredentials(Process, newProc);

                // Inherit signal dispositions
#if FIBER_NATIVE_KERNEL
                newProc.SignalActions.Inherit(Process.SignalActions);
#else
                foreach (var kv in Process.SignalActions) newProc.SignalActions[kv.Key] = kv.Value;
#endif

                CommonKernel.RegisterProcess(newProc);
            }

            var newTid = cloneThread ? CommonKernel.AllocateTaskId() : newProc.TGID;
            child = new FiberTask(newTid, newProc, newCpu, CommonKernel) { SeccompFilters = SeccompFilters };
            child.InheritScheduling(this);
            if (cloneThread)
                Process.Syscalls.InheritTaskFileDescriptors(this, child, cloneFiles);
            child.SignalMask = SignalMask;
            child.PendingSignals = 0;
            child.InterruptingSignal = null;

            // fork and vfork inherit the alternate stack; CLONE_VM without
            // CLONE_VFORK starts with no stack (including new pthreads).
            if (!cloneVm || cloneVfork)
            {
                child.AltStackSp = AltStackSp;
                child.AltStackSize = AltStackSize;
                child.AltStackFlags = AltStackFlags;
            }

            // Register engine with SyscallManager
            if (!cloneThread)
                child.Process.Syscalls.RegisterEngine(newCpu);
            else
                // Thread shares SyscallManager
                Process.Syscalls.RegisterEngine(newCpu);

            // 3. Setup Child State
            if (stackPtr != 0) child.CPU.StackPointer = stackPtr;
            child.CPU.SetSyscallResult(0); // Return 0 to child

            // TLS
            if (cloneSetTls && child.CPU.IsAArch64) child.CPU.WriteArmRegister(33, tlsPtr);
            else if (cloneSetTls && tlsPtr != 0)
            {
                var tlsBuf = new byte[4];
                if (tlsPtr > uint.MaxValue - 7 || !child.CPU.CopyFromUser((uint)tlsPtr + 4, tlsBuf))
                    throw new InvalidOperationException("Failed to read TLS base from child address space");
                var baseAddr = BinaryPrimitives.ReadUInt32LittleEndian(tlsBuf);
                child.CPU.SetSegBase(Seg.GS, baseAddr);
            }

            // TID Pointers
            if (cloneParentSetTid && ptidPtr != 0)
            {
                var tidBuf = new byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(tidBuf, child.TID);
                if (!CPU.CopyToUser(ptidPtr, tidBuf))
                    throw new InvalidOperationException("Failed to write TID to parent address space");
            }

            if (cloneChildSetTid && ctidPtr != 0)
            {
                var tidBuf = new byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(tidBuf, child.TID);
                if (!child.CPU.CopyToUser(ctidPtr, tidBuf))
                    throw new InvalidOperationException("Failed to write TID to child address space");
            }

            if (cloneChildClearTid) child.ChildClearTidPtr = ctidPtr;

            if (!cloneThread)
            {
                (parentChildrenOwner ?? Process).Children.Add(child.Process.TGID);
                linkedToParentChildren = true;
            }

            PtraceClone(child, (uint)flags);

            if (cloneVfork)
            {
                // vfork semantics: parent is suspended until child calls exec or exit.
                // The child shares the parent's address space (CLONE_VM), so the parent
                // MUST NOT run until the child replaces the memory (exec) or exits.
                var vforkEvent = new AsyncWaitQueue(CommonKernel);
                child.VforkDoneEvent = vforkEvent;
                child.VforkParent = this;
                Logger.LogInformationDeferred(
                    "[Clone] CLONE_VFORK: parent TID={ParentTid} suspending until child TID={ChildTid} does exec/exit",
                    $"{TID}{child.TID}");
                await vforkEvent.WaitAsync(this);
                Logger.LogInformationDeferred("[Clone] CLONE_VFORK: parent TID={ParentTid} resumed after child TID={ChildTid}",
                    $"{TID}{child.TID}");
                if (Ptrace is { } trace && (trace.Options & PtraceOptions.VforkDone) != 0)
                    trace.Stop(PtraceStop.Event, (int)Signal.SIGTRAP, PtraceEvent.VforkDone, (uint)child.TID);
            }

            return child;
        }
        catch
        {
            if (child != null)
                try
                {
                    CommonKernel.DetachTask(child);
                }
                catch
                {
                    // best-effort rollback
                }

            if (!cloneThread && createdProcess != null)
            {
                if (linkedToParentChildren)
                    (parentChildrenOwner ?? Process).Children.Remove(createdProcess.TGID);

                try
                {
                    CommonKernel.UnregisterProcess(createdProcess.TGID);
                }
                catch
                {
                    // best-effort rollback
                }

                try
                {
                    createdProcess.Syscalls.Close();
                }
                catch
                {
                    // best-effort rollback
                }

                if (newCpu != null)
                    try
                    {
                        CommonKernel.TryReleaseProcessMemory(createdProcess, newCpu);
                    }
                    catch
                    {
                        // best-effort rollback
                    }
            }

            if (newCpu != null)
                try
                {
                    newCpu.Dispose();
                }
                catch
                {
                    // best-effort rollback
                }

            throw;
        }
    }

    // Signals the parent task that a vforked child has completed its exec/exit.
    public void SignalVforkDone()
    {
        if (VforkDoneEvent != null)
        {
            Logger.LogInformationDeferred(
                "[SignalVforkDone] Child TID={ChildTid} signaling parent TID={ParentTid} that vfork is done",
                $"{TID}{VforkParent?.TID}");
            VforkDoneEvent.Set();
            VforkDoneEvent = null; // Clear the event after signaling
            VforkParent = null; // Clear parent reference
        }
    }

    private bool _handlingAsyncSyscall;

    // A pending syscall owns exactly one observer until its result is consumed on
    // the scheduler thread. Rust owns the operation id and park/ready/publish/take
    // decisions; C# retains only the observed ValueTask, exception object and
    // scheduler delivery.
    private sealed class ObservedAsyncSyscall(FiberTask task, long id, ValueTask<int>? scalar,
        ValueTask<long>? wide)
    {
        private Action? _completed;
        internal long Id { get; } = id;
        internal ValueTask<int>? Scalar { get; } = scalar;
        internal ValueTask<long>? Wide { get; } = wide;

        internal Action Completed => _completed ??= OnCompleted;
        private void OnCompleted() => Notify();

        // An external completion never reads or mutates the task's pending
        // ValueTask fields. Rust accepts the first wake for the exact
        // operation id; stale and duplicate notifications are ignored.
        internal void Notify()
        {
            if (NativeTask.fk_task_async_wake(task.NativeState, Id) != 0)
                task.CommonKernel.CompleteAsyncSyscall(task, Id);
        }
    }

    private const int AsyncSyscallPhaseParked = 1;
    private ObservedAsyncSyscall? _observedAsyncSyscall;

    private void HandleAsyncSyscall() =>
        ObservePendingSyscall(OperatingSystem.IsBrowser());

    internal void ObservePendingSyscall(bool captureSchedulerContext)
    {
        if (PendingSyscall == null) return;
        if (_handlingAsyncSyscall)
        {
            FiberTaskLog.HandleAsyncSyscallReentry(Logger);
            return;
        }

        var operationId = NativeTask.fk_task_async_park(NativeState);
        if (operationId == 0)
        {
            FiberTaskLog.HandleAsyncSyscallReentry(Logger);
            return;
        }

        _handlingAsyncSyscall = true;
        var observed = new ObservedAsyncSyscall(this, operationId, PendingSyscall, PendingWideSyscall);
        _observedAsyncSyscall = observed;
        // The observer instance binds the task and immutable operation id. Its
        // method-group delegate is allocated lazily only when an await is
        // actually registered, never for an already-completed ValueTask.
        // The single-threaded Browser runtime runs the kernel scheduler inside
        // a synchronous worker call. A Task-backed ValueTask observed without
        // a SynchronizationContext may queue its completion on the CLR
        // ThreadPool, which cannot run while that worker waits on guest I/O.
        // Capture the scheduler-wide context instead, not the per-task
        // context: late results still need consuming after task retirement.
        // Native continues to use the context-free observer.
        var previousContext = captureSchedulerContext ? SynchronizationContext.Current : null;
        if (captureSchedulerContext)
            SynchronizationContext.SetSynchronizationContext(CommonKernel.AsyncSyscallCompletionContext);
        try
        {
            if (observed.Wide is { } wide)
            {
                var awaiter = wide.ConfigureAwait(captureSchedulerContext).GetAwaiter();
                if (!awaiter.IsCompleted)
                {
                    awaiter.UnsafeOnCompleted(observed.Completed);
                    return;
                }
            }
            else
            {
                var awaiter = observed.Scalar!.Value.ConfigureAwait(captureSchedulerContext).GetAwaiter();
                if (!awaiter.IsCompleted)
                {
                    awaiter.UnsafeOnCompleted(observed.Completed);
                    return;
                }
            }
        }
        catch
        {
            NativeTask.fk_task_async_cancel(NativeState, operationId);
            if (ReferenceEquals(_observedAsyncSyscall, observed))
                _observedAsyncSyscall = null;
            _handlingAsyncSyscall = false;
            throw;
        }
        finally
        {
            if (captureSchedulerContext)
                SynchronizationContext.SetSynchronizationContext(previousContext);
        }

        // The ValueTask was already complete before registration. Wake still
        // arbitrates with any inline callback that fired during registration.
        observed.Notify();
    }

    private bool IsObservedSyscallWaiting(ValueTask<int> pending)
    {
        var observed = _observedAsyncSyscall;
        return observed != null && PendingSyscall == pending && observed.Scalar == pending &&
            NativeTask.fk_task_async_phase(NativeState, observed.Id) == AsyncSyscallPhaseParked;
    }

    internal void CompletePendingSyscall(long operationId)
    {
        // Claim grants exactly one GetResult consumer, including for an
        // external ValueTask that completes after task retirement.
        if (NativeTask.fk_task_async_claim(NativeState, operationId) == 0) return;
        var observed = _observedAsyncSyscall;
        if (observed == null || observed.Id != operationId)
        {
            // Never finalize a default result without the matching observer.
            NativeTask.fk_task_async_cancel(NativeState, operationId);
            return;
        }
        // Keep the observed value separate from PendingSyscall: an external
        // completion can race task retirement, and a ValueTaskSource may need
        // GetResult for reclamation even if the guest task has exited.
        _observedAsyncSyscall = null;
        long result = 0;
        Exception? error = null;
        try
        {
            result = observed.Wide is { } wideResult
                ? wideResult.GetAwaiter().GetResult()
                : observed.Scalar!.Value.GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            error = ex;
        }
        // Publish the scalar payload into the claimed Rust operation. Rust
        // decides whether retirement/cancellation discards it; finalization
        // runs only with the exact result returned by the single take.
        if (NativeTask.fk_task_async_publish(NativeState, operationId, result) == 0)
            return;
        if (NativeTask.fk_task_async_take(NativeState, operationId, out var publishedResult) == 0)
            return;
        FinalizeAsyncSyscall(publishedResult, error);
    }

    // Runs on scheduler thread; all mutable task/signal/cpu state transitions happen here.
    private void FinalizeAsyncSyscall(long result, Exception? error)
    {
        PendingWideSyscall = null;
#if PODISH_BOOT_PROFILE
        FinishBootProfileGraphicsWait(result, error);
        FinishBootProfileProbeWait(result, error);
#endif
        try
        {
            if (IsRetiring || Status == FiberTaskStatus.Terminated || Exited)
            {
                PendingSyscall = null;
                InterruptingSignal = null;
                _handlingAsyncSyscall = false;
                return;
            }

            if (error != null)
            {
                var ret = SyscallManager.MapSyscallExceptionToErrno(error);
                FiberTaskLog.HandleAsyncSyscallUnhandled(Logger, error, TID, PendingSyscall != null, ret);
                CPU.SetSyscallResult(ret);
                PendingSyscall = null;
                InterruptingSignal = null;
                if (!Exited)
                {
                    PrepareFreshWakeAfterAsyncWait();
                    if (PtraceSyscallCompleted()) return;
                    CommonKernel.Schedule(this);
                }

                return;
            }

            // Handle -ERESTARTSYS: decide restart vs EINTR, deliver signal if needed.
            // This mirrors Linux's do_signal(): we adjust registers FIRST, then set up
            // the signal frame. The sigcontext saves the adjusted state, so sigreturn
            // naturally does the right thing (restart or return EINTR).
            if (result == -(int)Errno.ERESTARTSYS || result == -(int)Errno.ERESTARTNOINTR ||
                result == -(int)Errno.ERESTARTNOHAND || result == -(int)Errno.ERESTART_RESTARTBLOCK)
            {
                var sig = InterruptingSignal;
                InterruptingSignal = null;

                // Fallback: if InterruptingSignal was overwritten by a second signal or
                // not set due to timing, find the first unblocked pending signal.
                if (!sig.HasValue)
                    using (EnterTaskStateScope())
                    {
                        var unblocked = (PendingSignals | Process.PendingProcessSignals) & ~SignalMask;
                        // SIGKILL/SIGSTOP are never blocked
                        unblocked |= (PendingSignals | Process.PendingProcessSignals) & ((1UL << 8) | (1UL << 18));
                        if (unblocked != 0)
                            for (var i = 0; i < 64; i++)
                                if ((unblocked & (1UL << i)) != 0)
                                {
                                    sig = i + 1;
                                    break;
                                }
                    }

                if (Ptrace != null)
                {
                    // The signal-delivery stop decides whether the syscall is restarted.
                    RestoreDeferredSignalMaskIfAny();
                    _ptraceInterruptedSyscall = result;
                    CPU.SetSyscallResult(result);
                    PendingSyscall = null;
                    PrepareFreshWakeAfterAsyncWait();
                    if (PtraceSyscallCompleted()) return;
                    CommonKernel.Schedule(this);
                    return;
                }

                var executeHandler = false;
                var hasRestart = false;

                if (sig.HasValue && Process.SignalActions.TryGetValue(sig.Value, out var action))
                    if (action.Handler > 1) // Real handler
                    {
                        executeHandler = true;

                        if (result == -(int)Errno.ERESTARTNOINTR)
                            hasRestart = true;
                        else if (result == -(int)Errno.ERESTARTNOHAND || result == -(int)Errno.ERESTART_RESTARTBLOCK)
                            hasRestart = false;
                        else // ERESTARTSYS
                            hasRestart = (action.Flags & LinuxConstants.SA_RESTART) != 0;

                        // According to Linux signal(7), certain syscalls are NEVER restarted
                        // regardless of SA_RESTART. FUTEX_WAIT* operations are on this list.
                        if (IsSyscallNeverRestart(this, SyscallNr, SyscallArg1, SyscallArg2))
                            hasRestart = false;
                    }

                if (executeHandler)
                {
                    // Step 1: Adjust registers BEFORE setting up signal frame.
                    if (hasRestart)
                    {
                        // SA_RESTART: rewind so sigreturn will re-execute syscall
                        CPU.InstructionPointer = SyscallEip;
                        if (!CPU.IsAArch64) CPU.RegWrite(Reg.EAX, SyscallNr);
                    }
                    else
                    {
                        // No restart: userspace will see -EINTR after handler
                        CPU.SetSyscallResult(-(int)Errno.EINTR);
                    }

                    // Step 2: Deliver the signal (sets up frame with adjusted registers)
                    DeliverSignalForRestart(sig!.Value, Process.SignalActions[sig.Value]);

                    PendingSyscall = null;
                    PrepareFreshWakeAfterAsyncWait();
                    CommonKernel.Schedule(this);
                    return;
                }

                // NO handler executed (either SIG_IGN, SIG_DFL, or no action found).
                // In Linux, if no handler is executed to intercept the return, the syscall is ALWAYS restarted!
                // Fatal signals will terminate the process before userspace is reached.
                // Stop signals will suspend the process, and when resumed, it will re-execute.
                if (sig.HasValue &&
                    IsStopSignal(sig.Value) &&
                    IsSyscallInterruptedByStopSignal(this, SyscallNr, SyscallArg1))
                {
                    CPU.SetSyscallResult(-(int)Errno.EINTR);
                    ConsumePendingSignalForDefaultAction(sig.Value);

                    PendingSyscall = null;
                    if (!Exited && Process.State != ProcessState.Stopped)
                    {
                        PrepareFreshWakeAfterAsyncWait();
                        CommonKernel.Schedule(this);
                    }

                    return;
                }

                RestoreDeferredSignalMaskIfAny();
                CPU.InstructionPointer = SyscallEip;
                if (!CPU.IsAArch64) CPU.RegWrite(Reg.EAX, SyscallNr);

                PendingSyscall = null;
                PrepareFreshWakeAfterAsyncWait();
                CommonKernel.Schedule(this);
                return;
            }
            else
            {
                // Clear interrupting signal if syscall completed normally
                InterruptingSignal = null;
                RestoreDeferredSignalMaskIfAny();
            }

            // We safely clear PendingSyscall here since the wait is truly over
            PendingSyscall = null;

            // Resume: write result to EAX
            CPU.SetSyscallResult(result);

            if (Process.Syscalls.Strace)
                SyscallTracer.TraceExit(Logger, Process.Syscalls, TID, SyscallNr, result, SyscallArg1, SyscallArg2,
                    SyscallArg3);

            PrepareFreshWakeAfterAsyncWait();
            if (PtraceSyscallCompleted()) return;
            // Reschedule the task
            FiberTaskLog.HandleAsyncSyscallFinalizeScheduling(Logger, TID, Environment.CurrentManagedThreadId,
                CommonKernel.OwnerThreadId, Status, IsReadyQueued);
            CommonKernel.Schedule(this);
        }
        finally
        {
            FiberTaskLog.HandleAsyncSyscallLeave(Logger, TID, PendingSyscall != null, Status);
            _handlingAsyncSyscall = false;
        }
    }

    /// <summary>
    ///     Determines if a syscall should never be restarted regardless of SA_RESTART.
    ///     According to Linux signal(7), certain syscalls are never restarted:
    ///     - futex(FUTEX_WAIT*): always returns EINTR when interrupted by signal
    ///     - pause(): always returns EINTR
    ///     - nanosleep(): always returns EINTR (with remaining time)
    ///     - wait*() variants: typically return EINTR
    ///     See: man 7 signal, "Interruption of system calls and library functions by signal handlers"
    /// </summary>
    private static bool IsSyscallNeverRestart(FiberTask task, uint syscallNr, uint syscallArg1, uint syscallArg2)
    {
        // pause syscall (x86 32-bit: 29) - always returns EINTR
        if (syscallNr == X86SyscallNumbers.pause)
            return true;

        if (syscallNr == X86SyscallNumbers.rt_sigsuspend)
            return true;

        // nanosleep syscall (x86 32-bit: 162) - always returns EINTR with remaining time
        if (syscallNr == X86SyscallNumbers.nanosleep)
            return true;

        // clock_nanosleep syscall (x86 32-bit: 267)
        if (syscallNr == X86SyscallNumbers.clock_nanosleep)
            return true;

        // Linux signal(7) and FUTEX_WAIT(2const): FUTEX_WAIT-style sleeps are not restarted.
        if (syscallNr == X86SyscallNumbers.futex || syscallNr == X86SyscallNumbers.futex_time64)
        {
            var futexOp = (int)syscallArg2 & 0x7F;
            if (futexOp == LinuxConstants.FUTEX_WAIT ||
                futexOp == LinuxConstants.FUTEX_WAIT_BITSET ||
                futexOp == LinuxConstants.FUTEX_WAIT_REQUEUE_PI)
                return true;
        }

        // epoll_wait (x86 32-bit: 256), epoll_pwait (319), epoll_pwait2 (441)
        if (syscallNr == X86SyscallNumbers.epoll_wait ||
            syscallNr == X86SyscallNumbers.epoll_pwait ||
            syscallNr == X86SyscallNumbers.epoll_pwait2)
            return true;

        // ppoll (x86 32-bit: 309), ppoll_time64 (414)
        if (syscallNr == X86SyscallNumbers.ppoll ||
            syscallNr == X86SyscallNumbers.ppoll_time64)
            return true;

        // pselect6 (x86 32-bit: 308), pselect6_time64 (413)
        if (syscallNr == X86SyscallNumbers.pselect6 ||
            syscallNr == X86SyscallNumbers.pselect6_time64)
            return true;

        // poll (168)
        if (syscallNr == X86SyscallNumbers.poll)
            return true;

        // select (82), _newselect (142)
        if (syscallNr == X86SyscallNumbers.select ||
            syscallNr == X86SyscallNumbers._newselect)
            return true;

        // semop(2) and semtimedop(2) waits are never automatically restarted.
        if (IsSemaphoreWait(syscallNr, syscallArg1))
            return true;

        if (HasSocketTimeoutForCurrentSyscall(task, syscallNr, syscallArg1))
            return true;

        return false;
    }

    private static bool IsSyscallInterruptedByStopSignal(FiberTask task, uint syscallNr, uint syscallArg1)
    {
        if (syscallNr == X86SyscallNumbers.epoll_wait ||
            syscallNr == X86SyscallNumbers.epoll_pwait ||
            syscallNr == X86SyscallNumbers.epoll_pwait2 ||
            IsSemaphoreWait(syscallNr, syscallArg1))
            return true;

        return HasSocketTimeoutForCurrentSyscall(task, syscallNr, syscallArg1);
    }

    private static bool IsSemaphoreWait(uint syscallNr, uint syscallArg1)
    {
        return syscallNr == X86SyscallNumbers.semtimedop_time64 ||
               syscallNr == X86SyscallNumbers.ipc &&
               (syscallArg1 & 0xffff) is LinuxConstants.SEMOP or LinuxConstants.SEMTIMEDOP;
    }

    private static bool HasSocketTimeoutForCurrentSyscall(FiberTask task, uint syscallNr, uint syscallArg1)
    {
        if (!TryResolveSocketSyscall(task, syscallNr, syscallArg1, out var fd, out var kind))
            return false;

        var file = task.Process.Syscalls.GetFD(fd, task);
        if (file?.OpenedInode is not HostSocketInode hostSocket)
            return false;

        return kind switch
        {
            SocketInterruptionKind.Receive => hostSocket.HasReceiveTimeout,
            SocketInterruptionKind.Send => hostSocket.HasSendTimeout,
            _ => false
        };
    }

    private static bool TryResolveSocketSyscall(FiberTask task, uint syscallNr, uint syscallArg1, out int fd,
        out SocketInterruptionKind kind)
    {
        fd = -1;
        kind = SocketInterruptionKind.None;

        switch (syscallNr)
        {
            case X86SyscallNumbers.connect:
                fd = (int)syscallArg1;
                kind = SocketInterruptionKind.Send;
                return true;
            case X86SyscallNumbers.accept4:
                fd = (int)syscallArg1;
                kind = SocketInterruptionKind.Receive;
                return true;
            case X86SyscallNumbers.sendto:
            case X86SyscallNumbers.sendmsg:
            case X86SyscallNumbers.sendmmsg:
                fd = (int)syscallArg1;
                kind = SocketInterruptionKind.Send;
                return true;
            case X86SyscallNumbers.recvfrom:
            case X86SyscallNumbers.recvmsg:
            case X86SyscallNumbers.recvmmsg:
                fd = (int)syscallArg1;
                kind = SocketInterruptionKind.Receive;
                return true;
            case X86SyscallNumbers.socketcall:
                return TryResolveSocketcall(task, (int)syscallArg1, out fd, out kind);
            default:
                return false;
        }
    }

    private static bool TryResolveSocketcall(FiberTask task, int subcall, out int fd, out SocketInterruptionKind kind)
    {
        fd = -1;
        kind = SocketInterruptionKind.None;

        Span<byte> buf = stackalloc byte[4];
        if (!task.CPU.CopyFromUser(task.SyscallArg2, buf))
            return false;
        fd = BinaryPrimitives.ReadInt32LittleEndian(buf);

        kind = subcall switch
        {
            3 => SocketInterruptionKind.Send, // connect
            5 => SocketInterruptionKind.Receive, // accept
            9 => SocketInterruptionKind.Send, // send
            10 => SocketInterruptionKind.Receive, // recv
            11 => SocketInterruptionKind.Send, // sendto
            12 => SocketInterruptionKind.Receive, // recvfrom
            16 => SocketInterruptionKind.Send, // sendmsg
            17 => SocketInterruptionKind.Receive, // recvmsg
            18 => SocketInterruptionKind.Receive, // accept4
            19 => SocketInterruptionKind.Receive, // recvmmsg
            20 => SocketInterruptionKind.Send, // sendmmsg
            _ => SocketInterruptionKind.None
        };

        return kind != SocketInterruptionKind.None;
    }

    private void ConsumePendingSignalForDefaultAction(int sig)
    {
        using (EnterTaskStateScope())
        {
            var target = ResolvePendingTargetUnsafe(sig);
            if (target == PendingSignalTarget.Process)
                Process.DequeueProcessSignalUnsafe(sig);
            else
                DequeueSignalUnsafe(sig);
        }

        ApplyDefaultSignalAction(sig, GetDefaultSignalAction(sig));
    }

    private static bool IsStopSignal(int sig)
    {
        return sig == (int)Signal.SIGSTOP ||
               sig == (int)Signal.SIGTSTP ||
               sig == (int)Signal.SIGTTIN ||
               sig == (int)Signal.SIGTTOU;
    }

    private enum SocketInterruptionKind
    {
        None,
        Receive,
        Send
    }

    private void PrepareFreshWakeAfterAsyncWait()
    {
        ExecutionMode = TaskExecutionMode.RunningGuest;
        Status = FiberTaskStatus.Ready;
        // EnqueueTask reuses an existing dequeue token and repairs a missing entry.
    }

    private void StorePendingAsyncSyscallCompletion(int result, Exception? error)
    {
        lock (_asyncSyscallCompletionGate)
        {
            _pendingAsyncSyscallResult = result;
            _pendingAsyncSyscallError = error;
            _hasPendingAsyncSyscallCompletion = true;
        }
    }

    private bool HasPendingAsyncSyscallCompletion()
    {
        lock (_asyncSyscallCompletionGate)
        {
            return _hasPendingAsyncSyscallCompletion;
        }
    }

    private bool TryTakePendingAsyncSyscallCompletion(out int result, out Exception? error)
    {
        lock (_asyncSyscallCompletionGate)
        {
            if (!_hasPendingAsyncSyscallCompletion)
            {
                result = 0;
                error = null;
                return false;
            }

            result = _pendingAsyncSyscallResult;
            error = _pendingAsyncSyscallError;
            _pendingAsyncSyscallResult = 0;
            _pendingAsyncSyscallError = null;
            _hasPendingAsyncSyscallCompletion = false;
            return true;
        }
    }

    public void ExitRobustList()
    {
        if (RobustListHead == 0) return;

        if (CPU.IsAArch64)
        {
            ExitArmRobustList(RobustListHead);
            return;
        }
        var head = (uint)RobustListHead;
        var limit = 2048; // ROBUST_LIST_LIMIT

        // read futex_offset
        var futexOffsetBuf = new byte[4];
        if (!CPU.CopyFromUser(head + 4, futexOffsetBuf)) return;
        var futexOffset = BinaryPrimitives.ReadInt32LittleEndian(futexOffsetBuf);

        // read list_op_pending
        var pendingBuf = new byte[4];
        if (!CPU.CopyFromUser(head + 8, pendingBuf)) return;
        var pendingObj = BinaryPrimitives.ReadUInt32LittleEndian(pendingBuf) & ~1u;

        // read list next
        var entryBuf = new byte[4];
        if (!CPU.CopyFromUser(head, entryBuf)) return;
        var entry = BinaryPrimitives.ReadUInt32LittleEndian(entryBuf) & ~1u;

        Logger.LogTraceDeferred("[ExitRobustList] FutexOffset={Offset} PendingObj={Pending:X8} FirstEntry={Entry:X8}",
            $"{futexOffset}{pendingObj}{entry}");

        var sm = Process.Syscalls;

        while (entry != head && entry != 0)
        {
            var nextBuf = new byte[4];
            var rc = CPU.CopyFromUser(entry, nextBuf);
            if (!rc) break; // Error reading next pointer
            var nextEntry = BinaryPrimitives.ReadUInt32LittleEndian(nextBuf) & ~1u;

            if (entry != pendingObj) HandleFutexDeath(sm, (uint)(entry + futexOffset), false);

            entry = nextEntry;
            if (--limit == 0) break;
        }

        if (pendingObj != 0)
        {
            Logger.LogTraceDeferred("[ExitRobustList] Handling death for pending {Uaddr:X8}", $"{pendingObj + futexOffset}");
            HandleFutexDeath(sm, (uint)(pendingObj + futexOffset), true);
        }
    }

    private void HandleFutexDeath(SyscallManager sm, ulong uaddr, bool pendingOp)
    {
        var uvalBuf = new byte[4];
        if (!CPU.CopyFromUser(uaddr, uvalBuf)) return;
        var uval = BinaryPrimitives.ReadUInt32LittleEndian(uvalBuf);

        var owner = uval & LinuxConstants.FUTEX_TID_MASK;

        // If this is a pending op, and no one owns it, we might just wake it
        if (pendingOp && owner == 0)
        {
            sm.WakeFutexAddress(CPU, uaddr, 1);
            return;
        }

        if (owner != TID) return;

        if ((uval & LinuxConstants.FUTEX_WAITERS) != 0 && sm.TransferDeadPiOwner(this, uaddr)) return;

        var mval = (uval & LinuxConstants.FUTEX_WAITERS) | LinuxConstants.FUTEX_OWNER_DIED;

        BinaryPrimitives.WriteUInt32LittleEndian(uvalBuf, mval);
        if (!CPU.CopyToUser(uaddr, uvalBuf)) return;

        if ((uval & LinuxConstants.FUTEX_WAITERS) != 0) sm.WakeFutexAddress(CPU, uaddr, 1);
    }

    public void ClearChildTidAndWake()
    {
        var clearTidPtr = ChildClearTidPtr;
        if (clearTidPtr == 0) return;

        // One-shot semantics: prevent duplicate wake attempts across exit paths.
        ChildClearTidPtr = 0;

        var zero = new byte[4];
        if (!CPU.CopyToUser(clearTidPtr, zero)) return;

        // Wake private-key waiters.
        Process.Syscalls.WakeFutexAddress(CPU, clearTidPtr, 1);
    }
}
