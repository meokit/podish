using Fiberish.Native;
using Fiberish.Memory;
using Xunit;

namespace Fiberish.Tests.Memory;

public sealed class OwnerPageNativeStateTests
{
#if FIBER_NATIVE_KERNEL
    [Fact]
    public void ParallelStrictAnonymousAllocationsCannotOvercommitOnePool()
    {
        using var context = new MemoryRuntimeContext { MemoryQuotaBytes = 4L * LinuxConstants.PageSize };
        var handles = new BackingPageHandle[64];
        try
        {
            Parallel.For(0, handles.Length, i =>
            {
                var success = context.BackingPagePool.TryAllocAnonPageMayFail(out handles[i], AllocationClass.Anonymous);
                Assert.Equal(success, handles[i].IsValid);
            });
            Assert.Equal(4, handles.Count(handle => handle.IsValid));
            Assert.Equal(context.MemoryQuotaBytes, context.GetTotalTrackedBytes());
        }
        finally
        {
            for (var i = 0; i < handles.Length; i++) BackingPageHandle.Release(ref handles[i]);
        }
        Assert.Equal(0, context.GetTotalTrackedBytes());
    }
#endif
#if FIBER_NATIVE_KERNEL
    [Fact]
    public void MoveRejectsOccupiedSlotAndPreservesSourceAcrossCowQuotaFailure()
    {
        using var context = new MemoryRuntimeContext();
        var source = new AnonVma(context);
        var target = new AnonVma(context);
        AnonVma? alias = null;
        try
        {
            var original = context.BackingPagePool.AllocAnonPage(AllocationClass.Anonymous);
            var other = context.BackingPagePool.AllocAnonPage(AllocationClass.Anonymous);
            var pointer = original.Pointer;
            var occupied = other.Pointer;
            System.Runtime.InteropServices.Marshal.WriteByte(pointer, 42);
            source.SetPage(2, ref original);
            target.SetPage(3, ref other);
            source.MarkDirty(2);
            alias = source.CloneForFork();
            Assert.False(source.TryMovePage(2, target, 3));
            Assert.Equal(occupied, target.PeekPage(3));
            var quota = context.MemoryQuotaBytes;
            context.MemoryQuotaBytes = 1;
            Assert.Throws<OutOfMemoryException>(() => source.TryMovePage(2, target, 4));
            Assert.Equal(pointer, source.PeekPage(2));
            Assert.Equal(pointer, alias.PeekPage(2));
            Assert.Equal(1, source.PageCount);
            Assert.Equal(1, target.PageCount);
            Assert.Equal(IntPtr.Zero, target.PeekPage(4));
            context.MemoryQuotaBytes = quota;
            Assert.True(source.TryMovePage(2, target, 4));
            var copy = target.PeekPage(4);
            Assert.NotEqual(pointer, copy);
            Assert.Equal(42, System.Runtime.InteropServices.Marshal.ReadByte(copy));
            Assert.True(target.PeekVmPage(4)!.Value.Dirty);
            Assert.Equal(pointer, alias.PeekPage(2));
            Assert.Equal(0, source.PageCount);
            Assert.Equal(2, target.PageCount);
            Assert.True(target.TryMovePage(4, target, 8));
            Assert.Equal(copy, target.PeekPage(8));
            Assert.Equal(2, target.PageCount);
        }
        finally
        {
            alias?.Release();
            target.Release();
            source.Release();
        }
    }
#endif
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
