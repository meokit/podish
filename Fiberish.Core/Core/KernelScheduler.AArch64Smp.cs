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
#if FIBER_AARCH64_SMP
    private const ulong SharedAddressSpaceContinuationLimit = 1_000_000;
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

    private GuestExecution BeginGuestExecution(uint participatingLanes = 0, ulong continuationLimit = 0)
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
            GuestSmpNative.BeginRound(_guestRoundStop, participatingLanes, continuationLimit);
            // The producer either observes the active round after publishing
            // work, or we see its item here after resetting the native flags.
            _urgentGuestStop = _urgentEvents.Reader.TryPeek(out _);
            if (_urgentGuestStop) GuestSmpNative.RequestUrgentStop(_guestRoundStop);
            _guestExecutionActive = true;
            return new GuestExecution(this, _guestRoundStop);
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

    private readonly struct GuestExecution(KernelScheduler scheduler, nint stop) : IDisposable
    {
        public nint Stop => stop;

        public void Dispose()
        {
            lock (scheduler._guestIngressGate)
                scheduler._guestExecutionActive = false;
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
            using var execution = BeginGuestExecution();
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

    private void RunAArch64GuestRound(GuestVirtualCpus cpus, FiberTask firstTask, bool foregroundDispatch)
    {
        var count = 0;
        var remainingAttempts = cpus.Slices.Length;
        var task = firstTask;
        try
        {
            do
            {
                if (task.Status == FiberTaskStatus.Ready)
                {
                    var interactive = foregroundDispatch || IsInteractiveDispatch(task);
                    if (interactive) task.ConsumeInteractiveBurstDispatch();
                    task.Status = FiberTaskStatus.Running;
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
            cpus.Run(count, allowContinuation);
#if FIBER_NATIVE_KERNEL && !PODISH_BROWSER_SYNC
            var resumedTasks = cpus.Completions.Consume(cpus.Slices, count);
            FinishParallelFutexes(cpus, count, resumedTasks);
#elif PODISH_BROWSER_SYNC
            FinishParallelFutexes(cpus, count);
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
#endif
        }
        finally
        {
#if FIBER_NATIVE_KERNEL && !PODISH_BROWSER_SYNC
            cpus.Completions.ClearCompleted();
#endif
            for (var index = 0; index < count; ++index)
                cpus.Slices[index].Clear();
        }
    }

    private void FinishParallelFutexes(GuestVirtualCpus cpus, int count, ArraySegment<FiberTask> resumed = default)
    {
        // Every new ticket must be rooted before draining any bucket:
        // another lane may already have woken it in this very round.
        // A resumed task may already have made a second WAIT or WAKE. The
        // previous wait was detached before this pass and still has its own
        // ticket in the completion FIFO.
        FiberTask? At(int index) => index < count ? cpus.Slices[index].Task : resumed[index - count];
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
        private readonly IVirtualCpu[] _workers;
#if FIBER_AARCH64_SMP && FIBER_GUEST_I386
        private int _mixedWorkerLimit;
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
            _workers = new IVirtualCpu[count - 1];
            for (var index = 0; index < count; ++index)
                Slices[index] = new GuestSlice(this, index);

            try
            {
#if FIBER_NATIVE_KERNEL && FIBER_AARCH64_SMP
                if (ResidentVirtualCpu.Enabled)
                {
                    foreach (var slice in Slices) slice.BindContext();
                    for (var index = 1; index < count; ++index)
                        _workers[index - 1] = new ResidentVirtualCpu(index, Slices[index], FitsHostCpuCount);
                    return;
                }
#endif
                for (var index = 1; index < count; ++index)
                    _workers[index - 1] = new VirtualCpu(index, Slices[index], FitsHostCpuCount);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

#if FIBER_AARCH64_SMP
#if FIBER_NATIVE_KERNEL
        public LocalFutexDispatch LocalWaits { get; } = new();
        public ReadyLeases Leases { get; } = new();
        public RoundCompletions Completions { get; } = new();
        public bool UrgentStop => _scheduler._urgentGuestStop;
#endif
        public void Run(int count, bool allowContinuation)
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
            // A replacement slice must never subtract a second time from the
            // initial lane count used by the optional extra-budget protocol.
            if (LocalWaits.Begin(_scheduler, Slices, count)) allowContinuation = false;
            else if (oneSharedAddressSpace) Leases.Begin(_scheduler, Slices, count);
            if (Leases.Active) allowContinuation = false;
            try
            {
#endif
                var continuationLimit = allowContinuation && oneSharedAddressSpace ? SharedAddressSpaceContinuationLimit : 0;
                using var execution = _scheduler.BeginGuestExecution(allowContinuation ? (uint)count : 0, continuationLimit);
                RoundStop = execution.Stop;
                RunWorkers(count);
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
            using var execution = _scheduler.BeginGuestExecution();
            RoundStop = execution.Stop;
            RunWorkers(count);
            return true;
        }
#endif

        private void RunWorkers(int count)
        {
            for (var index = 1; index < count; ++index)
                if (Slices[index].Task != null) _workers[index - 1].StartSlice();
            if (count != 0) Slices[0].Execute();
            for (var index = 1; index < count; ++index)
                if (Slices[index].Task != null) _workers[index - 1].WaitForSlice();
#if FIBER_AARCH64_SMP
            for (var index = 0; index < count; ++index)
                if (Slices[index].Task is { } task && task.CPU.IsAArch64) task.CPU.CommitStagedFaultPages();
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
            using var execution = _scheduler.BeginGuestExecution();
            RoundStop = execution.Stop;
            var engine = owner.CPU;
            engine.SetMixedGuestQuiescence(() =>
            {
                if (_mixedWorkerLimit == 0) return;
                owner.EndGuestCpuAccounting();
                QuiesceMixedWorkers();
                owner.BeginGuestCpuAccounting();
            });
            try
            {
                for (var index = 1; index < workerLimit; ++index)
                {
                    if (Slices[index].Task == null) continue;
                    Slices[index].MixedOwner = true;
                    _workers[index - 1].StartSlice();
                    _mixedWorkerLimit = index + 1;
                }
                owner.RunPreparedGuestSlice(instructionLimit, stepping, QuiesceMixedWorkers);
            }
            finally
            {
                QuiesceMixedWorkers();
                engine.SetMixedGuestQuiescence(null);
            }
        }

        private void QuiesceMixedWorkers()
        {
            var limit = _mixedWorkerLimit;
            if (limit == 0) return;
            AArch64Native.SetRoundStop(RoundStop, 1);
            _mixedWorkerLimit = 0;
            for (var index = 1; index < limit; ++index)
                if (Slices[index].Task != null) _workers[index - 1].WaitForSlice();
            for (var index = 1; index < limit; ++index)
            {
                var slice = Slices[index];
                if (slice.Task is not { } worker) continue;
                worker.CPU.CommitStagedFaultPages();
                worker.LastGuestHostThreadId = slice.HostThreadId;
                worker.AddCpuTime(FiberTask.ConvertStopwatchTicksToNanoseconds(slice.ElapsedTicks));
            }
        }
#endif

        public void Dispose()
        {
            foreach (var cpu in _workers) cpu?.Dispose();
#if FIBER_NATIVE_KERNEL && FIBER_AARCH64_SMP
            Leases.Dispose();
            foreach (var slice in Slices) slice.ReleaseContext();
#endif
        }
    }

#endif
#if PODISH_BROWSER_SYNC
    private sealed class GuestSlice(int lane)
#else
    private sealed class GuestSlice(GuestVirtualCpus cpus, int lane)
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
        // Each worker owns this buffer until join. Roots never escape the round.
        public const int ResumeLimit = 8;
        public readonly record struct Run(FiberTask Task, ulong Ticket, long Ticks, int ReadyPosition);
        private readonly Run[] _runs = new Run[ResumeLimit];
        private int _runCount;
        private long _resumedTicks;
        public ReadOnlySpan<Run> Runs => _runs.AsSpan(0, _runCount);
        private GCHandle _context;
        public nuint Context => (nuint)GCHandle.ToIntPtr(_context);
        public static GuestSlice FromContext(nuint context) => (GuestSlice)GCHandle.FromIntPtr((nint)context).Target!;
        public void BindContext() => _context = GCHandle.Alloc(this);
        public void ReleaseContext()
        {
            if (_context.IsAllocated) _context.Free();
        }

        public bool RunLocalSlot(int slot, bool ready = false)
        {
            try
            {
                ulong ticket = 0;
                var resumed = ready ? cpus.Leases.Claim(slot) : cpus.LocalWaits.Resolve(slot, out ticket);
                var start = Stopwatch.GetTimestamp();
                try
                {
                    resumed.Status = FiberTaskStatus.Running;
                    if (ready)
                    {
                        resumed.LastVirtualCpu = Task!.LastVirtualCpu;
                        resumed.CPU.RunReadyLease(ParallelInstructionLimit, lane, cpus.Slices.Length, cpus.RoundStop);
                    }
                    else resumed.CPU.ResumeLocalFutex(lane, cpus.Slices.Length, cpus.RoundStop);
                }
                finally
                {
                    var elapsed = Stopwatch.GetTimestamp() - start;
                    _runs[_runCount++] = new Run(resumed, ticket, elapsed, ready ? slot : -1);
                    _resumedTicks += elapsed;
                }
                return !cpus.UrgentStop && !resumed.CPU.NeedsOwnerService;
            }
            catch (Exception error)
            {
                Failure = ExceptionDispatchInfo.Capture(error);
                GuestSmpNative.RequestServiceStop(cpus.RoundStop);
                return false;
            }
        }
#endif
        public int HostThreadId { get; private set; }
        public long ElapsedTicks { get; private set; }
        public ExceptionDispatchInfo? Failure { get; private set; }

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
        public void Execute()
        {
            if (Task is not { } task) return;
            HostThreadId = Environment.CurrentManagedThreadId;
            var start = Stopwatch.GetTimestamp();
            try
            {
#if FIBER_I386_SMP
                if (!task.CPU.IsAArch64)
                {
                    task.CPU.RunParallelI386Round(ParallelInstructionLimit, task.LastVirtualCpu, cpus.Slices.Length, cpus.RoundStop, ExclusiveI386Data);
                    return;
                }
#endif
#if FIBER_AARCH64_SMP
#if FIBER_GUEST_I386
                var mixed = MixedOwner;
#else
                const bool mixed = false;
#endif
                var cacheLane = CanonicalCacheLane ? 0 : lane;
                task.CPU.RunParallelGuestRound(ParallelInstructionLimit, Stepping, cacheLane, cpus.Slices.Length,
                    mixed, cpus.RoundStop, FaultMode);
#if FIBER_NATIVE_KERNEL
                if (!cpus.UrgentStop)
                {
                    if (cpus.Leases.Active) cpus.Leases.Dispatch(this, task);
                    else cpus.LocalWaits.Dispatch(this, task.LastVirtualCpu);
                }
#endif
#endif
            }
            catch (Exception error)
            {
                Failure = ExceptionDispatchInfo.Capture(error);
                GuestSmpNative.RequestServiceStop(cpus.RoundStop);
            }
            finally
            {
                ElapsedTicks = Stopwatch.GetTimestamp() - start;
#if FIBER_NATIVE_KERNEL && FIBER_AARCH64_SMP
                ElapsedTicks -= _resumedTicks;
#endif
            }
        }

#endif
        public void Clear()
        {
#if FIBER_AARCH64_SMP
            Task?.CPU.DiscardPreparedDemandZeroPage();
#if FIBER_NATIVE_KERNEL && !PODISH_BROWSER_SYNC
            foreach (var run in Runs) run.Task.CPU.DiscardPreparedDemandZeroPage();
            Array.Clear(_runs, 0, _runCount);
            _runCount = 0;
            _resumedTicks = 0;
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

#if !PODISH_BROWSER_SYNC
    // Each handoff has a single producer and consumer and one outstanding notification.
    private sealed class VirtualCpuHandoff(bool spinBeforeWaiting) : IDisposable
    {
        private const int Empty = 0;
        private const int Parked = 1;
        private const int Ready = 2;
        private static readonly long SpinTicks = Stopwatch.Frequency * (OperatingSystem.IsMacOS() ? 8 : 4) / 1_000_000;
        private readonly AutoResetEvent _wake = new(false);
        private int _state;

        public void Wait()
        {
            if (spinBeforeWaiting && SpinTicks != 0 && Volatile.Read(ref _state) == Empty)
            {
                var deadline = Stopwatch.GetTimestamp() + SpinTicks;
                while (Volatile.Read(ref _state) == Empty && Stopwatch.GetTimestamp() < deadline)
                    Thread.SpinWait(16);
            }

            if (Interlocked.CompareExchange(ref _state, Parked, Empty) == Empty)
                _wake.WaitOne();
            Volatile.Write(ref _state, Empty);
        }

        public void Signal()
        {
            if (Interlocked.Exchange(ref _state, Ready) == Parked)
                _wake.Set();
        }

        public void Dispose() => _wake.Dispose();
    }

    private interface IVirtualCpu : IDisposable
    {
        void StartSlice();
        void WaitForSlice();
    }

    private sealed class VirtualCpu : IVirtualCpu
    {
        private readonly Thread _thread;
        private readonly VirtualCpuHandoff _start;
        private readonly VirtualCpuHandoff _done;
        private readonly GuestSlice _slice;
        private bool _stop;

        public VirtualCpu(int index, GuestSlice slice, bool allowSpinning)
        {
            _slice = slice;
            _start = new VirtualCpuHandoff(allowSpinning);
            _done = new VirtualCpuHandoff(allowSpinning);
            _thread = new Thread(Run)
            {
                IsBackground = true,
                Name = $"Podish vCPU {index}"
            };
            try
            {
                _thread.Start();
            }
            catch
            {
                _start.Dispose();
                _done.Dispose();
                throw;
            }
        }

        public void StartSlice() => _start.Signal();
        public void WaitForSlice() => _done.Wait();

        private void Run()
        {
            while (true)
            {
                _start.Wait();
                if (_stop) return;
                _slice.Execute();
                _done.Signal();
            }
        }

        public void Dispose()
        {
            _stop = true;
            _start.Signal();
            _thread.Join();
            _start.Dispose();
            _done.Dispose();
        }
    }
#endif
}
#endif
