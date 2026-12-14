#if FIBER_NATIVE_KERNEL
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Fiberish.Core;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.Memory;

// Managed VMAs stay strongly rooted in the attachment list. IDs carry only
// identity across the ABI and cannot retain a VMA after the list releases it.
internal sealed class NativeMemoryObject : SafeHandleZeroOrMinusOneIsInvalid
{
    private sealed class Identity { internal readonly ulong Value = unchecked((ulong)Interlocked.Increment(ref _nextId)); }
    private static long _nextId;
    private static readonly ConditionalWeakTable<VmArea, Identity> Ids = new();
    private static ulong Id(VmArea vma) => Ids.GetValue(vma, static _ => new Identity()).Value;

    internal NativeMemoryObject(NativeMemoryObject? parent = null) : base(true)
    {
        SetHandle(parent == null ? fk_mm_object_new() : fk_mm_object_child(parent));
    }
    internal void InheritForkOrigin(NativeMemoryObject parent) => fk_mm_object_fork_origin(this, parent);
    internal void AddRef()
    {
        if (fk_mm_object_addref(this) == 0) throw new ObjectDisposedException(nameof(NativeMemoryObject));
    }
    internal bool ReleaseRef() => fk_mm_object_release(this) != 0;
    internal bool Attach(VmArea vma, int count, uint start, uint end, out int index)
    {
        var result = fk_mm_object_attach(this, Id(vma), (nuint)count, start, end, out var nativeIndex);
        index = checked((int)nativeIndex);
        return result == 1;
    }
    internal bool Detach(VmArea vma, VmArea lastVma, out int index)
    {
        var result = fk_mm_object_detach(this, Id(vma), Id(lastVma), out var nativeIndex);
        index = checked((int)nativeIndex);
        return result != 0;
    }
    internal void UpdateRange(VmArea vma, uint start, uint end) => fk_mm_object_update_range(this, Id(vma), start, end);
    internal void Move(VmArea vma, int index) => fk_mm_object_move(this, Id(vma), (nuint)index);
    internal bool TryGetValue(VmArea vma, out int index)
    {
        var found = fk_mm_object_get(this, Id(vma), out var nativeIndex) != 0;
        index = checked((int)nativeIndex);
        return found;
    }
    internal int this[VmArea vma] { set => fk_mm_object_set(this, Id(vma), (nuint)value); }
    internal bool Remove(VmArea vma, out int index)
    {
        var found = fk_mm_object_remove(this, Id(vma), out var nativeIndex) != 0;
        index = checked((int)nativeIndex);
        return found;
    }
    internal void Clear() => fk_mm_object_clear(this);
    internal bool Exclusive(VmArea vma) => fk_mm_object_exclusive(this, Id(vma)) != 0;
    internal static uint RangeEnd(uint start, ulong length)
    {
        if (fk_mm_object_range(start, length, out var end) == 0) throw new OverflowException();
        return end;
    }
    internal unsafe int Select(uint page, Span<nuint> slots)
    {
        fixed (nuint* output = slots)
        {
            var count = fk_mm_object_select(this, page, output, (nuint)slots.Length);
            if (count > (nuint)slots.Length) throw new InvalidOperationException("Attachment selection buffer is too small.");
            return checked((int)count);
        }
    }
    internal static bool RmapPolicy(int action, uint start = 0, uint end = 0, uint page = 0,
        bool sameOwner = false, bool privateMap = false, bool shadowed = false, bool zero = false) =>
        fk_mm_object_rmap_policy(action, start, end, page, sameOwner ? 1 : 0, privateMap ? 1 : 0,
            shadowed ? 1 : 0, zero ? 1 : 0) != 0;
    protected override bool ReleaseHandle() { fk_mm_object_drop(handle); return true; }
    private const string Lib = NativeKernel.Library;
    [DllImport(Lib)] private static extern nint fk_mm_object_child(NativeMemoryObject parent);
    [DllImport(Lib)] private static extern void fk_mm_object_fork_origin(NativeMemoryObject child, NativeMemoryObject parent);
    [DllImport(Lib)] private static extern int fk_mm_object_rmap_policy(int action, uint start, uint end, uint page,
        int sameOwner, int privateMap, int shadowed, int zero);
    [DllImport(Lib)] private static extern nint fk_mm_object_new();
    [DllImport(Lib)] private static extern void fk_mm_object_drop(nint obj);
    [DllImport(Lib)] private static extern int fk_mm_object_addref(NativeMemoryObject obj);
    [DllImport(Lib)] private static extern int fk_mm_object_release(NativeMemoryObject obj);
    [DllImport(Lib)] private static extern int fk_mm_object_range(uint start, ulong length, out uint end);
    [DllImport(Lib)] private static extern unsafe nuint fk_mm_object_select(NativeMemoryObject obj, uint page, nuint* slots, nuint capacity);
    [DllImport(Lib)] private static extern void fk_mm_object_update_range(NativeMemoryObject obj, ulong id, uint start, uint end);
    [DllImport(Lib)] private static extern void fk_mm_object_move(NativeMemoryObject obj, ulong id, nuint index);
    [DllImport(Lib)] private static extern int fk_mm_object_attach(NativeMemoryObject obj, ulong id, nuint count, uint start, uint end, out nuint index);
    [DllImport(Lib)] private static extern int fk_mm_object_detach(NativeMemoryObject obj, ulong id, ulong lastId, out nuint index);
    [DllImport(Lib)] private static extern int fk_mm_object_get(NativeMemoryObject obj, ulong id, out nuint index);
    [DllImport(Lib)] private static extern void fk_mm_object_set(NativeMemoryObject obj, ulong id, nuint index);
    [DllImport(Lib)] private static extern int fk_mm_object_remove(NativeMemoryObject obj, ulong id, out nuint index);
    [DllImport(Lib)] private static extern void fk_mm_object_clear(NativeMemoryObject obj);
    [DllImport(Lib)] private static extern int fk_mm_object_exclusive(NativeMemoryObject obj, ulong id);
}
#endif
