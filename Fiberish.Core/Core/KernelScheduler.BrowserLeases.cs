#if PODISH_BROWSER_SYNC && FIBER_AARCH64_SMP
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using Fiberish.Cpu.Native;
using Fiberish.Memory;

namespace Fiberish.Core;

public partial class KernelScheduler
{
    internal readonly record struct BrowserLeaseCompletion(
        FiberTask Task,
        int Lane,
        long CpuTimeNs,
        AArch64Native.BrowserSlice Result,
        ExceptionDispatchInfo? Failure);

    // Owns the Rust ready-lease handle and the managed roots lent to one
    // Browser round. Candidate tasks retain their ready-queue tokens until
    // the owner reconciles the sorted claimed positions after the join.
    private sealed unsafe class BrowserLeases : IDisposable
    {
        private const int MaxCandidates = AArch64Native.BrowserLeasePlan.MaxLanes;
        private const int SwitchSamplesPerLane = 2;

        [DllImport(NativeKernel.Library)] private static extern nint fk_leases_new();
        [DllImport(NativeKernel.Library)] private static extern void fk_leases_drop(nint handle);
        [DllImport(NativeKernel.Library)]
        private static extern ulong fk_leases_begin_owned(nint handle, NativeExitCoordinator coord,
            OwnedRoute* routes, nuint count, ulong active);
        [DllImport(NativeKernel.Library)] private static extern int fk_leases_end(nint handle, ulong generation);

        private readonly bool _trace;
        private readonly FiberTask?[] _roots = new FiberTask?[MaxCandidates];
        private readonly BrowserLeaseCompletion[] _completions = new BrowserLeaseCompletion[MaxCandidates];
        private readonly int[] _switchSamples = new int[MaxCandidates];
        private nint _handle;
        private ulong _generation;
        private ulong _currentSubmission;
        private long _submission;
        private int _count;
        private int _completionCount;
        private bool _active;
        private bool _disposed;
        private long _rounds, _offered, _claimed;
        private long _switchEligible, _switchEmitted, _switchSkipped;

        internal BrowserLeases(bool trace)
        {
            if (Unsafe.SizeOf<OwnedRoute>() != 48)
                throw new InvalidOperationException("Unexpected Browser owned ready lease route layout.");
            _trace = trace;
        }

        internal ArraySegment<BrowserLeaseCompletion> Completions =>
            new(_completions, 0, _completionCount);

        private ulong NextSubmission()
        {
            while (true)
            {
                var next = Interlocked.Increment(ref _submission);
                if (next > 0) return (ulong)next;
                Interlocked.CompareExchange(ref _submission, 0, next);
            }
        }

        internal void RecordVcpuSwitch(ulong submission, int lane, int firstTid, int nextTid,
            uint firstWork, uint nextWork)
        {
            if (!_trace || submission == 0 || lane < 0 || lane >= MaxCandidates) return;
            if (firstTid <= 0 || nextTid <= 0 || firstTid == nextTid || firstWork == 0 || nextWork == 0) return;
            ++_switchEligible;
            if (_switchSamples[lane] >= SwitchSamplesPerLane)
            {
                ++_switchSkipped;
                return;
            }
            ++_switchSamples[lane];
            ++_switchEmitted;
            Console.WriteLine(
                $"[vcpu-switch] submission={submission} lane={lane} first_tid={firstTid} next_tid={nextTid} " +
                $"first_work={firstWork} next_work={nextWork}");
        }

        internal bool Begin(KernelScheduler owner, GuestSlice[] slices, int count,
            AArch64Native.BrowserSlice* work, AArch64Native.BrowserSlice* candidates,
            AArch64Native.BrowserLeasePlan* plan)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(BrowserLeases));
            if (_active) throw new InvalidOperationException("A Browser ready lease plan is already active.");
            ClearCompletions();
            ClearRootsOnly();
            if (count < 2 || count > MaxCandidates || count != slices.Length ||
                work == null || candidates == null || plan == null)
                return false;
            if (owner._runQueue.Count == 0 ||
                owner._deferredFutexWaker != null || owner._dependencies.Count != 0 ||
                owner._events.Reader.TryPeek(out _) || owner._urgentEvents.Reader.TryPeek(out _) ||
                owner.HasForegroundLatencyGrace || owner._timerSystem.HasLiveTimerDueWithinTwoTicks())
                return false;

