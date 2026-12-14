using Fiberish.Memory;
using Xunit;

namespace Fiberish.Tests.Memory;

public sealed class OwnerPageNativeStateTests
{
    [Fact]
    public void HostPageAliasesShareDirtyUptodateAndWritebackState()
    {
        using var context = new MemoryRuntimeContext();
        var handle = context.BackingPagePool.AllocAnonPage(AllocationClass.Anonymous);
        Assert.True(handle.IsValid);
        var page = context.HostPages.CreateWithBacking(ref handle, HostPageKind.Anon);
        var alias = page;
        page.Dirty = true;
        page.Uptodate = false;
        alias.Writeback = true;
        Assert.True(alias.Dirty);
        Assert.False(alias.Uptodate);
        Assert.True(page.Writeback);
        alias.Dirty = false;
        alias.Uptodate = true;
        page.Writeback = false;
        Assert.False(page.Dirty);
        Assert.True(page.Uptodate);
        Assert.False(alias.Writeback);
    }
    [Fact]
    public void ForkCloneRetainsSharedBackingAndDirtyStateAfterParentRelease()
    {
        using var context = new MemoryRuntimeContext();
        var parent = new AnonVma(context);
        AnonVma? child = null;
        try
        {
            var handle = context.BackingPagePool.AllocAnonPage(AllocationClass.Anonymous);
            Assert.True(handle.IsValid);
            parent.SetPage(7, ref handle);
            var pointer = parent.PeekPage(7);
            child = parent.CloneForFork();
            Assert.Equal(pointer, child.PeekPage(7));
            parent.MarkDirty(7);
            Assert.True(child.SnapshotPageStates().Single().Dirty);
            parent.Release();
            parent = null!;
            Assert.Equal(pointer, child.PeekPage(7));
            Assert.True(child.SnapshotPageStates().Single().Dirty);
        }
        finally
        {
            parent?.Release();
            child?.Release();
        }
    }
}
