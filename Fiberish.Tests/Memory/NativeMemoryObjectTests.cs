#if FIBER_NATIVE_KERNEL
using Fiberish.Memory;
using Xunit;

namespace Fiberish.Tests.Memory;

public class NativeMemoryObjectTests
{
    [Fact]
    public void AttachmentIndexTracksReplacementAndSwapRemoval()
    {
        using var state = new NativeMemoryObject();
        var first = new VmArea();
        var last = new VmArea();
        Assert.False(state.Attach(first, 0, 10, 20, out var firstIndex));
        Assert.Equal(0, firstIndex);
        Assert.False(state.Attach(last, 1, 15, 25, out var lastIndex));
        Assert.Equal(1, lastIndex);
        Assert.True(state.Attach(first, 2, 10, 20, out firstIndex));
        Assert.Equal(0, firstIndex);
        Span<nuint> slots = stackalloc nuint[2];
        var count = state.Select(15, slots);
        Assert.Equal(new nuint[] { 0, 1 }, slots[..count].ToArray());
        count = state.Select(21, slots);
        Assert.Equal(new nuint[] { 1 }, slots[..count].ToArray());
        Assert.True(state.Detach(first, last, out firstIndex));
        state.Move(last, firstIndex);
        Assert.True(state.TryGetValue(last, out lastIndex));
        Assert.Equal(0, lastIndex);
        Assert.True(state.Exclusive(last));
        Assert.False(state.Detach(first, last, out _));
    }

    [Fact]
    public void RefcountControlsFinalRelease()
    {
        using var state = new NativeMemoryObject();
        state.AddRef();
        Assert.False(state.ReleaseRef());
        Assert.True(state.ReleaseRef());
        Assert.False(state.ReleaseRef());
        Assert.Throws<ObjectDisposedException>(() => state.AddRef());
    }
}
#endif