            if (slices[0].Task is not { } first) return false;
            var process = first.Process;
            var syscalls = process.Syscalls;
            if (syscalls == null || process.NeedsCpuTimeAccounting || process.PendingProcessSignals != 0 ||
                syscalls.Strace || syscalls.ParallelSyscallDispatching != null)
                return false;
            var memory = process.Mem;
            var memoryIdentity = memory?.AddressSpaceIdentity ?? 0;
            if (memory == null || memoryIdentity == 0) return false;
            // Every primary already borrowed its process futex table in this
            // snapshot. Candidates may carry only that exact private WAKE tuple.
            var borrowedFutexTable = work[0].Kernel.FutexTable;
            var borrowedOwner = work[0].Kernel.Owner;
            var borrowedUserLimit = work[0].Kernel.UserLimit;
            if (borrowedFutexTable == 0 || borrowedOwner == 0 || borrowedUserLimit == 0)
                return false;

            ulong active = 0;
            for (var i = 0; i < count; ++i)
            {
                var slice = slices[i];
                var task = slice.Task;
                var kernel = work[i].Kernel;
                if (task is null || work[i].State == 0 || kernel.Enabled != 1 ||
                    kernel.FutexTable != borrowedFutexTable ||
                    kernel.Owner != borrowedOwner || kernel.UserLimit != borrowedUserLimit ||
                    work[i].State != task.CPU.State || task.CPU.State == 0 || slice.Stepping ||
                    !ReferenceEquals(task.Process, process) || !ReferenceEquals(task.CommonKernel, owner) ||
                    !task.CPU.IsAArch64 || !ReferenceEquals(task.CPU.Owner, task) ||
                    task.Ptrace != null || task.PtraceInSyscall || task.PtraceResumeSignal != null ||
                    task.IsRealtime || task.InteractiveSelection || task.HasInteractiveBurstBudget ||
                    task.SeccompFilters != null ||
                    task.EffectiveRank != first.EffectiveRank || task.DispatchRank != first.EffectiveRank ||
                    task.CPU.CurrentMmuIdentityInternal == 0 ||
                    task.CPU.CurrentMmuIdentityInternal != memoryIdentity ||
                    !ReferenceEquals(task.Process.Mem, memory))
                    return false;
                if (task.LastVirtualCpu < 0 || task.LastVirtualCpu >= count)
                    return false;
                for (var peer = 0; peer < i; ++peer)
                {
                    var previousTask = slices[peer].Task!;
                    if (ReferenceEquals(previousTask, task) || ReferenceEquals(previousTask.CPU, task.CPU) ||
                        previousTask.CPU.State == task.CPU.State)
                        return false;
                }
                var bit = 1UL << task.LastVirtualCpu;
                if ((active & bit) != 0) return false;
                active |= bit;
                if (active == 0) return false;
            }

