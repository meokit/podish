using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Fiberish.Memory;

internal enum HostPageKind
{
    PageCache,
    Anon,
    Zero
}

internal enum HostPageOwnerKind
{
    AddressSpace,
    AnonVma
}

internal enum OwnerRootTransferResult
{
    Transferred,
    NeedsCowCopy,
    Invalid
}

internal readonly record struct HostPageOwnerBinding
{
    public required HostPageOwnerKind OwnerKind { get; init; }
    public AddressSpace? Mapping { get; init; }
    public AnonVma? AnonVmaRoot { get; init; }
    public required uint PageIndex { get; init; }

    public void Validate(HostPageKind pageKind)
    {
        switch (pageKind)
        {
            case HostPageKind.PageCache:
                if (OwnerKind != HostPageOwnerKind.AddressSpace || Mapping == null || AnonVmaRoot != null)
                    throw new InvalidOperationException("Page-cache host pages must bind to an AddressSpace root.");
                break;
            case HostPageKind.Anon:
                if (OwnerKind != HostPageOwnerKind.AnonVma || AnonVmaRoot == null || Mapping != null)
                    throw new InvalidOperationException("Anonymous host pages must bind to an anon-vma root.");
                break;
            case HostPageKind.Zero:
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(pageKind), pageKind, null);
        }
    }

    public bool Matches(in HostPageOwnerBinding other)
    {
        return OwnerKind == other.OwnerKind &&
               ReferenceEquals(Mapping, other.Mapping) &&
               ReferenceEquals(AnonVmaRoot, other.AnonVmaRoot) &&
               PageIndex == other.PageIndex;
    }
}

internal sealed class RmapAttachment
{
    public required VMAManager Mm { get; init; }
    public required VmArea Vma { get; init; }
    public required uint StartPageIndex { get; init; }
    public required uint EndPageIndexExclusive { get; init; }

    public bool Covers(uint pageIndex)
    {
        return pageIndex >= StartPageIndex && pageIndex < EndPageIndexExclusive;
    }
}

internal enum TbCohWriterPolicyKind
{
    Uninitialized = 0,
    NoWriters,
    AllowAllWriters,
    ProtectAllWriters,
    ProtectAllExceptSingleExecIdentity
}

internal readonly record struct TbCohWriterPolicy(TbCohWriterPolicyKind Kind, nuint ExecIdentity = 0);

internal enum TbCohApplyKind
{
    FastNoWriters,
    FastSamePolicy,
    SlowScan
}

internal readonly record struct TbCohApplyResult(TbCohApplyKind Kind, int VisitedWriterPages);

internal struct HostPageTbCohSummary
{
    public int WriterRefCount;
    public int ExecIdentityCount;
    public nuint SingleExecIdentity;
    public Dictionary<nuint, int>? ExecIdentityRefCounts;
    public TbCohWriterPolicy AppliedPolicy;
    public bool AppliedPolicyValid;

    public readonly TbCohExecSummary GetExecSummary()
    {
        return new TbCohExecSummary(ExecIdentityCount != 0, ExecIdentityCount > 1, SingleExecIdentity);
    }

    public readonly TbCohWriterPolicy GetDesiredPolicy()
    {
        if (WriterRefCount == 0)
            return new TbCohWriterPolicy(TbCohWriterPolicyKind.NoWriters);

        if (ExecIdentityCount == 0)
            return new TbCohWriterPolicy(TbCohWriterPolicyKind.AllowAllWriters);

        if (ExecIdentityCount == 1)
            return new TbCohWriterPolicy(TbCohWriterPolicyKind.ProtectAllExceptSingleExecIdentity, SingleExecIdentity);

        return new TbCohWriterPolicy(TbCohWriterPolicyKind.ProtectAllWriters);
    }
}

internal sealed class TbCohWorkSet
{
    private readonly HashSet<IntPtr> _hostPages = [];

    public int Count => _hostPages.Count;

    public void Add(IntPtr hostPagePtr)
    {
        if (hostPagePtr == IntPtr.Zero)
            return;

        _hostPages.Add(hostPagePtr);
    }

    public void AddIfChanged(IntPtr hostPagePtr, bool changed)
    {
        if (!changed)
            return;

        Add(hostPagePtr);
    }

    public void Visit(Action<IntPtr> visitor)
    {
        ArgumentNullException.ThrowIfNull(visitor);
        foreach (var hostPagePtr in _hostPages)
            visitor(hostPagePtr);
    }
}

internal readonly record struct HostPageRmapKey(
    VMAManager Mm,
    VmArea Vma,
    HostPageOwnerKind OwnerKind,
    uint PageIndex)
{
    public bool Equals(HostPageRmapKey other)
    {
        return ReferenceEquals(Mm, other.Mm) &&
               ReferenceEquals(Vma, other.Vma) &&
               OwnerKind == other.OwnerKind &&
               PageIndex == other.PageIndex;
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(RuntimeHelpers.GetHashCode(Mm));
        hash.Add(RuntimeHelpers.GetHashCode(Vma));
        hash.Add((int)OwnerKind);
        hash.Add(PageIndex);
        return hash.ToHashCode();
    }
}

internal struct HostPageRmapRef
{
    public required VMAManager Mm { get; init; }
    public required VmArea Vma { get; init; }
    public required HostPageOwnerKind OwnerKind { get; init; }
    public required uint PageIndex { get; init; }
    public required ulong GuestPageStart { get; set; }

    public readonly HostPageRmapKey GetKey()
    {
        return new HostPageRmapKey(Mm, Vma, OwnerKind, PageIndex);
    }
}

internal sealed class OwnerRmapTracker
{
    private readonly record struct OwnerRmapPageBucketKey(uint PageIndex, IntPtr HostPagePtr);

    // Owner kind and page index are common to an owner's page bucket. HostPageRef
    // validates the owner's binding (kind/index) before forwarding a mutation
    // here. The index only needs the varying (address-space, VMA) identity;
    // keep the full entry snapshot and the existing visitor ABI.
    private readonly record struct AliasIndexKey(VMAManager Mm, VmArea Vma)
    {
        public bool Equals(AliasIndexKey other) => ReferenceEquals(Mm, other.Mm) && ReferenceEquals(Vma, other.Vma);

        public override int GetHashCode() => HashCode.Combine(RuntimeHelpers.GetHashCode(Mm),
            RuntimeHelpers.GetHashCode(Vma));
    }

#if FIBER_NATIVE_KERNEL
    // IDs are never reused while their managed identities are alive; bucket
    // entries retain the VM/VMA objects for the lifetime of each native key.
    private sealed class NativeAliasBindings
    {
        private sealed class Identity(ulong value) { internal readonly ulong Value = value; }
        private static readonly ConditionalWeakTable<object, Identity> Identities = new();
        private static long _nextIdentity;
        private readonly NativeAliasIndex _index = new();
        internal NativeAliasBindings(int capacity) { }
        internal static ulong Id(object value) => Identities.GetValue(value,
            static _ => new Identity(unchecked((ulong)Interlocked.Increment(ref _nextIdentity)))).Value;
        internal void Add(AliasIndexKey key, int value)
        {
            if (!_index.Put(Id(key.Mm), Id(key.Vma), value, false))
                throw new ArgumentException("Duplicate reverse-map alias.");
        }
        internal bool TryGetValue(AliasIndexKey key, out int value) => _index.Get(Id(key.Mm), Id(key.Vma), out value);
        internal bool Remove(AliasIndexKey key, out int value) => _index.Remove(Id(key.Mm), Id(key.Vma), out value);
        internal bool Remove(AliasIndexKey key) => Remove(key, out _);
        internal int this[AliasIndexKey key] { set => _index.Put(Id(key.Mm), Id(key.Vma), value, true); }
    }
#endif

    private struct OwnerRmapPageBucket
    {
        private const int SmallEntryThreshold = 4;
        private int _count;
        private HostPageRmapRef _singleEntry;
        private HostPageRmapRef[]? _entries;
#if FIBER_NATIVE_KERNEL
        private NativeAliasBindings? _entryIndices;
        private NativeSmallAliasIndex _smallIndex;
#else
        private Dictionary<AliasIndexKey, int>? _entryIndices;
#endif

        public bool IsEmpty => _count == 0;

        public void AddOrUpdate(HostPageRmapRef entry, out HostPageRmapRef previous, out bool existed)
        {
            var key = entry.GetKey();
            System.Diagnostics.Debug.Assert(_count == 0 ||
                (_count == 1 ? _singleEntry.OwnerKind == entry.OwnerKind && _singleEntry.PageIndex == entry.PageIndex
                    : MatchesBucket(key)));
            if (_count == 0)
            {
                _singleEntry = entry;
                _count = 1;
#if FIBER_NATIVE_KERNEL
                RebuildSmallIndex();
#endif
                previous = default;
                existed = false;
                return;
            }

            if (_count == 1)
            {
                if (MatchesSingle(key))
                {
                    previous = _singleEntry;
                    _singleEntry = entry;
                    existed = true;
                    return;
                }

                EnsureEntryCapacity(2);
                _entries![0] = _singleEntry;
                _entries[1] = entry;
                _singleEntry = default;
                _count = 2;
#if FIBER_NATIVE_KERNEL
                RebuildSmallIndex();
#endif
                previous = default;
                existed = false;
                return;
            }

            if (TryGetIndex(key, out var existingIndex))
            {
                previous = _entries![existingIndex];
                _entries[existingIndex] = entry;
                existed = true;
                return;
            }

            var insertIndex = _count;
            EnsureEntryCapacity(insertIndex + 1);
            _entries![insertIndex] = entry;
            _count = insertIndex + 1;
#if FIBER_NATIVE_KERNEL
            if (_count <= SmallEntryThreshold) RebuildSmallIndex();
#endif
            previous = default;
            existed = false;

            if (_entryIndices != null)
            {
                _entryIndices.Add(new AliasIndexKey(key.Mm, key.Vma), insertIndex);
                return;
            }

            if (_count > SmallEntryThreshold)
                PromoteToIndexed();
        }

