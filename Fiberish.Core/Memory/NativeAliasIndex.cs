#if FIBER_NATIVE_KERNEL
using System.Buffers;
using System.Runtime.InteropServices;
using Fiberish.Core;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.Memory;

// The owner holds its rmap gate across every operation. Roots keep both
// handles alive until Rust returns their slot on removal.
internal sealed class OwnerRmapTracker
{
    private readonly record struct AliasIndexKey(VMAManager Mm, VmArea Vma);
    [StructLayout(LayoutKind.Sequential)]
    private readonly struct Alias(HostPageRmapKey key)
    {
        private readonly ulong _mm = NativeMemoryIdentity.Get(key.Mm);
        private readonly ulong _area = NativeMemoryIdentity.Get(key.Vma);
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Hit { public ulong Address; public int Slot; public HostPageOwnerKind Kind; }
    private enum Change { Lookup, Put, Remove, Rebind }
    private sealed class Directory : SafeHandleZeroOrMinusOneIsInvalid
    {
        public Directory() : base(true) => SetHandle(fk_rmap_new());
        protected override bool ReleaseHandle() { fk_rmap_drop(handle); return true; }
    }
    [DllImport(NativeKernel.Library)] private static extern nint fk_rmap_new();
    [DllImport(NativeKernel.Library)] private static extern void fk_rmap_drop(nint index);
    [DllImport(NativeKernel.Library)] private static extern int fk_rmap_slot(Directory index);
    [DllImport(NativeKernel.Library)] private static extern int fk_rmap_change(Directory index, uint page, nint host,
        HostPageOwnerKind kind, Change operation, Alias key, Alias replacement, ulong address, out Hit hit);
    [DllImport(NativeKernel.Library)] private static extern unsafe nuint fk_rmap_snapshot(Directory index, uint page,
        nint host, Hit* output, nuint capacity);

    private Directory? _index;
    private readonly List<AliasIndexKey> _roots = [];

    private HostPageRmapRef Resolve(uint page, Hit hit)
    {
        var root = _roots[hit.Slot];
        return new HostPageRmapRef { Mm = root.Mm, Vma = root.Vma, PageIndex = page, OwnerKind = hit.Kind,
            GuestPageStart = hit.Address };
    }

    public void AddOrUpdate(uint pageIndex, IntPtr hostPagePtr, HostPageRmapRef entry, out HostPageRmapRef previous,
        out bool existed)
    {
        var index = _index ??= new Directory();
        if (fk_rmap_slot(index) == _roots.Count) _roots.EnsureCapacity(checked(_roots.Count + 1));
        var rc = fk_rmap_change(index, pageIndex, hostPagePtr, entry.OwnerKind, Change.Put,
            new Alias(entry.GetKey()), default, entry.GuestPageStart, out var hit);
        if (rc <= 0) throw new InvalidOperationException("Inconsistent reverse-map owner.");
        existed = rc == 1;
        previous = existed ? Resolve(pageIndex, hit) : default;
        if (existed) return;
        var root = new AliasIndexKey(entry.Mm, entry.Vma);
        if (hit.Slot == _roots.Count) _roots.Add(root);
        else _roots[hit.Slot] = root;
    }

    public bool TryRemove(uint pageIndex, IntPtr hostPagePtr, HostPageRmapKey key, out HostPageRmapRef removed)
    {
        removed = default;
        if (_index == null || key.PageIndex != pageIndex || fk_rmap_change(_index, pageIndex, hostPagePtr,
                key.OwnerKind, Change.Remove, new Alias(key), default, 0, out var hit) == 0) return false;
        removed = Resolve(pageIndex, hit);
        _roots[hit.Slot] = default;
        return true;
    }

    public bool Contains(uint pageIndex, IntPtr hostPagePtr, HostPageRmapKey key) =>
        _index != null && key.PageIndex == pageIndex && fk_rmap_change(_index, pageIndex, hostPagePtr,
            key.OwnerKind, Change.Lookup, new Alias(key), default, 0, out _) != 0;

    public bool TryRebind(uint pageIndex, IntPtr hostPagePtr, HostPageRmapKey oldKey, HostPageRmapRef newEntry,
        out HostPageRmapRef previous)
    {
        previous = default;
        if (_index == null || oldKey.PageIndex != pageIndex || newEntry.PageIndex != pageIndex ||
            oldKey.OwnerKind != newEntry.OwnerKind || fk_rmap_change(_index, pageIndex, hostPagePtr,
                oldKey.OwnerKind, Change.Rebind, new Alias(oldKey), new Alias(newEntry.GetKey()),
                newEntry.GuestPageStart, out var hit) == 0) return false;
        previous = Resolve(pageIndex, hit);
        _roots[hit.Slot] = new AliasIndexKey(newEntry.Mm, newEntry.Vma);
        return true;
    }

    public void CollectHits(uint pageIndex, IntPtr hostPagePtr, HostPageRef hostPageRef, List<RmapHit> output) =>
        Visit(pageIndex, hostPagePtr, hostPageRef, ref output,
            static (HostPageRef host, in HostPageRmapRef entry, ref List<RmapHit> hits) =>
                hits.Add(new RmapHit(host, entry.Mm, entry.Vma, entry.OwnerKind, entry.PageIndex, entry.GuestPageStart)));

    public unsafe bool Visit<TState>(uint pageIndex, IntPtr hostPagePtr, HostPageRef hostPageRef, ref TState state,
        HostPageRmapVisitor<TState> visitor)
    {
        if (_index == null) return false;
        Hit* inline = stackalloc Hit[8];
        var count = checked((int)fk_rmap_snapshot(_index, pageIndex, hostPagePtr, inline, 8));
        if (count == 0) return false;
        if (count == 1)
        {
            visitor(hostPageRef, Resolve(pageIndex, inline[0]), ref state);
            return true;
        }
        // A reentrant visitor may detach an alias and recycle its slot.
        // Resolve every root before calling the first visitor.
        var entries = ArrayPool<HostPageRmapRef>.Shared.Rent(count);
        try
        {
            var buffer = count > 8 ? ArrayPool<Hit>.Shared.Rent(count) : null;
            try
            {
                fixed (Hit* data = buffer)
                {
                    var hits = data == null ? inline : data;
                    if (data != null && fk_rmap_snapshot(_index, pageIndex, hostPagePtr, data, (nuint)count) != (nuint)count)
                        throw new InvalidOperationException("Reverse mappings changed under the owner gate.");
                    for (var i = 0; i < count; i++) entries[i] = Resolve(pageIndex, hits[i]);
                }
            }
            finally
            {
                if (buffer != null) ArrayPool<Hit>.Shared.Return(buffer);
            }
            for (var i = 0; i < count; i++) visitor(hostPageRef, entries[i], ref state);
            return true;
        }
        finally
        {
            ArrayPool<HostPageRmapRef>.Shared.Return(entries, clearArray: true);
        }
    }
}
#endif
