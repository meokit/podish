using Fiberish.Native;

namespace Fiberish.Memory;

public enum MappedPageOwnerKind
{
    AddressSpace,
    AnonVma
}

internal readonly struct MappedPageBinding
{
    public required IntPtr Ptr { get; init; }
    public required MappedPageOwnerKind OwnerKind { get; init; }
    public AddressSpace? Mapping { get; init; }
    public AnonVma? AnonVma { get; init; }
    public ResidentPageRecord? Page { get; init; }
    public uint PageIndex { get; init; }
    public FilePageIdentity FileIdentity { get; init; }

    internal static MappedPageBinding FromAddressSpacePage(AddressSpace mapping, uint pageIndex, ResidentPageRecord pageRecord)
    {
        return new MappedPageBinding
        {
            Ptr = pageRecord.Ptr,
            OwnerKind = MappedPageOwnerKind.AddressSpace,
            Mapping = mapping,
            Page = pageRecord,
            PageIndex = pageIndex,
            FileIdentity = pageRecord.FileIdentity
        };
    }

    internal static MappedPageBinding FromAnonVmaPage(AnonVma anonVma, uint pageIndex, ResidentPageRecord pageRecord)
    {
        return new MappedPageBinding
        {
            Ptr = pageRecord.Ptr,
            OwnerKind = MappedPageOwnerKind.AnonVma,
            AnonVma = anonVma,
            Page = pageRecord,
            PageIndex = pageIndex,
            FileIdentity = pageRecord.FileIdentity
        };
    }
}

public sealed class ProcessPageManager
{
    private readonly MemoryRuntimeContext _memoryContext;
    private readonly Dictionary<ulong, MappedPageBinding> _pages = [];

    public ProcessPageManager(MemoryRuntimeContext memoryContext)
    {
        ArgumentNullException.ThrowIfNull(memoryContext);
        _memoryContext = memoryContext;
    }

    public int Count => _pages.Count;

    internal void EnsureCapacity(int count) => _pages.EnsureCapacity(count);

#if FIBER_AARCH64_SMP
    internal void EnsureCapacityForFreshBinding() => _pages.EnsureCapacity(checked(_pages.Count + 1));

    // On success the binding owns the caller's existing mapping reference.
    internal bool TryAddBindingWithMappingReference(ulong pageAddr, MappedPageBinding binding) =>
        _pages.TryAdd(pageAddr, binding);
#endif

    public bool TryGet(ulong pageAddr, out IntPtr ptr)
    {
        if (_pages.TryGetValue(pageAddr, out var page))
        {
            ptr = page.Ptr;
            return true;
        }

        ptr = IntPtr.Zero;
        return false;
    }

    internal bool TryGetBinding(ulong pageAddr, out MappedPageBinding? binding)
    {
        if (_pages.TryGetValue(pageAddr, out var existing))
        {
            binding = existing;
            return true;
        }

        binding = null;
        return false;
    }

    internal bool AddBinding(ulong pageAddr, MappedPageBinding binding, out bool addedRef)
    {
        addedRef = false;
        if (binding.Ptr == IntPtr.Zero) return false;
        if (_pages.TryGetValue(pageAddr, out var existing)) return existing.Ptr == binding.Ptr;

        var boundHostPage = binding.Page?.HostPage ?? _memoryContext.HostPages.GetRequired(binding.Ptr);
#if FIBER_AARCH64_SMP
        // A non-null record is retained by its owner or an existing mapping.
        if (!boundHostPage.TryAddMappingReference(backingRetained: binding.Page != null)) return false;
        try
        {
            _pages[pageAddr] = binding;
        }
        catch
        {
            boundHostPage.ReleaseMappingReference();
            throw;
        }
#else
        boundHostPage.MapCount++;
        _pages[pageAddr] = binding;
#endif
        addedRef = true;
        return true;
    }

    public void Release(ulong pageAddr, bool preserveOwnerBinding = false)
    {
        if (!_pages.Remove(pageAddr, out var binding)) return;
        var hostPage = binding.Page?.HostPage ?? _memoryContext.HostPages.GetRequired(binding.Ptr);

#if FIBER_AARCH64_SMP
        hostPage.ReleaseMappingReference();
#else
        if (hostPage.MapCount > 0) hostPage.MapCount--;
#endif

        if (!preserveOwnerBinding &&
            binding.OwnerKind == MappedPageOwnerKind.AnonVma &&
            binding.AnonVma is { } anonVma &&
            binding.Page is { } anonPage &&
            anonPage.HostPage is { MapCount: <= 0, PinCount: <= 0, OwnerResidentCount: <= 1 })
            anonVma.RemovePageIfMatches(binding.PageIndex, anonPage);

        _memoryContext.HostPages.TryRemoveIfUnused(hostPage);
    }

    public void ReleaseRange(ulong addr, ulong length, bool preserveOwnerBinding = false)
    {
        if (length == 0 || _pages.Count == 0) return;
        var start = addr & LinuxConstants.PageMask64;
        var end = (addr + length + LinuxConstants.PageOffsetMask) & LinuxConstants.PageMask64;
        if ((end - start) / LinuxConstants.PageSize <= (ulong)_pages.Count)
        {
            for (var page = start; page < end; page += LinuxConstants.PageSize)
                Release(page, preserveOwnerBinding);
            return;
        }

        var pages = new List<ulong>();
        foreach (var page in _pages.Keys)
            if (page >= start && page < end)
                pages.Add(page);
        foreach (var page in pages)
            Release(page, preserveOwnerBinding);
    }

    internal void VisitMappedPages(ulong start, ulong end, Action<ulong, MappedPageBinding> visitor)
    {
        if (start >= end || _pages.Count == 0) return;
        if ((end - start) / LinuxConstants.PageSize < (ulong)_pages.Count)
        {
            for (var page = start; page < end; page += LinuxConstants.PageSize)
                if (_pages.TryGetValue(page, out var binding))
                    visitor(page, binding);
            return;
        }

        foreach (var (page, binding) in _pages)
            if (page >= start && page < end)
                visitor(page, binding);
    }

    public ulong[] SnapshotMappedPages()
    {
        if (_pages.Count == 0) return Array.Empty<ulong>();
        return _pages.Keys.ToArray();
    }

    public int CountInRange(ulong start, ulong end)
    {
        if (_pages.Count == 0 || start >= end) return 0;
        var count = 0;
        foreach (var pageAddr in _pages.Keys)
        {
            if (pageAddr >= start && pageAddr < end)
                count++;
        }
        return count;
    }
}
