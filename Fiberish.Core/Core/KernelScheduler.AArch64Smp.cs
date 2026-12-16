#if FIBER_AARCH64_SMP || FIBER_I386_SMP
using System.Diagnostics;
using System.Numerics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using Fiberish.Cpu.Native;
using Fiberish.Memory;

namespace Fiberish.Core;

public partial class KernelScheduler
{
    private const int ParallelInstructionLimit = 250_000;
    private const ulong SharedAddressSpaceContinuationLimit = 1_000_000;

    private readonly struct GuestRenewalWindow
    {
        internal readonly bool Sliced;
        internal readonly long MaxTicks;
        internal readonly double SliceDeadlineMs;

        internal GuestRenewalWindow(bool sliced, long maxTicks, double sliceDeadlineMs)
        {
            Sliced = sliced;
            MaxTicks = maxTicks;
            SliceDeadlineMs = sliceDeadlineMs;
        }
    }

    private readonly struct GuestRenewalPolicy
    {
        internal readonly bool Eligible;
        internal readonly GuestRenewalWindow Window;

        internal GuestRenewalPolicy(bool eligible, GuestRenewalWindow window)
        {
            Eligible = eligible;
            Window = window;
        }
    }

    private bool OwnerAllowsGuestRenewal(GuestRenewalWindow window)
    {
        if (!Running || _urgentGuestStop) return false;
        if (HasPendingWakeWork() || _dependencies.Count != 0) return false;
        if (_timerSystem.HasTimers || HasForegroundLatencyGrace || _cooperativeHostOperations != 0) return false;
#if PODISH_BROWSER_SYNC
        if (HasSynchronousHostReplies || _browserCheckpointPaused) return false;
#if FIBER_GUEST_AARCH64
        if (AArch64Native.BrowserRenewalPending(
                (uint)BrowserSchedulerHostBridge.RunnableInterruptMask(
                    _synchronousBrowserHostRun && HasSynchronousHostReplies)) != 0)
            return false;
#endif
#endif
        if (window.MaxTicks > 0 && CurrentSchedulerTick >= window.MaxTicks) return false;
        if (window.Sliced && _sw.Elapsed.TotalMilliseconds >= window.SliceDeadlineMs) return false;
        return true;
    }

#if FIBER_AARCH64_SMP
    private bool CanRenewAArch64Round(GuestSlice[] slices, int count, int capacity)
    {
        if (count < 2 || capacity != count || slices.Length != count)
            return false;
        if (slices[0].Task is not { } first) return false;
        var process = first.Process;
        var memory = process?.Mem;
        var syscalls = process?.Syscalls;
        if (process == null || memory == null || syscalls == null) return false;
        var identity = first.CPU.CurrentMmuIdentityInternal;
        if (identity == 0 || memory.AddressSpaceIdentity != identity ||
            process.NeedsCpuTimeAccounting || process.PendingProcessSignals != 0 ||
            syscalls.Strace || syscalls.ParallelSyscallDispatching != null ||
            syscalls.Futex.HasPendingWaiters)
            return false;
        for (var index = 0; index < count; ++index)
        {
            var slice = slices[index];
            if (slice.Stepping || slice.Task is not { } task) return false;
#if FIBER_GUEST_I386
            if (slice.MixedOwner) return false;
#endif
            if (!task.CPU.IsAArch64 || task.CPU.State == 0 || !ReferenceEquals(task.CPU.Owner, task) ||
                !ReferenceEquals(task.Process, process) || !ReferenceEquals(task.Process.Mem, memory) ||
                task.CPU.CurrentMmuIdentityInternal != identity ||
                task.Status != FiberTaskStatus.Running || task.Exited || task.IsRetiring ||
                task.Ptrace != null || task.PtraceInSyscall || task.PtraceResumeSignal != null ||
                task.SeccompFilters != null || task.PendingSyscall != null ||
                task.PendingWideSyscall != null || task.Continuation != null ||
                task.PendingSignals != 0 || task.InterruptingSignal != null ||
                task.IsRealtime || task.InteractiveSelection || task.HasInteractiveBurstBudget ||
                !task.TryEnterGuestRun())
                return false;
        }
        return true;
    }
#endif
#if FIBER_AARCH64_SMP
    private Engine? _soloAArch64Engine;
#endif
    private readonly object _guestIngressGate = new();
    private nint _guestRoundStop;
    private bool _guestExecutionActive;
    private volatile bool _urgentGuestStop;

    private bool EnqueueUrgentGuestIngress(SchedulerWorkItem item)
    {
        lock (_guestIngressGate)
        {
            if (_disposed || !_urgentEvents.Writer.TryWrite(item)) return false;
            if (_guestExecutionActive)
            {
                _urgentGuestStop = true;
                GuestSmpNative.RequestUrgentStop(_guestRoundStop);
            }
            return true;
        }
    }

    private struct MemoryLifetimeScope : IDisposable
    {
        private MemoryLifetime.MemoryLifetimeGuard _single;
        private MemoryLifetime.MemoryLifetimeGuard[]? _extra;

        private MemoryLifetimeScope(MemoryLifetime.MemoryLifetimeGuard single,
            MemoryLifetime.MemoryLifetimeGuard[]? extra)
        {
            _single = single;
            _extra = extra;
        }

        internal static MemoryLifetimeScope Enter(MemoryRuntimeContext? primary,
            MemoryRuntimeContext[]? additional)
        {
            var single = default(MemoryLifetime.MemoryLifetimeGuard);
            MemoryLifetime.MemoryLifetimeGuard[]? extra = null;
            List<MemoryLifetime.MemoryLifetimeGuard>? collected = null;
            try
            {
                if (primary != null)
                    single = primary.Lifetime.EnterGuestExecution();
                if (additional is { Length: > 0 })
                {
                    collected = [];
                    if (single.IsActive)
                    {
                        collected.Add(single);
                        single = default;
                    }
                    foreach (var context in additional)
                    {
                        if (context == null || ReferenceEquals(context, primary)) continue;
                        collected.Add(context.Lifetime.EnterGuestExecution());
                    }
                    if (collected.Count == 1)
                    {
                        single = collected[0];
                        collected = null;
                    }
                    else if (collected.Count > 1)
                    {
                        extra = collected.ToArray();
                        collected = null;
                    }
                    else
                        collected = null;
                }
                return new MemoryLifetimeScope(single, extra);
            }
            catch
            {
                single.Dispose();
                if (extra != null)
                    foreach (var pending in extra) pending.Dispose();
                if (collected != null)
                    foreach (var pending in collected) pending.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            try
            {
                _single.Dispose();
            }
            finally
            {
                if (_extra != null)
                {
                    var extra = _extra;
                    _extra = null;
                    foreach (var pending in extra) pending.Dispose();
                }
            }
        }
    }

    private GuestExecution BeginGuestExecution(
        MemoryRuntimeContext? memoryContext = null, MemoryRuntimeContext[]? additionalContexts = null)
    {
        lock (_guestIngressGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_guestExecutionActive)
                throw new InvalidOperationException("Guest scheduler execution cannot be re-entered.");
            if (_guestRoundStop == 0)
            {
                _guestRoundStop = GuestSmpNative.CreateRoundStop();
                if (_guestRoundStop == 0) throw new OutOfMemoryException("Could not allocate the vCPU stop flag.");
            }

            var baseContext = memoryContext ?? Runtime?.MemoryContext;
            var lifetime = MemoryLifetimeScope.Enter(baseContext, additionalContexts);
            try
            {
                GuestSmpNative.BeginRound(_guestRoundStop, 0, 0);
                // The producer either observes the active round after publishing
                // work, or we see its item here after resetting the native flags.
                _urgentGuestStop = _urgentEvents.Reader.TryPeek(out _);
                if (_urgentGuestStop) GuestSmpNative.RequestUrgentStop(_guestRoundStop);
                _guestExecutionActive = true;
                return new GuestExecution(this, _guestRoundStop, lifetime);
            }
            catch
            {
                lifetime.Dispose();
                throw;
            }
        }
    }

    private void ReleaseGuestRoundStop()
    {
        lock (_guestIngressGate)
        {
            if (_guestExecutionActive || _guestRoundStop == 0) return;
            GuestSmpNative.DestroyRoundStop(_guestRoundStop);
            _guestRoundStop = 0;
        }
    }

