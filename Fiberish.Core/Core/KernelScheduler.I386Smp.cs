#if FIBER_I386_SMP
using Fiberish.Cpu.Native;

namespace Fiberish.Core;

public partial class KernelScheduler
{
    private static void AssignI386ExclusiveData(GuestVirtualCpus cpus, int count)
    {
        // Only use the proof from final cohort admission. i386 services run
        // after the join, whereas AArch64 peers can finish approved I/O live.
        for (var lane = 0; lane < count; ++lane)
        {
            var slice = cpus.Slices[lane];
            slice.ExclusiveI386Data = false;
            if (slice.Task is not { } task || task.CPU.IsAArch64) continue;
            var exclusive = true;
            for (var peerLane = 0; peerLane < count; ++peerLane)
            {
                if (peerLane == lane || cpus.Slices[peerLane].Task is not { } peer) continue;
                var hasDisjointData = peerLane < lane ? slice.HasExclusiveI386Pair(peerLane) :
                    cpus.Slices[peerLane].HasExclusiveI386Pair(lane);
                if (peer.CPU.IsAArch64 || ReferenceEquals(peer.Process.Mem, task.Process.Mem) || !hasDisjointData)
                {
                    exclusive = false;
                    break;
                }
            }
            slice.ExclusiveI386Data = exclusive;
        }
    }

    internal bool TryRunI386OwnerWindow(FiberTask task, ulong instructionLimit)
    {
        var budget = task.CPU.TakeI386OwnerWindow(instructionLimit);
        if (budget == 0) return false;
        using var execution = BeginGuestExecution(memoryContext: task.CPU.MemoryContext);
        if (GuestSmpNative.RunI386OwnerWindow(task.CPU.State, budget, execution.Stop) == 0)
            throw new InvalidOperationException("Native guest execution cannot be re-entered from a callback.");
        return true;
    }

    private bool CanSelectI386CohortTask(FiberTask task)
    {
        if (task.Ptrace != null || task.IsRetiring || task.ExecutionMode == TaskExecutionMode.HostService)
            return false;
        var identity = task.CPU.CurrentMmuIdentityInternal;
        if (identity == 0 || task.Process.Mem.AddressSpaceIdentity != identity) return false;
        if (!task.CPU.IsAArch64) return task.CPU.CanRunParallelI386;
#if FIBER_AARCH64_SMP
        return AArch64VirtualCpuCount > 1;
#else
        return false;
#endif
    }