            var routes = stackalloc OwnedRoute[MaxCandidates];
            try
            {
                foreach (var task in owner._runQueue)
                {
                    if (_count == count) break;
                    var eligible = task.AllowedCpus & active;
                    if (eligible == 0 || !ReferenceEquals(task.Process, process) ||
                        !ReferenceEquals(task.CommonKernel, owner) ||
                        !ReferenceEquals(task.Process.Mem, memory) ||
                        task.Status != FiberTaskStatus.Ready || !task.IsReadyQueued ||
                        task.Ptrace != null || task.PtraceInSyscall || task.PtraceResumeSignal != null ||
                        task.IsRetiring || task.IsRealtime || task.InteractiveSelection ||
                        task.HasInteractiveBurstBudget || task.SeccompFilters != null ||
                        task.PendingSignals != 0 || task.InterruptingSignal != null ||
                        task.PendingSyscall != null || task.PendingWideSyscall != null ||
                        task.Continuation != null || task.InheritedRank != 0 ||
                        task.DispatchRank != first.EffectiveRank || task.EffectiveRank != first.EffectiveRank ||
                        !syscalls.CanEnterNativeKernel(task, localResume: false, preparingCandidate: true) ||
                        !task.TryEnterGuestRun() ||
                        !task.CPU.IsAArch64 || !ReferenceEquals(task.CPU.Owner, task) ||
                        task.CPU.State == 0 || task.CPU.CurrentMmuIdentityInternal != memoryIdentity)
                        break;

                    if (!task.CPU.HasInstalledTaskHandlers) break;
                    var conflicts = false;
                    for (var i = 0; i < count; ++i)
                    {
                        var primary = slices[i].Task!;
                        if (ReferenceEquals(primary, task) || ReferenceEquals(primary.CPU, task.CPU) ||
                            primary.CPU.State == task.CPU.State)
                        {
                            conflicts = true;
                            break;
                        }
                    }
                    if (!conflicts)
                        for (var slot = 0; slot < _count; ++slot)
                        {
                            var earlier = _roots[slot]!;
                            if (ReferenceEquals(earlier, task) || ReferenceEquals(earlier.CPU, task.CPU) ||
                                earlier.CPU.State == task.CPU.State)
                            {
                                conflicts = true;
                                break;
                            }
                        }
                    if (conflicts) break;

                    ProcessAddressSpaceSync.SyncEngineBeforeRun(memory, task.CPU, process);
                    // Candidate tasks remain Ready until a claim is reconciled
                    // after the join; the borrowed kernel stays disabled and
                    // carries only task metadata plus the borrowed private WAKE tuple.
                    var kernel = new AArch64Native.BrowserKernel
                    {
                        Enabled = 0,
                        Tid = task.TID,
                        AllowedCpus = task.AllowedCpus,
                        Cpu = (uint)task.LastVirtualCpu,
                        FutexTable = borrowedFutexTable,
                        Owner = borrowedOwner,
                        UserLimit = borrowedUserLimit
                    };
                    candidates[_count] = new AArch64Native.BrowserSlice
                    {
                        State = task.CPU.State,
                        Kernel = kernel,
                        ContinuationLimit = AArch64Native.BrowserBudgetContinuationLimit
                    };
                    routes[_count] = new OwnedRoute(task, eligible, _count, task.DispatchRank);
                    _roots[_count] = task;
                    ++_count;
                }
            }
            catch
            {
                ClearRootsOnly();
                throw;
            }

            if (_count == 0)
            {
                ClearRootsOnly();
                return false;
            }

