#if FIBER_AARCH64_SMP && FIBER_GUEST_I386 && !PODISH_BROWSER_SYNC
using Fiberish.Memory;

namespace Fiberish.Core;

public partial class KernelScheduler
{
    private bool HasMixedArmCandidate()
    {
        foreach (var task in _runQueue)
            if (task.Status == FiberTaskStatus.Ready && task.CPU.IsAArch64) return true;
        return false;
    }

    private bool TryRunMixedGuestRound(GuestVirtualCpus cpus, FiberTask owner, bool interactive)
    {
        var limit = 1;
        try
        {
            CollectMixedWorkers(cpus, owner, ref limit);
            if (limit == 1) return false;

            if (!owner.TryClaimReady())
            {
                for (var index = 1; index < limit; ++index)
                    if (cpus.Slices[index].Task is { Status: FiberTaskStatus.Ready } worker) EnqueueTask(worker);
                return true;
            }
            if (interactive) owner.ConsumeInteractiveBurstDispatch();
            bool ownerReady, ownerStepping;
            using (EnterGuestTaskContext(owner))
            {
                cpus.Slices[0].CaptureAddressSpace(owner);
                owner.PrepareGuestSlice(out ownerReady, out ownerStepping);
            }

            if (!ownerReady || !CanRunPreparedMixedTask(owner, arm: false))
            {
                if (ownerReady && owner.Status == FiberTaskStatus.Running) EnqueueTask(owner);
                for (var index = 1; index < limit; ++index)
                    if (cpus.Slices[index].Task is { Status: FiberTaskStatus.Ready } worker) EnqueueTask(worker);
                return true;
            }

            for (var index = 1; index < limit; ++index)
            {
                var slice = cpus.Slices[index];
                var task = slice.Task!;
                if (!task.CPU.IsAArch64 || !task.TryClaimReady())
                {
                    if (task.Status == FiberTaskStatus.Ready && !task.IsReadyQueued) EnqueueTask(task);
                    slice.Clear();
                    continue;
                }

                if (slice.ForegroundSelection || IsInteractiveDispatch(task)) task.ConsumeInteractiveBurstDispatch();
                using var context = EnterGuestTaskContext(task);
                slice.CaptureAddressSpace(task);
                task.PrepareGuestSlice(out var ready, out var stepping);
                if (ready) slice.Prepare(task, stepping);
                else slice.Clear();
            }

            var validOwner = CanRunPreparedMixedTask(owner, arm: false);
            if (validOwner) cpus.Slices[0].SyncAddressSpaceIfChanged(owner);
            ulong used = 1;
            var workerCount = 0;
            for (var index = 1; index < limit; ++index)
            {
                var slice = cpus.Slices[index];
                if (slice.Task is not { } worker) continue;
                if (validOwner && CanRunPreparedMixedTask(worker, arm: true))
                {
                    slice.SyncAddressSpaceIfChanged(worker);
                    if (slice.CanRunAlongside(owner, worker) && AssignCpu(worker, index, ref used))
                    {
                        ++workerCount;
                        continue;
                    }
                }
                if (worker.Status == FiberTaskStatus.Running) EnqueueTask(worker);
                slice.Clear();
            }

            if (!validOwner)
            {
                if (owner.Status == FiberTaskStatus.Running) EnqueueTask(owner);
                return true;
            }

            var instructionLimit = interactive ? InteractiveInstructionLimit : HasForegroundLatencyGrace
                ? LatencySensitiveInstructionLimit : DefaultInstructionLimit;
            using var completionLifetime = cpus.EnterGuestScope(owner.CPU.MemoryContext);
            using (EnterGuestTaskContext(owner))
            {
                if (workerCount == 0) owner.RunPreparedGuestSlice(instructionLimit, ownerStepping);
                else cpus.RunMixed(owner, ownerStepping, instructionLimit, limit);
            }
            CheckProcessCpuAccounting(owner.Process);

            for (var index = 1; index < limit; ++index)
            {
                var slice = cpus.Slices[index];
                slice.Failure?.Throw();
                if (slice.Task is not { Exited: false, IsRetiring: false } worker) continue;
                using (EnterGuestTaskContext(worker)) worker.CompleteParallelGuestSlice(slice.Stepping);
                CheckProcessCpuAccounting(worker.Process);
            }
            return true;
        }
        finally
        {
            for (var index = 0; index < limit; ++index) cpus.Slices[index].Clear();
        }
    }

    private void CollectMixedWorkers(GuestVirtualCpus cpus, FiberTask owner, ref int limit)
    {
        // Keep every skipped task in the same relative position and retain
        // its ready token. Only AArch64 can be removed for a worker lane.
        if (limit == cpus.Slices.Length) return;
        Span<int> selected = stackalloc int[cpus.Slices.Length];
        int index = 0, matches = 0;
        foreach (var task in _runQueue)
        {
            if (task.Status == FiberTaskStatus.Ready && task.CPU.IsAArch64 &&
                cpus.Slices[limit].CanRunAlongside(owner, task))
            {
                selected[matches++] = index;
                var slice = cpus.Slices[limit++];
                slice.Prepare(task, false);
                slice.ForegroundSelection = task.InteractiveSelection;
                if (limit == cpus.Slices.Length) break;
            }
            index++;
        }
        TakeSelectedReadyTasks(selected[..matches]);
    }

    private bool CanRunPreparedMixedTask(FiberTask task, bool arm) =>
        Running && task.Status == FiberTaskStatus.Running && !task.IsRetiring &&
        task.CPU.IsAArch64 == arm && task.TryEnterGuestRun();

}
#endif
