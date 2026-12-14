using Fiberish.Core;

namespace Fiberish.Memory;

public readonly record struct MemoryPressureResult(long ReclaimedBytes, int UnmappedPages)
{
    public bool MadeProgress => ReclaimedBytes > 0 || UnmappedPages > 0;
}

public sealed class MemoryPressureCoordinator
{
    private readonly AddressSpacePolicy _addressSpacePolicy;

    public MemoryPressureCoordinator(AddressSpacePolicy addressSpacePolicy)
    {
        ArgumentNullException.ThrowIfNull(addressSpacePolicy);
        _addressSpacePolicy = addressSpacePolicy;
    }

    public long TryReclaimForAllocation(long targetBytes, AllocationClass allocationClass,
        AllocationSource allocationSource)
    {
        _ = allocationSource;
#if FIBER_NATIVE_KERNEL
        if (NativePressure.fk_pressure_allocation(targetBytes, (int)allocationClass) == 0) return 0;
#else
        if (targetBytes <= 0) return 0;
        if (allocationClass == AllocationClass.Readahead) return 0;
#endif
        return _addressSpacePolicy.TryReclaimBytes(targetBytes);
    }

    public MemoryPressureResult TryRelieveFault(VMAManager addressSpace, Engine engine, long targetBytes,
        int targetMappedPages)
    {
#if FIBER_NATIVE_KERNEL
        var action = NativePressure.fk_pressure_fault(targetBytes, targetMappedPages);
        if (action == 0) return default;
        var unmappedPages = (action & 1) != 0
#else
        if (targetBytes <= 0 && targetMappedPages <= 0) return default;
        var unmappedPages = targetMappedPages > 0
#endif
            ? addressSpace.DropMappedCleanRecoverablePagesForPressure(engine, targetMappedPages)
            : 0;
#if FIBER_NATIVE_KERNEL
        var reclaimedBytes = (action & 2) != 0 ? _addressSpacePolicy.TryReclaimBytes(targetBytes) : 0;
#else
        var reclaimedBytes = targetBytes > 0 ? _addressSpacePolicy.TryReclaimBytes(targetBytes) : 0;
#endif
        return new MemoryPressureResult(reclaimedBytes, unmappedPages);
    }
}