    private bool TryRunI386Cohort(GuestVirtualCpus cpus, FiberTask first, bool foreground)
    {
        var count = 1;
        cpus.Slices[0].Prepare(first, false);
        cpus.Slices[0].ForegroundI386Selection = foreground;
        try
        {
            CollectI386Cohort(cpus, ref count);
            if (count == 1) return false;

            for (var lane = 0; lane < count; ++lane)
            {
                var slice = cpus.Slices[lane];
                var task = slice.Task!;
                if (!task.TryClaimReady())
                {
                    slice.Clear();
                    continue;
                }
                if (slice.ForegroundI386Selection || IsInteractiveDispatch(task))
                    task.ConsumeInteractiveBurstDispatch();
                using var context = EnterGuestTaskContext(task);
                slice.CaptureAddressSpace(task);
                task.PrepareGuestSlice(out var ready, out var stepping);
                if (ready) slice.Prepare(task, stepping);
                else slice.Clear();
            }

            for (var lane = 0; lane < count; ++lane)
            {
                var slice = cpus.Slices[lane];
                if (slice.Task is not { } task) continue;
                if (Running && task.Status == FiberTaskStatus.Running && !slice.Stepping &&
                    CanSelectI386CohortTask(task) && task.TryEnterGuestRun())
                {
                    // Other tasks' owner continuations may have changed mappings.
                    slice.SyncAddressSpaceIfChanged(task);
                    continue;
                }
                if (task.Status == FiberTaskStatus.Running) EnqueueTask(task);
                slice.Clear();
            }

            // Recheck aliases after every owner-side mapping synchronization.
            ulong used = 0;
            var active = 0;
            FiberTask? solo = null;
            for (var lane = 0; lane < count; ++lane)
            {
                var slice = cpus.Slices[lane];
                if (slice.Task is not { } task) continue;
                if (!CanSelectI386CohortTask(task) || !CanPairI386CohortTask(cpus, lane, task) ||
                    !AssignCpu(task, lane, ref used))
                {
                    EnqueueTask(task);
                    slice.Clear();
                    continue;
                }
                solo = task;
                ++active;
            }

            if (active >= 2) AssignI386ExclusiveData(cpus, count);
            using var completionLifetime = cpus.EnterGuestScope();
            if (active < 2 || !cpus.RunI386Cohort(count))
            {
                if (solo != null)
                {
                    for (var lane = 0; lane < count; ++lane)
                        if (cpus.Slices[lane].Task is { } peer && !ReferenceEquals(solo, peer)) EnqueueTask(peer);
                    using (EnterGuestTaskContext(solo)) solo.RunPreparedGuestSlice(ParallelInstructionLimit, false);
                    CheckProcessCpuAccounting(solo.Process);
                }
                return true;
            }

#if FIBER_AARCH64_SMP && FIBER_NATIVE_KERNEL
            FinishParallelFutexes(cpus, count);
#endif
            for (var lane = 0; lane < count; ++lane)
            {
                var slice = cpus.Slices[lane];
                if (slice.Task is not { } task) continue;
                task.LastGuestHostThreadId = slice.HostThreadId;
                task.AddCpuTime(FiberTask.ConvertStopwatchTicksToNanoseconds(slice.ElapsedTicks));
            }
            for (var lane = 0; lane < count; ++lane)
            {
                var slice = cpus.Slices[lane];
                slice.Failure?.Throw();
                if (slice.Task is not { Exited: false, IsRetiring: false } task) continue;
                using var context = EnterGuestTaskContext(task);
#if FIBER_AARCH64_SMP
                if (task.CPU.IsAArch64) task.CompleteParallelGuestSlice(slice.Stepping);
                else
#endif
                    task.CompleteParallelI386Slice();
                CheckProcessCpuAccounting(task.Process);
            }
            return true;
        }
        finally
        {
            for (var lane = 0; lane < count; ++lane) cpus.Slices[lane].Clear();
        }
    }

    private void CollectI386Cohort(GuestVirtualCpus cpus, ref int count)
    {
        if (count == cpus.Slices.Length) return;
        Span<int> selected = stackalloc int[cpus.Slices.Length];
        int index = 0, matches = 0;
        foreach (var task in _runQueue)
        {
            if (task.Status == FiberTaskStatus.Ready &&
                CanSelectI386CohortTask(task) && CanPairI386CohortTask(cpus, count, task))
            {
                selected[matches++] = index;
                var slice = cpus.Slices[count++];
                slice.Prepare(task, false);
                slice.ForegroundI386Selection = task.InteractiveSelection;
                if (count == cpus.Slices.Length) break;
            }
            index++;
        }
        TakeSelectedReadyTasks(selected[..matches]);
    }

    private static bool CanPairI386CohortTask(GuestVirtualCpus cpus, int lane, FiberTask candidate)
    {
        var slice = cpus.Slices[lane];
        for (var peerLane = 0; peerLane < lane; ++peerLane)
        {
            if (cpus.Slices[peerLane].Task is not { } peer) continue;
            var sameMemory = ReferenceEquals(peer.Process.Mem, candidate.Process.Mem);
            var sameNative = peer.CPU.CurrentMmuIdentityInternal == candidate.CPU.CurrentMmuIdentityInternal;
            if (sameMemory != sameNative) return false;
            if (peer.CPU.IsAArch64 && candidate.CPU.IsAArch64) continue;
#if FIBER_AARCH64_SMP
            if (peer.CPU.IsAArch64 != candidate.CPU.IsAArch64)
            {
                if (!(candidate.CPU.IsAArch64 ? slice.CanRunAlongside(peer, candidate) : slice.CanRunAlongside(candidate, peer)))
                    return false;
                continue;
            }
#endif
            if (!sameMemory && (HasUnprovenFileViewIsolation(peer.Process.Mem, candidate.Process.Mem) ||
                                !slice.CanRunI386Pair(peer, candidate, peerLane))) return false;
        }
        return true;
    }
}
#endif
