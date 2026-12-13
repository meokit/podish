#if FIBER_AARCH64_SMP
using Fiberish.Core;
using Xunit;

namespace Fiberish.Tests.Core;

public sealed class ArmLaneAssignmentTests
{
    [Fact]
    public void WakeupsAndQueueRotationKeepOtherThreadsWarm()
    {
        int[] lanes = [-1, 2, 3, 0];
        KernelScheduler.AssignArmLanes(lanes, 4);
        Assert.Equal(new[] { 1, 2, 3, 0 }, lanes);
        int[] sparse = [3, 1];
        KernelScheduler.AssignArmLanes(sparse, 4);
        Assert.Equal(new[] { 3, 1 }, sparse);
    }

    [Fact]
    public void ConflictsRespectQueueOrderAndFillAllLanes()
    {
        int[] lanes = [2, 2, 9, 0];
        KernelScheduler.AssignArmLanes(lanes, 4);
        Assert.Equal(new[] { 2, 1, 3, 0 }, lanes);
        var all = new int[64];
        all[0] = 63;
        KernelScheduler.AssignArmLanes(all, 64);
        Assert.Equal(63, all[0]);
        Assert.Equal(64, all.Distinct().Count());
    }
}
#endif