        public bool TryRemove(HostPageRmapKey key, out HostPageRmapRef removed)
        {
            if (_count == 0)
            {
                removed = default;
                return false;
            }

            if (_count == 1)
            {
                if (!MatchesSingle(key))
                {
                    removed = default;
                    return false;
                }

                removed = _singleEntry;
                Clear();
                return true;
            }

            int index;
            if (_entryIndices != null)
            {
                if (!MatchesBucket(key) || !_entryIndices.Remove(new AliasIndexKey(key.Mm, key.Vma), out index))
                {
                    removed = default;
                    return false;
                }
            }
            else if (!TryGetIndexLinear(key, out index))
            {
                removed = default;
                return false;
            }

            removed = _entries![index];
            RemoveAt(index);
            return true;
        }

        public bool Contains(HostPageRmapKey key)
        {
            return TryGetIndex(key, out _);
        }

        public bool TryRebind(HostPageRmapKey oldKey, HostPageRmapRef newEntry, out HostPageRmapRef previous)
        {
            if (_count == 0)
            {
                previous = default;
                return false;
            }

            var newKey = newEntry.GetKey();
            System.Diagnostics.Debug.Assert(oldKey.OwnerKind == newKey.OwnerKind && oldKey.PageIndex == newKey.PageIndex);
            if (_count == 1)
            {
                if (!MatchesSingle(oldKey))
                {
                    previous = default;
                    return false;
                }

                previous = _singleEntry;
                _singleEntry = newEntry;
#if FIBER_NATIVE_KERNEL
                RebuildSmallIndex();
#endif
                return true;
            }

            int index;
            if (_entryIndices != null)
            {
                if (!MatchesBucket(oldKey) || !_entryIndices.TryGetValue(new AliasIndexKey(oldKey.Mm, oldKey.Vma), out index))
                {
                    previous = default;
                    return false;
                }

                if (!oldKey.Equals(newKey))
                {
                    _entryIndices.Remove(new AliasIndexKey(oldKey.Mm, oldKey.Vma));
                    _entryIndices[new AliasIndexKey(newKey.Mm, newKey.Vma)] = index;
                }
            }
            else if (!TryGetIndexLinear(oldKey, out index))
            {
                previous = default;
                return false;
            }

            previous = _entries![index];
            _entries[index] = newEntry;
#if FIBER_NATIVE_KERNEL
            if (_entryIndices == null) RebuildSmallIndex();
#endif
            return true;
        }

        public void CollectHits(HostPageRef hostPageRef, List<RmapHit> output)
        {
            if (_count == 0)
                return;

            if (_count == 1)
            {
                output.Add(new RmapHit(hostPageRef, _singleEntry.Mm, _singleEntry.Vma, _singleEntry.OwnerKind,
                    _singleEntry.PageIndex, _singleEntry.GuestPageStart));
                return;
            }

            var entries = _entries!;
            for (var i = 0; i < _count; i++)
            {
                var entry = entries[i];
                output.Add(new RmapHit(hostPageRef, entry.Mm, entry.Vma, entry.OwnerKind, entry.PageIndex,
                    entry.GuestPageStart));
            }
        }

        public bool Visit<TState>(HostPageRef hostPageRef, ref TState state, HostPageRmapVisitor<TState> visitor)
        {
            if (_count == 0)
                return false;

            if (_count == 1)
            {
                visitor(hostPageRef, _singleEntry, ref state);
                return true;
            }

            var entries = _entries!;
            for (var i = 0; i < _count; i++)
                visitor(hostPageRef, entries[i], ref state);
            return true;
        }

        private bool TryGetIndex(HostPageRmapKey key, out int index)
        {
            if (_count == 0)
            {
                index = -1;
                return false;
            }

            if (_count == 1)
            {
                if (MatchesSingle(key))
                {
                    index = 0;
                    return true;
                }

                index = -1;
                return false;
            }

            if (_entryIndices != null)
            {
                if (!MatchesBucket(key))
                {
                    index = -1;
                    return false;
                }
                return _entryIndices.TryGetValue(new AliasIndexKey(key.Mm, key.Vma), out index);
            }

            return TryGetIndexLinear(key, out index);
        }

        private readonly bool MatchesBucket(HostPageRmapKey key)
        {
            ref readonly var entry = ref _entries![0];
            return key.PageIndex == entry.PageIndex && key.OwnerKind == entry.OwnerKind;
        }

        private bool TryGetIndexLinear(HostPageRmapKey key, out int index)
        {
#if FIBER_NATIVE_KERNEL
            if (!MatchesBucket(key)) { index = -1; return false; }
            index = _smallIndex.Find(NativeAliasBindings.Id(key.Mm), NativeAliasBindings.Id(key.Vma));
            return index >= 0;
#else
            var entries = _entries!;
            for (var i = 0; i < _count; i++)
            {
                if (!entries[i].GetKey().Equals(key))
                    continue;

                index = i;
                return true;
            }

            index = -1;
            return false;
#endif
        }

        private bool MatchesSingle(HostPageRmapKey key)
        {
#if FIBER_NATIVE_KERNEL
            return _singleEntry.OwnerKind == key.OwnerKind && _singleEntry.PageIndex == key.PageIndex &&
                   _smallIndex.Find(NativeAliasBindings.Id(key.Mm), NativeAliasBindings.Id(key.Vma)) == 0;
#else
            return _singleEntry.GetKey().Equals(key);
#endif
        }

#if FIBER_NATIVE_KERNEL
        private void RebuildSmallIndex()
        {
            _smallIndex.Clear();
            for (var i = 0; i < _count; i++)
            {
                var entry = _count == 1 ? _singleEntry : _entries![i];
                _smallIndex.Add(NativeAliasBindings.Id(entry.Mm), NativeAliasBindings.Id(entry.Vma));
            }
        }
#endif

        private void EnsureEntryCapacity(int requiredCount)
        {
            if (_entries == null)
            {
                _entries = new HostPageRmapRef[Math.Max(SmallEntryThreshold, requiredCount)];
                return;
            }

            if (_entries.Length >= requiredCount)
                return;

            Array.Resize(ref _entries, Math.Max(_entries.Length * 2, requiredCount));
        }

        private void PromoteToIndexed()
        {
#if FIBER_NATIVE_KERNEL
            var entryIndices = new NativeAliasBindings(_count);
#else
            var entryIndices = new Dictionary<AliasIndexKey, int>(_count);
#endif
            var entries = _entries!;
            for (var i = 0; i < _count; i++)
                entryIndices.Add(new AliasIndexKey(entries[i].Mm, entries[i].Vma), i);

            _entryIndices = entryIndices;
        }

        private void RemoveAt(int index)
        {
            var entries = _entries!;
            var lastIndex = _count - 1;
            if (index != lastIndex)
            {
                var swapped = entries[lastIndex];
                entries[index] = swapped;
                if (_entryIndices != null)
                    _entryIndices[new AliasIndexKey(swapped.Mm, swapped.Vma)] = index;
            }

            entries[lastIndex] = default;
            _count--;

            if (_count == 1)
            {
                _singleEntry = entries[0];
                entries[0] = default;
                _entries = null;
                _entryIndices = null;
#if FIBER_NATIVE_KERNEL
                RebuildSmallIndex();
#endif
                return;
            }

            if (_count <= SmallEntryThreshold)
            {
                _entryIndices = null;
#if FIBER_NATIVE_KERNEL
                RebuildSmallIndex();
#endif
            }
        }

        private void Clear()
        {
            _count = 0;
            _singleEntry = default;
            _entries = null;
            _entryIndices = null;
#if FIBER_NATIVE_KERNEL
            _smallIndex.Clear();
#endif
        }
    }

    private readonly Dictionary<OwnerRmapPageBucketKey, OwnerRmapPageBucket> _buckets = [];

    private ref OwnerRmapPageBucket GetOrAddPageBucketRef(uint pageIndex, IntPtr hostPagePtr)
    {
        var bucketKey = new OwnerRmapPageBucketKey(pageIndex, hostPagePtr);
        return ref CollectionsMarshal.GetValueRefOrAddDefault(_buckets, bucketKey, out _);
    }

    public void AddOrUpdate(uint pageIndex, IntPtr hostPagePtr, HostPageRmapRef entry, out HostPageRmapRef previous,
        out bool existed)
    {
        System.Diagnostics.Debug.Assert(pageIndex == entry.PageIndex);
        ref var pageBucket = ref GetOrAddPageBucketRef(pageIndex, hostPagePtr);
        pageBucket.AddOrUpdate(entry, out previous, out existed);
    }

    public bool TryRemove(uint pageIndex, IntPtr hostPagePtr, HostPageRmapKey key, out HostPageRmapRef removed)
    {
        var bucketKey = new OwnerRmapPageBucketKey(pageIndex, hostPagePtr);
        ref var pageBucket = ref CollectionsMarshal.GetValueRefOrNullRef(_buckets, bucketKey);
        if (Unsafe.IsNullRef(ref pageBucket) || !pageBucket.TryRemove(key, out removed))
        {
            removed = default;
            return false;
        }

        if (pageBucket.IsEmpty)
            _buckets.Remove(bucketKey);
        return true;
    }

    public bool Contains(uint pageIndex, IntPtr hostPagePtr, HostPageRmapKey key)
    {
        ref var pageBucket = ref CollectionsMarshal.GetValueRefOrNullRef(
            _buckets,
            new OwnerRmapPageBucketKey(pageIndex, hostPagePtr));
        return !Unsafe.IsNullRef(ref pageBucket) && pageBucket.Contains(key);
    }

    public bool TryRebind(uint pageIndex, IntPtr hostPagePtr, HostPageRmapKey oldKey, HostPageRmapRef newEntry,
        out HostPageRmapRef previous)
    {
        ref var pageBucket = ref CollectionsMarshal.GetValueRefOrNullRef(
            _buckets,
            new OwnerRmapPageBucketKey(pageIndex, hostPagePtr));
        if (Unsafe.IsNullRef(ref pageBucket) || !pageBucket.TryRebind(oldKey, newEntry, out previous))
        {
            previous = default;
            return false;
        }

        return true;
    }

