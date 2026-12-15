using Fiberish.Native;

namespace Fiberish.Core;

public partial class FiberTask
{
    internal const long RoundRobinNs = 100_000_000;
    internal int Nice { get; set; }
    internal int Policy { get; set; }
    internal int RtPriority { get; set; }
    internal bool ResetOnFork { get; set; }
    internal ulong Affinity { get; set; } = ulong.MaxValue;
    internal ulong AvailableCpus => ExecutionMode == TaskExecutionMode.HostService ? 1UL :
        ulong.MaxValue >> (64 - CommonKernel.GetVirtualCpuCount(CPU.IsAArch64));
    internal ulong AllowedCpus => Affinity & AvailableCpus;
    internal int PlannedCpu { get; set; } = -1;
    internal long RrUsedNs { get; set; }
    internal bool RetainRealtimePosition { get; set; }
    internal long ReadyOrder { get; set; }
    internal long ReadySince { get; set; }
    internal bool InteractiveSelection { get; set; }
    internal bool IsRealtime => Policy is LinuxConstants.SCHED_FIFO or LinuxConstants.SCHED_RR;

    // Only the scheduler owner claims a dequeued token. Native peer
    // execution uses a separate, generation-checked lease until join.
    internal bool TryClaimReady()
    {
        if (NativeTask.fk_task_claim_ready(NativeState) == 0) return false;
        RetainRealtimePosition = IsRealtime;
        return true;
    }

    internal void InheritScheduling(FiberTask parent)
    {
        Affinity = parent.Affinity;
        Nice = parent.ResetOnFork ? Math.Max(0, parent.Nice) : parent.Nice;
        if (!parent.ResetOnFork || !parent.IsRealtime)
        {
            Policy = parent.Policy;
            RtPriority = parent.RtPriority;
        }
    }

    internal FiberTask? PiBlockedOn { get; set; }
    internal int InheritedRank { get; set; }
    internal int DispatchRank { get; set; }
    internal int EffectiveRank => Math.Max(BaseRank, InheritedRank);
    internal int BaseRank => IsRealtime ? 100 + RtPriority :
        Policy == LinuxConstants.SCHED_IDLE ? 0 : 21 - Nice +
        (Policy == LinuxConstants.SCHED_OTHER && InteractiveSelection ? 5 : 0);
}
