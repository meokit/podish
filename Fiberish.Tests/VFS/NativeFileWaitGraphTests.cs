#if FIBER_NATIVE_KERNEL
using Fiberish.Memory;
using Fiberish.VFS;
using Xunit;

namespace Fiberish.Tests.VFS;

public class NativeFileWaitGraphTests
{
    [Fact]
    public void CrossInodeWaitsDetectCyclesAndStayRuntimeLocal()
    {
        using var runtime = new MemoryRuntimeContext();
        using var other = new MemoryRuntimeContext();
        var graph = NativeFileWaitGraph.For(runtime);
        var isolated = NativeFileWaitGraph.For(other);
        var first = new object();
        var second = new object();
        Assert.True(graph.Register(first, [second]));
        Assert.False(graph.Register(second, [first]));
        Assert.True(isolated.Register(second, [first]));
        graph.Clear(first);
        Assert.True(graph.Register(second, [first]));
        graph.Clear(second);
        isolated.Clear(second);
    }
}
#endif