    public void CollectHits(uint pageIndex, IntPtr hostPagePtr, HostPageRef hostPageRef, List<RmapHit> output)
    {
        ref var pageBucket = ref CollectionsMarshal.GetValueRefOrNullRef(
            _buckets,
            new OwnerRmapPageBucketKey(pageIndex, hostPagePtr));
        if (Unsafe.IsNullRef(ref pageBucket))
            return;

        pageBucket.CollectHits(hostPageRef, output);
    }

    public bool Visit<TState>(uint pageIndex, IntPtr hostPagePtr, HostPageRef hostPageRef, ref TState state,
        HostPageRmapVisitor<TState> visitor)
    {
        ref var pageBucket = ref CollectionsMarshal.GetValueRefOrNullRef(
            _buckets,
            new OwnerRmapPageBucketKey(pageIndex, hostPagePtr));
        if (Unsafe.IsNullRef(ref pageBucket) || pageBucket.IsEmpty)
        {
            return false;
        }

        return pageBucket.Visit(hostPageRef, ref state, visitor);
    }
}

internal readonly record struct RmapHit(
    HostPageRef HostPageRef,
    VMAManager Mm,
    VmArea Vma,
    HostPageOwnerKind OwnerKind,
    uint PageIndex,
    ulong GuestPageStart);

internal delegate void HostPageRmapVisitor<TState>(HostPageRef hostPageRef, in HostPageRmapRef rmapRef, ref TState state);
internal delegate void TbCohMmPageVisitor<TState>(VMAManager mm, ulong guestPageStart, ref TState state);

internal readonly record struct TbCohExecSummary(bool HasExecPeer, bool HasMultipleExecIdentities, nuint ExecIdentity);

internal struct HostPageData
{
    public IntPtr Ptr;
    public HostPageKind Kind;
#if FIBER_NATIVE_KERNEL
    public bool Dirty { readonly get => References?.Flag(1) ?? false; set => References?.SetFlag(1, value); }
    public bool Uptodate { readonly get => References?.Flag(2) ?? false; set => References?.SetFlag(2, value); }
    public bool Writeback { readonly get => References?.Flag(4) ?? false; set => References?.SetFlag(4, value); }
#else
    public bool Dirty;
    public bool Uptodate;
    public bool Writeback;
#endif
#if FIBER_NATIVE_KERNEL
    public NativePageReferences? References;
    public int MapCount { readonly get => References?.Get(0) ?? 0; set => References?.Set(0, value); }
    public int PinCount { readonly get => References?.Get(1) ?? 0; set => References?.Set(1, value); }
    public int OwnerResidentCount { readonly get => References?.Get(2) ?? 0; set => References?.Set(2, value); }
#else
    public int MapCount;
    public int PinCount;
    public int OwnerResidentCount;
#endif
    public long LastAccessTimestamp;
    public bool HasOwnerRoot;
    public HostPageOwnerKind OwnerRootKind;
    public AddressSpace? OwnerAddressSpace;
    public AnonVma? OwnerAnonRoot;
    public uint OwnerPageIndex;
    public BackingPageHandle BackingHandle;
#if !FIBER_NATIVE_KERNEL
    public HostPageTbCohSummary TbCohSummary;
#endif
}

internal struct HostPageSlot
{
    public bool InUse;
    public uint Generation;
    public HostPageData Page;
}

internal sealed class HostPageTableState
{
    public readonly Lock Gate = new();
    internal BackingRunLease? ActiveBackingRun;
    internal int RunPinCount(nint pointer) => ActiveBackingRun?.Contains(pointer) == true ? 1 : 0;
    public readonly Dictionary<IntPtr, int> SlotByPtr = [];
#if FIBER_NATIVE_KERNEL
    private readonly NativeHostPageSlots _nativeSlots = new();
#else
    public readonly Stack<int> FreeSlots = [];
#endif
#if FIBER_AARCH64_SMP
    // Pool registration can grow the table while another lane is using a
    // retained page. Grow by publishing segments without moving live slots.
    private const int FirstSegmentBits = 4;
    private readonly HostPageSlot[][] _segments = new HostPageSlot[31 - FirstSegmentBits][];
    private int _capacity;
#else
    public HostPageSlot[] Slots = new HostPageSlot[16];
#endif
    public int SlotCount;

    public ref HostPageSlot GetSlotRef(int slot)
    {
#if FIBER_AARCH64_SMP
        var bits = System.Numerics.BitOperations.Log2((uint)slot | (1u << FirstSegmentBits));
        var segment = bits - FirstSegmentBits;
        var start = segment == 0 ? 0 : 1 << bits;
        return ref _segments[segment][slot - start];
#else
        return ref Slots[slot];
#endif
    }

    public int RentSlot()
    {
#if FIBER_NATIVE_KERNEL
        var next = _nativeSlots.Peek();
#if FIBER_AARCH64_SMP
        EnsureSlotCapacity(checked(next + 1));
#else
        if (next >= Slots.Length) Array.Resize(ref Slots, checked(Math.Max(Slots.Length * 2, next + 1)));
#endif
        var rented = _nativeSlots.Rent(out var generation);
        if (rented != next) throw new InvalidOperationException("Host-page slot changed during reservation.");
        GetSlotRef(rented).Generation = generation;
        if (rented >= SlotCount)
        {
#if FIBER_AARCH64_SMP
            Volatile.Write(ref SlotCount, rented + 1);
#else
            SlotCount = rented + 1;
#endif
        }
        return rented;
#else
        if (FreeSlots.TryPop(out var slot))
            return slot;

#if FIBER_AARCH64_SMP
        EnsureSlotCapacity(checked(SlotCount + 1));
        slot = SlotCount;
        Volatile.Write(ref SlotCount, slot + 1);
        return slot;
#else
        if (SlotCount == Slots.Length)
            Array.Resize(ref Slots, Slots.Length * 2);

        return SlotCount++;
#endif
#endif
    }

    public void ReleaseSlot(int slot, uint generation)
    {
#if FIBER_NATIVE_KERNEL
        if (!_nativeSlots.Release(slot, generation)) throw new InvalidOperationException("Host-page slot generation changed during release.");
#else
        FreeSlots.Push(slot);
#endif
    }

    public void ResetFreeSlots()
    {
#if FIBER_NATIVE_KERNEL
        _nativeSlots.Reset();
#else
        FreeSlots.Clear();
#endif
    }

    public void EnsureAdditionalFreshSlotCapacity(int additionalFreshSlots)
    {
        if (additionalFreshSlots <= 0)
            return;

#if FIBER_NATIVE_KERNEL
        var reusableSlots = _nativeSlots.FreeCount;
#else
        var reusableSlots = FreeSlots.Count;
#endif
        var requiredFreshSlots = Math.Max(0, additionalFreshSlots - reusableSlots);
        if (requiredFreshSlots == 0)
            return;

        var requiredSlotCount = checked(SlotCount + requiredFreshSlots);
#if FIBER_AARCH64_SMP
        EnsureSlotCapacity(requiredSlotCount);
#else
        if (requiredSlotCount <= Slots.Length)
            return;

        var newLength = Slots.Length;
        while (newLength < requiredSlotCount)
            newLength *= 2;

        Array.Resize(ref Slots, newLength);
#endif
    }

#if FIBER_AARCH64_SMP
    private void EnsureSlotCapacity(int required)
    {
        while (required > _capacity)
        {
            var size = _capacity == 0 ? 2 << FirstSegmentBits : _capacity;
            var capacity = checked(_capacity + size);
            var segment = _capacity == 0 ? 0 : System.Numerics.BitOperations.Log2((uint)_capacity) - FirstSegmentBits;
            _segments[segment] = new HostPageSlot[size];
            _capacity = capacity;
        }
    }
#endif
}

internal struct HostPageRef
{
    private struct WriterPolicyApplyState
    {
        public TbCohWriterPolicy Policy;
        public int VisitedWriterPages;
    }

    private struct ExecPageVisitState<TState>
    {
        public required TbCohMmPageVisitor<TState> Visitor;
        public TState State;
    }

    internal readonly HostPageTableState? Owner;
    internal readonly int Slot;
    internal readonly uint Generation;

    internal HostPageRef(HostPageTableState owner, int slot, uint generation)
    {
        Owner = owner;
        Slot = slot;
        Generation = generation;
    }

    public IntPtr Ptr
    {
        get
        {
            if (!TryGetLiveSlot(out var owner, out var slot))
                return IntPtr.Zero;

            return owner.GetSlotRef(slot).Page.Ptr;
        }
    }

    public HostPageKind Kind
    {
        get
        {
            if (!TryGetLiveSlot(out var owner, out var slot))
                return default;

            return owner.GetSlotRef(slot).Page.Kind;
        }
    }

    internal bool HasStableBacking => TryGetLiveSlot(out var owner, out var slot) &&
                                      owner.GetSlotRef(slot).Page.BackingHandle.IsPooled;

    internal bool SharesPooledSegment(in HostPageRef other)
        => TryGetLiveSlot(out var owner, out var slot) &&
           other.TryGetLiveSlot(out var otherOwner, out var otherSlot) &&
           owner.GetSlotRef(slot).Page.BackingHandle.SharesPooledSegment(
               otherOwner.GetSlotRef(otherSlot).Page.BackingHandle);

#if FIBER_AARCH64_SMP
    // The caller retains its mapped binding. A distinct live fault can only
    // add a fresh non-executable backing and leaves this entry unchanged.
    internal bool IsPooledWithoutExecAliasesWhileMapped()
    {
        if (Owner is not { } owner || (uint)Slot >= (uint)Volatile.Read(ref owner.SlotCount)) return false;
        ref var slot = ref owner.GetSlotRef(Slot);
        if (Volatile.Read(ref slot.Generation) != Generation || !Volatile.Read(ref slot.InUse)) return false;

#if FIBER_NATIVE_KERNEL
        return slot.Page.BackingHandle.IsPooled && (slot.Page.References?.CoherenceCount(exec: true) ?? 0) == 0 &&
#else
        return slot.Page.BackingHandle.IsPooled && Volatile.Read(ref slot.Page.TbCohSummary.ExecIdentityCount) == 0 &&
#endif
               Volatile.Read(ref slot.Generation) == Generation;
    }