    private struct GuestExecution(KernelScheduler scheduler, nint stop,
        MemoryLifetimeScope lifetime) : IDisposable
    {
        public nint Stop => stop;

        public void Dispose()
        {
            lock (scheduler._guestIngressGate)
                scheduler._guestExecutionActive = false;
            lifetime.Dispose();
            if (scheduler._disposed) scheduler.ReleaseGuestRoundStop();
        }
    }

#if FIBER_AARCH64_SMP
    internal void RunSoloAArch64Slice(FiberTask task, ulong instructionLimit, bool stepping)
    {
        task.LastVirtualCpu = System.Numerics.BitOperations.TrailingZeroCount(task.AllowedCpus);
        task.LastGuestHostThreadId = Environment.CurrentManagedThreadId;
#if PODISH_BROWSER_SYNC
        // No peer can request a round stop in a single-vCPU browser session.
        if (AArch64VirtualCpuCount == 1)
        {
            task.CPU.RunAArch64GuestSlice(instructionLimit, stepping, sharedMemory: false);
            return;
        }
#endif
        var previousSoloEngine = _soloAArch64Engine;
        _soloAArch64Engine = AArch64VirtualCpuCount > 1 ? task.CPU : null;
        try
        {
            // A debugger step or the one-instruction owner fault replay must retire
            // its original instruction before the scheduler handles queued work.
            if (stepping || instructionLimit <= 1)
            {
                task.CPU.RunAArch64GuestSlice(instructionLimit, stepping, sharedMemory: false);
                return;
            }
            using var execution = BeginGuestExecution(memoryContext: task.CPU.MemoryContext);
            task.CPU.RunInterruptibleSoloAArch64Slice(instructionLimit, execution.Stop);
        }
        finally
        {
            _soloAArch64Engine = previousSoloEngine;
        }
    }

    // The input is a list of already selected tasks, in run-queue order.
    // Reserve uncontested warm lanes before assigning newcomers. Collisions
    // favour the first task in queue. No task can displace another from the round.
    internal static void AssignArmLanes(Span<int> lanes, int capacity)
    {
        ulong free = ulong.MaxValue >> (64 - capacity);
        for (int i = 0; i < lanes.Length; ++i)
        {
            int preferred = lanes[i];
            if ((uint)preferred < (uint)capacity && (free & (1UL << preferred)) != 0)
                free &= ~(1UL << preferred);
            else
                lanes[i] = -1;
        }
        for (int i = 0; i < lanes.Length; ++i)
            if (lanes[i] < 0)
            {
                lanes[i] = BitOperations.TrailingZeroCount(free);
                free &= free - 1;
            }
    }

    private void RunAArch64GuestRound(GuestVirtualCpus cpus, FiberTask firstTask, bool foregroundDispatch,
        bool sliced, long maxTicks, double sliceDeadline)
    {
        var renewalWindow = new GuestRenewalWindow(sliced, maxTicks, sliceDeadline);
        var count = 0;
        var remainingAttempts = cpus.Slices.Length;
        var task = firstTask;
        try
        {
            do
            {
                if (task.TryClaimReady())
                {
                    var interactive = foregroundDispatch || IsInteractiveDispatch(task);
                    if (interactive) task.ConsumeInteractiveBurstDispatch();
                    using var context = EnterGuestTaskContext(task);
                    var slice = cpus.Slices[count];
                    slice.CaptureAddressSpace(task);
                    task.PrepareGuestSlice(out var ready, out var stepping);
                    if (ready)
                    {
                        slice.Prepare(task, stepping);
                        ++count;
                    }
                    else
                        slice.Clear();
                }
            } while (Running && --remainingAttempts > 0 &&
                     TryDequeueAArch64Task(out task, out foregroundDispatch));

            // Preparing another task can run a continuation that stops or terminates a task
            // already selected in this round. Recheck before any native execution starts.
            ulong used = 0;
            var activeCount = 0;
            GuestSlice? solo = null;
            for (var index = 0; index < count; ++index)
            {
                var slice = cpus.Slices[index];
                task = slice.Task!;
                if (Running && task.Status == FiberTaskStatus.Running && !task.IsRetiring &&
                    task.CPU.IsAArch64 && AssignCpu(task, index, ref used) && task.TryEnterGuestRun())
                {
                    slice.SyncAddressSpaceIfChanged(task);
                    ++activeCount;
                    solo = slice;
                    continue;
                }
                if (task.Status == FiberTaskStatus.Running) EnqueueTask(task);
                slice.Clear();
            }

            if (activeCount == 0) return;
            if (activeCount == 1)
            {
                task = solo!.Task!;
                using var soloLifetime = cpus.EnterGuestScope();
                using (EnterGuestTaskContext(task))
                    task.RunPreparedGuestSlice(ParallelInstructionLimit, solo.Stepping);
                CheckProcessCpuAccounting(task.Process);
                return;
            }

            // Preserve completion order even when a wakeup changes lane order.
            // The physical slices stay attached to their original workers.
            Span<int> lanes = stackalloc int[activeCount];
            int selected = 0;
            for (int i = 0; i < count; ++i)
                if (cpus.Slices[i].Task is { } candidate)
                    lanes[selected++] = candidate.PreferredVirtualCpu;
            AssignArmLanes(lanes, cpus.Slices.Length);
            var staged = cpus.Staged;
            selected = 0;
            for (int i = 0; i < count; ++i)
                if (cpus.Slices[i].Task != null)
                    staged[selected++] = cpus.Slices[i].TakePrepared();
            for (int i = 0; i < activeCount; ++i)
            {
                int lane = lanes[i];
                var (running, step) = staged[i];
                staged[i] = default;
#if PODISH_BROWSER_SYNC
                cpus.RecordLane(running.PreferredVirtualCpu, lane);
#endif
                running.PreferredVirtualCpu = lane;
                cpus.Slices[lane].Prepare(running, step);
                count = Math.Max(count, lane + 1);
            }

            // Extra work can only fill a wait for another lane's original budget.
            // Skip it if other tasks or scheduler events are already ready.
            var allowContinuation = cpus.FitsHostCpuCount && activeCount == cpus.Slices.Length && !HasPendingWakeWork() &&
                                    !_timerSystem.HasLiveTimerDueWithinTwoTicks();
            // Keep the lifetime pins active through lane follow-ups, futex wakes
            // and managed slice completion, not only the native CPU call.
            using var completionLifetime = cpus.EnterGuestScope();
            cpus.Run(count, allowContinuation, renewalWindow);
#if FIBER_NATIVE_KERNEL && !PODISH_BROWSER_SYNC
            var resumedTasks = cpus.Completions.Consume(cpus.Slices, count);
            FinishParallelFutexes(cpus, count, resumedTasks);
#elif PODISH_BROWSER_SYNC
            var browserLeases = cpus.BrowserLeaseCompletions;
            FinishParallelFutexes(cpus, count, browserLeases);
#endif

            for (var index = 0; index < activeCount; ++index)
            {
                var slice = cpus.Slices[lanes[index]];
                if (slice.Task is not { } executed) continue;
                executed.LastGuestHostThreadId = slice.HostThreadId;
                executed.AddCpuTime(FiberTask.ConvertStopwatchTicksToNanoseconds(slice.ElapsedTicks));
            }

            for (var index = 0; index < activeCount; ++index)
            {
                var slice = cpus.Slices[lanes[index]];
                slice.Failure?.Throw();
                if (slice.Task is not { Exited: false, IsRetiring: false } completed) continue;
                using (EnterGuestTaskContext(completed))
                    completed.CompleteParallelGuestSlice(slice.Stepping);
                CheckProcessCpuAccounting(completed.Process);
            }
#if FIBER_NATIVE_KERNEL && !PODISH_BROWSER_SYNC
            foreach (var resumed in resumedTasks)
            {
                if (resumed.Exited || resumed.IsRetiring) continue;
                using (EnterGuestTaskContext(resumed))
                    resumed.CompleteParallelGuestSlice(false);
                CheckProcessCpuAccounting(resumed.Process);
            }
#elif PODISH_BROWSER_SYNC
            cpus.CompleteBrowserLeases(browserLeases);
#endif
        }
        finally
        {
#if FIBER_NATIVE_KERNEL && !PODISH_BROWSER_SYNC
            cpus.Completions.ClearCompleted();
#elif PODISH_BROWSER_SYNC
            cpus.ReleaseBrowserLeases();
            BrowserServices?.EndRound();
#endif
            for (var index = 0; index < count; ++index)
                cpus.Slices[index].Clear();
        }
    }

#if PODISH_BROWSER_SYNC
    private void FinishParallelFutexes(GuestVirtualCpus cpus, int count,
        ArraySegment<BrowserLeaseCompletion> resumed = default)
#else
    private void FinishParallelFutexes(GuestVirtualCpus cpus, int count, ArraySegment<FiberTask> resumed = default)
#endif
    {
        // Every new ticket must be rooted before draining any bucket:
        // another lane may already have woken it in this very round.
        // A resumed task may already have made a second WAIT or WAKE. The
        // previous wait was detached before this pass and still has its own
        // ticket in the completion FIFO.
        FiberTask? At(int index)
        {
            if (index < count) return cpus.Slices[index].Task;
#if PODISH_BROWSER_SYNC
            return resumed[index - count].Task;
#else
            return resumed[index - count];
#endif
        }
        int total = count + resumed.Count;
        bool hasFutexWork = false;
        for (var i = 0; i < total; i++)
        {
            if (At(i) is not { } task) continue;
            if (task.CPU.StagedFutexWait is { } waiter)
            {
                task.Process.Syscalls.Futex.PublishWait(waiter);
                hasFutexWork = true;
            }
            hasFutexWork |= task.CPU.StagedFutexWake.HasValue;
        }
        if (!hasFutexWork) return;

        // Deliver all claimed wakes before a deferred signal, mapping edit,
        // timeout, requeue or task exit can run on the scheduler.
        for (var i = 0; i < total; i++)
        {
            if (At(i) is not { } task || task.CPU.StagedFutexWake is not { } key) continue;
            task.CPU.StagedFutexWake = null;
            using (EnterGuestTaskContext(task))
                task.Process.Syscalls.Futex.DrainParallel(key);
        }
        for (var i = 0; i < total; i++)
        {
            if (At(i) is not { } task || task.CPU.StagedFutexWait == null) continue;
            using (EnterGuestTaskContext(task))
                task.CPU.FinishStagedFutexWait(task.Process.Syscalls.Futex);
        }
    }

