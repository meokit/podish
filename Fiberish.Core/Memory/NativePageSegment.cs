#if FIBER_NATIVE_KERNEL
using System.Runtime.InteropServices;
using Fiberish.Core;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.Memory;

internal sealed class NativePageSegment : SafeHandleZeroOrMinusOneIsInvalid
{
    internal NativePageSegment(int pages, int hostSpan) : base(true)
    {
        SetHandle(fk_page_segment_new((nuint)pages, (nuint)hostSpan));
        if (IsInvalid) throw new InvalidOperationException("Could not create page segment metadata.");
    }

    private static byte Owner(AllocationClass cls, AllocationSource source, bool anonymous)
    {
        if ((uint)cls >= 5 || (uint)source >= 4)
            throw new ArgumentOutOfRangeException(nameof(cls), "Invalid allocation class or source.");
        return (byte)(1 + ((int)cls << 3) + ((int)source << 1) + (anonymous ? 1 : 0));
    }
    internal int Allocate(AllocationClass cls, AllocationSource source, bool anonymous) =>
        fk_page_segment_allocate(this, Owner(cls, source, anonymous));
    internal int Release(int page, AllocationClass cls, AllocationSource source, bool anonymous) =>
        fk_page_segment_release(this, (nuint)page, Owner(cls, source, anonymous));
    protected override bool ReleaseHandle() { fk_page_segment_drop(handle); return true; }

    [DllImport(NativeKernel.Library)] private static extern nint fk_page_segment_new(nuint pages, nuint hostSpan);
    [DllImport(NativeKernel.Library)] private static extern void fk_page_segment_drop(nint segment);
    [DllImport(NativeKernel.Library)] private static extern int fk_page_segment_allocate(NativePageSegment segment, byte owner);
    [DllImport(NativeKernel.Library)] private static extern int fk_page_segment_release(NativePageSegment segment, nuint page, byte owner);
}
internal sealed class NativePageDirectory : SafeHandleZeroOrMinusOneIsInvalid
{
    internal NativePageDirectory() : base(true) => SetHandle(fk_page_directory_new());
    internal void Clear() => fk_page_directory_clear(this);
    internal void Add(long id) => fk_page_directory_add(this, (ulong)id);
    internal void Remove(long id) => fk_page_directory_remove(this, (ulong)id);
    internal long Last => (long)fk_page_directory_last(this);
    internal int Count => checked((int)fk_page_directory_count(this));
    internal long Anonymous => fk_page_directory_anonymous(this);
    internal long Stat(int kind, int index, bool released) => fk_page_directory_stat(this, (nuint)kind, (nuint)index, released ? 1 : 0);
    internal void Account(AllocationClass cls, AllocationSource source, bool anonymous, bool release)
    {
        if (fk_page_directory_account(this, (nuint)cls, (nuint)source, anonymous ? 1 : 0, release ? 1 : 0) != 0)
            throw new ArgumentOutOfRangeException(nameof(cls), "Invalid allocation class or source.");
    }
    protected override bool ReleaseHandle() { fk_page_directory_drop(handle); return true; }

    [DllImport(NativeKernel.Library)] private static extern int fk_page_directory_account(NativePageDirectory directory, nuint cls, nuint source, int anonymous, int release);
    [DllImport(NativeKernel.Library)] private static extern long fk_page_directory_stat(NativePageDirectory directory, nuint kind, nuint index, int released);
    [DllImport(NativeKernel.Library)] private static extern long fk_page_directory_anonymous(NativePageDirectory directory);
    [DllImport(NativeKernel.Library)] private static extern nint fk_page_directory_new();
    [DllImport(NativeKernel.Library)] private static extern void fk_page_directory_drop(nint directory);
    [DllImport(NativeKernel.Library)] private static extern void fk_page_directory_clear(NativePageDirectory directory);
    [DllImport(NativeKernel.Library)] private static extern void fk_page_directory_add(NativePageDirectory directory, ulong id);
    [DllImport(NativeKernel.Library)] private static extern void fk_page_directory_remove(NativePageDirectory directory, ulong id);
    [DllImport(NativeKernel.Library)] private static extern ulong fk_page_directory_last(NativePageDirectory directory);
    [DllImport(NativeKernel.Library)] private static extern nuint fk_page_directory_count(NativePageDirectory directory);
}
#endif