    // The page-cache slot retains the backing. Quiesced VMA updates keep
    // the writable reverse-map count stable throughout the resident copy.
    internal bool IsPooledWithoutWriterAliasesWhileResident()
    {
        if (Owner is not { } owner || (uint)Slot >= (uint)Volatile.Read(ref owner.SlotCount)) return false;
        ref var slot = ref owner.GetSlotRef(Slot);
        if (Volatile.Read(ref slot.Generation) != Generation || !Volatile.Read(ref slot.InUse)) return false;

#if FIBER_NATIVE_KERNEL
        return slot.Page.BackingHandle.IsPooled && (slot.Page.References?.CoherenceCount(exec: false) ?? 0) == 0 &&
#else
        return slot.Page.BackingHandle.IsPooled && Volatile.Read(ref slot.Page.TbCohSummary.WriterRefCount) == 0 &&
#endif
               Volatile.Read(ref slot.Generation) == Generation;
    }

    internal bool TryAddMappingReference(bool backingRetained)
    {
        if (!TryGetLiveSlot(out var owner, out var slot)) return false;
        if (backingRetained)
        {
            // The caller still owns the resident slot or an existing mapping.
#if FIBER_NATIVE_KERNEL
            owner.GetSlotRef(slot).Page.References!.Add(0, 1);
#else
            Interlocked.Increment(ref owner.GetSlotRef(slot).Page.MapCount);
#endif
            return true;
        }
        lock (owner.Gate)
        {
            ref var entry = ref owner.GetSlotRef(slot);
            if (!entry.InUse || entry.Generation != Generation) return false;
#if FIBER_NATIVE_KERNEL
            entry.Page.References!.Add(0, 1);
#else
            Interlocked.Increment(ref entry.Page.MapCount);
#endif
            return true;
        }
    }

    internal void ReleaseMappingReference()
    {
        if (!TryGetLiveSlot(out var owner, out var slot)) return;
        // The mapping reference being released keeps the slot alive up to the
        // decrement. A following TryRemoveIfUnused must recheck the generation.
#if FIBER_NATIVE_KERNEL
        owner.GetSlotRef(slot).Page.References!.Add(0, -1);
#else
        Interlocked.Decrement(ref owner.GetSlotRef(slot).Page.MapCount);
#endif
    }
#endif

    public bool Dirty
    {
        get
        {
            if (!TryGetLiveSlot(out var owner, out var slot))
                return false;

            return owner.GetSlotRef(slot).Page.Dirty;
        }
        set
        {
            if (!TryGetLiveSlot(out var owner, out var slot))
                return;

            owner.GetSlotRef(slot).Page.Dirty = value;
        }
    }

    public bool Uptodate
    {
        get
        {
            if (!TryGetLiveSlot(out var owner, out var slot))
                return false;

            return owner.GetSlotRef(slot).Page.Uptodate;
        }
        set
        {
            if (!TryGetLiveSlot(out var owner, out var slot))
                return;

            owner.GetSlotRef(slot).Page.Uptodate = value;
        }
    }

    public bool Writeback
    {
        get
        {
            if (!TryGetLiveSlot(out var owner, out var slot))
                return false;

            return owner.GetSlotRef(slot).Page.Writeback;
        }
        set
        {
            if (!TryGetLiveSlot(out var owner, out var slot))
                return;

            owner.GetSlotRef(slot).Page.Writeback = value;
        }
    }

    public int MapCount
    {
        get
        {
            if (!TryGetLiveSlot(out var owner, out var slot))
                return 0;

#if FIBER_AARCH64_SMP && !FIBER_NATIVE_KERNEL
            return Volatile.Read(ref owner.GetSlotRef(slot).Page.MapCount);
#else
            return owner.GetSlotRef(slot).Page.MapCount;
#endif
        }
        set
        {
            if (!TryGetLiveSlot(out var owner, out var slot))
                return;

            owner.GetSlotRef(slot).Page.MapCount = value;
        }
    }

    public int PinCount
    {
        get
        {
            if (!TryGetLiveSlot(out var owner, out var slot))
                return 0;

            ref var page = ref owner.GetSlotRef(slot).Page;
            return page.PinCount + owner.RunPinCount(page.Ptr);
        }
        set
        {
            if (!TryGetLiveSlot(out var owner, out var slot))
                return;

            ref var page = ref owner.GetSlotRef(slot).Page;
            page.PinCount = Math.Max(0, value - owner.RunPinCount(page.Ptr));
        }
    }

    public int OwnerResidentCount
    {
        get
        {
            if (!TryGetLiveSlot(out var owner, out var slot))
                return 0;

            return owner.GetSlotRef(slot).Page.OwnerResidentCount;
        }
    }

    public uint OwnerPageIndex
    {
        get
        {
            if (!TryGetLiveSlot(out var owner, out var slot))
                return 0;

            return owner.GetSlotRef(slot).Page.OwnerPageIndex;
        }
    }

    public long LastAccessTimestamp
    {
        get
        {
            if (!TryGetLiveSlot(out var owner, out var slot))
                return 0;

            return owner.GetSlotRef(slot).Page.LastAccessTimestamp;
        }
        set
        {
            if (!TryGetLiveSlot(out var owner, out var slot))
                return;

            owner.GetSlotRef(slot).Page.LastAccessTimestamp = value;
        }
    }

    public void UpgradeKind(HostPageKind preferredKind)
    {
        if (!TryGetLiveSlot(out var owner, out var slot))
            return;

        ref var page = ref owner.GetSlotRef(slot).Page;
        if (page.Kind == preferredKind)
            return;

        if (page.Kind == HostPageKind.Zero || preferredKind == HostPageKind.Zero)
            throw new InvalidOperationException(
                $"Host page kind mismatch for {page.Ptr}: existing={page.Kind}, requested={preferredKind}.");

        // Keep the non-zero kind stable if callsites discover the page through
        // slightly different paths before owner-root binding finishes.
        page.Kind = preferredKind;
    }

    public bool BindOwnerRoot(HostPageOwnerBinding ownerBinding)
    {
        if (!TryGetLiveSlot(out var owner, out var slot))
            return false;

        lock (owner.Gate)
        {
            ref var slotRef = ref owner.GetSlotRef(slot);
            if (!slotRef.InUse || slotRef.Generation != Generation)
                return false;

            ref var page = ref slotRef.Page;
            if (page.Kind == HostPageKind.Zero)
                return true;

            ownerBinding.Validate(page.Kind);
#if FIBER_NATIVE_KERNEL
            var result = page.References!.Bind(ownerBinding);
            if (result < 0)
                throw new InvalidOperationException($"Host page {page.Ptr} is already bound to a different owner root.");
            if (result == 1) SetOwnerBinding(ref page, ownerBinding);
#else
            if (page.HasOwnerRoot)
            {
                var existing = GetOwnerBinding(ref page);
                if (!existing.Matches(ownerBinding))
                    throw new InvalidOperationException(
                        $"Host page {page.Ptr} is already bound to a different owner root.");
            }
            else
            {
                SetOwnerBinding(ref page, ownerBinding);
            }

            page.OwnerResidentCount++;
#endif
        }

        return true;
    }

    public bool UnbindOwnerRoot(HostPageOwnerBinding ownerBinding)
    {
        if (!TryGetLiveSlot(out var owner, out var slot))
            return false;

        lock (owner.Gate)
        {
            ref var slotRef = ref owner.GetSlotRef(slot);
            if (!slotRef.InUse || slotRef.Generation != Generation)
                return false;

            ref var page = ref slotRef.Page;
            if (page.Kind == HostPageKind.Zero || !page.HasOwnerRoot)
                return true;

#if FIBER_NATIVE_KERNEL
            if (page.References!.Matches(ownerBinding) < 0)
#else
            var existing = GetOwnerBinding(ref page);
            if (!existing.Matches(ownerBinding))
#endif
                throw new InvalidOperationException(
                    $"Host page {page.Ptr} attempted to unbind a non-owning owner root.");

#if !FIBER_NATIVE_KERNEL
            ownerBinding = existing;
#endif
        }

        if (TryGetLiveSlot(out owner, out slot))
        {
            lock (owner.Gate)
            {
                ref var slotRef = ref owner.GetSlotRef(slot);
                if (!slotRef.InUse || slotRef.Generation != Generation)
                    return false;

                ref var page = ref slotRef.Page;
#if FIBER_NATIVE_KERNEL
                var result = page.References!.Unbind(ownerBinding);
                if (result <= 0) return false;
                if (result == 1)
#else
                if (!page.HasOwnerRoot || !GetOwnerBinding(ref page).Matches(ownerBinding))
                    return false;
                if (page.OwnerResidentCount > 0)
                    page.OwnerResidentCount--;

                if (page.OwnerResidentCount == 0)
#endif
                    ClearOwnerBinding(ref page);
            }
        }

        TryRemoveIfUnused();
        return true;
    }