            try
            {
                if (_handle == 0)
                {
                    _handle = fk_leases_new();
                    if (_handle == 0)
                        throw new InvalidOperationException("Could not allocate Browser ready lease state.");
                }
                _generation = fk_leases_begin_owned(_handle, owner._exit, routes, (nuint)_count, active);
                if (_generation == 0)
                    throw new InvalidOperationException("Invalid Browser ready lease plan.");
                plan->Reset(candidates, _handle, (uint)_count, _generation);
                ValidatePlan(candidates, plan, borrowedFutexTable, borrowedOwner, borrowedUserLimit);
                _currentSubmission = NextSubmission();
                _active = true;
                return true;
            }
            catch
            {
                if (_generation != 0)
                {
                    try { _ = fk_leases_end(_handle, _generation); }
                    catch { /* preserve the original failure */ }
                    _generation = 0;
                }
                ClearPlan(plan);
                ClearRootsOnly();
                throw;
            }
        }

        private void ValidatePlan(AArch64Native.BrowserSlice* candidates, AArch64Native.BrowserLeasePlan* plan,
            ulong borrowedFutexTable, ulong borrowedOwner, ulong borrowedUserLimit)
        {
            if (borrowedFutexTable == 0 || borrowedOwner == 0 || borrowedUserLimit == 0 ||
                plan == null || candidates == null ||
                plan->Candidates != (uint)(nuint)candidates ||
                plan->CandidateCount < 1 || plan->CandidateCount > MaxCandidates ||
                plan->CandidateCount != (uint)_count || plan->Leases != (uint)(nuint)_handle ||
                plan->Reserved != 0 || plan->Generation == 0 || plan->Generation != _generation)
                throw new InvalidOperationException("Invalid Browser ready lease plan.");
            for (var lane = 0; lane < MaxCandidates; ++lane)
            {
                if (plan->GetSlot(lane) != -1 || plan->GetFirstWork(lane) != 0 ||
                    plan->GetNextWork(lane) != 0)
                    throw new InvalidOperationException("Invalid Browser ready lease plan outputs.");
            }
            for (var slot = 0; slot < _count; ++slot)
            {
                var kernel = candidates[slot].Kernel;
                if (_roots[slot] is null || candidates[slot].State == 0 ||
                    candidates[slot].Service != 0 || kernel.Enabled != 0 ||
                    kernel.Tid <= 0 ||
                    candidates[slot].ExecutedLane != 0 || candidates[slot].ExecutedWork != 0 ||
                    candidates[slot].ContinuationLimit != AArch64Native.BrowserBudgetContinuationLimit ||
                    kernel.FutexTable != borrowedFutexTable ||
                    kernel.Owner != borrowedOwner ||
                    kernel.UserLimit != borrowedUserLimit ||
                    kernel.WritablePage != 0 || kernel.FdTable != 0 ||
                    kernel.Nofile != 0 || kernel.ProfileCounts != 0 ||
                    kernel.LastPc != 0 || kernel.Futexes != 0 ||
                    kernel.Address != 0 || kernel.Ticket != 0 || kernel.Mask != 0 ||
                    kernel.Created != 0 || kernel.Woken != 0)
                    throw new InvalidOperationException("Invalid Browser ready lease candidate.");
                for (var earlier = 0; earlier < slot; ++earlier)
                {
                    if (_roots[slot] is null || _roots[earlier] is null ||
                        ReferenceEquals(_roots[slot], _roots[earlier]) ||
                        ReferenceEquals(_roots[slot]!.CPU, _roots[earlier]!.CPU) ||
                        candidates[slot].State == candidates[earlier].State ||
                        candidates[slot].Kernel.Tid == candidates[earlier].Kernel.Tid)
                        throw new InvalidOperationException("Duplicate Browser ready lease candidate.");
                }
            }
        }

        internal void End(KernelScheduler owner, GuestSlice[] slices, int count,
            AArch64Native.BrowserSlice* work, AArch64Native.BrowserSlice* candidates,
            AArch64Native.BrowserLeasePlan* plan, bool roundSucceeded)
        {
            if (!_active) return;
            _active = false;
            int claimed;
            try
            {
                claimed = fk_leases_end(_handle, _generation);
                _generation = 0;
            }
            catch
            {
                _generation = 0;
                ClearPlan(plan);
                ClearRootsOnly();
                throw;
            }

            if (!roundSucceeded || plan == null || candidates == null || claimed < 0)
            {
                ClearPlan(plan);
                ClearRootsOnly();
                if (roundSucceeded) throw new InvalidOperationException("Invalid Browser ready lease plan.");
                return;
            }

            var candidateCount = _count;
            try
            {
                Span<int> positions = stackalloc int[candidateCount];
                var positionCount = 0;
                for (var slot = 0; slot < candidateCount; ++slot)
                {
                    var lanePlusOne = candidates[slot].ExecutedLane;
                    if (lanePlusOne == 0) continue;
                    if (lanePlusOne > (uint)count)
                        throw new InvalidOperationException("Invalid Browser ready lease lane.");
                    positions[positionCount++] = slot;
                }
                if (positionCount != claimed)
                    throw new InvalidOperationException("Ready claims differ from completed slices.");
                var selected = positions[..positionCount];
                selected.Sort();
                if (positionCount != 0) owner.TakeSelectedReadyTasks(selected);

                uint tracedLanes = 0;
                for (var slot = 0; slot < candidateCount; ++slot)
                {
                    var lanePlusOne = candidates[slot].ExecutedLane;
                    if (lanePlusOne == 0) continue;
                    var lane = (int)lanePlusOne - 1;
                    var task = _roots[slot];
                    if (task is null) continue;
                    var result = candidates[slot];
                    // The borrowed table is live only through the joined round;
                    // never retain its raw pointer in a post-terminal completion.
                    result.Kernel.FutexTable = 0;
                    ExceptionDispatchInfo? failure = null;
                    if (result.Service < 0)
                        failure = ExceptionDispatchInfo.Capture(
                            new InvalidOperationException("Browser guest execution failed."));
                    else
                        try
                        {
                            task.CPU.SetBrowserService(result.Service, result.Kernel);
                        }
                        catch (Exception error)
                        {
                            failure = ExceptionDispatchInfo.Capture(error);
                        }

                    task.Status = FiberTaskStatus.Running;
                    var primary = lane < slices.Length ? slices[lane].Task : null;
                    if (primary != null)
                    {
                        task.LastVirtualCpu = primary.LastVirtualCpu;
                        task.PreferredVirtualCpu = lane;
                    }
                    var elapsedTicks = (long)result.ElapsedUs * Stopwatch.Frequency / 1_000_000;
                    var cpuTimeNs = FiberTask.ConvertStopwatchTicksToNanoseconds(elapsedTicks);
                    if (_completionCount >= _completions.Length)
                        throw new InvalidOperationException("Too many Browser ready lease completions.");
                    _completions[_completionCount++] =
                        new BrowserLeaseCompletion(task, lane, cpuTimeNs, result, failure);
                    var firstWork = work != null && lane < count ? work[lane].ExecutedWork : 0;
                    if (primary != null && !ReferenceEquals(primary, task) && result.Service >= 0 &&
                        (tracedLanes & (1u << lane)) == 0)
                    {
                        tracedLanes |= 1u << lane;
                        RecordVcpuSwitch(_currentSubmission, lane, primary.TID, task.TID,
                            firstWork, result.ExecutedWork);
                    }
                }

                for (var slot = 0; slot < candidateCount; ++slot)
                    _roots[slot] = null;
                _count = 0;
                if (_trace)
                {
                    ++_rounds;
                    _offered += candidateCount;
                    _claimed += claimed;
                }
                ClearPlan(plan);
            }
            catch
            {
                ClearCompletions();
                ClearRootsOnly();
                ClearPlan(plan);
                throw;
            }
        }

        private static void ClearPlan(AArch64Native.BrowserLeasePlan* plan)
        {
            if (plan != null) plan->Reset(null, 0, 0, 0);
        }

        private void ClearRootsOnly()
        {
            for (var slot = 0; slot < _count; ++slot)
                _roots[slot] = null;
            _count = 0;
        }

        private void ClearCompletions()
        {
            Array.Clear(_completions, 0, _completionCount);
            _completionCount = 0;
        }

        internal void Release()
        {
            if (_active) return;
            ClearCompletions();
            ClearRootsOnly();
        }

        public void Dispose()
        {
            if (_disposed || _active) return;
            _disposed = true;
            Release();
            if (_generation != 0)
            {
                try { _ = fk_leases_end(_handle, _generation); }
                catch { /* preserve teardown */ }
                _generation = 0;
            }
            if (_handle != 0)
            {
                fk_leases_drop(_handle);
                _handle = 0;
            }
            if (_trace)
            {
                Console.WriteLine($"[ready-leases] rounds={_rounds} offered={_offered} claimed={_claimed}");
                Console.WriteLine(
                    $"[vcpu-switch-summary] eligible={_switchEligible} emitted={_switchEmitted} skipped={_switchSkipped}");
            }
        }
    }
}
#endif
