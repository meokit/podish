using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.Syscalls;
using Xunit;

namespace Fiberish.Tests.Memory;

public class MemoryLifetimeTests
{
    private const ulong MapAddress = 0x4B000000;
    private const int PageSize = LinuxConstants.PageSize;

    [Fact]
    public void DeferredBackingRetainsGenerationAndPageUntilGuardLeaves()
    {
        using var context = new MemoryRuntimeContext();
        var anon = new AnonVma(context);
        try
        {
            var firstHandle = context.BackingPagePool.AllocAnonPage(AllocationClass.Anonymous);
            Assert.True(firstHandle.IsValid);
            var firstPointer = firstHandle.Pointer;
            Marshal.WriteInt32(firstPointer, 0x5A5A5A5A);
            var stale = context.HostPages.CreateWithBacking(ref firstHandle, HostPageKind.Anon);
            var binding = new HostPageOwnerBinding
            {
                OwnerKind = HostPageOwnerKind.AnonVma,
                AnonVmaRoot = anon,
                PageIndex = 3
            };
            Assert.True(stale.BindOwnerRoot(binding));

            var guard = context.Lifetime.EnterGuestExecution();
            try
            {
                Assert.True(stale.UnbindOwnerRoot(binding));
                Assert.False(context.HostPages.TryLookup(firstPointer, out _));
                Assert.Equal(1, context.Lifetime.DeferredReleaseCount);
                Assert.Equal(0x5A5A5A5A, Marshal.ReadInt32(firstPointer));

                // The retired backing is still live, so the allocator cannot
                // hand its address out again. Its host-page slot may be reused
                // with a new generation; stale references must reject it.
                var nextHandle = context.BackingPagePool.AllocAnonPage(AllocationClass.Anonymous);
                Assert.True(nextHandle.IsValid);
                Assert.NotEqual(firstPointer, nextHandle.Pointer);
                var current = context.HostPages.CreateWithBacking(ref nextHandle, HostPageKind.Anon);
                Assert.Equal(stale.Slot, current.Slot);
                Assert.NotEqual(stale.Generation, current.Generation);
                Assert.Equal(IntPtr.Zero, stale.Ptr);
                Assert.False(stale.SameSlot(current));
                Assert.Equal(0x5A5A5A5A, Marshal.ReadInt32(firstPointer));

                // A new reader does not delay the old retirement, and draining
                // on the worker never waits while an older guard is active.
                using (var newer = context.Lifetime.EnterGuestExecution())
                {
                    Assert.Equal(0, context.Lifetime.DrainReady());
                    Assert.Equal(1, context.Lifetime.DeferredReleaseCount);
                }
                Assert.Equal(0, context.Lifetime.DrainReady());
            }
            finally
            {
                guard.Dispose();
            }

            Assert.Equal(0, context.Lifetime.DeferredReleaseCount);
            // Releasing the pooled backing clears the retired page.
            Assert.Equal(0, Marshal.ReadInt32(firstPointer));
            var reused = context.BackingPagePool.AllocAnonPage(AllocationClass.Anonymous);
            Assert.True(reused.IsValid);
            Assert.Equal(firstPointer, reused.Pointer);
            Assert.Equal(0, Marshal.ReadInt32(reused.Pointer));
            BackingPageHandle.Release(ref reused);
        }
        finally
        {
            anon.Release();
        }
    }

    [Fact]
    public void ReleaseWithoutActiveGuardUsesAllocationFreeImmediatePath()
    {
        using var context = new MemoryRuntimeContext();
        var handle = context.BackingPagePool.AllocAnonPage(AllocationClass.Anonymous);
        Assert.True(handle.IsValid);
        var retiredBefore = context.Lifetime.RetiredDeferredReleaseCount;
        context.Lifetime.ReleaseOrDeferBacking(ref handle);
        Assert.False(handle.IsValid);
        Assert.Equal(0, context.Lifetime.DeferredReleaseCount);
        Assert.Equal(retiredBefore + 1, context.Lifetime.RetiredDeferredReleaseCount);
    }

    [Fact]
    public void DrainReadyConsumesMoreThanStackCapacity()
    {
        using var context = new MemoryRuntimeContext();
        var guard = context.Lifetime.EnterGuestExecution();
        try
        {
            const int count = 200;
            for (var i = 0; i < count; ++i)
            {
                var handle = context.BackingPagePool.AllocAnonPage(AllocationClass.Anonymous);
                Assert.True(handle.IsValid);
                context.Lifetime.ReleaseOrDeferBacking(ref handle);
                Assert.False(handle.IsValid);
            }
            Assert.Equal(count, context.Lifetime.DeferredReleaseCount);
        }
        finally
        {
            guard.Dispose();
        }
        Assert.Equal(0, context.Lifetime.DeferredReleaseCount);
        Assert.Equal(0UL, context.Lifetime.ActiveGuardCount);
    }