    public OwnerRootTransferResult TryTransferOwnerRoot(HostPageOwnerBinding oldBinding,
        HostPageOwnerBinding newBinding)
    {
        if (!TryGetLiveSlot(out var owner, out var slot))
            return OwnerRootTransferResult.Invalid;

        lock (owner.Gate)
        {
            ref var slotRef = ref owner.GetSlotRef(slot);
            if (!slotRef.InUse || slotRef.Generation != Generation)
                return OwnerRootTransferResult.Invalid;

            ref var page = ref slotRef.Page;
            if (page.Kind == HostPageKind.Zero)
                return OwnerRootTransferResult.Transferred;

            newBinding.Validate(page.Kind);
#if FIBER_NATIVE_KERNEL
            var transfer = page.References!.Transfer(oldBinding, newBinding);
            if (transfer < 0)
                throw new InvalidOperationException($"Host page {page.Ptr} attempted to transfer from a non-owning owner root.");
            if (transfer == 0) return OwnerRootTransferResult.NeedsCowCopy;
            if (transfer == 2) SetOwnerBinding(ref page, newBinding);
            return OwnerRootTransferResult.Transferred;
#else
            if (!page.HasOwnerRoot)
            {
                SetOwnerBinding(ref page, newBinding);
                page.OwnerResidentCount = 1;
                return OwnerRootTransferResult.Transferred;
            }

            var existing = GetOwnerBinding(ref page);
            if (!existing.Matches(oldBinding))
                throw new InvalidOperationException(
                    $"Host page {page.Ptr} attempted to transfer from a non-owning owner root.");

            if (existing.Matches(newBinding))
                return OwnerRootTransferResult.Transferred;

            if (page.OwnerResidentCount <= 1)
            {
                SetOwnerBinding(ref page, newBinding);
                return OwnerRootTransferResult.Transferred;
            }

            return OwnerRootTransferResult.NeedsCowCopy;
#endif
        }
    }

    public bool HasOwnerRoot
    {
        get
        {
            if (!TryGetLiveSlot(out var owner, out var slot))
                return false;

            return owner.GetSlotRef(slot).Page.HasOwnerRoot;
        }
    }

    public bool SameSlot(in HostPageRef other)
    {
        return ReferenceEquals(Owner, other.Owner) &&
               Slot == other.Slot &&
               Generation == other.Generation;
    }

    public bool TryPin()
    {
        if (!TryGetLiveSlot(out var owner, out var slot))
            return false;

        lock (owner.Gate)
        {
            ref var slotRef = ref owner.GetSlotRef(slot);
            if (!slotRef.InUse || slotRef.Generation != Generation)
                return false;

            if (slotRef.Page.Kind == HostPageKind.Zero)
                return true;

            slotRef.Page.PinCount++;
            return true;
        }
    }

    public void Unpin()
    {
        if (!TryGetLiveSlot(out var owner, out var slot))
            return;

        var shouldTryRemove = false;
        lock (owner.Gate)
        {
            ref var slotRef = ref owner.GetSlotRef(slot);
            if (!slotRef.InUse || slotRef.Generation != Generation)
                return;

            if (slotRef.Page.Kind == HostPageKind.Zero)
                return;

#if FIBER_NATIVE_KERNEL
            shouldTryRemove = slotRef.Page.References!.Unpin(slotRef.Page.HasOwnerRoot);
#else
            if (slotRef.Page.PinCount > 0)
                slotRef.Page.PinCount--;

            shouldTryRemove = slotRef.Page.OwnerResidentCount == 0 &&
                              slotRef.Page.MapCount == 0 &&
                              slotRef.Page.PinCount == 0 &&
                              !slotRef.Page.HasOwnerRoot;
#endif
        }

        if (shouldTryRemove)
            TryRemoveIfUnused();
    }

    internal void TryRemoveIfUnused()
    {
        BackingPageHandle backingHandle = default;
        IntPtr removedPtr = IntPtr.Zero;
        HostPageKind removedKind = default;
        if (Kind == HostPageKind.Zero)
            return;
        if (OwnerResidentCount > 0 || MapCount > 0 || HasOwnerRoot)
            return;
        if (!TryGetLiveSlot(out var state, out var slot))
            return;
        if (state.GetSlotRef(slot).Page.PinCount > 0)
            return;

        lock (state.Gate)
        {
            ref var slotRef = ref state.GetSlotRef(slot);
            if (!slotRef.InUse || slotRef.Generation != Generation)
                return;
            if (slotRef.Page.Kind == HostPageKind.Zero)
                return;
#if FIBER_NATIVE_KERNEL
            if (!slotRef.Page.References!.Removable(slotRef.Page.HasOwnerRoot))
                return;
#else
            if (slotRef.Page.OwnerResidentCount > 0 || slotRef.Page.MapCount > 0 || slotRef.Page.PinCount > 0)
                return;
            if (slotRef.Page.HasOwnerRoot)
                return;
#endif
            if (state.ActiveBackingRun is { } run && run.Contains(slotRef.Page.Ptr))
            {
                run.MarkNeedsSweep();
                return;
            }

            backingHandle = slotRef.Page.BackingHandle;
            removedPtr = slotRef.Page.Ptr;
            removedKind = slotRef.Page.Kind;
            slotRef.Page.BackingHandle = default;
            state.SlotByPtr.Remove(slotRef.Page.Ptr);
            slotRef.Page = default;
            slotRef.InUse = false;
            state.ReleaseSlot(slot, slotRef.Generation);
        }

        if (backingHandle.IsValid)
            BackingPageHandle.Release(ref backingHandle);
    }

    private static bool HasExecRole(Protection perms)
    {
        return (perms & Protection.Exec) != 0;
    }

    private static bool HasWriteRole(Protection perms)
    {
        return (perms & Protection.Write) != 0;
    }

    private static nuint GetCoherenceIdentity(VMAManager mm)
    {
        return mm.AddressSpaceIdentity;
    }

    private static void ApplyWriterPolicy(VMAManager mm, ulong pageStart, ref WriterPolicyApplyState state)
    {
        state.VisitedWriterPages++;
#if FIBER_NATIVE_KERNEL
        switch (NativeCoherence.WriterAction(state.Policy, mm.AddressSpaceIdentity))
        {
            case 0: mm.UnmarkTbWp(pageStart); return;
            case 1: mm.MarkTbWp(pageStart); return;
            default: throw new InvalidOperationException($"Unsupported TbCoh writer policy: {state.Policy.Kind}.");
        }
#else
        switch (state.Policy.Kind)
        {
            case TbCohWriterPolicyKind.AllowAllWriters:
            case TbCohWriterPolicyKind.NoWriters:
                mm.UnmarkTbWp(pageStart);
                return;
            case TbCohWriterPolicyKind.ProtectAllWriters:
                mm.MarkTbWp(pageStart);
                return;
            case TbCohWriterPolicyKind.ProtectAllExceptSingleExecIdentity:
                if (mm.AddressSpaceIdentity == state.Policy.ExecIdentity)
                    mm.UnmarkTbWp(pageStart);
                else
                    mm.MarkTbWp(pageStart);
                return;
            default:
                throw new InvalidOperationException($"Unsupported TbCoh writer policy: {state.Policy.Kind}.");
        }
#endif
    }

    public TbCohApplyResult ApplyTbCohPolicyIfChanged()
    {
        while (true)
        {
            if (!TryGetLiveSlot(out var owner, out var slot))
                return new TbCohApplyResult(TbCohApplyKind.FastNoWriters, 0);

            TbCohWriterPolicy desired;
            lock (owner.Gate)
            {
                ref var slotRef = ref owner.GetSlotRef(slot);
                if (!slotRef.InUse || slotRef.Generation != Generation)
                    continue;

                ref var page = ref slotRef.Page;
#if FIBER_NATIVE_KERNEL
                var plan = page.References!.CoherencePlan(out desired);
                if (plan == 0) return new TbCohApplyResult(TbCohApplyKind.FastNoWriters, 0);
                if (plan == 1) return new TbCohApplyResult(TbCohApplyKind.FastSamePolicy, 0);
#else
                desired = page.TbCohSummary.GetDesiredPolicy();
                if (desired.Kind == TbCohWriterPolicyKind.NoWriters)
                {
                    page.TbCohSummary.AppliedPolicy = desired;
                    page.TbCohSummary.AppliedPolicyValid = true;
                    return new TbCohApplyResult(TbCohApplyKind.FastNoWriters, 0);
                }

                if (page.TbCohSummary.AppliedPolicyValid && page.TbCohSummary.AppliedPolicy == desired)
                    return new TbCohApplyResult(TbCohApplyKind.FastSamePolicy, 0);
#endif
            }

            var applyState = new WriterPolicyApplyState { Policy = desired };
            VisitRmapRefs(ref applyState, ApplyWriterPolicyForRmapRef);

            lock (owner.Gate)
            {
                ref var slotRef = ref owner.GetSlotRef(slot);
                if (!slotRef.InUse || slotRef.Generation != Generation)
                    continue;

                ref var page = ref slotRef.Page;
#if FIBER_NATIVE_KERNEL
                if (!page.References!.CommitCoherence(desired)) continue;
#else
                if (page.TbCohSummary.GetDesiredPolicy() != desired)
                    continue;

                page.TbCohSummary.AppliedPolicy = desired;
                page.TbCohSummary.AppliedPolicyValid = true;
#endif
                return new TbCohApplyResult(TbCohApplyKind.SlowScan, applyState.VisitedWriterPages);
            }
        }
    }

    public bool AddOrUpdateRmapRef(VMAManager mm, VmArea vma, HostPageOwnerKind ownerKind, uint pageIndex,
        ulong guestPageStart)
    {
        if (!TryGetOwnerBinding(out var ownerBinding))
            return false;
        if (ownerBinding.OwnerKind != ownerKind || ownerBinding.PageIndex != pageIndex)
            return false;

        var key = new HostPageRmapKey(mm, vma, ownerKind, pageIndex);
        var entry = new HostPageRmapRef
        {
            Mm = mm,
            Vma = vma,
            OwnerKind = ownerKind,
            PageIndex = pageIndex,
            GuestPageStart = guestPageStart
        };

        AddOrUpdateOwnerRmap(ownerBinding, entry, out var previous, out var existed);
        if (existed)
            return previous.GuestPageStart != guestPageStart &&
                   TryUpdateTbCohSummary(mm, previous.Vma.Perms, vma.Perms, out var changedExisting)
                ? changedExisting
                : false;

        return TryUpdateTbCohSummary(mm, Protection.None, vma.Perms, out var changed) && changed;
    }

    public bool RemoveRmapRef(VMAManager mm, VmArea vma, HostPageOwnerKind ownerKind, uint pageIndex)
    {
        if (!TryGetOwnerBinding(out var ownerBinding))
            return false;
        if (ownerBinding.OwnerKind != ownerKind || ownerBinding.PageIndex != pageIndex)
            return false;

        var key = new HostPageRmapKey(mm, vma, ownerKind, pageIndex);
        if (!RemoveOwnerRmap(ownerBinding, key, out var removedEntry))
            return false;

        return TryUpdateTbCohSummary(mm, removedEntry.Vma.Perms, Protection.None, out var changed) && changed;
    }