    private bool TryDequeueAArch64Task(out FiberTask task, out bool foregroundDispatch)
    {
        task = null!;
        foregroundDispatch = false;
        if (!HasQueuedAArch64Task()) return false;
        TakeReadyTask(out var dequeued, out foregroundDispatch);
        task = dequeued!;
        return true;
    }

    private bool HasQueuedAArch64Task()
    {
        return _runQueue.TryPeek(out var next) && next.CPU.IsAArch64;
    }
#endif

    private GuestTaskContext EnterGuestTaskContext(FiberTask task) => new(this, task);

#if FIBER_I386_SMP || (FIBER_AARCH64_SMP && FIBER_GUEST_I386)
    private static bool HasUnprovenFileViewIsolation(VMAManager first, VMAManager second)
    {
        var firstMappings = FileViewAccess(first);
        var secondMappings = FileViewAccess(second);
        // Independent host mappings of the same file can have different
        // pointers. A writable shared view may alias the other MMU's file view.
        return firstMappings.SharedWrite && secondMappings.AnyFile ||
               secondMappings.SharedWrite && firstMappings.AnyFile;
    }

    private static (bool AnyFile, bool SharedWrite) FileViewAccess(VMAManager mm)
    {
        var anyFile = false;
        foreach (var vma in mm.VMAs)
        {
            if (!vma.IsFileBacked || vma.Perms == Protection.None) continue;
            anyFile = true;
            if ((vma.Flags & MapFlags.Shared) != 0 && (vma.Perms & Protection.Write) != 0)
                return (true, true);
        }
        return (anyFile, false);
    }
#endif

    private readonly struct GuestTaskContext : IDisposable
    {
        private readonly KernelScheduler _scheduler;
        private readonly FiberTask _task;
        private readonly FiberTask? _previousTask;
        private readonly SynchronizationContext? _previousSynchronizationContext;

        public GuestTaskContext(KernelScheduler scheduler, FiberTask task)
        {
            _scheduler = scheduler;
            _task = task;
            _previousTask = scheduler.CurrentTask;
            _previousSynchronizationContext = SynchronizationContext.Current;
            scheduler.CurrentTask = task;
            task.Process.RunningTask = task;
            SynchronizationContext.SetSynchronizationContext(scheduler.GetSynchronizationContextFor(task));
        }

        public void Dispose()
        {
            if (ReferenceEquals(_task.Process.RunningTask, _task))
                _task.Process.RunningTask = null;
            SynchronizationContext.SetSynchronizationContext(_previousSynchronizationContext);
            _scheduler.CurrentTask = _previousTask;
        }
    }

#if !PODISH_BROWSER_SYNC
    private sealed class GuestVirtualCpus : IDisposable
    {
        private readonly KernelScheduler _scheduler;
        private readonly NativeCpuPool _pool;
#if FIBER_AARCH64_SMP && FIBER_GUEST_I386
        private int _mixedWorkerLimit;
        private NativeRoundBuffers? _mixedBuffers;
        private ulong _mixedGeneration;
        private int _mixedCount;
#endif
        public nint RoundStop { get; private set; }
        public GuestSlice[] Slices { get; }
        public (FiberTask Task, bool Stepping)[] Staged { get; }
        public bool FitsHostCpuCount { get; }

        public GuestVirtualCpus(KernelScheduler scheduler, int count)
        {
            _scheduler = scheduler;
            FitsHostCpuCount = count <= Environment.ProcessorCount;
            Slices = new GuestSlice[count];
            Staged = new (FiberTask, bool)[count];
            for (var index = 0; index < count; ++index)
            {
#if FIBER_I386_SMP
                Slices[index] = new GuestSlice(this);
#else
                Slices[index] = new GuestSlice();
#endif
            }
            var spin = FitsHostCpuCount ? (OperatingSystem.IsMacOS() ? 8u : 4u) : 0u;
            _pool = new NativeCpuPool(count, spin);


        }

        private void CollectMemoryContexts(out MemoryRuntimeContext? first, out MemoryRuntimeContext[]? extra)
        {
            first = null;
            extra = null;
            for (var index = 0; index < Slices.Length; ++index)
            {
                if (Slices[index].Task is not { } task) continue;
                var context = task.CPU.MemoryContext;
                if (first == null)
                {
                    first = context;
                    continue;
                }
                if (ReferenceEquals(first, context)) continue;
                if (extra == null)
                {
                    extra = [context];
                    continue;
                }
                var found = false;
                for (var i = 0; i < extra.Length; ++i)
                    if (ReferenceEquals(extra[i], context)) { found = true; break; }
                if (found) continue;
                Array.Resize(ref extra, extra.Length + 1);
                extra[^1] = context;
            }
        }

        internal MemoryLifetimeScope EnterGuestScope(MemoryRuntimeContext? extraContext = null)
        {
            CollectMemoryContexts(out var first, out var extra);
            if (extraContext != null)
            {
                if (first == null) first = extraContext;
                else if (!ReferenceEquals(first, extraContext))
                {
                    if (extra == null) extra = [extraContext];
                    else
                    {
                        var found = false;
                        for (var i = 0; i < extra.Length; ++i)
                            if (ReferenceEquals(extra[i], extraContext)) { found = true; break; }
                        if (!found)
                        {
                            Array.Resize(ref extra, extra.Length + 1);
                            extra[^1] = extraContext;
                        }
                    }
                }
            }
            return MemoryLifetimeScope.Enter(first, extra);
        }

#if FIBER_AARCH64_SMP
#if FIBER_NATIVE_KERNEL
        public LocalFutexDispatch LocalWaits { get; } = new();
        public ReadyLeases Leases { get; } = new();
        public RoundCompletions Completions { get; } = new();
        public bool UrgentStop => _scheduler._urgentGuestStop;
#endif

