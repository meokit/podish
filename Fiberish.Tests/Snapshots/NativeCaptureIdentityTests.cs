#if FIBER_NATIVE_KERNEL
using Fiberish.Syscalls;
using System.Runtime.InteropServices;
using Xunit;

namespace Fiberish.Tests.Snapshots;

public class NativeCaptureIdentityTests
{
    [Fact]
    public void MemoryCaptureDeduplicatesRootsAndPagesAndRollsBack()
    {
        using var memory = new NativeCaptureMemory();
        Assert.Equal(1, memory.Root(7));
        Assert.Equal(1, memory.Root(7));
        Assert.Equal(2, memory.Root(8));
        var page = Marshal.AllocHGlobal(4096);
        try
        {
            Marshal.Copy(new byte[4096], 0, page, 4096);
            Assert.Equal(2, memory.Page(page, out var id));
            Assert.Equal(0, id);
            Assert.Equal(1, memory.Page(page, out id));
            memory.CancelPage(page, id);
            Marshal.WriteByte(page, 55, 1);
            Assert.Equal(2, memory.Page(page, out id));
            Assert.Equal(1, id);
            memory.CancelPage(page, id);
            Assert.Equal(2, memory.Page(page, out id));
            Assert.Equal(1, id);
        }
        finally { Marshal.FreeHGlobal(page); }
    }
    [Fact]
    public void CaptureIdentityUsesObjectIdentityAndKeepsInsertionOrder()
    {
        using var ids = new NativeCaptureIds<object>();
        var first = new object();
        var second = new object();
        Assert.False(ids.TryGetValue(first, out _));
        ids.Add(first, 0);
        ids.Add(second, 1);
        Assert.Equal(2, ids.Count);
        Assert.True(ids.TryGetValue(first, out var found));
        Assert.Equal(0, found);
        Assert.Equal(new[] { first, second }, ids.Select(pair => pair.Key));
        Assert.Throws<ArgumentException>(() => ids.Add(first, 2));
    }
}
#endif