    public bool UpdateTbCohRolesForRmapRef(VMAManager mm, VmArea vma, HostPageOwnerKind ownerKind, uint pageIndex,
        ulong guestPageStart, Protection oldPerms, Protection newPerms)
    {
        if (!TryGetOwnerBinding(out var ownerBinding))
            return false;
        if (ownerBinding.OwnerKind != ownerKind || ownerBinding.PageIndex != pageIndex)
            return false;

        var key = new HostPageRmapKey(mm, vma, ownerKind, pageIndex);
        if (!ContainsOwnerRmap(ownerBinding, key))
            return false;

        return TryUpdateTbCohSummary(mm, oldPerms, newPerms, out var changed) && changed;
    }

    public bool RebindRmapRef(VMAManager mm, VmArea oldVma, VmArea newVma, HostPageOwnerKind ownerKind, uint pageIndex,
        ulong guestPageStart, Protection oldPerms, Protection newPerms)
    {
        ArgumentNullException.ThrowIfNull(mm);
        ArgumentNullException.ThrowIfNull(oldVma);
        ArgumentNullException.ThrowIfNull(newVma);

        var oldKey = new HostPageRmapKey(mm, oldVma, ownerKind, pageIndex);
        if (!TryGetOwnerBinding(out var ownerBinding))
            return false;
        if (ownerBinding.OwnerKind != ownerKind || ownerBinding.PageIndex != pageIndex)
            return false;

        var newEntry = new HostPageRmapRef
        {
            Mm = mm,
            Vma = newVma,
            OwnerKind = ownerKind,
            PageIndex = pageIndex,
            GuestPageStart = guestPageStart
        };

        if (!RebindOwnerRmap(ownerBinding, oldKey, newEntry, out var previous))
            return false;

        if (previous.GuestPageStart != guestPageStart)
            return TryUpdateTbCohSummary(mm, oldPerms, newPerms, out var changedRebindGuest) && changedRebindGuest;

        return TryUpdateTbCohSummary(mm, oldPerms, newPerms, out var changedRebind) && changedRebind;
    }

    public TbCohExecSummary GetTbCohExecSummary()
    {
        if (!TryGetLiveSlot(out var owner, out var slot))
            return default;

        lock (owner.Gate)
        {
            ref var slotRef = ref owner.GetSlotRef(slot);
            if (!slotRef.InUse || slotRef.Generation != Generation)
                return default;

#if FIBER_NATIVE_KERNEL
            return slotRef.Page.References!.ExecSummary();
#else
            return slotRef.Page.TbCohSummary.GetExecSummary();
#endif
        }
    }

    public bool VisitTbCohExecPages<TState>(ref TState state, TbCohMmPageVisitor<TState> visitor)
    {
        ArgumentNullException.ThrowIfNull(visitor);
        var visitState = new ExecPageVisitState<TState> { Visitor = visitor, State = state };
        if (!TryGetOwnerBinding(out var ownerBinding))
            return false;

        var visited = VisitOwnerRmapRefs(ownerBinding, ref visitState, VisitExecRmapRef);
        state = visitState.State;
        return visited;
    }

    public void CollectRmapHits(List<RmapHit> output)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (!TryGetOwnerBinding(out var ownerBinding))
            return;

        CollectOwnerRmapHits(ownerBinding, output);
    }

    public void VisitRmapRefs<TState>(ref TState state, HostPageRmapVisitor<TState> visitor)
    {
        ArgumentNullException.ThrowIfNull(visitor);
        if (!TryGetOwnerBinding(out var ownerBinding))
            return;

        VisitOwnerRmapRefs(ownerBinding, ref state, visitor);
    }

    internal int SlotIndexForDebug => Slot;

    internal uint HandleGenerationForDebug => Generation;

    internal HostPageOwnerKind? OwnerRootKindForDebug => TryGetOwnerBinding(out var binding) ? binding.OwnerKind : null;

    internal AddressSpace? OwnerAddressSpaceForDebug =>
        TryGetOwnerBinding(out var binding) && binding.OwnerKind == HostPageOwnerKind.AddressSpace
            ? binding.Mapping
            : null;

    internal AnonVma? OwnerAnonRootForDebug =>
        TryGetOwnerBinding(out var binding) && binding.OwnerKind == HostPageOwnerKind.AnonVma
            ? binding.AnonVmaRoot
            : null;

    internal uint OwnerPageIndexForDebug => TryGetOwnerBinding(out var binding) ? binding.PageIndex : 0;

    private bool TryGetLiveSlot(out HostPageTableState owner, out int slot)
    {
        owner = Owner!;
        slot = Slot;
#if FIBER_AARCH64_SMP
        if (owner == null || (uint)slot >= (uint)Volatile.Read(ref owner.SlotCount))
#else
        if (owner == null || (uint)slot >= (uint)owner.SlotCount)
#endif
            return false;

        ref var slotRef = ref owner.GetSlotRef(slot);
        return slotRef.InUse && slotRef.Generation == Generation;
    }

    private bool TryGetOwnerBinding(out HostPageOwnerBinding binding)
    {
        if (!TryGetLiveSlot(out var owner, out var slot))
        {
            binding = default;
            return false;
        }

        ref var page = ref owner.GetSlotRef(slot).Page;
        if (!page.HasOwnerRoot)
        {
            binding = default;
            return false;
        }

        binding = GetOwnerBinding(ref page);
        return true;
    }

    private static HostPageOwnerBinding GetOwnerBinding(ref HostPageData page)
    {
        return new HostPageOwnerBinding
        {
            OwnerKind = page.OwnerRootKind,
            Mapping = page.OwnerAddressSpace,
            AnonVmaRoot = page.OwnerAnonRoot,
            PageIndex = page.OwnerPageIndex
        };
    }

    private static void SetOwnerBinding(ref HostPageData page, HostPageOwnerBinding binding)
    {
        page.HasOwnerRoot = true;
        page.OwnerRootKind = binding.OwnerKind;
        page.OwnerAddressSpace = binding.OwnerKind == HostPageOwnerKind.AddressSpace ? binding.Mapping : null;
        page.OwnerAnonRoot = binding.OwnerKind == HostPageOwnerKind.AnonVma ? binding.AnonVmaRoot : null;
        page.OwnerPageIndex = binding.PageIndex;
    }

    private static void ClearOwnerBinding(ref HostPageData page)
    {
        page.HasOwnerRoot = false;
        page.OwnerRootKind = default;
        page.OwnerAddressSpace = null;
        page.OwnerAnonRoot = null;
        page.OwnerPageIndex = 0;
    }

    private void AddOrUpdateOwnerRmap(HostPageOwnerBinding binding, HostPageRmapRef entry, out HostPageRmapRef previous,
        out bool existed)
    {
        var hostPagePtr = Ptr;
        switch (binding.OwnerKind)
        {
            case HostPageOwnerKind.AddressSpace:
                binding.Mapping!.AddOrUpdateOwnerRmap(binding.PageIndex, hostPagePtr, entry, out previous, out existed);
                return;
            case HostPageOwnerKind.AnonVma:
                binding.AnonVmaRoot!.AddOrUpdateOwnerRmap(binding.PageIndex, hostPagePtr, entry, out previous, out existed);
                return;
            default:
                throw new ArgumentOutOfRangeException();
        }
    }

    private bool RemoveOwnerRmap(HostPageOwnerBinding binding, HostPageRmapKey key, out HostPageRmapRef removed)
    {
        var hostPagePtr = Ptr;
        return binding.OwnerKind switch
        {
            HostPageOwnerKind.AddressSpace => binding.Mapping!.RemoveOwnerRmap(binding.PageIndex, hostPagePtr, key,
                out removed),
            HostPageOwnerKind.AnonVma => binding.AnonVmaRoot!.RemoveOwnerRmap(binding.PageIndex, hostPagePtr, key,
                out removed),
            _ => throw new ArgumentOutOfRangeException()
        };
    }

    private bool ContainsOwnerRmap(HostPageOwnerBinding binding, HostPageRmapKey key)
    {
        var hostPagePtr = Ptr;
        return binding.OwnerKind switch
        {
            HostPageOwnerKind.AddressSpace => binding.Mapping!.ContainsOwnerRmap(binding.PageIndex, hostPagePtr, key),
            HostPageOwnerKind.AnonVma => binding.AnonVmaRoot!.ContainsOwnerRmap(binding.PageIndex, hostPagePtr, key),
            _ => throw new ArgumentOutOfRangeException()
        };
    }

    private bool RebindOwnerRmap(HostPageOwnerBinding binding, HostPageRmapKey oldKey, HostPageRmapRef newEntry,
        out HostPageRmapRef previous)
    {
        var hostPagePtr = Ptr;
        return binding.OwnerKind switch
        {
            HostPageOwnerKind.AddressSpace => binding.Mapping!.RebindOwnerRmap(binding.PageIndex, hostPagePtr, oldKey,
                newEntry, out previous),
            HostPageOwnerKind.AnonVma => binding.AnonVmaRoot!.RebindOwnerRmap(binding.PageIndex, hostPagePtr, oldKey,
                newEntry, out previous),
            _ => throw new ArgumentOutOfRangeException()
        };
    }

    private void CollectOwnerRmapHits(HostPageOwnerBinding binding, List<RmapHit> output)
    {
        var hostPagePtr = Ptr;
        switch (binding.OwnerKind)
        {
            case HostPageOwnerKind.AddressSpace:
                binding.Mapping!.CollectOwnerRmapHits(binding.PageIndex, hostPagePtr, this, output);
                return;
            case HostPageOwnerKind.AnonVma:
                binding.AnonVmaRoot!.CollectOwnerRmapHits(binding.PageIndex, hostPagePtr, this, output);
                return;
            default:
                throw new ArgumentOutOfRangeException();
        }
    }

    private bool VisitOwnerRmapRefs<TState>(HostPageOwnerBinding binding, ref TState state,
        HostPageRmapVisitor<TState> visitor)
    {
        var hostPagePtr = Ptr;
        return binding.OwnerKind switch
        {
            HostPageOwnerKind.AddressSpace => binding.Mapping!.VisitOwnerRmapRefs(binding.PageIndex, hostPagePtr, this,
                ref state, visitor),
            HostPageOwnerKind.AnonVma => binding.AnonVmaRoot!.VisitOwnerRmapRefs(binding.PageIndex, hostPagePtr, this,
                ref state, visitor),
            _ => throw new ArgumentOutOfRangeException()
        };
    }

    private static void ApplyWriterPolicyForRmapRef(HostPageRef hostPageRef, in HostPageRmapRef rmapRef,
        ref WriterPolicyApplyState state)
    {
        if (!HasWriteRole(rmapRef.Vma.Perms))
            return;

        ApplyWriterPolicy(rmapRef.Mm, rmapRef.GuestPageStart, ref state);
    }

    private static void VisitExecRmapRef<TState>(HostPageRef hostPageRef, in HostPageRmapRef rmapRef,
        ref ExecPageVisitState<TState> state)
    {
        if (!HasExecRole(rmapRef.Vma.Perms))
            return;

        state.Visitor(rmapRef.Mm, rmapRef.GuestPageStart, ref state.State);
    }

    private bool TryUpdateTbCohSummary(VMAManager mm, Protection oldPerms, Protection newPerms, out bool changed)
    {
        changed = false;
        if (!TryGetLiveSlot(out var owner, out var slot))
            return false;

        lock (owner.Gate)
        {
            ref var slotRef = ref owner.GetSlotRef(slot);
            if (!slotRef.InUse || slotRef.Generation != Generation)
                return false;

#if FIBER_NATIVE_KERNEL
            changed = slotRef.Page.References!.UpdateCoherence(GetCoherenceIdentity(mm), oldPerms, newPerms);
#else
            changed = UpdateTbCohSummary(ref slotRef.Page.TbCohSummary, mm, oldPerms, newPerms);
#endif
            return true;
        }
    }

