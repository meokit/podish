using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.VFS;
using Xunit;

namespace Fiberish.Tests.Memory;

public class RmapTests
{
#if FIBER_NATIVE_KERNEL
    [Fact]
    public void MultiMappingEditsPublishOneGenerationAndPreserveSurvivingOwners()
    {
        var runtime = new TestRuntimeFactory();
        using var engine = runtime.CreateEngine();
        var mm = runtime.CreateAddressSpace();
        const ulong start = 0x5210_0000;
        const ulong page = LinuxConstants.PageSize;
        const MapFlags flags = MapFlags.Private | MapFlags.Fixed | MapFlags.Anonymous;
        for (ulong i = 0; i < 2; i++)
        {
            var addr = start + i * 3 * page;
            Assert.Equal(addr, mm.Mmap(addr, 3 * page, Protection.Read | Protection.Write,
                flags, null, 0, "edits", engine));
            for (ulong j = 0; j < 3; j++) Assert.True(mm.HandleFault(addr + j * page, true, engine));
        }
        var left = mm.FindVmArea(start)!;
        var right = mm.FindVmArea(start + 3 * page)!;
        var leftPage = left.VmAnonVma!.PeekPage(0);
        var rightPage = right.VmAnonVma!.PeekPage(2);
        var version = mm.MappingGeneration;
        Assert.Equal(0, mm.Mprotect(start + page, 4 * page, Protection.Read, engine, out _));
        Assert.Equal(++version, mm.MappingGeneration);
        Assert.Same(left, mm.FindVmArea(start));
        Assert.Same(right, mm.FindVmArea(start + 3 * page));
        Assert.Equal(0, mm.Munmap(start + page, 4 * page, engine));
        Assert.Equal(++version, mm.MappingGeneration);
        Assert.Null(mm.FindVmArea(start + 2 * page));
        var tail = mm.FindVmArea(start + 5 * page)!;
        Assert.Equal(rightPage, tail.VmAnonVma!.PeekPage(2));
        Assert.Contains(ResolveHits(runtime.MemoryContext.HostPages, leftPage),
            hit => ReferenceEquals(hit.Vma, left));
        Assert.Contains(ResolveHits(runtime.MemoryContext.HostPages, rightPage),
            hit => ReferenceEquals(hit.Vma, tail));
        mm.Clear(engine);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void EditPreflight_RejectsLaterOverflowWithoutChangingEarlierAttachment(int operation)
    {
        var runtime = new TestRuntimeFactory();
        using var engine = runtime.CreateEngine();
        var mm = runtime.CreateAddressSpace();
        const uint start = 0x50000000;
        const uint page = LinuxConstants.PageSize;
        Assert.Equal((ulong)start, mm.Mmap(start, 2 * page, Protection.Read | Protection.Write,
            MapFlags.Private | MapFlags.Fixed | MapFlags.Anonymous, null, 0, "first", engine));
        Assert.Equal((ulong)(start + 2 * page), mm.Mmap(start + 2 * page, 2 * page, Protection.Read,
            MapFlags.Private | MapFlags.Fixed | MapFlags.Anonymous, null, 0, "second", engine));
        Assert.True(mm.HandleFault(start, true, engine));
        var first = Assert.IsType<VmArea>(mm.FindVmArea(start));
        var second = Assert.IsType<VmArea>(mm.FindVmArea(start + 2 * page));
        var ptr = first.VmAnonVma!.PeekPage(first.GetPageIndex(start));
        var beforeHits = ResolveHits(runtime.MemoryContext.HostPages, ptr);
        Assert.Contains(beforeHits, hit => ReferenceEquals(hit.Mm, mm) && ReferenceEquals(hit.Vma, first));
        var oldPgoff = second.VmPgoff;
        second.VmPgoff = uint.MaxValue;
        var generation = mm.MappingGeneration;
        try
        {
            var rc = operation switch
            {
                0 => mm.Munmap(start + page, 2 * page, engine),
                3 => mm.Munmap(start + page, 3 * page, engine),
                1 => mm.Mprotect(start + page, 2 * page, Protection.None, engine, out _),
                _ => mm.MadviseForkInheritance(start + page, 2 * page, true)
            };
            Assert.Equal(-(int)Errno.ENOMEM, rc);
            Assert.Equal(generation, mm.MappingGeneration);
            Assert.Same(first, mm.FindVmArea(start));
            Assert.Equal((ulong)start, first.Start);
            Assert.Equal((ulong)(start + 2 * page), first.End);
            Assert.Equal(Protection.Read | Protection.Write, first.Perms);
            Assert.False(first.DontFork);
            Assert.Same(second, mm.FindVmArea(start + 2 * page));
            var afterHits = ResolveHits(runtime.MemoryContext.HostPages, ptr);
            Assert.Contains(afterHits, hit => ReferenceEquals(hit.Mm, mm) && ReferenceEquals(hit.Vma, first));
            Assert.Equal(beforeHits.Count, afterHits.Count);
        }
        finally { second.VmPgoff = oldPgoff; }
    }

    [Fact]
    public void MappingGeneration_TracksIndexAndMetadataEdits()
    {
        var runtime = new TestRuntimeFactory();
        using var engine = runtime.CreateEngine();
        var mm = runtime.CreateAddressSpace();
        const uint start = 0x51000000;
        const uint page = LinuxConstants.PageSize;
        var initial = mm.MappingGeneration;
        Assert.Equal((ulong)start, mm.Mmap(start, 3 * page, Protection.Read,
            MapFlags.Private | MapFlags.Fixed | MapFlags.Anonymous, null, 0, "generation", engine));
        var added = mm.MappingGeneration;
        Assert.True(added > initial);
        Assert.Equal(0, mm.Mprotect(start + page, page, Protection.Write, engine, out _));
        var split = mm.MappingGeneration;
        Assert.True(split > added);
        Assert.Equal(0, mm.MadviseForkInheritance(start + page, page, true));
        var metadata = mm.MappingGeneration;
        Assert.True(metadata > split);
        var detached = Assert.IsType<VmArea>(mm.FindVmArea(start + page));
        Assert.Equal(0, mm.Munmap(start + page, page, engine));
        var removed = mm.MappingGeneration;
        Assert.True(removed > metadata);
        detached.Perms = Protection.Exec;
        Assert.Equal(removed, mm.MappingGeneration);
    }
#endif

    private const int IndexPromotionThreshold = 4;
    private const int IndexDemotionThreshold = 4;

    [Fact]
    public void SharedFilePage_RmapReturnsAllHoldingVmas()
    {
        var runtime = new TestRuntimeFactory();
        using var fixture = new TmpfsFileFixture(runtime.MemoryContext, new byte[LinuxConstants.PageSize]);
        using var engineA = runtime.CreateEngine();
        using var engineB = runtime.CreateEngine();
        var mmA = runtime.CreateAddressSpace();
        var mmB = runtime.CreateAddressSpace();
        var fileA = fixture.Open();
        var fileB = fixture.Open();

        try
        {
            const uint addrA = 0x50000000;
            const uint addrB = 0x51000000;
            mmA.Mmap(addrA, LinuxConstants.PageSize, Protection.Read | Protection.Write,
                MapFlags.Shared | MapFlags.Fixed, fileA, 0, "MAP_SHARED_A", engineA);
            mmB.Mmap(addrB, LinuxConstants.PageSize, Protection.Read | Protection.Write,
                MapFlags.Shared | MapFlags.Fixed, fileB, 0, "MAP_SHARED_B", engineB);

            Assert.True(mmA.HandleFault(addrA, false, engineA));
            Assert.True(mmB.HandleFault(addrB, false, engineB));

            var vmaA = Assert.IsType<VmArea>(mmA.FindVmArea(addrA));
            var vmaB = Assert.IsType<VmArea>(mmB.FindVmArea(addrB));
            var pageIndexA = vmaA.GetPageIndex(addrA);
            var filePtr = vmaA.VmMapping!.PeekPage(pageIndexA);
            Assert.NotEqual(IntPtr.Zero, filePtr);

            var hits = ResolveHits(runtime.MemoryContext.HostPages, filePtr);

            Assert.Equal(2, hits.Count);
            Assert.Contains(hits, hit => ReferenceEquals(hit.Mm, mmA) && ReferenceEquals(hit.Vma, vmaA));
            Assert.Contains(hits, hit => ReferenceEquals(hit.Mm, mmB) && ReferenceEquals(hit.Vma, vmaB));
            Assert.All(hits, hit => Assert.Equal(HostPageOwnerKind.AddressSpace, hit.OwnerKind));
        }
        finally
        {
            fileA.Close();
            fileB.Close();
        }
    }

    [Fact]
    public void PrivateFilePage_CowMovesRmapFromFilePageToAnonPage()
    {
        var runtime = new TestRuntimeFactory();
        using var fixture = new TmpfsFileFixture(runtime.MemoryContext, "hello"u8.ToArray());
        using var engine = runtime.CreateEngine();
        var mm = runtime.CreateAddressSpace();
        var file = fixture.Open();
        try
        {
            const uint addr = 0x52000000;
            mm.Mmap(addr, LinuxConstants.PageSize, Protection.Read | Protection.Write,
                MapFlags.Private | MapFlags.Fixed, file, 0, "MAP_PRIVATE", engine);

            Assert.True(mm.HandleFault(addr, false, engine));
            var vma = Assert.IsType<VmArea>(mm.FindVmArea(addr));
            var pageIndex = vma.GetPageIndex(addr);
            var filePtr = vma.VmMapping!.PeekPage(pageIndex);
            Assert.NotEqual(IntPtr.Zero, filePtr);
            var filePage = runtime.MemoryContext.HostPages.GetRequired(filePtr);
            Assert.Equal(HostPageOwnerKind.AddressSpace, filePage.OwnerRootKindForDebug);
            Assert.Same(vma.VmMapping, filePage.OwnerAddressSpaceForDebug);
            Assert.Equal(pageIndex, filePage.OwnerPageIndexForDebug);

            var fileHitsBeforeCow = ResolveHits(runtime.MemoryContext.HostPages, filePtr);
            Assert.Single(fileHitsBeforeCow);
            Assert.Same(vma, fileHitsBeforeCow[0].Vma);
            Assert.Equal(HostPageOwnerKind.AddressSpace, fileHitsBeforeCow[0].OwnerKind);

            Assert.True(mm.HandleFault(addr, true, engine));
            var anonPtr = vma.VmAnonVma!.PeekPage(pageIndex);
            Assert.NotEqual(IntPtr.Zero, anonPtr);
            Assert.NotEqual(filePtr, anonPtr);
            var anonPage = runtime.MemoryContext.HostPages.GetRequired(anonPtr);
            Assert.Equal(HostPageOwnerKind.AnonVma, anonPage.OwnerRootKindForDebug);
            Assert.Same(vma.VmAnonVma.Root, anonPage.OwnerAnonRootForDebug);
            Assert.Equal(pageIndex, anonPage.OwnerPageIndexForDebug);

            var fileHitsAfterCow = ResolveHits(runtime.MemoryContext.HostPages, filePtr);
            Assert.Empty(fileHitsAfterCow);

            var anonHits = ResolveHits(runtime.MemoryContext.HostPages, anonPtr);
            Assert.Single(anonHits);
            Assert.Same(vma, anonHits[0].Vma);
            Assert.Equal(HostPageOwnerKind.AnonVma, anonHits[0].OwnerKind);
        }
        finally
        {
            file.Close();
        }
    }

    [Fact]
    public void ForkSharedPrivatePage_RmapTracksParentAndChildUntilCow()
    {
        var runtime = new TestRuntimeFactory();
        using var parentEngine = runtime.CreateEngine();
        using var childEngine = runtime.CreateEngine();
        var parentMm = runtime.CreateAddressSpace();

        const uint addr = 0x53000000;
        parentMm.Mmap(addr, LinuxConstants.PageSize, Protection.Read | Protection.Write,
            MapFlags.Private | MapFlags.Fixed | MapFlags.Anonymous, null, 0, "MAP_PRIVATE_ANON", parentEngine);
        Assert.True(parentMm.HandleFault(addr, true, parentEngine));

        var parentVma = Assert.IsType<VmArea>(parentMm.FindVmArea(addr));
        var pageIndex = parentVma.GetPageIndex(addr);
        var sharedPtr = parentVma.VmAnonVma!.PeekPage(pageIndex);
        Assert.NotEqual(IntPtr.Zero, sharedPtr);

        var childMm = parentMm.Clone();
        var childVma = Assert.IsType<VmArea>(childMm.FindVmArea(addr));
        Assert.NotSame(parentVma.VmAnonVma, childVma.VmAnonVma);
        Assert.Same(parentVma.VmAnonVma!.Root, childVma.VmAnonVma!.Root);
        var sharedPage = runtime.MemoryContext.HostPages.GetRequired(sharedPtr);
        Assert.Equal(HostPageOwnerKind.AnonVma, sharedPage.OwnerRootKindForDebug);
        Assert.Same(parentVma.VmAnonVma.Root, sharedPage.OwnerAnonRootForDebug);
        Assert.Equal(pageIndex, sharedPage.OwnerPageIndexForDebug);

        var sharedHits = ResolveHits(runtime.MemoryContext.HostPages, sharedPtr);
        Assert.Equal(2, sharedHits.Count);
        Assert.Contains(sharedHits, hit => ReferenceEquals(hit.Mm, parentMm) && ReferenceEquals(hit.Vma, parentVma));
        Assert.Contains(sharedHits, hit => ReferenceEquals(hit.Mm, childMm) && ReferenceEquals(hit.Vma, childVma));

        Assert.True(childMm.HandleFault(addr, true, childEngine));
        var childPtr = childVma.VmAnonVma!.PeekPage(pageIndex);
        Assert.NotEqual(IntPtr.Zero, childPtr);
        Assert.NotEqual(sharedPtr, childPtr);

        var parentHits = ResolveHits(runtime.MemoryContext.HostPages, sharedPtr);
        Assert.Single(parentHits);
        Assert.Same(parentVma, parentHits[0].Vma);

        var childHits = ResolveHits(runtime.MemoryContext.HostPages, childPtr);
        Assert.Single(childHits);
        Assert.Same(childVma, childHits[0].Vma);
    }

    [Fact]
    public void MprotectSplit_UpdatesRmapToNewVmaFragment()
    {
        var runtime = new TestRuntimeFactory();
        using var fixture = new TmpfsFileFixture(runtime.MemoryContext, new byte[LinuxConstants.PageSize * 2]);
        using var engine = runtime.CreateEngine();
        var mm = runtime.CreateAddressSpace();
        var file = fixture.Open();
        try
        {
            const uint addr = 0x54000000;
            var secondPageAddr = addr + LinuxConstants.PageSize;
            mm.Mmap(addr, LinuxConstants.PageSize * 2, Protection.Read | Protection.Write,
                MapFlags.Shared | MapFlags.Fixed, file, 0, "MAP_SHARED_2P", engine);
            Assert.True(mm.HandleFault(secondPageAddr, false, engine));

            var originalVma = Assert.IsType<VmArea>(mm.FindVmArea(secondPageAddr));
            Assert.Equal(addr, originalVma.Start);
            Assert.Equal(addr + LinuxConstants.PageSize * 2u, originalVma.End);
            var secondPageIndex = originalVma.GetPageIndex(secondPageAddr);
            var secondPagePtr = originalVma.VmMapping!.PeekPage(secondPageIndex);
            Assert.NotEqual(IntPtr.Zero, secondPagePtr);

            Assert.Equal(0, mm.Mprotect(secondPageAddr, LinuxConstants.PageSize, Protection.Read, engine, out _));

            var hits = ResolveHits(runtime.MemoryContext.HostPages, secondPagePtr);
            var hit = Assert.Single(hits);
            Assert.Equal(secondPageAddr, hit.Vma.Start);
            Assert.Equal(secondPageAddr + LinuxConstants.PageSize, hit.Vma.End);
        }
        finally
        {
            file.Close();
        }
    }

    [Fact]
    public void MprotectSplit_RebuildsDirectRefsOnlyForResidentPages()
    {
        var runtime = new TestRuntimeFactory();
        using var engine = runtime.CreateEngine();
        var mm = runtime.CreateAddressSpace();

        const uint addr = 0x55000000;
        var secondPageAddr = addr + LinuxConstants.PageSize;
        mm.Mmap(addr, LinuxConstants.PageSize * 2, Protection.Read | Protection.Write,
            MapFlags.Shared | MapFlags.Fixed | MapFlags.Anonymous, null, 0, "MAP_SHARED_ANON_2P", engine);
        Assert.True(mm.HandleFault(secondPageAddr, false, engine));

        var originalSecondVma = Assert.IsType<VmArea>(mm.FindVmArea(secondPageAddr));
        var secondPageIndex = originalSecondVma.GetPageIndex(secondPageAddr);
        Assert.Equal(IntPtr.Zero, originalSecondVma.VmMapping!.PeekPage(originalSecondVma.GetPageIndex(addr)));
        var secondPagePtr = originalSecondVma.VmMapping.PeekPage(secondPageIndex);
        Assert.NotEqual(IntPtr.Zero, secondPagePtr);

        Assert.Equal(0, mm.Mprotect(secondPageAddr, LinuxConstants.PageSize, Protection.Read, engine, out _));

        var secondHitsAfterSplit = ResolveHits(runtime.MemoryContext.HostPages, secondPagePtr);
        var secondHit = Assert.Single(secondHitsAfterSplit);
        Assert.Same(mm, secondHit.Mm);
        Assert.Equal(secondPageAddr, secondHit.Vma.Start);
        Assert.Equal(secondPageAddr + LinuxConstants.PageSize, secondHit.Vma.End);

        Assert.True(mm.HandleFault(addr, false, engine));
        var firstVma = Assert.IsType<VmArea>(mm.FindVmArea(addr));
        var firstPagePtr = firstVma.VmMapping!.PeekPage(firstVma.GetPageIndex(addr));
        Assert.NotEqual(IntPtr.Zero, firstPagePtr);

        var firstHits = ResolveHits(runtime.MemoryContext.HostPages, firstPagePtr);
        var firstHit = Assert.Single(firstHits);
        Assert.Same(mm, firstHit.Mm);
        Assert.Equal(addr, firstHit.Vma.Start);
        Assert.Equal(addr + LinuxConstants.PageSize, firstHit.Vma.End);

        secondHitsAfterSplit = ResolveHits(runtime.MemoryContext.HostPages, secondPagePtr);
        Assert.Single(secondHitsAfterSplit);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(8)]
    [InlineData(16)]
    [InlineData(64)]
    public void SharedFilePage_RmapTracksAliasesAcrossStorageTransitions(int count)
    {
        var runtime = new TestRuntimeFactory();
        using var fixture = new TmpfsFileFixture(runtime.MemoryContext, new byte[LinuxConstants.PageSize]);
        using var engine = runtime.CreateEngine();
        var mm = runtime.CreateAddressSpace();
        var files = new List<LinuxFile>();

        try
        {
            var mappings = MapSharedAliases(fixture, engine, mm, count, files);
            var hits = ResolveHits(runtime.MemoryContext.HostPages, mappings.HostPagePtr);

            Assert.Equal(count, hits.Count);
            AssertHitsMatch(hits, mm, mappings.Vmas);
        }
        finally
        {
            foreach (var file in files)
                file.Close();
        }
    }

    [Fact]
    public void SharedFilePage_RmapDemotesBackToSmallBucketAfterAliasRemoval()
    {
        var runtime = new TestRuntimeFactory();
        using var fixture = new TmpfsFileFixture(runtime.MemoryContext, new byte[LinuxConstants.PageSize]);
        using var engine = runtime.CreateEngine();
        var mm = runtime.CreateAddressSpace();
        var files = new List<LinuxFile>();

        var mappings = MapSharedAliases(fixture, engine, mm, IndexPromotionThreshold + 1, files);

        for (var i = IndexDemotionThreshold; i < mappings.Addresses.Length; i++)
            mm.Munmap(mappings.Addresses[i], LinuxConstants.PageSize, engine);
        var remainingVmas = mappings.Vmas.Take(IndexDemotionThreshold).ToArray();
        var hitsAtThreshold = ResolveHits(runtime.MemoryContext.HostPages, mappings.HostPagePtr);
        Assert.Equal(IndexDemotionThreshold, hitsAtThreshold.Count);
        AssertHitsMatch(hitsAtThreshold, mm, remainingVmas);
        Assert.DoesNotContain(hitsAtThreshold, hit => ReferenceEquals(hit.Vma, mappings.Vmas[^1]));

        for (var i = 1; i < IndexDemotionThreshold; i++)
            mm.Munmap(mappings.Addresses[i], LinuxConstants.PageSize, engine);

        var singleHit = Assert.Single(ResolveHits(runtime.MemoryContext.HostPages, mappings.HostPagePtr));
        Assert.Same(mm, singleHit.Mm);
        Assert.Same(mappings.Vmas[0], singleHit.Vma);

        mm.Munmap(mappings.Addresses[0], LinuxConstants.PageSize, engine);
        Assert.Empty(ResolveHits(runtime.MemoryContext.HostPages, mappings.HostPagePtr));
    }

    [Fact]
    public void HighFanoutSharedPageTracksLatentExecutableAliasBeforeFaultAndAfterRemoval()
    {
        var runtime = new TestRuntimeFactory();
        using var fixture = new TmpfsFileFixture(runtime.MemoryContext, new byte[LinuxConstants.PageSize]);
        using var engine = runtime.CreateEngine();
        var mm = runtime.CreateAddressSpace();
        var files = new List<LinuxFile>();
        try
        {
            var mappings = MapSharedAliases(fixture, engine, mm, 64, files);
            Assert.True(runtime.MemoryContext.HostPages.TryLookup(mappings.HostPagePtr, out var backing));
            Assert.False(backing.GetTbCohExecSummary().HasExecPeer);
            const uint rxAddress = 0x57000000;
            var file = fixture.Open();
            files.Add(file);
            Assert.Equal(rxAddress, mm.Mmap(rxAddress, LinuxConstants.PageSize, Protection.Read | Protection.Exec,
                MapFlags.Shared | MapFlags.Fixed, file, 0, "latent-rx-alias", engine));
            // Check the candidate reverse map without installing a native PTE.
            Assert.Equal(IntPtr.Zero, engine.GetPhysicalAddressSafe(rxAddress, false));
            var latent = Assert.IsType<VmArea>(mm.FindVmArea(rxAddress));
            Assert.Equal(65, ResolveHits(runtime.MemoryContext.HostPages, mappings.HostPagePtr).Count);
            Assert.Contains(ResolveHits(runtime.MemoryContext.HostPages, mappings.HostPagePtr),
                hit => ReferenceEquals(hit.Vma, latent) && hit.GuestPageStart == rxAddress);
            Assert.True(backing.GetTbCohExecSummary().HasExecPeer);
            mm.Munmap(rxAddress, LinuxConstants.PageSize, engine);
            Assert.False(backing.GetTbCohExecSummary().HasExecPeer);
            Assert.Equal(64, ResolveHits(runtime.MemoryContext.HostPages, mappings.HostPagePtr).Count);
            foreach (var address in mappings.Addresses)
                mm.Munmap(address, LinuxConstants.PageSize, engine);
            Assert.Empty(ResolveHits(runtime.MemoryContext.HostPages, mappings.HostPagePtr));
        }
        finally
        {
            foreach (var file in files) file.Close();
        }
    }

    [Fact]
    public void HostPageSlot_ReusesSlotWithNewGeneration_AndStaleHostPageCannotLeakTbCohState()
    {
        var runtime = new TestRuntimeFactory();

        var handle1 = runtime.MemoryContext.BackingPagePool.AllocAnonPage(AllocationClass.KernelInternal);
        var ptr1 = handle1.Pointer;
        Assert.NotEqual(IntPtr.Zero, ptr1);
        var anonRoot1 = new AnonVma(runtime.MemoryContext);

        HostPageOwnerBinding owner1 = new()
        {
            OwnerKind = HostPageOwnerKind.AnonVma,
            AnonVmaRoot = anonRoot1.Root,
            PageIndex = 1
        };

        var page1 = runtime.MemoryContext.HostPages.CreateWithBacking(ref handle1, HostPageKind.Anon);
        Assert.True(page1.BindOwnerRoot(owner1));
        Assert.True(page1.HasOwnerRoot);
        Assert.Equal(HostPageOwnerKind.AnonVma, page1.OwnerRootKindForDebug);
        Assert.Same(anonRoot1.Root, page1.OwnerAnonRootForDebug);
        Assert.Equal(1u, page1.OwnerPageIndexForDebug);
        var slotIndex1 = page1.SlotIndexForDebug;
        var generation1 = page1.HandleGenerationForDebug;

        var mm = runtime.CreateAddressSpace();
        var vma = new VmArea
        {
            Start = 0x1000,
            End = 0x2000,
            Perms = Protection.Read | Protection.Write | Protection.Exec,
            VmAnonVma = anonRoot1
        };
        Assert.True(page1.AddOrUpdateRmapRef(mm, vma, HostPageOwnerKind.AnonVma, 1, 0x1000));
        Assert.Equal(TbCohApplyKind.SlowScan, runtime.MemoryContext.HostPages.ApplyTbCohPolicyIfChanged(ptr1).Kind);
        Assert.True(page1.RemoveRmapRef(mm, vma, HostPageOwnerKind.AnonVma, 1));

        Assert.True(page1.UnbindOwnerRoot(owner1));
        Assert.False(runtime.MemoryContext.HostPages.TryLookup(ptr1, out _));
        Assert.False(page1.HasOwnerRoot);
        Assert.Null(page1.OwnerRootKindForDebug);
        Assert.Null(page1.OwnerAnonRootForDebug);

        var handle2 = runtime.MemoryContext.BackingPagePool.AllocatePoolBackedPage(AllocationClass.KernelInternal);
        var ptr2 = handle2.Pointer;
        Assert.NotEqual(IntPtr.Zero, ptr2);
        var mapping2 = new AddressSpace(runtime.MemoryContext, AddressSpaceKind.File);

        HostPageOwnerBinding owner2 = new()
        {
            OwnerKind = HostPageOwnerKind.AddressSpace,
            Mapping = mapping2,
            PageIndex = 2
        };

        var page2 = runtime.MemoryContext.HostPages.CreateWithBacking(ref handle2, HostPageKind.PageCache);
        Assert.True(page2.BindOwnerRoot(owner2));
        Assert.True(page2.HasOwnerRoot);
        Assert.Equal(slotIndex1, page2.SlotIndexForDebug);
        Assert.NotEqual(generation1, page2.HandleGenerationForDebug);
        Assert.Equal(HostPageOwnerKind.AddressSpace, page2.OwnerRootKindForDebug);
        Assert.Same(mapping2, page2.OwnerAddressSpaceForDebug);
        Assert.Equal(2u, page2.OwnerPageIndexForDebug);
        Assert.Equal(TbCohApplyKind.FastNoWriters, runtime.MemoryContext.HostPages.ApplyTbCohPolicyIfChanged(ptr2).Kind);

        Assert.False(page1.BindOwnerRoot(new HostPageOwnerBinding
        {
            OwnerKind = HostPageOwnerKind.AnonVma,
            AnonVmaRoot = anonRoot1.Root,
            PageIndex = 99
        }));

        Assert.False(page1.HasOwnerRoot);
        Assert.True(page2.HasOwnerRoot);
        Assert.Same(mapping2, page2.OwnerAddressSpaceForDebug);
        Assert.Equal(2u, page2.OwnerPageIndexForDebug);

        Assert.True(page2.UnbindOwnerRoot(owner2));
        mapping2.Release();
        anonRoot1.Release();
    }

    private static List<RmapHit> ResolveHits(HostPageManager hostPages, IntPtr ptr)
    {
        var hits = new List<RmapHit>();
        VmRmap.ResolveHostPageHolders(hostPages, ptr, hits);
        return hits;
    }

    private static void AssertHitsMatch(IReadOnlyCollection<RmapHit> hits, VMAManager mm, IReadOnlyCollection<VmArea> expectedVmas)
    {
        Assert.Equal(expectedVmas.Count, hits.Count);
        foreach (var expectedVma in expectedVmas)
        {
            Assert.Contains(hits, hit => ReferenceEquals(hit.Mm, mm) &&
                                         ReferenceEquals(hit.Vma, expectedVma) &&
                                         hit.OwnerKind == HostPageOwnerKind.AddressSpace);
        }
    }

    private static (uint[] Addresses, VmArea[] Vmas, IntPtr HostPagePtr) MapSharedAliases(TmpfsFileFixture fixture,
        Engine engine, VMAManager mm, int count, List<LinuxFile> files)
    {
        var addresses = new uint[count];
        var vmas = new VmArea[count];

        for (var i = 0; i < count; i++)
        {
            var addr = 0x56000000u + (uint)(i * LinuxConstants.PageSize * 2);
            var file = fixture.Open();
            files.Add(file);
            mm.Mmap(addr, LinuxConstants.PageSize, Protection.Read | Protection.Write,
                MapFlags.Shared | MapFlags.Fixed, file, 0, $"MAP_SHARED_ALIAS_{i}", engine);

            Assert.True(mm.HandleFault(addr, false, engine));

            addresses[i] = addr;
            vmas[i] = Assert.IsType<VmArea>(mm.FindVmArea(addr));
        }

        var pageIndex = vmas[0].GetPageIndex(addresses[0]);
        var hostPagePtr = vmas[0].VmMapping!.PeekPage(pageIndex);
        Assert.NotEqual(IntPtr.Zero, hostPagePtr);
        return (addresses, vmas, hostPagePtr);
    }

    private sealed class TmpfsFileFixture : IDisposable
    {
        private readonly SuperBlock _superBlock;
        private readonly Dentry _root;

        public TmpfsFileFixture(MemoryRuntimeContext memoryContext, byte[] contents)
        {
            var fsType = new FileSystemType { Name = "tmpfs", Factory = static _ => new Tmpfs() };
            _superBlock = fsType.CreateAnonymousFileSystem(memoryContext).ReadSuper(fsType, 0, "tmp", null);
            _root = _superBlock.Root;
            Dentry = new Dentry(FsName.FromString("data.bin"), null, _root, _superBlock);
            _root.Inode!.Create(Dentry, 0x1B6, 0, 0);

            var file = Open();
            try
            {
                Assert.Equal(contents.Length, Dentry.Inode!.WriteFromHost(null, file, contents, 0));
            }
            finally
            {
                file.Close();
            }
        }

        public Dentry Dentry { get; }

        public LinuxFile Open()
        {
            return new LinuxFile(Dentry, FileFlags.O_RDWR, null!);
        }

        public void Dispose()
        {
        }
    }
}
