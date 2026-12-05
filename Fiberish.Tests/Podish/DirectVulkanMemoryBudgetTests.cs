using Podish.Core.Graphics;
using Xunit;
using Kind = Podish.Core.Graphics.DirectVulkanMemoryBudget.Kind;
using Result = Podish.Core.Graphics.DirectVulkanMemoryBudget.Result;

namespace Fiberish.Tests.Podish;

public sealed class DirectVulkanMemoryBudgetTests
{
    [Fact]
    public void ByteBudgetsAndPhysicalHeapAreSeparateFromObjectLimit()
    {
        var budget = new DirectVulkanMemoryBudget(deviceByteCap: 100, containerByteCap: 150, containerObjectCap: 10);
        var first = budget.CreateDevice(DirectVulkanPhysicalProfileTests.Profile(heapSize: 90));
        var second = budget.CreateDevice(DirectVulkanPhysicalProfileTests.Profile());
        Assert.Equal(Result.Success, first.TryReserve(0, 40, Kind.Guest, out var a));
        Assert.Equal(Result.Success, first.TryReserve(0, 40, Kind.ImportedBacking, out var b));
        Assert.Equal(Result.ByteQuota, first.TryReserve(0, 11, Kind.OptimalBacking, out _)); // physical heap
        Assert.Equal(Result.Success, second.TryReserve(0, 70, Kind.Guest, out var c));
        Assert.Equal(Result.ByteQuota, second.TryReserve(0, 1, Kind.Guest, out _)); // container budget
        Assert.Equal(150UL, budget.Bytes);
        Assert.Equal(3u, budget.Objects);
        b.Dispose();
        b.Dispose(); // cancellation/cleanup cannot double-release a charge
        Assert.Equal(110UL, budget.Bytes);
        Assert.Equal(2u, budget.Objects);
        Assert.Equal(Result.Success, first.TryReserve(0, 40, Kind.OptimalBacking, out var d));
        d.Dispose(); a.Dispose(); c.Dispose();
        Assert.Equal(0UL, budget.Bytes);
        Assert.Equal(0u, budget.Objects);
        Assert.Equal(0UL, first.Bytes);
        Assert.Equal(0UL, second.Bytes);
    }

    [Fact]
    public void NativeObjectCountIncludesInternalBackingReservations()
    {
        var budget = new DirectVulkanMemoryBudget(deviceByteCap: 1024, containerByteCap: 2048, containerObjectCap: 4);
        var account = budget.CreateDevice(DirectVulkanPhysicalProfileTests.Profile(nativeCount: 3));
        Assert.Equal(Result.Success, account.TryReserve(0, 1, Kind.Guest, out var guest));
        Assert.Equal(Result.Success, account.TryReserve(0, 1, Kind.ImportedBacking, out var import));
        Assert.Equal(Result.Success, account.TryReserve(0, 1, Kind.OptimalBacking, out var optimal));
        Assert.Equal(1u, account.GuestObjects);
        Assert.Equal(3u, account.Objects);
        Assert.Equal(Result.ObjectQuota, account.TryReserve(0, 1, Kind.Guest, out _));
        var second = budget.CreateDevice(DirectVulkanPhysicalProfileTests.Profile());
        Assert.Equal(Result.Success, second.TryReserve(0, 1, Kind.Guest, out var secondGuest));
        Assert.Equal(Result.ObjectQuota, second.TryReserve(0, 1, Kind.Guest, out _));
        optimal.Dispose(); import.Dispose();
        Assert.Equal(Result.Success, account.TryReserve(0, 1, Kind.Guest, out var recovered));
        recovered.Dispose(); guest.Dispose(); secondGuest.Dispose();
        Assert.Equal(0u, budget.Objects);
    }

    [Fact]
    public void GuestCardinalityAndInternalQuotaAreIndependent()
    {
        var budget = new DirectVulkanMemoryBudget(internalAllocationCap: 2);
        var account = budget.CreateDevice(DirectVulkanPhysicalProfileTests.Profile());
        var guest = new List<DirectVulkanMemoryBudget.DeviceAccount.Charge>();
        for (int i = 0; i < 128; i++)
        {
            Assert.Equal(Result.Success, account.TryReserve(0, 16 * 1024, Kind.Guest, out var charge));
            guest.Add(charge);
        }
        Assert.Equal(Result.ObjectQuota, account.TryReserve(0, 1, Kind.Guest, out _));
        Assert.Equal(Result.Success, account.TryReserve(0, 4096, Kind.ImportedBacking, out var import));
        Assert.Equal(Result.Success, account.TryReserve(0, 4096, Kind.OptimalBacking, out var optimal));
        Assert.Equal(Result.ObjectQuota, account.TryReserve(0, 1, Kind.OptimalBacking, out _));
        Assert.Equal(130u, account.Objects);
        Assert.Equal(128u, account.GuestObjects);
        foreach (var allocation in guest) allocation.Dispose();
        import.Dispose(); optimal.Dispose();
        Assert.Equal(0u, account.Objects);
        Assert.Equal(0UL, budget.Bytes);
    }
}
