using System.Reflection;
using System.Runtime.InteropServices;
using Fiberish.Core;
using Fiberish.Memory;
using Xunit;

namespace Fiberish.Tests.Memory;

public class MemoryLifetimeInteropTests
{
    [Fact]
    public void DirectRustReaderCountsForDiagnosticsDisposalAndOtherContexts()
    {
        using var context = new MemoryRuntimeContext();
        using var other = new MemoryRuntimeContext();
        var handle = LifetimeHandle(context.Lifetime);
        var direct = fk_mm_lifetime_enter(handle);
        Assert.NotEqual(0UL, direct);
        try
        {
            Assert.Equal(1UL, context.Lifetime.ActiveGuardCount);
            var error = Assert.Throws<InvalidOperationException>(() => context.Dispose());
            Assert.Contains("while 1 guest execution guard", error.Message);
            Assert.Equal(1UL, context.Lifetime.ActiveGuardCount);

            using (context.Lifetime.EnterGuestExecution())
                Assert.Equal(2UL, context.Lifetime.ActiveGuardCount);
            Assert.Equal(1UL, context.Lifetime.ActiveGuardCount);

            var otherRetired = other.Lifetime.RetiredDeferredReleaseCount;
            var otherReleased = other.Lifetime.ReleasedDeferredReleaseCount;
            var backing = other.BackingPagePool.AllocAnonPage(AllocationClass.Anonymous);
            Assert.True(backing.IsValid);
            other.Lifetime.ReleaseOrDeferBacking(ref backing);
            Assert.False(backing.IsValid);
            Assert.Equal(0, other.Lifetime.DeferredReleaseCount);
            Assert.Equal(otherRetired + 1, other.Lifetime.RetiredDeferredReleaseCount);
            Assert.Equal(otherReleased + 1, other.Lifetime.ReleasedDeferredReleaseCount);
            Assert.Equal(0, other.BackingPagePool.GetAllocatedPageCount());
        }
        finally
        {
            if (!handle.IsClosed)
                fk_mm_lifetime_leave(handle, direct);
        }

        Assert.Equal(0UL, context.Lifetime.ActiveGuardCount);
        context.Dispose();
        context.Dispose();
    }

    [Fact]
    public void DirectReaderLeaveDrainsOnceAndYoungerReaderDoesNotDelayEligibleBacking()
    {
        using var context = new MemoryRuntimeContext();
        var handle = LifetimeHandle(context.Lifetime);
        var direct = fk_mm_lifetime_enter(handle);
        Assert.NotEqual(0UL, direct);
        var left = false;
        try
        {
            Assert.Equal(1UL, context.Lifetime.ActiveGuardCount);
            var releasedBefore = context.Lifetime.ReleasedDeferredReleaseCount;
            var backing = context.BackingPagePool.AllocAnonPage(AllocationClass.Anonymous);
            Assert.True(backing.IsValid);
            context.Lifetime.ReleaseOrDeferBacking(ref backing);
            Assert.False(backing.IsValid);
            Assert.Equal(1, context.Lifetime.DeferredReleaseCount);

            using (context.Lifetime.EnterGuestExecution())
            {
                Assert.Equal(2UL, context.Lifetime.ActiveGuardCount);
                Assert.Equal(1, context.Lifetime.DeferredReleaseCount);
                Assert.Equal(0, context.Lifetime.DrainReady());

                var firstLeave = fk_mm_lifetime_leave(handle, direct);
                left = firstLeave != 0;
                Assert.Equal(1, firstLeave);
                Assert.Equal(0, fk_mm_lifetime_leave(handle, direct));
                Assert.Equal(1UL, context.Lifetime.ActiveGuardCount);

                Assert.Equal(1, context.Lifetime.DrainReady());
                Assert.Equal(0, context.Lifetime.DeferredReleaseCount);
                Assert.Equal(releasedBefore + 1, context.Lifetime.ReleasedDeferredReleaseCount);
                Assert.Equal(0, context.Lifetime.DrainReady());
                Assert.Equal(releasedBefore + 1, context.Lifetime.ReleasedDeferredReleaseCount);
                Assert.Equal(0, context.BackingPagePool.GetAllocatedPageCount());
                Assert.Equal(1UL, context.Lifetime.ActiveGuardCount);
            }
            Assert.Equal(0UL, context.Lifetime.ActiveGuardCount);
            Assert.Equal(0, context.Lifetime.DeferredReleaseCount);
            Assert.Equal(releasedBefore + 1, context.Lifetime.ReleasedDeferredReleaseCount);
        }
        finally
        {
            if (!left && !handle.IsClosed)
                fk_mm_lifetime_leave(handle, direct);
        }
    }

