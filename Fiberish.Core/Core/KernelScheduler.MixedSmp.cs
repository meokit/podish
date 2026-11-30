#if FIBER_AARCH64_SMP && FIBER_GUEST_I386
using Fiberish.Memory;

namespace Fiberish.Core;

public partial class KernelScheduler
{
    private bool HasMixedArmCandidate() => HasReadyArm(_foregroundRunQueue) || HasReadyArm(_runQueue);

    private static bool HasReadyArm(Queue<FiberTask> queue)
    {
        foreach (var task in queue)
            if (task.Status == FiberTaskStatus.Ready && task.CPU.IsAArch64) return true;
        return false;
    }

    private bool TryRunMixedGuestRound(AArch64VirtualCpus cpus, FiberTask owner, bool interactive)
    {
        var limit = 1;
        try
        {
            CollectMixedWorkers(cpus, owner, _foregroundRunQueue, true, ref limit);
            CollectMixedWorkers(cpus, owner, _runQueue, false, ref limit);
            if (limit == 1) return false;

            if (interactive) owner.ConsumeInteractiveBurstDispatch();
            owner.Status = FiberTaskStatus.Running;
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
                if (task.Status != FiberTaskStatus.Ready || task.IsReadyQueued || !task.CPU.IsAArch64)
                {
                    if (task.Status == FiberTaskStatus.Ready && !task.IsReadyQueued) EnqueueTask(task);
                    slice.Clear();
                    continue;
                }

                if (slice.ForegroundSelection || ShouldUseForegroundQueue(task)) task.ConsumeInteractiveBurstDispatch();
                task.Status = FiberTaskStatus.Running;
                using var context = EnterGuestTaskContext(task);
                slice.CaptureAddressSpace(task);
                task.PrepareGuestSlice(out var ready, out var stepping);
                if (ready) slice.Prepare(task, stepping);
                else slice.Clear();
            }

            var validOwner = CanRunPreparedMixedTask(owner, arm: false);
            if (validOwner) cpus.Slices[0].SyncAddressSpaceIfChanged(owner);
            var workerCount = 0;
            for (var index = 1; index < limit; ++index)
            {
                var slice = cpus.Slices[index];
                if (slice.Task is not { } worker) continue;
                if (validOwner && CanRunPreparedMixedTask(worker, arm: true))
                {
                    slice.SyncAddressSpaceIfChanged(worker);
                    if (slice.CanRunAlongside(owner, worker))
                    {
                        worker.LastVirtualCpu = index;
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

    private void CollectMixedWorkers(AArch64VirtualCpus cpus, FiberTask owner, Queue<FiberTask> queue,
        bool foreground, ref int limit)
    {
        // Keep every skipped task in the same relative position and retain
        // its ready token. Only AArch64 can be removed for a worker lane.
        if (limit == cpus.Slices.Length) return;
        var count = queue.Count;
        for (var index = 0; index < count; ++index)
        {
            var task = queue.Dequeue();
            if (limit < cpus.Slices.Length && task.Status == FiberTaskStatus.Ready && task.CPU.IsAArch64 &&
                cpus.Slices[limit].CanRunAlongside(owner, task))
            {
                task.IsReadyQueued = false;
                var slice = cpus.Slices[limit++];
                slice.Prepare(task, false);
                slice.ForegroundSelection = foreground;
            }
            else queue.Enqueue(task);
        }
    }

    private bool CanRunPreparedMixedTask(FiberTask task, bool arm) =>
        Running && task.Status == FiberTaskStatus.Running && !task.IsRetiring &&
        task.CPU.IsAArch64 == arm && task.TryEnterGuestRun();

    private static bool HasUnprovenFileViewIsolation(VMAManager first, VMAManager second)
    {
        var firstMappings = FileViewAccess(first);
        var secondMappings = FileViewAccess(second);
        // Independent host mappings of the same file can have different
        // pointers. Until physical identity is established, a writable
        // shared file view may alias any file view in the other MMU.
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
}
#endif