        public void Run(int count, bool allowContinuation, GuestRenewalWindow renewalWindow)
        {
            var oneSharedAddressSpace = AssignParallelFaultModes(count, null);
            PrepareParallelCodeCaches(count, mixedOwner: false);
            if (allowContinuation)
            {
                for (var index = 0; index < count; ++index)
                {
                    var slice = Slices[index];
                    if (!slice.Stepping && slice.Task is { Ptrace: null } task && !task.Process.NeedsCpuTimeAccounting)
                        continue;
                    allowContinuation = false;
                    break;
                }
            }
#if FIBER_NATIVE_KERNEL
            if (!LocalWaits.Begin(_scheduler, Slices, count) && oneSharedAddressSpace)
                Leases.Begin(_scheduler, Slices, count);
            try
            {
#endif
                var continuationLimit = allowContinuation && oneSharedAddressSpace ? SharedAddressSpaceContinuationLimit : 0;
                CollectMemoryContexts(out var memoryContext, out var extraContexts);
                using var execution = _scheduler.BeginGuestExecution(
                    memoryContext: memoryContext, additionalContexts: extraContexts);
                RoundStop = execution.Stop;
                RunWorkers(count, continuationLimit, renewalWindow, allowRenewal: true);
#if FIBER_NATIVE_KERNEL
            }
            finally
            {
                LocalWaits.End();
                Leases.End(_scheduler, Slices, count);
            }
#endif
        }
#endif

#if FIBER_I386_SMP
        public bool RunI386Cohort(int count)
        {
            var hasI386 = false;
            for (var index = 0; index < count; ++index)
            {
                if (Slices[index].Task is not { } task || task.CPU.IsAArch64) continue;
                hasI386 = true;
                if (GuestSmpNative.PrepareI386ParallelCodeCache(task.CPU.State, Slices.Length) == 0) return false;
            }
#if FIBER_AARCH64_SMP
            AssignParallelFaultModes(count, null);
            PrepareParallelCodeCaches(count, mixedOwner: false);
            // Cross-ISA owner work keeps the established first ARM service
            // checkpoint even when the i386 interrupt was deferred by a worker.
            if (hasI386)
                for (var index = 0; index < count; ++index)
                    if (Slices[index].Task?.CPU.IsAArch64 == true) Slices[index].MixedOwner = true;
#else
            if (!hasI386) return false;
#endif
            CollectMemoryContexts(out var memoryContext, out var extraContexts);
            var continuationLimit = FitsHostCpuCount && count == Slices.Length &&
                !_scheduler.HasPendingWakeWork() && !_scheduler.TimerSystem.HasLiveTimerDueWithinTwoTicks()
                ? SharedAddressSpaceContinuationLimit : 0;
            using var execution = _scheduler.BeginGuestExecution(memoryContext: memoryContext,
                additionalContexts: extraContexts);
            RoundStop = execution.Stop;
            RunWorkers(count, continuationLimit, new GuestRenewalWindow(false, -1, 0), allowRenewal: false);
            return true;
        }
#endif

        private bool VisitOwnerUrgentStop()
        {
            // Read-only managed owner visit between native completions. Do not
            // drain events, execute guest callbacks, inspect ordinary ready/
            // timer/channel state or alter leases here: only actual urgent
            // ingress or a scheduler stop closes admission and drains jobs.
            return _scheduler._urgentGuestStop || !_scheduler.Running;
        }

        private static int EmergencyDrainNativeRound(NativeCpuPool pool, ulong generation)
        {
            int result;
            try
            {
                // One urgent request closes fresh admission and must prove the
                // native round terminal in that single call.
                result = pool.Advance(generation, NativeCpuPool.AdvanceUrgentDrain);
            }
            catch (Exception error)
            {
                Environment.FailFast(
                    $"Native CPU pool generation {generation} emergency mode-2 drain threw. " +
                    "This is a native advance ABI invariant failure: a live round cannot unwind without terminal proof.",
                    error);
                throw;
            }
            if (result is not (NativeCpuPool.AdvanceDrainedSuccess or NativeCpuPool.AdvanceDrainedFailed))
            {
                Environment.FailFast(
                    $"Native CPU pool generation {generation} emergency mode-2 drain returned {result}; " +
                    "expected terminal 0 or 1. This is a native advance ABI invariant failure: " +
                    "a live round cannot unwind without terminal proof.");
                throw new InvalidOperationException("Environment.FailFast returned.");
            }
            return result;
        }

        private int AdvanceWorkers(ulong generation, GuestRenewalPolicy renewal)
        {
            var urgent = VisitOwnerUrgentStop();
            var renewing = !urgent && renewal.Eligible &&
                           _scheduler.OwnerAllowsGuestRenewal(renewal.Window);
            while (true)
            {
                var mode = urgent
                    ? NativeCpuPool.AdvanceUrgentDrain
                    : renewing
                        ? NativeCpuPool.AdvanceWaitRenewOne
                        : NativeCpuPool.AdvanceWaitOne;
                var result = _pool.Advance(generation, mode);
                if (result is NativeCpuPool.AdvanceDrainedSuccess or NativeCpuPool.AdvanceDrainedFailed)
                    return result;
                if (urgent)
                    throw new InvalidOperationException(
                        "Native urgent mode-2 advance did not drain the active round in one call.");
                if (result != NativeCpuPool.AdvancePending &&
                    result != NativeCpuPool.AdvancePendingProgress)
                    throw new InvalidOperationException("Native Rust CPU pool rejected the active round generation.");
                if (mode == NativeCpuPool.AdvanceWaitRenewOne &&
                    result == NativeCpuPool.AdvancePendingProgress)
                    _scheduler.RecordGuestRenewalAdvance();
                // One completion (or a pending step) retired; visit the managed
                // owner read-only before requesting the next native advance.
                urgent |= VisitOwnerUrgentStop();
                if (renewing && !urgent && !_scheduler.OwnerAllowsGuestRenewal(renewal.Window))
                {
                    GuestSmpNative.RequestUrgentStop(RoundStop);
                    urgent = true;
                }
            }
        }

#if FIBER_AARCH64_SMP && FIBER_NATIVE_KERNEL
        private static bool NativePrimaryRequestsEligible(NativeRoundBuffers buffers, int capacity)
        {
            if (buffers.Count != capacity) return false;
            for (var lane = 0; lane < capacity; ++lane)
            {
                var request = buffers.Requests[lane];
                if (request.Cpu == 0 || request.Task == 0 || request.Budget == 0 ||
                    request.Kind != NativeCpuAbi.KindAArch64Cooperative ||
                    request.Lane != (uint)lane || request.LaneCount != (uint)capacity ||
                    (request.Flags & (NativeCpuAbi.FlagStepping | NativeCpuAbi.FlagMixedOwner)) != 0)
                    return false;
            }
            return true;
        }
#endif

        private void RunWorkers(int count, ulong continuationLimit, GuestRenewalWindow renewalWindow,
            bool allowRenewal)
        {
            var capacity = Slices.Length;
            var submission = _pool.NextSubmission();
            var plan = BuildFollowupPlan(capacity, submission);
            var buffers = _pool.AcquireRound(plan);
            var ownerThreadId = Environment.CurrentManagedThreadId;
            var generationOpen = false;
            ulong generation = 0;
            try
            {
                for (var index = 0; index < count; ++index)
                {
                    if (Slices[index].Task is not { } task) continue;
                    PrepareRequest(buffers, index, capacity, submission, task, Slices[index], localResume: false,
                        followup: false);
                }
                buffers.Timings[0].HostThreadId = (uint)ownerThreadId;
#if FIBER_AARCH64_SMP
                var noFollowup = plan == null;
#if FIBER_NATIVE_KERNEL
                if (LocalWaits.HasPlan || Leases.Active) noFollowup = false;
#endif
                var renewal = new GuestRenewalPolicy(
                    allowRenewal && noFollowup && continuationLimit > 0 &&
                    _scheduler.CanRenewAArch64Round(Slices, count, capacity) &&
                    NativePrimaryRequestsEligible(buffers, capacity),
                    renewalWindow);
#else
                var renewal = new GuestRenewalPolicy(false, renewalWindow);
#endif
                generation = _pool.Begin(buffers, continuationLimit);
                if (generation == 0)
                    throw new InvalidOperationException("Native Rust CPU pool rejected the round.");
                generationOpen = true;
                var inlineResult = 1;
                int endResult;
                if (_pool.InlineLaneZero)
                {
                    if (buffers.Requests[0].Cpu != 0)
                        inlineResult = _pool.Inline(generation);
                    endResult = _pool.End(generation);
                    if (endResult is not (NativeCpuPool.AdvanceDrainedSuccess or NativeCpuPool.AdvanceDrainedFailed))
                        throw new InvalidOperationException("Native Rust CPU pool rejected the inline round generation.");
                }
                else
                {
                    endResult = AdvanceWorkers(generation, renewal);
                }
                generationOpen = false;
                CompleteRequests(buffers, capacity, inlineResult, endResult);
                HarvestFollowups(plan, buffers, capacity, submission);
            }
            catch (Exception)
            {
                if (generationOpen)
                {
                    // Exceptional path after successful Begin with a live
                    // generation: one emergency mode 2 must prove terminal
                    // before guest MM guards, roots or callbacks are released.
                    EmergencyDrainNativeRound(_pool, generation);
                    generationOpen = false;
                }
                try
                {
                    try
                    {
                        ResetRequestEnvironments(buffers, capacity);
                    }
                    finally
                    {
                        _pool.ReleaseRound();
                    }
                }
                catch
                {
                    // Preserve the original exception after a proven drain;
                    // unproven drains fail fast inside EmergencyDrainNativeRound.
                }
                throw;
            }
            _pool.ReleaseRound();
#if FIBER_AARCH64_SMP
            for (var index = 0; index < capacity; ++index)
                if (Slices[index].Task is { } task && task.CPU.IsAArch64) task.CPU.CommitStagedFaultPages();
#endif
        }

