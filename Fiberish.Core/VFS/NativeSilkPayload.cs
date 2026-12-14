using System.Runtime.InteropServices;
using Fiberish.Core;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.VFS;

internal sealed class NativeSilkPayload : SafeHandleZeroOrMinusOneIsInvalid
{
    private const string Lib = NativeKernel.Library;
    internal const int Inline = 1;
    internal const int Promote = 2;

    internal NativeSilkPayload(long quota, int threshold) : base(true) =>
        SetHandle(fk_silk_payload_new(quota, threshold));

    protected override bool ReleaseHandle()
    {
        fk_silk_payload_free(handle);
        return true;
    }

    internal long UsedBytes => fk_silk_payload_used(this);
    internal long FreeBytes => fk_silk_payload_free_bytes(this);
    internal bool CreateInline => fk_silk_payload_create_inline(this) != 0;

    internal void Reset(long used)
    {
        if (fk_silk_payload_reset(this, used) < 0)
            throw new InvalidDataException("Invalid SilkFS logical byte count.");
    }

    internal void Account(ulong previous, ulong size)
    {
        if (fk_silk_payload_account(this, previous, size) < 0)
            throw new InvalidOperationException("SilkFS logical byte accounting overflow or underflow.");
    }

    internal int LimitWrite(long size, long offset, int count) => fk_silk_payload_limit(this, size, offset, count);
    internal int Write(long size, long offset, long count, bool inline, out long end) =>
        fk_silk_payload_write(this, size, offset, count, inline ? 1 : 0, out end);
    internal int Resize(long previous, long size, bool inline) =>
        fk_silk_payload_resize(this, previous, size, inline ? 1 : 0);

    [DllImport(Lib)] private static extern nint fk_silk_payload_new(long quota, int threshold);
    [DllImport(Lib)] private static extern void fk_silk_payload_free(nint state);
    [DllImport(Lib)] private static extern long fk_silk_payload_used(NativeSilkPayload state);
    [DllImport(Lib)] private static extern long fk_silk_payload_free_bytes(NativeSilkPayload state);
    [DllImport(Lib)] private static extern int fk_silk_payload_reset(NativeSilkPayload state, long used);
    [DllImport(Lib)] private static extern int fk_silk_payload_account(NativeSilkPayload state, ulong previous, ulong size);
    [DllImport(Lib)] private static extern int fk_silk_payload_create_inline(NativeSilkPayload state);
    [DllImport(Lib)] private static extern int fk_silk_payload_limit(NativeSilkPayload state, long size,
        long offset, int count);
    [DllImport(Lib)] private static extern int fk_silk_payload_write(NativeSilkPayload state, long size,
        long offset, long count, int inline, out long end);
    [DllImport(Lib)] private static extern int fk_silk_payload_resize(NativeSilkPayload state, long previous,
        long size, int inline);
}
