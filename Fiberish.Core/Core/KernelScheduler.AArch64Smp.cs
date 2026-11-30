#if FIBER_AARCH64_SMP
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using Fiberish.Cpu.Native;
using Fiberish.Memory;

namespace Fiberish.Core;

public partial class KernelScheduler
{
    private const int ParallelInstructionLimit = 250_000;
    private const ulong SharedAddressSpaceContinuationLimit = 1_000_000;
    private readonly object _armIngressGate = new();
    private nint _armRoundStop;
    private bool _armExecutionActive;
    private Engine? _soloAArch64Engine;

    private bool EnqueueUrgentArmIngress(SchedulerWorkItem item)
    {
        lock (_armIngressGate)
        {
            if (_disposed || !_urgentEvents.Writer.TryWrite(item)) return false;
            if (_armExecutionActive) AArch64Native.RequestUrgentRoundStop(_armRoundStop);
            return true;
        }
    }

    private ArmExecution BeginArmExecution(uint participatingLanes = 0, ulong continuationLimit = 0)
    {
        lock (_armIngressGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_armExecutionActive)
                throw new InvalidOperationException("AArch64 scheduler execution cannot be re-entered.");
            if (_armRoundStop == 0)
            {
                _armRoundStop = AArch64Native.CreateRoundStop();
                if (_armRoundStop == 0) throw new OutOfMemoryException("Could not allocate the vCPU stop flag.");
            }
            AArch64Native.BeginBudgetRoundWithLimit(_armRoundStop, participatingLanes, continuationLimit);
            // The producer either observes the active round after publishing
            // work, or we see its item here after resetting the native flags.
            if (_urgentEvents.Reader.TryPeek(out _)) AArch64Native.RequestUrgentRoundStop(_armRoundStop);
            _armExecutionActive = true;
            return new ArmExecution(this, _armRoundStop);
        }
    }

    private void ReleaseArmRoundStop()
    {
        lock (_armIngressGate)
        {
            if (_armExecutionActive || _armRoundStop == 0) return;
            AArch64Native.DestroyRoundStop(_armRoundStop);
            _armRoundStop = 0;
        }
    }

    private readonly struct ArmExecution(KernelScheduler scheduler, nint stop) : IDisposable
    {
        public nint Stop => stop;

        public void Dispose()
        {
            lock (scheduler._armIngressGate)
                scheduler._armExecutionActive = false;
            if (scheduler._disposed) scheduler.ReleaseArmRoundStop();
        }
    }

    internal void RunSoloAArch64Slice(FiberTask task, ulong instructionLimit, bool stepping)
    {
        task.LastVirtualCpu = 0;
        task.LastGuestHostThreadId = Environment.CurrentManagedThreadId;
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
            using var execution = BeginArmExecution();
            task.CPU.RunInterruptibleSoloAArch64Slice(instructionLimit, execution.Stop);
        }
        finally
        {
            _soloAArch64Engine = previousSoloEngine;
        }
    }

    private void RunAArch64GuestRound(AArch64VirtualCpus cpus, FiberTask firstTask, bool foregroundDispatch)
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
                    var interactive = foregroundDispatch || ShouldUseForegroundQueue(task);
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
            var activeCount = 0;
            GuestSlice? solo = null;
            for (var index = 0; index < count; ++index)
            {
                var slice = cpus.Slices[index];
                task = slice.Task!;
                if (Running && task.Status == FiberTaskStatus.Running && !task.IsRetiring &&
                    task.CPU.IsAArch64 && task.TryEnterGuestRun())
                {
                    slice.SyncAddressSpaceIfChanged(task);
                    task.LastVirtualCpu = index;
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

            // Approved synchronous syscalls can complete in a slice. Owner-only
            // services and lifecycle work wait for every worker.
            // Extra work can only fill a wait for another lane's original budget.
            // Skip it if other tasks or scheduler events are already ready.
            var allowContinuation = cpus.FitsHostCpuCount && activeCount == cpus.Slices.Length && !HasPendingWakeWork() &&
                                    !_timerSystem.HasLiveTimerDueWithinTwoTicks();
            cpus.Run(count, allowContinuation);

            for (var index = 0; index < count; ++index)
            {
                var slice = cpus.Slices[index];
                if (slice.Task is not { } executed) continue;
                executed.LastGuestHostThreadId = slice.HostThreadId;
                executed.AddCpuTime(FiberTask.ConvertStopwatchTicksToNanoseconds(slice.ElapsedTicks));
            }

            for (var index = 0; index < count; ++index)
            {
                var slice = cpus.Slices[index];
                slice.Failure?.Throw();
                if (slice.Task is not { Exited: false, IsRetiring: false } completed) continue;
                using (EnterGuestTaskContext(completed))
                    completed.CompleteParallelGuestSlice(slice.Stepping);
                CheckProcessCpuAccounting(completed.Process);
            }
        }
        finally
        {
            for (var index = 0; index < count; ++index)
                cpus.Slices[index].Clear();
        }
    }

    private bool TryDequeueAArch64Task(out FiberTask task, out bool foregroundDispatch)
    {
        task = null!;
        foregroundDispatch = false;
        if (!HasQueuedAArch64Task()) return false;
        TryDequeueInternal(out var dequeued, out foregroundDispatch);
        task = dequeued!;
        return true;
    }

    private bool HasQueuedAArch64Task()
    {
        return (_foregroundRunQueue.TryPeek(out var next) || _runQueue.TryPeek(out next)) && next.CPU.IsAArch64;
    }

    private GuestTaskContext EnterGuestTaskContext(FiberTask task) => new(this, task);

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

    private sealed class AArch64VirtualCpus : IDisposable
    {
        private readonly KernelScheduler _scheduler;
        private readonly VirtualCpu[] _workers;
#if FIBER_GUEST_I386
        private int _mixedWorkerLimit;
#endif
        public nint RoundStop { get; private set; }
        public GuestSlice[] Slices { get; }
        public bool FitsHostCpuCount { get; }

        public AArch64VirtualCpus(KernelScheduler scheduler, int count)
        {
            _scheduler = scheduler;
            FitsHostCpuCount = count <= Environment.ProcessorCount;
            Slices = new GuestSlice[count];
            _workers = new VirtualCpu[count - 1];
            for (var index = 0; index < count; ++index)
                Slices[index] = new GuestSlice(this, index);

            try
            {
                for (var index = 1; index < count; ++index)
                    _workers[index - 1] = new VirtualCpu(index, Slices[index], FitsHostCpuCount);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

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
            var continuationLimit = allowContinuation && oneSharedAddressSpace ? SharedAddressSpaceContinuationLimit : 0;
            using var execution = _scheduler.BeginArmExecution(allowContinuation ? (uint)count : 0, continuationLimit);
            RoundStop = execution.Stop;
            for (var index = 1; index < count; ++index)
                if (Slices[index].Task != null) _workers[index - 1].StartSlice();
            if (count != 0) Slices[0].Execute();
            for (var index = 1; index < count; ++index)
                if (Slices[index].Task != null) _workers[index - 1].WaitForSlice();
            for (var index = 0; index < count; ++index)
                Slices[index].Task?.CPU.CommitStagedFaultPages();
        }

        private void PrepareParallelCodeCaches(int limit, bool mixedOwner)
        {
            // Restore divided budgets even for a task ineligible for live faults.
            // Its native MM may have borrowed inactive capacity in a previous round.
            for (var index = 0; index < limit; ++index)
            {
                var slice = Slices[index];
                if (slice.Task is not { } task) continue;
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
                if (slice.Stepping || slice.Task is not { } task) continue;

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

#if FIBER_GUEST_I386
        public void RunMixed(FiberTask owner, bool stepping, int instructionLimit, int workerLimit)
        {
            AssignParallelFaultModes(workerLimit, owner);
            PrepareParallelCodeCaches(workerLimit, mixedOwner: true);
            using var execution = _scheduler.BeginArmExecution();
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
        }
    }

    private sealed class GuestSlice(AArch64VirtualCpus cpus, int lane)
    {
        private VMAManager? _addressSpace;
        private long _codeCacheSequence;
        private ulong _writeProtectSequence;
#if FIBER_GUEST_I386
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
        public Engine.ParallelFaultMode FaultMode { get; set; }
        public bool CanonicalCacheLane { get; set; }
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

        public void Prepare(FiberTask task, bool stepping)
        {
            Task = task;
            Stepping = stepping;
        }

        public void Execute()
        {
            if (Task is not { } task) return;
            HostThreadId = Environment.CurrentManagedThreadId;
            var start = Stopwatch.GetTimestamp();
            try
            {
#if FIBER_GUEST_I386
                var mixed = MixedOwner;
#else
                const bool mixed = false;
#endif
                var cacheLane = CanonicalCacheLane ? 0 : lane;
                task.CPU.RunParallelGuestRound(ParallelInstructionLimit, Stepping, cacheLane, cpus.Slices.Length,
                    mixed, cpus.RoundStop, FaultMode);
            }
            catch (Exception error)
            {
                Failure = ExceptionDispatchInfo.Capture(error);
                AArch64Native.SetRoundStop(cpus.RoundStop, 1);
            }
            finally
            {
                ElapsedTicks = Stopwatch.GetTimestamp() - start;
            }
        }

        public void Clear()
        {
            Task?.CPU.DiscardPreparedDemandZeroPage();
            _addressSpace = null;
            Task = null;
            Failure = null;
            FaultMode = Engine.ParallelFaultMode.None;
            CanonicalCacheLane = false;
#if FIBER_GUEST_I386
            MixedOwner = false;
#endif
        }
    }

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

    private sealed class VirtualCpu : IDisposable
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
}
#endif