        private NativeFollowupPlan? BuildFollowupPlan(int capacity, ulong submission)
        {
#if FIBER_AARCH64_SMP && FIBER_NATIVE_KERNEL
            if (LocalWaits.HasPlan)
            {
                var candidates = LocalWaits.PlanCount;
                if (candidates == 0) return null;
                var plan = _pool.AcquireFollowupPlan(NativeCpuAbi.FollowupLocalFutex, capacity, candidates,
                    GuestSlice.ResumeLimit, (ulong)RoundStop);
                try
                {
                    plan.HoldSource(LocalWaits.SourceHandle);
                    plan.Source = (ulong)LocalWaits.SourceHandle!.DangerousGetHandle();
                    for (var slot = 0; slot < candidates; ++slot)
                    {
                        var task = LocalWaits.PlanRoot(slot);
                        plan.Roots[slot] = task;
                        plan.Tickets[slot] = LocalWaits.PlanTicket(slot);
                        PrepareRequestCandidate(plan, slot, capacity, submission, task, localFutex: true);
                    }
                    return plan;
                }
                catch
                {
                    for (var slot = 0; slot < candidates; ++slot)
                    {
                        if (plan.Prepared[slot] && plan.Roots[slot] is FiberTask task && task.CPU.IsAArch64)
                            task.CPU.EndStructuredAArch64Slice();
                    }
                    plan.ReleaseRoundData();
                    throw;
                }
            }
            if (Leases.Active)
            {
                var candidates = Leases.PlanCount;
                if (candidates == 0) return null;
                var plan = _pool.AcquireFollowupPlan(NativeCpuAbi.FollowupReadyLease, capacity, candidates,
                    GuestSlice.ResumeLimit, (ulong)RoundStop);
                plan.LeasesGeneration = Leases.Generation;
                try
                {
                    plan.HoldSource(Leases.SourceHandle);
                    plan.Source = (ulong)Leases.SourceHandle!.DangerousGetHandle();
                    for (var slot = 0; slot < candidates; ++slot)
                    {
                        var task = Leases.PlanRoot(slot);
                        plan.Roots[slot] = task;
                        PrepareRequestCandidate(plan, slot, capacity, submission, task, localFutex: false);
                    }
                    return plan;
                }
                catch
                {
                    for (var slot = 0; slot < candidates; ++slot)
                    {
                        if (plan.Prepared[slot] && plan.Roots[slot] is FiberTask task && task.CPU.IsAArch64)
                            task.CPU.EndStructuredAArch64Slice();
                    }
                    plan.ReleaseRoundData();
                    throw;
                }
            }
#endif
            return null;
        }

        private void PrepareRequestCandidate(NativeFollowupPlan plan, int slot, int capacity, ulong submission,
            FiberTask task, bool localFutex)
        {
            var request = new NativeSliceRequest
            {
                Size = NativeCpuAbi.RequestSize,
                Version = NativeCpuAbi.Version,
                Kind = NativeCpuAbi.KindAArch64Cooperative,
                Flags = localFutex ? NativeCpuAbi.FlagLocalFutexResume : 0,
                Cpu = (ulong)task.CPU.State,
                Stop = (ulong)RoundStop,
                Task = (ulong)task.NativeState.DangerousGetHandle(),
                DispatchGeneration = submission,
                AddressSpaceGeneration = task.Process.Mem.AddressSpaceIdentity,
                Budget = localFutex ? 4096UL : (ulong)ParallelInstructionLimit,
                Lane = 0,
                LaneCount = (uint)capacity,
                CacheLane = 0,
                PinnedCpu = (uint)task.LastVirtualCpu
            };
            plan.Requests[slot] = request;
            plan.Prepared[slot] = true;
#if FIBER_AARCH64_SMP && FIBER_GUEST_AARCH64
            if (task.CPU.IsAArch64)
                plan.KernelUsed[slot] = task.CPU.BeginStructuredAArch64Slice(task, stepping: false,
                    mixedOwner: false, Engine.ParallelFaultMode.None, localFutex, ref plan.Requests[slot],
                    ref plan.KernelRound(slot), plan.KernelRoundPointer(slot),
                    preparingCandidate: true);
#endif
        }

        private void PrepareRequest(NativeRoundBuffers buffers, int lane, int capacity, ulong submission,
            FiberTask task, GuestSlice slice, bool localResume, bool followup)
        {
            var request = new NativeSliceRequest
            {
                Size = NativeCpuAbi.RequestSize,
                Version = NativeCpuAbi.Version,
                Cpu = (ulong)task.CPU.State,
                Stop = (ulong)RoundStop,
                Task = (ulong)task.NativeState.DangerousGetHandle(),
                DispatchGeneration = submission,
                AddressSpaceGeneration = task.Process.Mem.AddressSpaceIdentity,
                Budget = ParallelInstructionLimit,
                Lane = (uint)lane,
                LaneCount = (uint)capacity,
                CacheLane = 0,
                PinnedCpu = (uint)task.LastVirtualCpu
            };
            if (task.CPU.IsAArch64)
            {
#if FIBER_AARCH64_SMP
#if FIBER_GUEST_I386
                var mixedOwner = slice.MixedOwner;
#else
                const bool mixedOwner = false;
#endif
                request.Kind = NativeCpuAbi.KindAArch64Cooperative;
                request.Flags = (slice.Stepping ? NativeCpuAbi.FlagStepping : 0) |
                                (mixedOwner ? NativeCpuAbi.FlagMixedOwner : 0) |
                                NativeCpuAbi.FlagNativeServices;
                request.CacheLane = slice.CanonicalCacheLane ? 0u : (uint)lane;
                buffers.Requests[lane] = request;
#if FIBER_GUEST_AARCH64
                task.CPU.BeginStructuredAArch64Slice(task, slice.Stepping, mixedOwner,
                    slice.FaultMode, localResume, ref buffers.Requests[lane],
                    ref buffers.KernelRound(lane), buffers.KernelRoundPointer(lane));
#endif
#else
                buffers.Requests[lane] = default;
#endif
            }
            else
            {
#if FIBER_I386_SMP
                request.Kind = NativeCpuAbi.KindI386Cooperative;
                request.Flags = (slice.ExclusiveI386Data ? NativeCpuAbi.FlagExclusiveData : 0) |
                                NativeCpuAbi.FlagNativeServices;
                buffers.Requests[lane] = request;
                task.CPU.BeginStructuredI386Slice();
#else
                buffers.Requests[lane] = default;
#endif
            }
        }

        private void ResetActiveEnvironments(NativeRoundBuffers buffers, int capacity)
        {
            for (var lane = 0; lane < capacity; ++lane)
            {
                if (buffers.Requests[lane].Cpu == 0 || Slices[lane].Task is not { } task) continue;
                if (task.CPU.IsAArch64)
                {
#if FIBER_AARCH64_SMP
                    task.CPU.EndStructuredAArch64Slice();
#endif
                }
#if FIBER_I386_SMP
                else task.CPU.EndStructuredI386Slice();
#endif
            }
        }

