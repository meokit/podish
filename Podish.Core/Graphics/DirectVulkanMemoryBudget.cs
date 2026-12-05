namespace Podish.Core.Graphics;

// Count and byte reservations are separate from physical per-resource limits.
// All calls are serialized by the owning direct Vulkan device gate. A charge
// is held until its exact native allocation is destroyed; failed creates
// dispose their provisional charge. Quarantined native work retains charges.
internal sealed class DirectVulkanMemoryBudget
{
    internal const ulong DeviceByteCap = 64UL * 1024 * 1024, ContainerByteCap = 256UL * 1024 * 1024;
    internal const uint InternalAllocationCap = 16, ContainerObjectCap = 2080;
    internal enum Kind : byte { Guest, ImportedBacking, OptimalBacking }
    internal enum Result : byte { Success, ByteQuota, ObjectQuota }

    private readonly ulong _deviceByteCap, _containerByteCap;
    private readonly uint _containerObjectCap, _internalAllocationCap;
    internal ulong Bytes { get; private set; }
    internal uint Objects { get; private set; }

    internal DirectVulkanMemoryBudget(ulong deviceByteCap = DeviceByteCap, ulong containerByteCap = ContainerByteCap,
        uint containerObjectCap = ContainerObjectCap, uint internalAllocationCap = InternalAllocationCap)
    {
        _deviceByteCap = deviceByteCap; _containerByteCap = containerByteCap;
        _containerObjectCap = containerObjectCap; _internalAllocationCap = internalAllocationCap;
    }

    internal DeviceAccount CreateDevice(DirectVulkanPhysicalProfile profile) => new(this, profile);

    internal sealed class DeviceAccount
    {
        private readonly DirectVulkanMemoryBudget _owner;
        private readonly DirectVulkanPhysicalProfile _profile;
        private readonly ulong[] _heapBytes = new ulong[16];
        private readonly uint _nativeObjectCap, _internalObjectCap;
        internal ulong Bytes { get; private set; }
        internal uint Objects { get; private set; }
        internal uint GuestObjects { get; private set; }

        internal DeviceAccount(DirectVulkanMemoryBudget owner, DirectVulkanPhysicalProfile profile)
        {
            _owner = owner; _profile = profile;
            _internalObjectCap = Math.Min(owner._internalAllocationCap, profile.NativeAllocationCount - profile.AllocationCount);
            _nativeObjectCap = profile.AllocationCount + _internalObjectCap;
        }

        internal Result TryReserve(uint type, ulong size, Kind kind, out Charge charge)
        {
            charge = null!;
            // Per-resource maximum is checked separately by the native
            // operation's profile; budget only measures live allocations.
            if (size == 0 || type >= _profile.MemoryTypes.Length) return Result.ByteQuota;
            var memoryType = _profile.MemoryTypes[(int)type];
            int heap = (int)memoryType.HeapIndex;
            if (Objects >= _nativeObjectCap || _owner.Objects >= _owner._containerObjectCap ||
                kind == Kind.Guest && GuestObjects >= _profile.AllocationCount ||
                kind != Kind.Guest && Objects - GuestObjects >= _internalObjectCap)
                return Result.ObjectQuota;
            if (Bytes > _owner._deviceByteCap || size > _owner._deviceByteCap - Bytes ||
                _owner.Bytes > _owner._containerByteCap || size > _owner._containerByteCap - _owner.Bytes ||
                _heapBytes[heap] > memoryType.HeapSize || size > memoryType.HeapSize - _heapBytes[heap])
                return Result.ByteQuota;

            charge = new Charge(this, heap, size, kind);
            Bytes += size; Objects++; _heapBytes[heap] += size;
            _owner.Bytes += size; _owner.Objects++;
            if (kind == Kind.Guest) GuestObjects++;
            return Result.Success;
        }

        private void Release(int heap, ulong bytes, Kind kind)
        {
            Bytes -= bytes; Objects--; _heapBytes[heap] -= bytes;
            _owner.Bytes -= bytes; _owner.Objects--;
            if (kind == Kind.Guest) GuestObjects--;
        }

        internal sealed class Charge : IDisposable
        {
            private DeviceAccount? _account;
            private readonly int _heap;
            private readonly ulong _bytes;
            private readonly Kind _kind;

            internal Charge(DeviceAccount account, int heap, ulong bytes, Kind kind)
            { _account = account; _heap = heap; _bytes = bytes; _kind = kind; }

            public void Dispose()
            {
                var account = _account;
                if (account == null) return;
                _account = null;
                account.Release(_heap, _bytes, _kind);
            }
        }
    }
}