    [Fact]
    public void ConcurrentRetireAndDrainNeverLosesReadyTokens()
    {
        using var context = new MemoryRuntimeContext();
        var errors = new ConcurrentQueue<Exception>();
        Parallel.For(0, 4, worker =>
        {
            try
            {
                for (var i = 0; i < 250; ++i)
                {
                    var guard = context.Lifetime.EnterGuestExecution();
                    try
                    {
                        var handle = context.BackingPagePool.AllocAnonPage(AllocationClass.Anonymous);
                        Assert.True(handle.IsValid);
                        context.Lifetime.ReleaseOrDeferBacking(ref handle);
                        if ((i & 7) == 0) context.Lifetime.DrainReady();
                    }
                    finally
                    {
                        guard.Dispose();
                    }
                    if ((i & 3) == 0) context.Lifetime.DrainReady();
                }
            }
            catch (Exception error)
            {
                errors.Enqueue(error);
            }
        });
        Assert.Empty(errors);
        // Do not add a final manual drain: the last guard exits must complete
        // the handshake and leave no lost ready entries.
        Assert.Equal(0, context.Lifetime.DeferredReleaseCount);
        Assert.Equal(0UL, context.Lifetime.ActiveGuardCount);
    }

    [Fact]
    public void DisposeWithActiveGuardThrowsWithoutReleasingPendingBacking()
    {
        using var context = new MemoryRuntimeContext();
        var guard = context.Lifetime.EnterGuestExecution();
        var handle = context.BackingPagePool.AllocAnonPage(AllocationClass.Anonymous);
        Assert.True(handle.IsValid);
        var pointer = handle.Pointer;
        Marshal.WriteInt32(pointer, 0x13572468);
        context.Lifetime.ReleaseOrDeferBacking(ref handle);
        Assert.Equal(1, context.Lifetime.DeferredReleaseCount);

        var error = Assert.Throws<InvalidOperationException>(() => context.Lifetime.Dispose());
        Assert.Contains("active", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, context.Lifetime.DeferredReleaseCount);
        Assert.Equal(0x13572468, Marshal.ReadInt32(pointer));

        guard.Dispose();
        guard.Dispose(); // idempotent disposal of a struct guard
        Assert.Equal(0UL, context.Lifetime.ActiveGuardCount);
        Assert.Equal(0, context.Lifetime.DeferredReleaseCount);
    }

