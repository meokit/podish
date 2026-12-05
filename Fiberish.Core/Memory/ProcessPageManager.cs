using Fiberish.Native;

namespace Fiberish.Memory;

public enum MappedPageOwnerKind
{
    AddressSpace,
    AnonVma
}

internal readonly struct MappedPageBinding
{
    // Retain the original owner even when VMA metadata is split or remapped.
    // The host-page generation handle is the lifetime identity of the installed
    // page. Ptr is the installed translation, not a lookup of a new owner slot.
    private readonly object? _owner;
    public IntPtr Ptr { get; }
    public HostPageRef HostPage { get; }
    public uint PageIndex { get; }
    // The creation path guarantees a retained resident record during insert.
    // It does not imply that the owner slot remains resident forever.
    internal bool HasResidentBacking { get; }

    public MappedPageOwnerKind OwnerKind => _owner is AnonVma
        ? MappedPageOwnerKind.AnonVma : MappedPageOwnerKind.AddressSpace;
    public AddressSpace? Mapping => _owner as AddressSpace;
    public AnonVma? AnonVma => _owner as AnonVma;

    // Used only for backing diagnostics. The resident slot, not this per-PTE
    // record, owns the file identity and release metadata.
    public FilePageIdentity FileIdentity =>
        Mapping?.PeekVmPage(PageIndex) is { } page && page.HostPage.SameSlot(HostPage)
            ? page.FileIdentity : default;

    private MappedPageBinding(object? owner, uint pageIndex, IntPtr ptr, HostPageRef hostPage, bool hasResidentBacking)
    {
        _owner = owner;
        PageIndex = pageIndex;
        Ptr = ptr;
        HostPage = hostPage;
        HasResidentBacking = hasResidentBacking;
    }

    internal static MappedPageBinding FromAddressSpacePage(AddressSpace mapping, uint pageIndex, ResidentPageRecord pageRecord)
        => new(mapping, pageIndex, pageRecord.Ptr, pageRecord.HostPage, true);

    internal static MappedPageBinding FromAnonVmaPage(AnonVma anonVma, uint pageIndex, ResidentPageRecord pageRecord)
        => new(anonVma, pageIndex, pageRecord.Ptr, pageRecord.HostPage, true);

    // The mremap fallback retains the existing backing identity when the target
    // has no materialized resident record. Never re-resolve it by its raw address.
    internal MappedPageBinding RebindAddressSpace(AddressSpace? mapping, uint pageIndex)
    {
        if (OwnerKind != MappedPageOwnerKind.AddressSpace)
            throw new InvalidOperationException("Cannot rebind an anonymous owner as a shared mapping.");
        return new(mapping, pageIndex, Ptr, HostPage, false);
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
        binding.Ptr != IntPtr.Zero && binding.HostPage.Ptr == binding.Ptr && _pages.TryAdd(pageAddr, binding);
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
        if (_pages.TryGetValue(pageAddr, out var existing))
            return existing.Ptr == binding.Ptr && existing.HostPage.SameSlot(binding.HostPage);

        var boundHostPage = binding.HostPage;
        if (boundHostPage.Ptr != binding.Ptr) return false;
#if FIBER_AARCH64_SMP
        // Normal constructors originate in a retained resident slot. A
        // detached mremap fallback is pinned but does not have a target
        // resident record, so acquire its mapping reference under the gate.
        if (!boundHostPage.TryAddMappingReference(backingRetained: binding.HasResidentBacking)) return false;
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
        var hostPage = binding.HostPage;

#if FIBER_AARCH64_SMP
        hostPage.ReleaseMappingReference();
#else
        if (hostPage.MapCount > 0) hostPage.MapCount--;
#endif

        if (!preserveOwnerBinding &&
            binding.OwnerKind == MappedPageOwnerKind.AnonVma &&
            binding.AnonVma is { } anonVma &&
            hostPage is { MapCount: <= 0, PinCount: <= 0, OwnerResidentCount: <= 1 })
            anonVma.RemovePageIfMatches(binding.PageIndex, hostPage);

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