        private void ResetRequestEnvironments(NativeRoundBuffers buffers, int capacity)
        {
            ResetActiveEnvironments(buffers, capacity);
            if (buffers.Followup is { } plan)
            {
                for (var slot = 0; slot < plan.CandidateCount; ++slot)
                {
                    if (!plan.Prepared[slot] || plan.Roots[slot] is not FiberTask task) continue;
#if FIBER_AARCH64_SMP
                    if (task.CPU.IsAArch64) task.CPU.EndStructuredAArch64Slice();
#endif
                }
            }
        }

        private void CompleteRequests(NativeRoundBuffers buffers, int capacity,
            int inlineResult, int endResult)
        {
            var anyFailure = endResult != 1;
            try
            {
                for (var lane = 0; lane < capacity; ++lane)
                {
                    var request = buffers.Requests[lane];
                    if (request.Cpu == 0) continue;
                    var slice = Slices[lane];
                    if (slice.Task is not { } task) continue;
                    var timing = buffers.Timings[lane];
                    slice.HostThreadId = unchecked((int)timing.HostThreadId);
                    slice.ElapsedTicks = timing.ElapsedNs == 0
                        ? 0
                        : Math.Max(1, (long)(timing.ElapsedNs * (double)Stopwatch.Frequency / 1_000_000_000.0));
                    var result = buffers.Results[lane];
                    if (task.CPU.IsAArch64)
                    {
#if FIBER_AARCH64_SMP && FIBER_GUEST_AARCH64
                        if (request.KernelEnter != 0)
                            task.CPU.ApplyKernelRound(task, ref buffers.KernelRound(lane));
                        task.CPU.EndStructuredAArch64Slice();
#endif
                    }
                    else
                    {
#if FIBER_I386_SMP
                        task.CPU.ApplyStructuredI386Result(result);
                        task.CPU.EndStructuredI386Slice();
#endif
                    }
                    if (result.Size != NativeCpuAbi.ResultSize || result.Version != NativeCpuAbi.Version ||
                        result.Exit == NativeCpuAbi.ExitFailure)
                    {
                        slice.Failure ??= ExceptionDispatchInfo.Capture(
                            new InvalidOperationException("Native guest slice entry rejected the request."));
                        anyFailure = true;
                    }
                    else if (lane == 0 && _pool.InlineLaneZero && inlineResult != 1)
                    {
                        slice.Failure ??= ExceptionDispatchInfo.Capture(
                            new InvalidOperationException("Native inline lane zero failed."));
                        anyFailure = true;
                    }
                }
                if (anyFailure)
                {
                    var surfaced = false;
                    for (var lane = 0; lane < capacity; ++lane)
                        if (buffers.Requests[lane].Cpu != 0 && Slices[lane].Failure != null)
                        {
                            surfaced = true;
                            break;
                        }
                    if (!surfaced)
                        for (var lane = 0; lane < capacity; ++lane)
                            if (buffers.Requests[lane].Cpu != 0 && Slices[lane].Task != null)
                            {
                                Slices[lane].Failure = ExceptionDispatchInfo.Capture(
                                    new InvalidOperationException("Native guest execution could not complete."));
                                break;
                            }
                }
            }
            finally
            {
                ResetActiveEnvironments(buffers, capacity);
            }
        }

        private static bool AcceptedResult(in NativeSliceResult result) =>
            result.Size == NativeCpuAbi.ResultSize && result.Version == NativeCpuAbi.Version &&
            result.Exit <= NativeCpuAbi.ExitStop;

        private void HarvestFollowups(NativeFollowupPlan? plan, NativeRoundBuffers buffers, int capacity,
            ulong submission)
        {
            if (plan == null) return;
#if FIBER_AARCH64_SMP
            try
            {
                Array.Clear(plan.FailedSlots, 0, plan.CandidateCount);
                Array.Clear(plan.ClaimedSlots, 0, plan.CandidateCount);
                for (var lane = 0; lane < capacity; ++lane)
                {
                    var runCount = plan.RunCounts[lane];
                    if (runCount > (uint)plan.MaxRuns) runCount = (uint)plan.MaxRuns;
                    for (var index = 0; index < runCount; ++index)
                    {
                        var record = plan.Runs[lane * plan.MaxRuns + index];
                        if (record.Slot >= (uint)plan.CandidateCount) continue;
                        var claimedSlot = (int)record.Slot;
                        plan.ClaimedSlots[claimedSlot] = true;
                        if (plan.Roots[claimedSlot] is not FiberTask resumed ||
                            !AcceptedResult(plan.Results[claimedSlot])) continue;
                        if (!resumed.Exited && resumed.Status != FiberTaskStatus.Terminated &&
                            resumed.Status != FiberTaskStatus.Running)
                            resumed.Status = FiberTaskStatus.Running;
                    }
                }
                for (var slot = 0; slot < plan.CandidateCount; ++slot)
                {
                    if (!plan.Prepared[slot] || !plan.ClaimedSlots[slot]) continue;
                    if (plan.Roots[slot] is not FiberTask task) continue;
                    var result = plan.Results[slot];
                    if (!AcceptedResult(result))
                    {
                        plan.FailedSlots[slot] = true;
                        continue;
                    }
#if FIBER_AARCH64_SMP && FIBER_GUEST_AARCH64
                    if (plan.KernelUsed[slot])
                        task.CPU.ApplyKernelRound(task, ref plan.KernelRound(slot));
                    if (result.FaultVector != -1 || result.Exit == NativeCpuAbi.ExitFault)
                        task.CPU.HarvestStructuredFault(result.FaultAccess, result.FaultAddress);
                    if (result.InterruptVector >= 0)
                        task.CPU.HarvestStructuredInterrupt((uint)result.InterruptVector);
#endif
                }
                for (var lane = 0; lane < capacity; ++lane)
                {
                    var slice = Slices[lane];
                    if (slice.Task is not { } primary) continue;
                    var primaryResult = buffers.Results[lane];
                    var runCount = plan.RunCounts[lane];
                    if (runCount > (uint)plan.MaxRuns) runCount = (uint)plan.MaxRuns;
                    for (var index = 0; index < runCount; ++index)
                    {
                        var record = plan.Runs[lane * plan.MaxRuns + index];
                        if (record.Slot >= (uint)plan.CandidateCount) continue;
                        var runSlot = (int)record.Slot;
                        if (plan.Roots[runSlot] is not FiberTask resumed) continue;
                        var acceptedFollowup = AcceptedResult(plan.Results[runSlot]);
                        if (acceptedFollowup)
                        {
                            if (plan.Mode == NativeCpuAbi.FollowupReadyLease &&
                                record.Kind == NativeCpuAbi.FollowupReadyLease)
                                resumed.CPU.RecordReadyLeaseDispatch();
                            else if (plan.Mode == NativeCpuAbi.FollowupLocalFutex &&
                                     record.Kind == NativeCpuAbi.FollowupLocalFutex)
                                resumed.CPU.RecordLocalFutexDispatch();
                        }
                        ulong ticket = 0;
                        var readyPosition = -1;
                        if (plan.Mode == NativeCpuAbi.FollowupLocalFutex)
                            ticket = plan.Tickets[runSlot];
                        else
                            readyPosition = runSlot;
                        var ticks = record.ElapsedNs == 0
                            ? 0
                            : Math.Max(1, (long)(record.ElapsedNs * (double)Stopwatch.Frequency / 1_000_000_000.0));
                        try { slice.AddFollowupRun(resumed, ticket, ticks, readyPosition); }
                        catch (Exception error)
                        {
                            slice.Failure ??= ExceptionDispatchInfo.Capture(error);
                        }
                        if (plan.Mode == NativeCpuAbi.FollowupReadyLease &&
                            record.Kind == NativeCpuAbi.FollowupReadyLease &&
                            AcceptedResult(primaryResult) && acceptedFollowup &&
                            !ReferenceEquals(primary, resumed) &&
                            primary.TID != resumed.TID &&
                            primary.TID > 0 && resumed.TID > 0)
                        {
                            Leases.RecordVcpuSwitch(submission, lane, primary.TID, resumed.TID,
                                primaryResult.ConsumedWork, plan.Results[runSlot].ConsumedWork);
                        }
                        if (plan.FailedSlots[runSlot])
                            slice.Failure ??= ExceptionDispatchInfo.Capture(
                                new InvalidOperationException("Native borrowed follow-up slice failed."));
                    }
                }
            }
            finally
            {
                for (var slot = 0; slot < plan.CandidateCount; ++slot)
                {
                    if (!plan.Prepared[slot] || plan.Roots[slot] is not FiberTask task) continue;
                    if (task.CPU.IsAArch64) task.CPU.EndStructuredAArch64Slice();
                }
            }
#endif
        }

#if FIBER_AARCH64_SMP
        private void PrepareParallelCodeCaches(int limit, bool mixedOwner)
        {
            // Restore divided budgets even for a task ineligible for live faults.
            // Its native MM may have borrowed inactive capacity in a previous round.
            for (var index = 0; index < limit; ++index)
            {
                var slice = Slices[index];
                if (slice.Task is not { } task || !task.CPU.IsAArch64) continue;
                var exclusive = !mixedOwner && slice.FaultMode == Engine.ParallelFaultMode.Exclusive;
                slice.CanonicalCacheLane = AArch64Native.PrepareParallelCodeCache(task.CPU.State,
                    Slices.Length, exclusive ? 1 : 0) != 0;
            }
        }