    [Fact]
    public void UnmapDuringGuestExecutionDefersBackingUntilEngineAcknowledgesInvalidation()
    {
        using var context = new MemoryRuntimeContext();
        using var engineA = new Engine(context);
        using var engineB = engineA.Clone(shareMem: true);
        var mm = new VMAManager(context);
        var syscalls = new SyscallManager(engineA, mm, 0);
        syscalls.RegisterEngine(engineB);
        try
        {
            Assert.Equal(MapAddress, mm.Mmap(MapAddress, PageSize, Protection.Read | Protection.Write,
                MapFlags.Private | MapFlags.Anonymous | MapFlags.FixedNoReplace, null, 0, "lifetime-unmap",
                engineA));
            Assert.True(engineA.CopyToUser(MapAddress, [0x11, 0x22, 0x33, 0x44]));
            Assert.True(mm.PageMapping.TryGetBinding(MapAddress, out var nullableBinding));
            var binding = nullableBinding!.Value;
            var hostPointer = binding.Ptr;
            Assert.Equal(0x44332211, Marshal.ReadInt32(hostPointer));

            var guard = context.Lifetime.EnterGuestExecution();
            var readerStop = new ManualResetEventSlim();
            Exception? readerFailure = null;
            var reader = new Thread(() =>
            {
                try
                {
                    while (!readerStop.IsSet)
                    {
                        if (Marshal.ReadInt32(hostPointer) != 0x44332211)
                            throw new InvalidOperationException("Retired backing changed while a slice was active.");
                        Marshal.WriteInt32(hostPointer, 0x44332211);
                    }
                }
                catch (Exception error)
                {
                    readerFailure = error;
                }
            });
            reader.Start();
            try
            {
                var watch = Stopwatch.StartNew();
                ProcessAddressSpaceSync.Munmap(mm, engineA, MapAddress, PageSize);
                watch.Stop();
                Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), "Munmap waited for the active reader.");

                Assert.False(mm.PageMapping.TryGet(MapAddress, out _));
                Assert.False(context.HostPages.TryLookup(hostPointer, out _));
                Assert.Equal(1, context.Lifetime.DeferredReleaseCount);
                Assert.Equal(0x44332211, Marshal.ReadInt32(hostPointer));

                // The reader represents a still-running slice. It leaves
                // before the lifetime guard is released.
                readerStop.Set();
                reader.Join();
                Assert.Null(readerFailure);

                // The first engine acknowledged the new code-cache sequence in
                // PublishCodeCacheInvalidation, but its peer has not run yet.
                guard.Dispose();
                Assert.Equal(1, context.Lifetime.DeferredReleaseCount);
                Assert.Equal(0, context.Lifetime.DrainReady());
                Assert.Equal(0x44332211, Marshal.ReadInt32(hostPointer));

                ProcessAddressSpaceSync.SyncEngineBeforeRun(mm, engineB, null);
                Assert.Equal(0, context.Lifetime.DeferredReleaseCount);
                var reused = context.BackingPagePool.AllocAnonPage(AllocationClass.Anonymous);
                Assert.True(reused.IsValid);
                Assert.Equal(0, Marshal.ReadInt32(reused.Pointer));
                BackingPageHandle.Release(ref reused);
            }
            finally
            {
                readerStop.Set();
                reader.Join();
                guard.Dispose();
            }
            Assert.Null(readerFailure);
        }
        finally
        {
            syscalls.UnregisterEngine(engineB);
            syscalls.Close();
            engineB.Dispose();
        }
    }

    [Fact]
    public void ProcessExitForgetsAddressSpaceAcknowledgmentRecord()
    {
        using var context = new MemoryRuntimeContext();
        using var engine = new Engine(context);
        var mm = new VMAManager(context);
        var syscalls = new SyscallManager(engine, mm, 0);
        try
        {
            Assert.Equal(MapAddress, mm.Mmap(MapAddress, PageSize, Protection.Read | Protection.Write,
                MapFlags.Private | MapFlags.Anonymous | MapFlags.FixedNoReplace, null, 0, "lifetime-exit",
                engine));
            Assert.True(engine.CopyToUser(MapAddress, [0x5A]));
            using (var guard = context.Lifetime.EnterGuestExecution())
                ProcessAddressSpaceSync.Munmap(mm, engine, MapAddress, PageSize);
            Assert.Equal(0, context.Lifetime.DeferredReleaseCount);
            Assert.True(context.Lifetime.AddressSpaceAckCount >= 1);

            syscalls.UnregisterEngine(engine);
            Assert.Equal(0, mm.ReleaseSharedRef(engine));
            Assert.Equal(0, context.Lifetime.AddressSpaceAckCount);
        }
        finally
        {
            syscalls.Close();
        }
    }

    [Fact]
    public void CleanPageReclaimDuringGuestExecutionDefersBackingUntilGuardLeaves()
    {
        using var context = new MemoryRuntimeContext();
        var cache = new AddressSpace(context, AddressSpaceKind.File);
        try
        {
            var pointer = cache.GetOrCreatePage(0, ptr =>
            {
                Marshal.WriteInt32(ptr, 0x01020304);
                return true;
            }, out var created);
            Assert.True(created);
            Assert.True(cache.TryEvictCleanPage(0));
            Assert.Equal(0, cache.PageCount);

            var guard = context.Lifetime.EnterGuestExecution();
            IntPtr reclaim;
            try
            {
                // A clean owner page eviction uses the same retirement path.
                reclaim = cache.GetOrCreatePage(0, ptr =>
                {
                    Marshal.WriteInt32(ptr, 0x05060708);
                    return true;
                }, out var recreated);
                Assert.True(recreated);
                Assert.Equal(0x05060708, Marshal.ReadInt32(reclaim));
                Assert.True(cache.TryEvictCleanPage(0));
                Assert.Equal(0, cache.PageCount);
                Assert.Equal(1, context.Lifetime.DeferredReleaseCount);
                Assert.Equal(0x05060708, Marshal.ReadInt32(reclaim));
            }
            finally
            {
                guard.Dispose();
            }
            Assert.Equal(0, context.Lifetime.DeferredReleaseCount);
        }
        finally
        {
            cache.Release();
        }
    }

    [Fact]
    public void AllocationPressureReclaimDefersBackingUntilGuardLeaves()
    {
        using var context = new MemoryRuntimeContext();
        var cache = new AddressSpace(context, AddressSpaceKind.File);
        try
        {
            context.AddressSpacePolicy.TrackAddressSpace(cache);
            var page = cache.GetOrCreatePage(0, ptr =>
            {
                Marshal.WriteInt32(ptr, 0x0A0B0C0D);
                return true;
            }, out var created);
            Assert.True(created);
            Assert.Equal(1, cache.PageCount);

            var guard = context.Lifetime.EnterGuestExecution();
            try
            {
                var reclaimed = context.MemoryPressure.TryReclaimForAllocation(
                    PageSize, AllocationClass.Anonymous, AllocationSource.AnonFault);
                Assert.True(reclaimed >= PageSize);
                Assert.Equal(0, cache.PageCount);
                Assert.Equal(1, context.Lifetime.DeferredReleaseCount);
                Assert.Equal(0x0A0B0C0D, Marshal.ReadInt32(page));
            }
            finally
            {
                guard.Dispose();
            }
            Assert.Equal(0, context.Lifetime.DeferredReleaseCount);
        }
        finally
        {
            cache.Release();
        }
    }

    [Fact]
    public void ConcurrentGuardsAndRetirementsDoNotBlockEachOtherOrLeakBacking()
    {
        using var context = new MemoryRuntimeContext();
        var anon = new AnonVma(context);
        try
        {
            Parallel.For(0, 128, index =>
            {
                using var guard = context.Lifetime.EnterGuestExecution();
                var handle = context.BackingPagePool.AllocAnonPage(AllocationClass.Anonymous);
                Assert.True(handle.IsValid);
                var page = context.HostPages.CreateWithBacking(ref handle, HostPageKind.Anon);
                var binding = new HostPageOwnerBinding
                {
                    OwnerKind = HostPageOwnerKind.AnonVma,
                    AnonVmaRoot = anon,
                    PageIndex = (uint)index
                };
                Assert.True(page.BindOwnerRoot(binding));
                Assert.True(page.UnbindOwnerRoot(binding));
                context.Lifetime.DrainReady();
            });

            Assert.Equal(0UL, context.Lifetime.ActiveGuardCount);
            Assert.Equal(0, context.Lifetime.DeferredReleaseCount);
            Assert.Equal(0, context.Lifetime.DrainReady());
            Assert.Equal(0, context.BackingPagePool.GetAllocatedPageCount());
        }
        finally
        {
            anon.Release();
        }
    }

    [Fact]
    public void ForkCloneAndUnmapDuringGuestExecutionKeepSharedBackingUntilGuardLeaves()
    {
        using var context = new MemoryRuntimeContext();
        using var engineA = new Engine(context);
        using var engineB = engineA.Clone(shareMem: true);
        var mm = new VMAManager(context);
        var syscalls = new SyscallManager(engineA, mm, 0);
        syscalls.RegisterEngine(engineB);
        VMAManager? child = null;
        Engine? childEngine = null;
        try
        {
            Assert.Equal(MapAddress, mm.Mmap(MapAddress, PageSize, Protection.Read | Protection.Write,
                MapFlags.Private | MapFlags.Anonymous | MapFlags.FixedNoReplace, null, 0, "lifetime-fork",
                engineA));
            Assert.True(engineA.CopyToUser(MapAddress, [0x31, 0x41, 0x59, 0x26]));
            Assert.True(mm.PageMapping.TryGetBinding(MapAddress, out var nullableBinding));
            var hostPointer = nullableBinding!.Value.Ptr;
            Assert.Equal(0x26594131, Marshal.ReadInt32(hostPointer));

            var guard = context.Lifetime.EnterGuestExecution();
            try
            {
                // Fork while a guest slice is active: the child shares the
                // anonymous backing, and unmapping both address spaces must
                // not recycle the page while the guard can read it.
                child = mm.Clone();
                childEngine = engineA.Clone(false);
                child.RebuildPageBindingsFromNative(childEngine, child.VMAs);
                ProcessAddressSpaceSync.Munmap(mm, engineA, MapAddress, PageSize);
                Assert.False(mm.PageMapping.TryGet(MapAddress, out _));
                child.Clear(childEngine);
                Assert.Equal(0x26594131, Marshal.ReadInt32(hostPointer));
                Assert.True(context.Lifetime.DeferredReleaseCount >= 1);
            }
            finally
            {
                guard.Dispose();
            }
            Assert.Equal(0, context.Lifetime.DeferredReleaseCount);
            Assert.Equal(0UL, context.Lifetime.ActiveGuardCount);
        }
        finally
        {
            childEngine?.Dispose();
            syscalls.UnregisterEngine(engineB);
            syscalls.Close();
        }
    }

    [Fact]
    public void ContextDisposeRejectsActiveGuardThenStaysUsableAndRetries()
    {
        var context = new MemoryRuntimeContext();
        var guard = context.Lifetime.EnterGuestExecution();
        try
        {
            var handle = context.BackingPagePool.AllocAnonPage(AllocationClass.Anonymous);
            Assert.True(handle.IsValid);
            var pointer = handle.Pointer;
            Marshal.WriteInt32(pointer, 0x24681357);
            context.Lifetime.ReleaseOrDeferBacking(ref handle);
            Assert.Equal(1, context.Lifetime.DeferredReleaseCount);

            var error = Assert.Throws<InvalidOperationException>(() => context.Dispose());
            Assert.Contains("guard", error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(1UL, context.Lifetime.ActiveGuardCount);
            Assert.Equal(1, context.Lifetime.DeferredReleaseCount);
            Assert.Equal(0x24681357, Marshal.ReadInt32(pointer));

            // A rejected Dispose must not poison admission or teardown state.
            using (var second = context.Lifetime.EnterGuestExecution())
                Assert.Equal(2UL, context.Lifetime.ActiveGuardCount);
            Assert.Equal(1UL, context.Lifetime.ActiveGuardCount);
        }
        finally
        {
            guard.Dispose();
        }
        Assert.Equal(0UL, context.Lifetime.ActiveGuardCount);
        Assert.Equal(0, context.Lifetime.DeferredReleaseCount);
        context.Dispose();
        context.Dispose();
    }

    [Fact]
    public void ContextDisposeRejectsExternalReadThenRetriesAfterSettlement()
    {
        var context = new MemoryRuntimeContext();
        var reservation = context.TryReserveExternalRead();
        Assert.NotNull(reservation);
        try
        {
            var error = Assert.Throws<InvalidOperationException>(() => context.Dispose());
            Assert.Contains("External", error.Message, StringComparison.OrdinalIgnoreCase);

            // Guest admission remains closed? No: failure must not commit close.
            using (var guard = context.Lifetime.EnterGuestExecution())
                Assert.Equal(1UL, context.Lifetime.ActiveGuardCount);
            Assert.Equal(0UL, context.Lifetime.ActiveGuardCount);
        }
        finally
        {
            reservation.Dispose();
        }
        context.Dispose();
        context.Dispose();
    }

    [Fact]
    public void StaleEngineWithZeroGuardsBlocksRetireUntilAcknowledged()
    {
        using var context = new MemoryRuntimeContext();
        using var engineA = new Engine(context);
        using var engineB = engineA.Clone(shareMem: true);
        var mm = new VMAManager(context);
        var syscalls = new SyscallManager(engineA, mm, 0);
        syscalls.RegisterEngine(engineB);
        try
        {
            Assert.Equal(MapAddress, mm.Mmap(MapAddress, PageSize, Protection.Read | Protection.Write,
                MapFlags.Private | MapFlags.Anonymous | MapFlags.FixedNoReplace, null, 0, "lifetime-stale",
                engineA));
            Assert.True(engineA.CopyToUser(MapAddress, [0x6D, 0x2C, 0x93, 0x71]));
            Assert.True(mm.PageMapping.TryGetBinding(MapAddress, out var nullableBinding));
            var hostPointer = nullableBinding!.Value.Ptr;
            Assert.Equal(0x71932C6D, Marshal.ReadInt32(hostPointer));
            // Ensure the peer engine is measurably behind before the unmap
            // publishes its invalidation sequence.
            Assert.True(mm.BumpCodeCacheSequence() > 0);

            ProcessAddressSpaceSync.Munmap(mm, engineA, MapAddress, PageSize);
            Assert.Equal(0UL, context.Lifetime.ActiveGuardCount);
            Assert.False(mm.PageMapping.TryGet(MapAddress, out _));
            Assert.Equal(1, context.Lifetime.DeferredReleaseCount);
            Assert.Equal(0, context.Lifetime.DrainReady());
            Assert.Equal(0x71932C6D, Marshal.ReadInt32(hostPointer));

            ProcessAddressSpaceSync.SyncEngineBeforeRun(mm, engineB, null);
            Assert.Equal(0, context.Lifetime.DeferredReleaseCount);
            var reused = context.BackingPagePool.AllocAnonPage(AllocationClass.Anonymous);
            Assert.True(reused.IsValid);
            Assert.Equal(0, Marshal.ReadInt32(reused.Pointer));
            BackingPageHandle.Release(ref reused);
        }
        finally
        {
            syscalls.UnregisterEngine(engineB);
            syscalls.Close();
            engineB.Dispose();
        }
    }

    [Fact]
    public void LargeHeldGuardRetirementBatchStaysBlockedAndReleasesOnce()
    {
        using var context = new MemoryRuntimeContext();
        var guard = context.Lifetime.EnterGuestExecution();
        const int count = 1024;
        try
        {
            for (var i = 0; i < count; ++i)
            {
                var handle = context.BackingPagePool.AllocAnonPage(AllocationClass.Anonymous);
                Assert.True(handle.IsValid);
                context.Lifetime.ReleaseOrDeferBacking(ref handle);
                Assert.False(handle.IsValid);
            }
            Assert.Equal(count, context.Lifetime.DeferredReleaseCount);
            // The oldest guard blocks every retirement; repeated drains must
            // not consume or scan the whole pending batch.
            for (var i = 0; i < 32; ++i)
                Assert.Equal(0, context.Lifetime.DrainReady());
            Assert.Equal(count, context.Lifetime.DeferredReleaseCount);
        }
        finally
        {
            guard.Dispose();
        }
        Assert.Equal(0, context.Lifetime.DeferredReleaseCount);
        Assert.Equal(0UL, context.Lifetime.ActiveGuardCount);
        Assert.Equal(0, context.BackingPagePool.GetAllocatedPageCount());
    }

    [Fact]
    public void SyncedPeersDeferRealUnmapAndRemapUntilPeerAcknowledges()
    {
        using var context = new MemoryRuntimeContext();
        using var engineA = new Engine(context);
        using var engineB = engineA.Clone(shareMem: true);
        var mm = new VMAManager(context);
        var syscalls = new SyscallManager(engineA, mm, 0);
        syscalls.RegisterEngine(engineB);
        try
        {
            Assert.Equal(MapAddress, ProcessAddressSpaceSync.Mmap(mm, engineA, MapAddress, PageSize,
                Protection.Read | Protection.Write, MapFlags.Private | MapFlags.Anonymous | MapFlags.FixedNoReplace,
                null, 0, "synced-unmap", null));
            Assert.True(engineA.CopyToUser(MapAddress, [0x21, 0x43, 0x65, 0x87]));
            Assert.True(mm.PageMapping.TryGetBinding(MapAddress, out var firstBinding));
            var firstPointer = firstBinding!.Value.Ptr;
            Assert.Equal(unchecked((int)0x87654321), Marshal.ReadInt32(firstPointer));

            ProcessAddressSpaceSync.SyncEngineBeforeRun(mm, engineA, null);
            ProcessAddressSpaceSync.SyncEngineBeforeRun(mm, engineB, null);
            var firstSequence = mm.CurrentCodeCacheSequence;
            Assert.Equal(firstSequence, engineA.AddressSpaceCodeCacheSequenceSeen);
            Assert.Equal(firstSequence, engineB.AddressSpaceCodeCacheSequenceSeen);
            Assert.Equal(0UL, context.Lifetime.ActiveGuardCount);

            ProcessAddressSpaceSync.Munmap(mm, engineA, MapAddress, PageSize);
            Assert.False(mm.PageMapping.TryGet(MapAddress, out _));
            Assert.True(mm.CurrentCodeCacheSequence > firstSequence);
            Assert.Equal(1, context.Lifetime.DeferredReleaseCount);
            Assert.Equal(0, context.Lifetime.DrainReady());
            Assert.Equal(unchecked((int)0x87654321), Marshal.ReadInt32(firstPointer));
            var fresh = context.BackingPagePool.AllocAnonPage(AllocationClass.Anonymous);
            Assert.True(fresh.IsValid);
            Assert.NotEqual(firstPointer, fresh.Pointer);
            BackingPageHandle.Release(ref fresh);

            Assert.Equal(1, context.Lifetime.DeferredReleaseCount);
            ProcessAddressSpaceSync.SyncEngineBeforeRun(mm, engineB, null);
            Assert.Equal(0, context.Lifetime.DeferredReleaseCount);

            Assert.Equal(MapAddress, ProcessAddressSpaceSync.Mmap(mm, engineA, MapAddress, PageSize,
                Protection.Read | Protection.Write, MapFlags.Private | MapFlags.Anonymous | MapFlags.FixedNoReplace,
                null, 0, "synced-unmap-2", null));
            Assert.True(engineA.CopyToUser(MapAddress, [0x9A, 0xBC, 0xDE, 0xF0]));
            Assert.True(mm.PageMapping.TryGetBinding(MapAddress, out var secondBinding));
            var secondPointer = secondBinding!.Value.Ptr;
            Assert.Equal(unchecked((int)0xF0DEBC9A), Marshal.ReadInt32(secondPointer));

            ProcessAddressSpaceSync.SyncEngineBeforeRun(mm, engineA, null);
            ProcessAddressSpaceSync.SyncEngineBeforeRun(mm, engineB, null);
            Assert.Equal(mm.CurrentCodeCacheSequence, engineA.AddressSpaceCodeCacheSequenceSeen);
            Assert.Equal(mm.CurrentCodeCacheSequence, engineB.AddressSpaceCodeCacheSequenceSeen);

            ProcessAddressSpaceSync.Munmap(mm, engineA, MapAddress, PageSize);
            Assert.Equal(1, context.Lifetime.DeferredReleaseCount);
            Assert.Equal(0, context.Lifetime.DrainReady());
            Assert.Equal(unchecked((int)0xF0DEBC9A), Marshal.ReadInt32(secondPointer));

            ProcessAddressSpaceSync.SyncEngineBeforeRun(mm, engineB, null);
            Assert.Equal(0, context.Lifetime.DeferredReleaseCount);
        }
        finally
        {
            syscalls.UnregisterEngine(engineB);
            syscalls.Close();
            engineB.Dispose();
        }
    }

    [Fact]
    public void ZeroSequenceRealUnmapIsProtectedByPrePublishOrdering()
    {
        using var context = new MemoryRuntimeContext();
        using var engineA = new Engine(context);
        using var engineB = engineA.Clone(shareMem: true);
        var mm = new VMAManager(context);
        ProcessAddressSpaceSync.RegisterEngineAddressSpace(mm, engineA);
        ProcessAddressSpaceSync.RegisterEngineAddressSpace(mm, engineB);
        try
        {
            Assert.Equal(0, mm.CurrentCodeCacheSequence);
            Assert.Equal(MapAddress, mm.Mmap(MapAddress, PageSize, Protection.Read | Protection.Write,
                MapFlags.Private | MapFlags.Anonymous | MapFlags.FixedNoReplace, null, 0, "zero-seq-unmap",
                engineA));
            Assert.Equal(FaultResult.Handled, mm.HandleFaultDetailed(MapAddress, true, engineA));
            Assert.Equal(0, mm.CurrentCodeCacheSequence);
            Assert.True(mm.PageMapping.TryGetBinding(MapAddress, out var binding));
            var hostPointer = binding!.Value.Ptr;
            Marshal.WriteInt32(hostPointer, 0x31415926);
            Assert.Equal(0, engineA.AddressSpaceCodeCacheSequenceSeen);
            Assert.Equal(0, engineB.AddressSpaceCodeCacheSequenceSeen);

            ProcessAddressSpaceSync.Munmap(mm, engineA, MapAddress, PageSize);
            Assert.True(mm.CurrentCodeCacheSequence > 0);
            Assert.Equal(1, context.Lifetime.DeferredReleaseCount);
            Assert.Equal(0x31415926, Marshal.ReadInt32(hostPointer));
            Assert.Equal(0, context.Lifetime.DrainReady());

            ProcessAddressSpaceSync.SyncEngineBeforeRun(mm, engineB, null);
            Assert.Equal(0, context.Lifetime.DeferredReleaseCount);
        }
        finally
        {
            ProcessAddressSpaceSync.UnregisterEngineAddressSpace(mm, engineB);
            ProcessAddressSpaceSync.UnregisterEngineAddressSpace(mm, engineA);
        }
    }

    [Fact]
    public void SingleEngineUnmapReleasesAndInvalidNoOpDoesNotStrandTokens()
    {
        using var context = new MemoryRuntimeContext();
        using var engine = new Engine(context);
        var mm = new VMAManager(context);
        var syscalls = new SyscallManager(engine, mm, 0);
        try
        {
            Assert.Equal(0, ProcessAddressSpaceSync.Munmap(mm, engine, MapAddress, PageSize));
            Assert.Equal(0, context.Lifetime.DeferredReleaseCount);
            Assert.Equal(0UL, context.Lifetime.ActiveGuardCount);

            var beforeInvalid = mm.CurrentCodeCacheSequence;
            Assert.True(ProcessAddressSpaceSync.Munmap(mm, engine, ulong.MaxValue, PageSize) < 0);
            Assert.Equal(beforeInvalid, mm.CurrentCodeCacheSequence);
            Assert.Equal(0, context.Lifetime.DeferredReleaseCount);
            Assert.Equal(0UL, context.Lifetime.ActiveGuardCount);

            Assert.Equal(MapAddress, ProcessAddressSpaceSync.Mmap(mm, engine, MapAddress, PageSize,
                Protection.Read | Protection.Write, MapFlags.Private | MapFlags.Anonymous | MapFlags.FixedNoReplace,
                null, 0, "single-engine", null));
            Assert.True(engine.CopyToUser(MapAddress, [0x55]));
            Assert.True(mm.PageMapping.TryGetBinding(MapAddress, out var binding));
            var hostPointer = binding!.Value.Ptr;
            Assert.Equal(0x55, Marshal.ReadByte(hostPointer));
            ProcessAddressSpaceSync.SyncEngineBeforeRun(mm, engine, null);
            var sequence = mm.CurrentCodeCacheSequence;
            Assert.Equal(sequence, engine.AddressSpaceCodeCacheSequenceSeen);

            Assert.Equal(0, ProcessAddressSpaceSync.Munmap(mm, engine, MapAddress, PageSize));
            Assert.Equal(0, context.Lifetime.DeferredReleaseCount);
            Assert.Equal(0, context.Lifetime.DrainReady());
        }
        finally
        {
            syscalls.Close();
        }
    }

    [Fact]
    public void FixedReplacementUnmapDefersOldBackingUntilPeerAcknowledges()
    {
        using var context = new MemoryRuntimeContext();
        using var engineA = new Engine(context);
        using var engineB = engineA.Clone(shareMem: true);
        var mm = new VMAManager(context);
        var syscalls = new SyscallManager(engineA, mm, 0);
        syscalls.RegisterEngine(engineB);
        try
        {
            Assert.Equal(MapAddress, ProcessAddressSpaceSync.Mmap(mm, engineA, MapAddress, PageSize,
                Protection.Read | Protection.Write, MapFlags.Private | MapFlags.Anonymous | MapFlags.FixedNoReplace,
                null, 0, "replace-old", null));
            Assert.True(engineA.CopyToUser(MapAddress, [0xDE, 0xAD, 0xBE, 0xEF]));
            Assert.True(mm.PageMapping.TryGetBinding(MapAddress, out var binding));
            var oldPointer = binding!.Value.Ptr;
            Assert.Equal(unchecked((int)0xEFBEADDE), Marshal.ReadInt32(oldPointer));
            ProcessAddressSpaceSync.SyncEngineBeforeRun(mm, engineA, null);
            ProcessAddressSpaceSync.SyncEngineBeforeRun(mm, engineB, null);

            Assert.Equal(MapAddress, ProcessAddressSpaceSync.Mmap(mm, engineA, MapAddress, PageSize,
                Protection.Read | Protection.Write, MapFlags.Private | MapFlags.Anonymous | MapFlags.Fixed,
                null, 0, "replace-new", null));
            Assert.Equal(1, context.Lifetime.DeferredReleaseCount);
            Assert.Equal(unchecked((int)0xEFBEADDE), Marshal.ReadInt32(oldPointer));
            Assert.Equal(0, context.Lifetime.DrainReady());

            // Unregistering the remaining stale peer must also acknowledge the
            // invalidation and release the deferred backing.
            syscalls.UnregisterEngine(engineB);
            Assert.Equal(0, context.Lifetime.DeferredReleaseCount);
        }
        finally
        {
            if (engineB.RegisteredAddressSpace != null)
                syscalls.UnregisterEngine(engineB);
            syscalls.Close();
            engineB.Dispose();
        }
    }

    [Fact]
    public void ExecMadviseDontNeedPublishesAndWaitsForPeerAck()
    {
        using var context = new MemoryRuntimeContext();
        using var engineA = new Engine(context);
        using var engineB = engineA.Clone(shareMem: true);
        var mm = new VMAManager(context);
        var syscalls = new SyscallManager(engineA, mm, 0);
        syscalls.RegisterEngine(engineB);
        try
        {
            Assert.Equal(MapAddress, ProcessAddressSpaceSync.Mmap(mm, engineA, MapAddress, PageSize,
                Protection.Read | Protection.Write | Protection.Exec,
                MapFlags.Private | MapFlags.Anonymous | MapFlags.FixedNoReplace, null, 0, "exec-madvise", null));
            Assert.True(engineA.CopyToUser(MapAddress, [0x12, 0x34, 0x56, 0x78]));
            Assert.True(mm.PageMapping.TryGetBinding(MapAddress, out var binding));
            var hostPointer = binding!.Value.Ptr;
            Assert.Equal(0x78563412, Marshal.ReadInt32(hostPointer));

            ProcessAddressSpaceSync.SyncEngineBeforeRun(mm, engineA, null);
            ProcessAddressSpaceSync.SyncEngineBeforeRun(mm, engineB, null);
            var before = mm.CurrentCodeCacheSequence;
            Assert.Equal(before, engineA.AddressSpaceCodeCacheSequenceSeen);
            Assert.Equal(before, engineB.AddressSpaceCodeCacheSequenceSeen);

            Assert.Equal(0, ProcessAddressSpaceSync.MadviseDontNeed(mm, engineA, MapAddress, PageSize));
            Assert.True(mm.CurrentCodeCacheSequence > before);
            Assert.False(mm.PageMapping.TryGet(MapAddress, out _));
            Assert.Equal(1, context.Lifetime.DeferredReleaseCount);
            Assert.Equal(0, context.Lifetime.DrainReady());
            Assert.Equal(0x78563412, Marshal.ReadInt32(hostPointer));

            ProcessAddressSpaceSync.SyncEngineBeforeRun(mm, engineB, null);
            Assert.Equal(0, context.Lifetime.DeferredReleaseCount);
        }
        finally
        {
            syscalls.UnregisterEngine(engineB);
            syscalls.Close();
            engineB.Dispose();
        }
    }

    [Fact]
    public void FaultAndMadviseDontNeedDuringGuestExecutionDeferAndReleaseBacking()
    {
        using var context = new MemoryRuntimeContext();
        using var engine = new Engine(context);
        var mm = new VMAManager(context);
        var syscalls = new SyscallManager(engine, mm, 0);
        try
        {
            const ulong address = MapAddress + PageSize;
            Assert.Equal(address, mm.Mmap(address, PageSize, Protection.Read | Protection.Write,
                MapFlags.Private | MapFlags.Anonymous | MapFlags.FixedNoReplace, null, 0, "lifetime-fault",
                engine));
            var guard = context.Lifetime.EnterGuestExecution();
            IntPtr hostPointer;
            try
            {
                Assert.True(engine.CopyToUser(address, [0xAA, 0x55, 0xAA, 0x55]));
                Assert.True(mm.PageMapping.TryGetBinding(address, out var nullableBinding));
                hostPointer = nullableBinding!.Value.Ptr;
                Assert.Equal(0x55AA55AA, Marshal.ReadInt32(hostPointer));

                Assert.Equal(0, mm.MadviseDontNeed(address, PageSize, engine, out _));
                Assert.False(mm.PageMapping.TryGet(address, out _));
                Assert.Equal(1, context.Lifetime.DeferredReleaseCount);
                Assert.Equal(0x55AA55AA, Marshal.ReadInt32(hostPointer));
            }
            finally
            {
                guard.Dispose();
            }

            Assert.Equal(0, context.Lifetime.DeferredReleaseCount);
            var reused = context.BackingPagePool.AllocAnonPage(AllocationClass.Anonymous);
            Assert.True(reused.IsValid);
            Assert.Equal(0, Marshal.ReadInt32(reused.Pointer));
            BackingPageHandle.Release(ref reused);
        }
        finally
        {
            syscalls.Close();
        }
    }
}
