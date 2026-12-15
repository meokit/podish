#if FIBER_NATIVE_KERNEL
using Fiberish.Core;
using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;

namespace Fiberish.Memory;

internal sealed class NativeRangeHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    [DllImport(NativeKernel.Library)] private static extern unsafe int fk_area_label(NativeRangeHandle area, nuint which, char* output, int capacity);
    [DllImport(NativeKernel.Library)] private static extern unsafe void fk_area_set_label(NativeRangeHandle area, nuint which, char* data, int length);
    internal unsafe string? Label(nuint which)
    {
        Span<char> buffer = stackalloc char[96];
        while (true)
        {
            int len;
            fixed (char* output = buffer)
                len = fk_area_label(this, which, output, buffer.Length);
            if (len < 0) return null;
            if (len <= buffer.Length) return new string(buffer[..len]);
            buffer = new char[len];
        }
    }
    internal unsafe void SetLabel(nuint which, string? value)
    {
        fixed (char* data = value)
            fk_area_set_label(this, which, data, value?.Length ?? -1);
    }

    internal enum FileReadMode { Owner, Parallel, SharedCache }

    [StructLayout(LayoutKind.Sequential)]
    internal struct FileRead
    {
        internal long Offset;
        internal uint Index;
        internal int Length;
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct TruncatePlan
    {
        internal ulong From, Length, Tail;
        internal uint TailIndex;
        internal int TailAction;
    }
    [DllImport(NativeKernel.Library)] internal static extern int fk_area_truncate(NativeRangeHandle area,
        ulong size, out TruncatePlan plan);
    [DllImport(NativeKernel.Library)] internal static extern int fk_area_code_range(NativeRangeHandle area,
        long start, long length, out ulong guest, out ulong count);
    [DllImport(NativeKernel.Library)] internal static extern ulong fk_area_file_bytes(NativeRangeHandle area, ulong size);
    [DllImport(NativeKernel.Library)] internal static extern int fk_area_file_read(NativeRangeHandle area, ulong address,
        ulong size, NativeFaultAccess access, FileReadMode mode, out FileRead read);
    [DllImport(NativeKernel.Library)] internal static extern int fk_area_zero_candidate(NativeRangeHandle area, ulong page,
        int live, out uint index);
    [DllImport(NativeKernel.Library)] internal static extern int fk_area_copy(NativeRangeHandle area, NativeRangeHandle child, int fork);
    internal NativeRangeHandle(nint range) : base(true) => SetHandle(range);
    internal NativeRangeHandle() : base(true) => SetHandle(fk_area_new());
    protected override bool ReleaseHandle() { fk_area_drop(handle); return true; }
    [DllImport(NativeKernel.Library)] internal static extern ulong fk_area_get(NativeRangeHandle area, uint field);
    [DllImport(NativeKernel.Library)] internal static extern void fk_area_set(NativeRangeHandle area, uint field, ulong value);
    [DllImport(NativeKernel.Library)] internal static extern void fk_area_trim_zero(NativeRangeHandle area);
    [DllImport(NativeKernel.Library)] private static extern nint fk_area_new();
    [DllImport(NativeKernel.Library)] private static extern void fk_area_drop(nint area);
    [DllImport(NativeKernel.Library)] internal static extern ulong fk_area_start(NativeRangeHandle area);
    [DllImport(NativeKernel.Library)] internal static extern ulong fk_area_end(NativeRangeHandle area);
    [DllImport(NativeKernel.Library)] internal static extern void fk_area_set_start(NativeRangeHandle area, ulong value);
    [DllImport(NativeKernel.Library)] internal static extern void fk_area_set_end(NativeRangeHandle area, ulong value);
}

internal sealed class NativeVmaIndex : SafeHandleZeroOrMinusOneIsInvalid
{
    [DllImport(NativeKernel.Library)] internal static extern int fk_vm_ref(NativeVmaIndex index, int futex, int delta);
    [DllImport(NativeKernel.Library)] internal static extern unsafe nuint fk_vm_merge_ranges(VMAManager.NativeRange* data, nuint length);
    internal enum ZeroTransition { Publish, Take, Discard }
    [DllImport(NativeKernel.Library)] internal static extern ulong fk_vm_zero_reserve(NativeVmaIndex index, ulong page);
    [DllImport(NativeKernel.Library)] internal static extern ulong fk_vm_zero_reserve_identity(NativeVmaIndex index, ulong page, ulong area, ulong anon, uint pageIndex);
    [DllImport(NativeKernel.Library)] internal static extern int fk_vm_zero_matches(NativeVmaIndex index, ulong page, ulong ticket, ulong area, ulong anon, uint pageIndex);
    [DllImport(NativeKernel.Library)] internal static extern ulong fk_vm_zero_ticket(NativeVmaIndex index, ulong page);
    [DllImport(NativeKernel.Library)] internal static extern int fk_vm_zero_transition(NativeVmaIndex index,
        ulong page, ulong ticket, ZeroTransition action);
    internal NativeVmaIndex() : base(true) => SetHandle(fk_vm_new());
    protected override bool ReleaseHandle() { fk_vm_drop(handle); return true; }
    [DllImport(NativeKernel.Library)] private static extern nint fk_vm_new();
    [DllImport(NativeKernel.Library)] private static extern void fk_vm_drop(nint index);
    [DllImport(NativeKernel.Library)] internal static extern ulong fk_vm_generation(NativeVmaIndex index);
    [DllImport(NativeKernel.Library)] internal static extern void fk_vm_put(NativeVmaIndex index, nuint slot, NativeRangeHandle area, int replace);
    [DllImport(NativeKernel.Library)] internal static extern void fk_vm_remove(NativeVmaIndex index, nuint slot, nuint count);
    [DllImport(NativeKernel.Library)] internal static extern int fk_vm_lower_bound(NativeVmaIndex index, ulong address);
    [DllImport(NativeKernel.Library)] internal static extern int fk_vm_first_after(NativeVmaIndex index, ulong address);
    [DllImport(NativeKernel.Library)] internal static extern int fk_vm_find(NativeVmaIndex index, ulong address);
    [DllImport(NativeKernel.Library)] internal static extern int fk_vm_window(NativeVmaIndex index, ulong start, ulong end, out int first, out int last);
    [DllImport(NativeKernel.Library)] internal static extern int fk_vm_contiguous_window(NativeVmaIndex index, ulong start, ulong end, out int first, out int last);
    [DllImport(NativeKernel.Library)] internal static extern int fk_vm_inherited_count(NativeVmaIndex index);
    [DllImport(NativeKernel.Library)] internal static extern ulong fk_vm_choose(NativeVmaIndex index, in Layout layout, ulong size);
    [DllImport(NativeKernel.Library)] internal static extern int fk_vm_prepare_map(NativeVmaIndex index, in Layout layout,
        NativeRangeHandle area, ulong hint, ulong length, Protection perms, MapFlags flags, long offset, int file, out Plan plan);
    [DllImport(NativeKernel.Library)] internal static extern int fk_vm_publish_map(NativeVmaIndex index, in Plan plan, NativeRangeHandle area);

    internal enum Backing { None, Zero, Shmem, File }
    [StructLayout(LayoutKind.Sequential)]
    internal struct Layout
    {
        public ulong TaskSize, LowBase;
        public int Android, MaxMaps;
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct Plan
    {
        public ulong Start, End, Generation;
        public int Slot;
        public Backing Backing;
    }
}
#endif