    [Fact]
    public void TokenCollisionDuringHeldGuardDefersBothPagesUntilGuardExits()
    {
        using var context = new MemoryRuntimeContext();
        var releasedBefore = context.Lifetime.ReleasedDeferredReleaseCount;
        var retiredBefore = context.Lifetime.RetiredDeferredReleaseCount;
        var guard = context.Lifetime.EnterGuestExecution();
        try
        {
            var first = context.BackingPagePool.AllocAnonPage(AllocationClass.Anonymous);
            var second = context.BackingPagePool.AllocAnonPage(AllocationClass.Anonymous);
            Assert.True(first.IsValid);
            Assert.True(second.IsValid);
            Assert.Equal(2, context.BackingPagePool.GetAllocatedPageCount());

            context.Lifetime.ReleaseOrDeferBacking(ref first);
            Assert.False(first.IsValid);
            Assert.Equal(1, context.Lifetime.DeferredReleaseCount);

            var tokenField = typeof(MemoryLifetime).GetField("_nextToken",
                BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(tokenField);
            tokenField!.SetValue(context.Lifetime, -1L);

            context.Lifetime.ReleaseOrDeferBacking(ref second);
            Assert.False(second.IsValid);
            Assert.Equal(2, context.Lifetime.DeferredReleaseCount);
            Assert.Equal(retiredBefore + 2, context.Lifetime.RetiredDeferredReleaseCount);
            Assert.Equal(releasedBefore, context.Lifetime.ReleasedDeferredReleaseCount);
            Assert.Equal(2, context.BackingPagePool.GetAllocatedPageCount());
            Assert.Equal(0, context.Lifetime.DrainReady());
            Assert.Equal(2, context.Lifetime.DeferredReleaseCount);
            Assert.Equal(2, context.BackingPagePool.GetAllocatedPageCount());
        }
        finally
        {
            guard.Dispose();
        }

        Assert.Equal(0UL, context.Lifetime.ActiveGuardCount);
        Assert.Equal(0, context.Lifetime.DeferredReleaseCount);
        Assert.Equal(retiredBefore + 2, context.Lifetime.RetiredDeferredReleaseCount);
        Assert.Equal(releasedBefore + 2, context.Lifetime.ReleasedDeferredReleaseCount);
        Assert.Equal(0, context.Lifetime.ReadyDeferredReleaseCount);
        Assert.Equal(0, context.BackingPagePool.GetAllocatedPageCount());
        Assert.Equal(0, context.Lifetime.DrainReady());
        Assert.Equal(releasedBefore + 2, context.Lifetime.ReleasedDeferredReleaseCount);
    }

    private static SafeHandle LifetimeHandle(MemoryLifetime lifetime)
    {
        var field = typeof(MemoryLifetime).GetField("_handle", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        return Assert.IsAssignableFrom<SafeHandle>(field!.GetValue(lifetime));
    }

    [DllImport(NativeKernel.Library)] private static extern ulong fk_mm_lifetime_enter(SafeHandle lifetime);
    [DllImport(NativeKernel.Library)] private static extern int fk_mm_lifetime_leave(SafeHandle lifetime, ulong guard);
}
