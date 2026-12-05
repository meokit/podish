using System.Runtime.CompilerServices;
using Fiberish.Memory;
using Fiberish.Native;
using Xunit;

namespace Fiberish.Tests.Memory;

public class CompactPageBindingTests
{
    [Fact]
    public void BindingAndResidentSlotFitCompactLayout()
    {
        // Keep a conservative budget on other architectures; the important
        // contract is that no per-binding owner-record or FilePageIdentity copy
        // is silently reintroduced.
        Assert.True(Unsafe.SizeOf<MappedPageBinding>() <= 40,
            $"Binding size: {Unsafe.SizeOf<MappedPageBinding>()}");
        Assert.True(Unsafe.SizeOf<ResidentPageRecord>() <= 40,
            $"Resident slot size: {Unsafe.SizeOf<ResidentPageRecord>()}");
        if (IntPtr.Size == 8)
        {
            Assert.Equal(40, Unsafe.SizeOf<MappedPageBinding>());
            Assert.Equal(40, Unsafe.SizeOf<ResidentPageRecord>());
        }
    }

    [Fact]
    public void ReleaseOnlyRemovesTheStillMatchingOwnerSlot()
    {
        using var context = new MemoryRuntimeContext();
        var anon = new AnonVma(context);
        var bindings = new ProcessPageManager(context);
        const uint index = 5;
        const ulong page = 0x10000;
        var initialHandle = context.BackingPagePool.AllocAnonPage(AllocationClass.Anonymous);
        BackingPageHandle replacementHandle = default;
        try
        {
            anon.SetPage(index, ref initialHandle);
            var initial = anon.PeekVmPage(index)!.Value;
            Assert.True(bindings.AddBinding(page, MappedPageBinding.FromAnonVmaPage(anon, index, initial), out var added));
            Assert.True(added);
            Assert.Equal(1, initial.HostPage.MapCount);

            // The installed mapping keeps its old backing alive, while its
            // original owner now has a different resident page at this index.
            replacementHandle = context.BackingPagePool.AllocAnonPage(AllocationClass.Anonymous);
            anon.SetPage(index, ref replacementHandle);
            var replacement = anon.PeekVmPage(index)!.Value;
            Assert.NotEqual(initial.Ptr, replacement.Ptr);
            Assert.Equal(1, initial.HostPage.MapCount);
            Assert.Equal(0, initial.HostPage.OwnerResidentCount);
            Assert.Equal(1, replacement.HostPage.OwnerResidentCount);

            bindings.Release(page);
            Assert.False(context.HostPages.TryLookup(initial.Ptr, out _));
            Assert.Equal(0, bindings.Count);
            Assert.Equal(1, anon.PageCount);
            Assert.True(replacement.HostPage.SameSlot(anon.PeekVmPage(index)!.Value.HostPage));
            Assert.Equal(1, replacement.HostPage.OwnerResidentCount);
        }
        finally
        {
            bindings.Release(page);
            anon.Release();
            BackingPageHandle.Release(ref replacementHandle);
            BackingPageHandle.Release(ref initialHandle);
        }
    }

    [Fact]
    public void StaleBackingGenerationCannotRemoveReusedOwnerSlot()
    {
        using var context = new MemoryRuntimeContext();
        var anon = new AnonVma(context);
        const uint index = 5;
        var initialHandle = context.BackingPagePool.AllocAnonPage(AllocationClass.Anonymous);
        BackingPageHandle replacementHandle = default;
        try
        {
            anon.SetPage(index, ref initialHandle);
            var stale = anon.PeekVmPage(index)!.Value.HostPage;
            Assert.True(anon.RemovePageIfMatches(index, stale));
            Assert.Equal(0, anon.PageCount);

            replacementHandle = context.BackingPagePool.AllocAnonPage(AllocationClass.Anonymous);
            anon.SetPage(index, ref replacementHandle);
            var current = anon.PeekVmPage(index)!.Value.HostPage;
            Assert.Equal(stale.Slot, current.Slot);
            Assert.NotEqual(stale.Generation, current.Generation);
            Assert.False(anon.RemovePageIfMatches(index, stale));
            Assert.True(current.SameSlot(anon.PeekVmPage(index)!.Value.HostPage));
            Assert.Equal(1, current.OwnerResidentCount);
        }
        finally
        {
            anon.Release();
            BackingPageHandle.Release(ref replacementHandle);
            BackingPageHandle.Release(ref initialHandle);
        }
    }

    [Fact]
    public void DetachedRemapRetainsBackingGenerationAcrossSourceRelease()
    {
        using var context = new MemoryRuntimeContext();
        var source = new AddressSpace(context, AddressSpaceKind.Shmem);
        var target = new AddressSpace(context, AddressSpaceKind.Shmem);
        var bindings = new ProcessPageManager(context);
        const uint index = 1;
        const ulong sourceAddr = 0x10000, targetAddr = 0x20000;
        var pinned = false;
        HostPageRef backing = default;
        try
        {
            Assert.False(bindings.AddBinding(sourceAddr, default, out _));
            source.GetOrCreatePage(index, null, out _);
            var original = source.PeekVmPage(index)!.Value;
            backing = original.HostPage;
            var binding = MappedPageBinding.FromAddressSpacePage(source, index, original);
            Assert.True(bindings.AddBinding(sourceAddr, binding, out var added));
            Assert.True(added);

            // A detached record can survive its backing owner's resident slot.
            // Transfer the physical lifetime to a pin before dropping the only
            // installed mapping, as MigrateVmaPages does for its fallback.
            Assert.Equal(1, source.RemovePagesInRange(index, index + 1));
            Assert.Equal(0, backing.OwnerResidentCount);
            Assert.True(backing.TryPin());
            pinned = true;
            bindings.Release(sourceAddr, preserveOwnerBinding: true);
            Assert.Equal(0, backing.MapCount);
            Assert.True(context.HostPages.TryLookup(original.Ptr, out var retained));
            Assert.True(retained.SameSlot(backing));

            var rebound = binding.RebindAddressSpace(target, index + 1);
            Assert.False(rebound.HasResidentBacking);
            Assert.Same(target, rebound.Mapping);
            Assert.Equal(index + 1, rebound.PageIndex);
            Assert.True(rebound.HostPage.SameSlot(backing));
            Assert.True(bindings.AddBinding(targetAddr, rebound, out added));
            Assert.True(added);
            backing.Unpin();
            pinned = false;
            Assert.Equal(1, backing.MapCount);
            Assert.True(context.HostPages.TryLookup(original.Ptr, out retained));
            bindings.Release(targetAddr);
            Assert.False(context.HostPages.TryLookup(original.Ptr, out _));

            // No stale handle or bare pointer may be inserted as a new mapping.
            Assert.False(bindings.AddBinding(targetAddr, rebound, out _));
            Assert.Equal(0, bindings.Count);
        }
        finally
        {
            bindings.Release(sourceAddr);
            bindings.Release(targetAddr);
            if (pinned) backing.Unpin();
            source.Release();
            target.Release();
        }
    }

}
