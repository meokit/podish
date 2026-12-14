#if FIBER_NATIVE_KERNEL
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.Core;

internal sealed class NativeRestoreMm : SafeHandleZeroOrMinusOneIsInvalid
{
    internal NativeRestoreMm() : base(true) => SetHandle(fk_restore_mm_new());
    internal void Add(ulong start, ulong length, int index) => fk_restore_mm_add(this, start, length, (nuint)index);
    internal unsafe int[] Order(int count, ulong limit)
    {
        var native = new nuint[count];
        fixed (nuint* p = native)
            if (fk_restore_mm_order(this, limit, p, (nuint)count) == 0)
                throw new InvalidDataException("Invalid or overlapping checkpoint mapping.");
        var result = new int[count];
        for (var i = 0; i < count; i++) result[i] = checked((int)native[i]);
        return result;
    }
    internal static int PageAction(bool zero, int? backing, bool existing) =>
        fk_restore_page_action(zero ? 1 : 0, backing ?? 0, existing ? 1 : 0);
    protected override bool ReleaseHandle() { fk_restore_mm_drop(handle); return true; }
    private const string Lib = NativeKernel.Library;
    [DllImport(Lib)] private static extern nint fk_restore_mm_new();
    [DllImport(Lib)] private static extern void fk_restore_mm_drop(nint plan);
    [DllImport(Lib)] private static extern void fk_restore_mm_add(NativeRestoreMm plan, ulong start, ulong length, nuint index);
    [DllImport(Lib)] private static extern unsafe int fk_restore_mm_order(NativeRestoreMm plan, ulong limit, nuint* output, nuint capacity);
    [DllImport(Lib)] private static extern int fk_restore_page_action(int zero, int backing, int existing);
}

internal sealed class NativeRestorePages : SafeHandleZeroOrMinusOneIsInvalid
{
    internal NativeRestorePages(ulong length) : base(true) => SetHandle(fk_restore_pages_new(length));
    internal bool Add(ulong offset) => fk_restore_pages_add(this, offset, 0) != 0;
    internal bool AddExecutable(ulong offset) => fk_restore_pages_add(this, offset, 1) != 0;
    internal bool Contains(ulong offset) => fk_restore_pages_contains(this, offset) != 0;
    protected override bool ReleaseHandle() { fk_restore_pages_drop(handle); return true; }
    private const string Lib = NativeKernel.Library;
    [DllImport(Lib)] private static extern nint fk_restore_pages_new(ulong length);
    [DllImport(Lib)] private static extern void fk_restore_pages_drop(nint pages);
    [DllImport(Lib)] private static extern int fk_restore_pages_add(NativeRestorePages pages, ulong offset, int executable);
    [DllImport(Lib)] private static extern int fk_restore_pages_contains(NativeRestorePages pages, ulong offset);
}
#endif
