#if FIBER_NATIVE_KERNEL
using Fiberish.Syscalls;
using Xunit;

namespace Fiberish.Tests.Syscalls;

public class NativeRestoreFilesTests
{
    [Fact]
    public void DescriptorAliasesAndOrdering()
    {
        using var plan = new NativeRestoreFiles();
        Assert.True(plan.Description(3));
        Assert.False(plan.Description(3));
        var slots = new[]
        {
            new FileDescriptorSnapshot { Number = 8, DescriptionId = 3 },
            new FileDescriptorSnapshot { Number = 2, DescriptionId = 3 }
        };
        Assert.True(plan.Slot(8, 3, 0, true));
        Assert.True(plan.Slot(2, 3, 1, true));
        Assert.False(plan.Slot(2, 3, 2, true));
        Assert.True(plan.AllDescriptionsUsed);
        Assert.Equal(new[] { 2, 8 }, plan.Ordered(slots).Select(x => x.Number));
    }

    [Fact]
    public void PrivateBackingAndEpollDependencies()
    {
        using var plan = new NativeRestoreFiles();
        Assert.Equal(2, plan.Root(7, 0, out var root));
        Assert.Equal(1, plan.Root(7, 1, out var sameRoot));
        Assert.Equal(root, sameRoot);
        Assert.True(plan.Binding(1, 7, 4));
        Assert.False(plan.Binding(1, 7, 5));
        nint pointer = 123;
        Assert.True(plan.Page(1, ref pointer, true));
        pointer = 0;
        Assert.True(plan.Page(1, ref pointer, false));
        Assert.Equal((nint)123, pointer);
        plan.EpollNode(1);
        plan.EpollNode(2);
        plan.EpollEdge(1, 2);
        Assert.Equal(new[] { 2, 1 }, plan.EpollOrder(2));
        plan.EpollEdge(2, 1);
        Assert.Throws<InvalidDataException>(() => plan.EpollOrder(2));
    }
}
#endif
