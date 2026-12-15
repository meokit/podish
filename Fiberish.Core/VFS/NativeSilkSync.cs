using System.Runtime.InteropServices;
using Fiberish.Core;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.VFS;

internal sealed class NativeSilkSync : SafeHandleZeroOrMinusOneIsInvalid
{
    [Flags]
    internal enum Facts
    {
        File = 1, External = 2, Full = 4, Force = 8, MappingDirty = 16, RetryDirty = 32,
        Range = 64, RangeDirty = 128
    }
    internal enum Step { Done, Pages, Windows, Payload, Metadata }

    internal NativeSilkSync() : base(true) => SetHandle(fk_silk_sync_new());
    protected override bool ReleaseHandle()
    {
        fk_silk_sync_drop(handle);
        return true;
    }

    internal void MarkMetadataDirty() => fk_silk_sync_dirty(this);
    internal void MarkPages(long first, long last) => fk_silk_sync_mark(this, first, last);
    internal ulong Version(long page) => fk_silk_sync_version(this, page);
    internal bool TryComplete(long page, ulong version) => fk_silk_sync_complete(this, page, version) != 0;
    internal void Remove(long page) => fk_silk_sync_remove(this, page);
    internal void Truncate(long first) => fk_silk_sync_truncate(this, first);
    internal bool HasFrom(long first) => fk_silk_sync_has_from(this, first) != 0;
    internal Step Next(Facts facts, Step previous, int result, long first, long last) =>
        fk_silk_sync_next(this, facts, previous, result, first, last);

    private const string Lib = NativeKernel.Library;
    [DllImport(Lib)] private static extern nint fk_silk_sync_new();
    [DllImport(Lib)] private static extern void fk_silk_sync_drop(nint sync);
    [DllImport(Lib)] private static extern void fk_silk_sync_dirty(NativeSilkSync sync);
    [DllImport(Lib)] private static extern void fk_silk_sync_mark(NativeSilkSync sync, long first, long last);
    [DllImport(Lib)] private static extern ulong fk_silk_sync_version(NativeSilkSync sync, long page);
    [DllImport(Lib)] private static extern int fk_silk_sync_complete(NativeSilkSync sync, long page, ulong version);
    [DllImport(Lib)] private static extern void fk_silk_sync_remove(NativeSilkSync sync, long page);
    [DllImport(Lib)] private static extern void fk_silk_sync_truncate(NativeSilkSync sync, long first);
    [DllImport(Lib)] private static extern int fk_silk_sync_has_from(NativeSilkSync sync, long first);
    [DllImport(Lib)] private static extern Step fk_silk_sync_next(NativeSilkSync sync, Facts facts, Step previous, int result, long first, long last);
}