        private bool AssignParallelFaultModes(int limit, FiberTask? mixedOwner)
        {
            var sharedLanes = 0;
            var sharedAddressSpaces = 0;
            for (var index = 0; index < limit; ++index)
            {
                var slice = Slices[index];
                if (slice.Stepping || slice.Task is not { } task || !task.CPU.IsAArch64) continue;

                var identity = task.CPU.CurrentMmuIdentityInternal;
                var memory = task.Process.Mem;
                if (identity == 0 || memory.AddressSpaceIdentity != identity ||
                    mixedOwner != null && (mixedOwner.CPU.CurrentMmuIdentityInternal == identity ||
                                          ReferenceEquals(mixedOwner.Process.Mem, memory))) continue;

                var mode = Engine.ParallelFaultMode.Exclusive;
                var preparedByPeer = false;
                for (var peer = 0; peer < limit; ++peer)
                {
                    if (peer == index || Slices[peer].Task is not { } peerTask) continue;
                    var sharesNative = peerTask.CPU.CurrentMmuIdentityInternal == identity;
                    var sharesManaged = ReferenceEquals(peerTask.Process.Mem, memory);
                    if (sharesNative != sharesManaged)
                    {
                        mode = Engine.ParallelFaultMode.None;
                        break;
                    }
                    if (sharesNative)
                    {
                        mode = Engine.ParallelFaultMode.Shared;
                        preparedByPeer |= peer < index && Slices[peer].FaultMode == Engine.ParallelFaultMode.Shared;
                    }
                }
                if (mode == Engine.ParallelFaultMode.Shared)
                {
                    ++sharedLanes;
                    if (!preparedByPeer)
                    {
                        ++sharedAddressSpaces;
                        AArch64Native.PrepareStagedFaultPages(task.CPU.State);
                    }
                }
                slice.FaultMode = mode;
            }
            return sharedAddressSpaces == 1 && sharedLanes == limit;
        }
#endif

#if FIBER_AARCH64_SMP && FIBER_GUEST_I386
        public void RunMixed(FiberTask owner, bool stepping, int instructionLimit, int workerLimit)
        {
            AssignParallelFaultModes(workerLimit, owner);
            PrepareParallelCodeCaches(workerLimit, mixedOwner: true);
            CollectMemoryContexts(out var memoryContext, out var extraContexts);
            if (memoryContext == null) memoryContext = owner.CPU.MemoryContext;
            else if (!ReferenceEquals(memoryContext, owner.CPU.MemoryContext))
            {
                if (extraContexts == null) extraContexts = [owner.CPU.MemoryContext];
                else
                {
                    var found = false;
                    for (var i = 0; i < extraContexts.Length; ++i)
                        if (ReferenceEquals(extraContexts[i], owner.CPU.MemoryContext)) { found = true; break; }
                    if (!found)
                    {
                        Array.Resize(ref extraContexts, extraContexts.Length + 1);
                        extraContexts[^1] = owner.CPU.MemoryContext;
                    }
                }
            }
            using var execution = _scheduler.BeginGuestExecution(memoryContext: memoryContext,
                additionalContexts: extraContexts);
            RoundStop = execution.Stop;
            var engine = owner.CPU;
            var count = Slices.Length;
            var submission = _pool.NextSubmission();
            var buffers = _pool.AcquireRound(null);
            var ownerThreadId = Environment.CurrentManagedThreadId;
            var started = false;
            engine.SetMixedGuestQuiescence(() =>
            {
                if (_mixedGeneration == 0) return;
                owner.EndGuestCpuAccounting();
                QuiesceMixedWorkers();
                owner.BeginGuestCpuAccounting();
            });
            try
            {
                try
                {
                    // The special mixed i386 owner window executes on the owner thread
                    // and quiesces these ARM workers before any managed callback. Pool
                    // lane zero stays parked; only worker lanes enter the Rust pool.
                    for (var index = 1; index < workerLimit; ++index)
                    {
                        if (Slices[index].Task is not { } worker) continue;
                        Slices[index].MixedOwner = true;
                        PrepareRequest(buffers, index, count, submission, worker, Slices[index], localResume: false,
                            followup: false);
                    }
                    _mixedBuffers = buffers;
                    _mixedCount = count;
                    buffers.Timings[0].HostThreadId = (uint)ownerThreadId;
                    _mixedGeneration = _pool.Begin(buffers);
                    if (_mixedGeneration == 0)
                    {
                        _mixedBuffers = null;
                        throw new InvalidOperationException("Native Rust CPU pool rejected the mixed round.");
                    }
                    _mixedWorkerLimit = workerLimit;
                    started = true;
                    owner.RunPreparedGuestSlice(instructionLimit, stepping, () => QuiesceMixedWorkers());
                }
                catch (Exception)
                {
                    if (started)
                    {
                        try
                        {
                            QuiesceMixedWorkers(emergency: true);
                        }
                        catch
                        {
                            // Preserve the original exception after a proven
                            // drain; unproven drains fail fast inside Quiesce.
                        }
                    }
                    else
                    {
                        try
                        {
                            var generation = _mixedGeneration;
                            if (generation != 0)
                            {
                                EmergencyDrainNativeRound(_pool, generation);
                                _mixedGeneration = 0;
                            }
                            ResetMixedEnvironments(buffers, count);
                            _mixedBuffers = null;
                            _pool.ReleaseRound();
                        }
                        catch
                        {
                            // Preserve the original exception after a proven
                            // drain; unproven drains fail fast inside EmergencyDrainNativeRound.
                        }
                    }
                    throw;
                }
                if (started) QuiesceMixedWorkers();
            }
            finally
            {
                engine.SetMixedGuestQuiescence(null);
            }
        }

        private void ResetMixedEnvironments(NativeRoundBuffers buffers, int count)
        {
            for (var index = 1; index < count; ++index)
            {
                if (Slices[index].Task is not { } worker || buffers.Requests[index].Cpu == 0) continue;
                worker.CPU.EndStructuredAArch64Slice();
            }
        }