#if !FIBER_NATIVE_KERNEL
    private static bool UpdateTbCohSummary(ref HostPageTbCohSummary summary, VMAManager mm, Protection oldPerms,
        Protection newPerms)
    {
        var oldExec = HasExecRole(oldPerms);
        var newExec = HasExecRole(newPerms);
        var oldWrite = HasWriteRole(oldPerms);
        var newWrite = HasWriteRole(newPerms);
        if (oldExec == newExec && oldWrite == newWrite)
            return false;

        if (oldWrite != newWrite)
        {
            if (newWrite)
            {
                summary.WriterRefCount++;
            }
            else if (summary.WriterRefCount > 0)
            {
                summary.WriterRefCount--;
            }
        }

        if (oldExec != newExec)
        {
            var identity = GetCoherenceIdentity(mm);
            if (newExec)
                AddExecIdentity(ref summary, identity);
            else
                RemoveExecIdentity(ref summary, identity);
        }

        summary.AppliedPolicyValid = false;
        return true;
    }

    private static void AddExecIdentity(ref HostPageTbCohSummary summary, nuint identity)
    {
        summary.ExecIdentityRefCounts ??= [];
        if (summary.ExecIdentityRefCounts.TryGetValue(identity, out var existing))
        {
            summary.ExecIdentityRefCounts[identity] = existing + 1;
            return;
        }

        summary.ExecIdentityRefCounts[identity] = 1;
        summary.ExecIdentityCount++;
        summary.SingleExecIdentity = summary.ExecIdentityCount == 1 ? identity : 0;
    }

    private static void RemoveExecIdentity(ref HostPageTbCohSummary summary, nuint identity)
    {
        var counts = summary.ExecIdentityRefCounts;
        if (counts == null || !counts.TryGetValue(identity, out var existing))
            return;

        if (existing > 1)
        {
            counts[identity] = existing - 1;
            return;
        }

        counts.Remove(identity);
        if (counts.Count == 0)
        {
            summary.ExecIdentityRefCounts = null;
            summary.ExecIdentityCount = 0;
            summary.SingleExecIdentity = 0;
            return;
        }

        summary.ExecIdentityCount--;
        if (summary.ExecIdentityCount == 1)
        {
            foreach (var remainingIdentity in counts.Keys)
            {
                summary.SingleExecIdentity = remainingIdentity;
                return;
            }
        }

        summary.SingleExecIdentity = 0;
    }
#endif
}

internal sealed class HostPageManager : IDisposable
{
    private readonly HostPageTableState _state = new();

    private static int GetBatchInsertCapacity(int currentCount, int additionalEntries)
    {
        if (additionalEntries <= 0)
            return currentCount;

        var minRequired = checked(currentCount + additionalEntries);
        var growth = Math.Max(additionalEntries, Math.Max(256, currentCount / 2));
        return Math.Max(minRequired, checked(currentCount + growth));
    }

    private static HostPageOwnerBinding GetOwnerBinding(ref HostPageData page)
    {
        return new HostPageOwnerBinding
        {
            OwnerKind = page.OwnerRootKind,
            Mapping = page.OwnerRootKind == HostPageOwnerKind.AddressSpace ? page.OwnerAddressSpace : null,
            AnonVmaRoot = page.OwnerRootKind == HostPageOwnerKind.AnonVma ? page.OwnerAnonRoot : null,
            PageIndex = page.OwnerPageIndex
        };
    }

    private static void SetOwnerBinding(ref HostPageData page, HostPageOwnerBinding binding)
    {
        page.HasOwnerRoot = true;
        page.OwnerRootKind = binding.OwnerKind;
        page.OwnerAddressSpace = binding.OwnerKind == HostPageOwnerKind.AddressSpace ? binding.Mapping : null;
        page.OwnerAnonRoot = binding.OwnerKind == HostPageOwnerKind.AnonVma ? binding.AnonVmaRoot : null;
        page.OwnerPageIndex = binding.PageIndex;
    }

    private static HostPageRef GetOrCreateLocked(HostPageTableState state, IntPtr ptr, HostPageKind preferredKind,
        long accessTimestamp)
    {
        if (state.SlotByPtr.TryGetValue(ptr, out var slot))
        {
            ref var existing = ref state.GetSlotRef(slot);
            var hostPage = new HostPageRef(state, slot, existing.Generation);
            hostPage.UpgradeKind(preferredKind);
            return hostPage;
        }

        slot = state.RentSlot();
        ref var slotRef = ref state.GetSlotRef(slot);
#if !FIBER_NATIVE_KERNEL
        unchecked
        {
            slotRef.Generation++;
            if (slotRef.Generation == 0)
                slotRef.Generation = 1;
        }
#endif

        slotRef.InUse = true;
        slotRef.Page = new HostPageData
        {
#if FIBER_NATIVE_KERNEL
            References = new NativePageReferences(),
#endif
            Ptr = ptr,
            Kind = preferredKind,
            Uptodate = true,
            LastAccessTimestamp = accessTimestamp
        };
        state.SlotByPtr[ptr] = slot;
        return new HostPageRef(state, slot, slotRef.Generation);
    }

    private static HostPageRef CreateWithBackingLocked(HostPageTableState state, ref BackingPageHandle backingHandle,
        HostPageKind preferredKind, long accessTimestamp)
    {
        if (!backingHandle.IsValid)
            throw new ArgumentException("Backing handle must be valid.", nameof(backingHandle));

        var ptr = backingHandle.Pointer;
        if (state.SlotByPtr.TryGetValue(ptr, out var slot))
        {
            ref var existing = ref state.GetSlotRef(slot);
            var hostPage = new HostPageRef(state, slot, existing.Generation);
            hostPage.UpgradeKind(preferredKind);
            if (existing.Page.BackingHandle.IsValid)
                throw new InvalidOperationException($"Host page 0x{ptr.ToInt64():X} already owns backing state.");

            existing.Page.BackingHandle = backingHandle;
            backingHandle = default;
            return hostPage;
        }

#if FIBER_AARCH64_SMP
        // Reserve the index before consuming an exclusively owned page handle.
        state.SlotByPtr.EnsureCapacity(checked(state.SlotByPtr.Count + 1));
#endif
        slot = state.RentSlot();
        ref var slotRef = ref state.GetSlotRef(slot);
#if !FIBER_NATIVE_KERNEL
        unchecked
        {
            slotRef.Generation++;
            if (slotRef.Generation == 0)
                slotRef.Generation = 1;
        }
#endif

        slotRef.InUse = true;
        slotRef.Page = new HostPageData
        {
#if FIBER_NATIVE_KERNEL
            References = new NativePageReferences(),
#endif
            Ptr = ptr,
            Kind = preferredKind,
            Uptodate = true,
            LastAccessTimestamp = accessTimestamp,
            BackingHandle = backingHandle
        };
        backingHandle = default;
        state.SlotByPtr[ptr] = slot;
        return new HostPageRef(state, slot, slotRef.Generation);
    }

    private static void BindOwnerRootLocked(HostPageTableState state, in HostPageRef hostPage,
        HostPageOwnerBinding ownerBinding)
    {
        ref var slotRef = ref state.GetSlotRef(hostPage.Slot);
        if (!slotRef.InUse || slotRef.Generation != hostPage.Generation)
            throw new InvalidOperationException("Host page ref became invalid during batch owner binding.");

        ref var page = ref slotRef.Page;
        if (page.Kind == HostPageKind.Zero)
            return;

        ownerBinding.Validate(page.Kind);
#if FIBER_NATIVE_KERNEL
        var result = page.References!.Bind(ownerBinding);
        if (result < 0)
            throw new InvalidOperationException($"Host page {page.Ptr} is already bound to a different owner root.");
        if (result == 1) SetOwnerBinding(ref page, ownerBinding);
#else
        if (page.HasOwnerRoot)
        {
            var existing = GetOwnerBinding(ref page);
            if (!existing.Matches(ownerBinding))
                throw new InvalidOperationException(
                    $"Host page {page.Ptr} is already bound to a different owner root.");
        }
        else
        {
            SetOwnerBinding(ref page, ownerBinding);
        }

        page.OwnerResidentCount++;
#endif
    }