        private void QuiesceMixedWorkers(bool emergency = false)
        {
            if (_mixedGeneration == 0) return;
            _mixedWorkerLimit = 0;
            var buffers = _mixedBuffers;
            var generation = _mixedGeneration;
            _mixedGeneration = 0;
            _mixedBuffers = null;
            if (buffers == null)
            {
                // A live generation without buffers is inconsistent; prove the
                // native round terminal before releasing anything, then surface
                // the managed invariant failure.
                EmergencyDrainNativeRound(_pool, generation);
                _pool.ReleaseRound();
                throw new InvalidOperationException(
                    $"Native mixed CPU pool generation {generation} lost its round buffers.");
            }
            var count = _mixedCount;
            ExceptionDispatchInfo? failure = null;
            int endResult;
            if (emergency)
            {
                // Exceptional unwind: one mode 2 must prove terminal before
                // any guest MM guard, slice root or callback is released.
                endResult = EmergencyDrainNativeRound(_pool, generation);
            }
            else
            {
                try
                {
                    // SetRoundStop is part of the protected normal path: if the
                    // entry point throws, the catch below still initiates the
                    // single emergency mode-2 drain before unwinding.
                    AArch64Native.SetRoundStop(RoundStop, 1);
                    endResult = _pool.End(generation);
                    if (endResult is not (NativeCpuPool.AdvanceDrainedSuccess or NativeCpuPool.AdvanceDrainedFailed))
                        throw new InvalidOperationException("Native mixed CPU pool round did not drain.");
                }
                catch (Exception error)
                {
                    endResult = EmergencyDrainNativeRound(_pool, generation);
                    failure = ExceptionDispatchInfo.Capture(error);
                }
            }
            try
            {
                for (var index = 1; index < count; ++index)
                {
                    var slice = Slices[index];
                    if (slice.Task is not { } worker) continue;
                    var request = buffers.Requests[index];
                    if (request.Cpu == 0) continue;
                    var timing = buffers.Timings[index];
                    slice.HostThreadId = unchecked((int)timing.HostThreadId);
                    slice.ElapsedTicks = timing.ElapsedNs == 0
                        ? 0
                        : Math.Max(1, (long)(timing.ElapsedNs * (double)Stopwatch.Frequency / 1_000_000_000.0));
                    if (request.KernelEnter != 0)
                        worker.CPU.ApplyKernelRound(worker, ref buffers.KernelRound(index));
                    var result = buffers.Results[index];
                    if (result.Size != NativeCpuAbi.ResultSize ||
                        result.Version != NativeCpuAbi.Version ||
                        result.Exit == NativeCpuAbi.ExitFailure || endResult != 1)
                        slice.Failure ??= ExceptionDispatchInfo.Capture(
                            new InvalidOperationException("Native mixed peer slice failed."));
                    worker.CPU.CommitStagedFaultPages();
                    worker.LastGuestHostThreadId = slice.HostThreadId;
                    worker.AddCpuTime(FiberTask.ConvertStopwatchTicksToNanoseconds(slice.ElapsedTicks));
                }
            }
            catch (Exception error)
            {
                failure ??= ExceptionDispatchInfo.Capture(error);
            }
            finally
            {
                ResetMixedEnvironments(buffers, count);
                _pool.ReleaseRound();
            }
            failure?.Throw();
        }
#endif

        public void Dispose()
        {
#if FIBER_AARCH64_SMP && FIBER_GUEST_I386
            if (_mixedGeneration != 0)
            {
                try
                {
                    QuiesceMixedWorkers();
                }
                catch
                {
                    // Cleanup already completed after a proven drain; unproven
                    // drains fail fast inside QuiesceMixedWorkers.
                }
            }
            if (_pool.CurrentGeneration == 0) _mixedBuffers = null;
#endif
            _pool.ReleaseRound();
            _pool.Dispose();
#if FIBER_NATIVE_KERNEL && FIBER_AARCH64_SMP
            Leases.Dispose();
#endif
        }
    }

#endif
#if PODISH_BROWSER_SYNC
    private sealed class GuestSlice(int lane)
#elif FIBER_I386_SMP
    private sealed class GuestSlice(GuestVirtualCpus cpus)
#else
    private sealed class GuestSlice
#endif
    {
        private VMAManager? _addressSpace;
        private long _codeCacheSequence;
        private ulong _writeProtectSequence;
#if FIBER_AARCH64_SMP && FIBER_GUEST_I386
        private AArch64Native.MixedMemoryStamp _mixedMemoryStamp;
        public bool MixedOwner { get; set; }
        public bool ForegroundSelection { get; set; }

        public bool CanRunAlongside(FiberTask owner, FiberTask candidate)
        {
            if (ReferenceEquals(owner.Process, candidate.Process) ||
                ReferenceEquals(owner.Process.Mem, candidate.Process.Mem) ||
                HasUnprovenFileViewIsolation(owner.Process.Mem, candidate.Process.Mem)) return false;
            return AArch64Native.CanShareI386Slice(candidate.CPU.State, owner.CPU.State, ref _mixedMemoryStamp) != 0;
        }
#endif

        public FiberTask? Task { get; private set; }
        public bool Stepping { get; private set; }
#if FIBER_AARCH64_SMP
        public Engine.ParallelFaultMode FaultMode { get; set; }
        public bool CanonicalCacheLane { get; set; }
#endif
#if FIBER_I386_SMP
        public bool ForegroundI386Selection { get; set; }
        public bool ExclusiveI386Data { get; set; }
        public bool HasExclusiveI386Pair(int peerLane) => _i386MemoryStamps is { } stamps &&
                                                        stamps[peerLane].ExclusiveData != 0;
        private GuestSmpNative.I386MemoryStamp[]? _i386MemoryStamps;

        public bool CanRunI386Pair(FiberTask first, FiberTask second, int peerLane)
        {
            _i386MemoryStamps ??= new GuestSmpNative.I386MemoryStamp[cpus.Slices.Length];
            return GuestSmpNative.CanRunI386CooperativePair(first.CPU.State, second.CPU.State,
                ref _i386MemoryStamps[peerLane]) != 0;
        }
#endif
#if FIBER_NATIVE_KERNEL && FIBER_AARCH64_SMP && !PODISH_BROWSER_SYNC
        public const int ResumeLimit = 8;
        public readonly record struct Run(FiberTask Task, ulong Ticket, long Ticks, int ReadyPosition);
        private readonly Run[] _runs = new Run[ResumeLimit];
        private int _runCount;
        public ReadOnlySpan<Run> Runs => _runs.AsSpan(0, _runCount);
        internal void AddFollowupRun(FiberTask task, ulong ticket, long ticks, int readyPosition)
        {
            if (_runCount == _runs.Length)
                throw new InvalidOperationException("Too many borrowed follow-up runs for one lane.");
            _runs[_runCount++] = new Run(task, ticket, ticks, readyPosition);
        }
#endif
        public int HostThreadId { get; internal set; }
        public long ElapsedTicks { get; internal set; }
        public ExceptionDispatchInfo? Failure { get; internal set; }

        public void CaptureAddressSpace(FiberTask task)
        {
            var memory = task.Process.Mem;
            _addressSpace = memory;
            _codeCacheSequence = memory.CurrentCodeCacheSequence;
            _writeProtectSequence = memory.TbWriteProtectSequence;
        }

        public void SyncAddressSpaceIfChanged(FiberTask task)
        {
            var memory = task.Process.Mem;
            if (!ReferenceEquals(_addressSpace, memory) || _codeCacheSequence != memory.CurrentCodeCacheSequence ||
                _writeProtectSequence != memory.TbWriteProtectSequence)
                ProcessAddressSpaceSync.SyncEngineBeforeRun(memory, task.CPU, task.Process);
        }

        public (FiberTask Task, bool Stepping) TakePrepared()
        {
            var task = Task!;
            Task = null;
            return (task, Stepping);
        }

        public void Prepare(FiberTask task, bool stepping)
        {
            Task = task;
            Stepping = stepping;
        }

#if PODISH_BROWSER_SYNC
        public void FinishBrowserSlice(in AArch64Native.BrowserSlice result)
        {
            if (Task == null) return;
            HostThreadId = lane + 1;
            ElapsedTicks = (long)result.ElapsedUs * Stopwatch.Frequency / 1_000_000;
            Task.CPU.SetBrowserService(result.Service, result.Kernel);
        }
#else

#endif
        public void Clear()
        {
#if FIBER_AARCH64_SMP
#if PODISH_BROWSER_SYNC
            Task?.DiscardBrowserRead();
#endif
            Task?.CPU.DiscardPreparedDemandZeroPage();
#if FIBER_NATIVE_KERNEL && !PODISH_BROWSER_SYNC
            foreach (var run in Runs) run.Task.CPU.DiscardPreparedDemandZeroPage();
            Array.Clear(_runs, 0, _runCount);
            _runCount = 0;
#endif
#endif
            _addressSpace = null;
            Task = null;
            Failure = null;
#if FIBER_AARCH64_SMP
            FaultMode = Engine.ParallelFaultMode.None;
            CanonicalCacheLane = false;
#endif
#if FIBER_AARCH64_SMP && FIBER_GUEST_I386
            MixedOwner = false;
#endif
#if FIBER_I386_SMP
            ForegroundI386Selection = false;
#endif
        }
    }
}
#endif