    internal HostPageRefStatsSnapshot CaptureStats()
    {
        var state = _state;
        HostPageKindRefStatsAccumulator pageCache = default;
        HostPageKindRefStatsAccumulator anon = default;
        HostPageKindRefStatsAccumulator zero = default;
        lock (state.Gate)
        {
            for (var slot = 0; slot < state.SlotCount; slot++)
            {
                ref var slotRef = ref state.GetSlotRef(slot);
                if (!slotRef.InUse)
                    continue;

                ref var page = ref slotRef.Page;
                switch (page.Kind)
                {
                    case HostPageKind.PageCache:
                        pageCache.Include(page, state.RunPinCount(page.Ptr));
                        break;
                    case HostPageKind.Anon:
                        anon.Include(page, state.RunPinCount(page.Ptr));
                        break;
                    case HostPageKind.Zero:
                        zero.Include(page, state.RunPinCount(page.Ptr));
                        break;
                    default:
                        throw new ArgumentOutOfRangeException();
                }
            }
        }

        return new HostPageRefStatsSnapshot(pageCache.ToSnapshot(), anon.ToSnapshot(), zero.ToSnapshot());
    }

    internal HostPageRef GetOrCreate(IntPtr ptr, HostPageKind preferredKind)
    {
        if (ptr == IntPtr.Zero)
            throw new ArgumentException("Host page pointer must be non-zero.", nameof(ptr));

        var state = _state;
        lock (state.Gate)
        {
            return GetOrCreateLocked(state, ptr, preferredKind, MonotonicTime.GetTimestamp());
        }
    }

    internal HostPageRef CreateWithBacking(ref BackingPageHandle backingHandle, HostPageKind preferredKind)
    {
        if (!backingHandle.IsValid)
            throw new ArgumentException("Backing handle must be valid.", nameof(backingHandle));

        var state = _state;
        lock (state.Gate)
        {
            return CreateWithBackingLocked(state, ref backingHandle, preferredKind, MonotonicTime.GetTimestamp());
        }
    }

    internal void CreateWithBackingsAndBindOwnerRoots(Span<BackingPageHandle> backingHandles,
        HostPageKind preferredKind, ReadOnlySpan<HostPageOwnerBinding> ownerBindings, long accessTimestamp,
        Span<HostPageRef> hostPages)
    {
        if (backingHandles.Length != ownerBindings.Length)
            throw new ArgumentException("Batch host page registration inputs must have matching lengths.");
        if (hostPages.Length < backingHandles.Length)
            throw new ArgumentException("Output span is smaller than input batch.", nameof(hostPages));

        var count = backingHandles.Length;
        if (count == 0)
            return;

        var state = _state;
        lock (state.Gate)
        {
            var additionalSlots = 0;
            for (var i = 0; i < count; i++)
            {
                if (!backingHandles[i].IsValid)
                    throw new ArgumentException("All backing handles in a batch must be valid.", nameof(backingHandles));

                if (!state.SlotByPtr.ContainsKey(backingHandles[i].Pointer))
                    additionalSlots++;
            }

            if (additionalSlots > 0)
            {
                state.SlotByPtr.EnsureCapacity(GetBatchInsertCapacity(state.SlotByPtr.Count, additionalSlots));
                state.EnsureAdditionalFreshSlotCapacity(additionalSlots);
            }

            for (var i = 0; i < count; i++)
            {
                var hostPage = CreateWithBackingLocked(state, ref backingHandles[i], preferredKind, accessTimestamp);
                BindOwnerRootLocked(state, hostPage, ownerBindings[i]);

                ref var slotRef = ref state.GetSlotRef(hostPage.Slot);
                slotRef.Page.LastAccessTimestamp = accessTimestamp;
                hostPages[i] = hostPage;
            }
        }
    }

    internal bool TryLookup(IntPtr ptr, out HostPageRef pageRef)
    {
        var state = _state;
        lock (state.Gate)
        {
            if (!state.SlotByPtr.TryGetValue(ptr, out var slot))
            {
                pageRef = default;
                return false;
            }

            ref var slotRef = ref state.GetSlotRef(slot);
            if (!slotRef.InUse)
            {
                pageRef = default;
                return false;
            }

            pageRef = new HostPageRef(state, slot, slotRef.Generation);
            return true;
        }
    }

    internal HostPageRef GetRequired(IntPtr ptr)
    {
        if (!TryLookup(ptr, out var page))
            throw new InvalidOperationException($"HostPage metadata for 0x{ptr.ToInt64():X} is not registered.");

        return page;
    }

    internal void TryRemoveIfUnused(HostPageRef pageRef)
    {
        pageRef.TryRemoveIfUnused();
    }

    internal void TryRemoveIfUnused(IntPtr ptr)
    {
        if (!TryLookup(ptr, out var page))
            return;

        TryRemoveIfUnused(page);
    }

    internal TbCohApplyResult ApplyTbCohPolicyIfChanged(IntPtr ptr)
    {
        if (!TryLookup(ptr, out var page))
            return new TbCohApplyResult(TbCohApplyKind.FastNoWriters, 0);

        return page.ApplyTbCohPolicyIfChanged();
    }

    internal bool VisitTbCohExecPages<TState>(IntPtr ptr, ref TState state, TbCohMmPageVisitor<TState> visitor)
    {
        ArgumentNullException.ThrowIfNull(visitor);
        if (!TryLookup(ptr, out var page))
            return false;

        return page.VisitTbCohExecPages(ref state, visitor);
    }

    internal bool BindOwnerRoot(IntPtr ptr, HostPageKind preferredKind, HostPageOwnerBinding ownerBinding)
    {
        return GetOrCreate(ptr, preferredKind).BindOwnerRoot(ownerBinding);
    }

    internal bool UnbindOwnerRoot(IntPtr ptr, HostPageOwnerBinding ownerBinding)
    {
        if (!TryLookup(ptr, out var page))
            return false;

        return page.UnbindOwnerRoot(ownerBinding);
    }

    internal bool AddOrUpdateRmapRef(IntPtr ptr, HostPageKind preferredKind, VMAManager mm, VmArea vma,
        HostPageOwnerKind ownerKind, uint pageIndex, ulong guestPageStart)
    {
        return GetOrCreate(ptr, preferredKind).AddOrUpdateRmapRef(mm, vma, ownerKind, pageIndex, guestPageStart);
    }

    internal bool RemoveRmapRef(IntPtr ptr, VMAManager mm, VmArea vma, HostPageOwnerKind ownerKind,
        uint pageIndex)
    {
        if (!TryLookup(ptr, out var page))
            return false;

        return page.RemoveRmapRef(mm, vma, ownerKind, pageIndex);
    }

    internal bool UpdateTbCohRolesForRmapRef(IntPtr ptr, VMAManager mm, VmArea vma,
        HostPageOwnerKind ownerKind, uint pageIndex, ulong guestPageStart, Protection oldPerms, Protection newPerms)
    {
        if (!TryLookup(ptr, out var page))
            return false;

        return page.UpdateTbCohRolesForRmapRef(mm, vma, ownerKind, pageIndex, guestPageStart, oldPerms, newPerms);
    }

    internal bool RebindRmapRef(IntPtr ptr, VMAManager mm, VmArea oldVma, VmArea newVma,
        HostPageOwnerKind ownerKind, uint pageIndex, ulong guestPageStart, Protection oldPerms, Protection newPerms)
    {
        if (!TryLookup(ptr, out var page))
            return false;

        return page.RebindRmapRef(mm, oldVma, newVma, ownerKind, pageIndex, guestPageStart, oldPerms, newPerms);
    }

    public void Dispose()
    {
        List<BackingPageHandle>? handles = null;
        lock (_state.Gate)
        {
            if (_state.ActiveBackingRun != null)
                throw new InvalidOperationException("External backing run is still retained.");
            for (var slot = 0; slot < _state.SlotCount; slot++)
            {
                ref var slotRef = ref _state.GetSlotRef(slot);
                if (!slotRef.InUse)
                    continue;

                if (slotRef.Page.BackingHandle.IsValid)
                {
                    handles ??= [];
                    handles.Add(slotRef.Page.BackingHandle);
                    slotRef.Page.BackingHandle = default;
                }

                slotRef.Page = default;
                slotRef.InUse = false;
            }

            _state.SlotByPtr.Clear();
            _state.ResetFreeSlots();
            _state.SlotCount = 0;
        }

        if (handles == null)
            return;

        foreach (var handle in handles)
        {
            var released = handle;
            BackingPageHandle.Release(ref released);
        }
    }

    private static bool TryGetLiveSlot(HostPageRef pageRef, out HostPageTableState state, out int slot)
    {
        state = pageRef.Owner!;
        slot = pageRef.Slot;
        if (state == null)
            return false;
        if ((uint)slot >= (uint)state.SlotCount)
            return false;

        ref var slotRef = ref state.GetSlotRef(slot);
        return slotRef.InUse && slotRef.Generation == pageRef.Generation;
    }

}

internal static class VmRmap
{
    internal static void ResolveHostPageHolders(HostPageManager hostPages, IntPtr ptr, List<RmapHit> output)
    {
        ArgumentNullException.ThrowIfNull(hostPages);
        ArgumentNullException.ThrowIfNull(output);
        output.Clear();
        if (!hostPages.TryLookup(ptr, out var hostPage))
            return;
        hostPage.CollectRmapHits(output);
    }

    internal static bool VisitHostPageHolders<TState>(HostPageManager hostPages, IntPtr ptr, ref TState state,
        HostPageRmapVisitor<TState> visitor)
    {
        ArgumentNullException.ThrowIfNull(hostPages);
        ArgumentNullException.ThrowIfNull(visitor);
        if (!hostPages.TryLookup(ptr, out var hostPage))
            return false;

        hostPage.VisitRmapRefs(ref state, visitor);
        return true;
    }
}
