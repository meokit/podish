#if FIBER_NATIVE_KERNEL
using System.Runtime.InteropServices;
using Fiberish.Core;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.VFS;

// Each effect returns to the caller before filesystem or host operations run.
internal sealed class NativeWritebackPlan : SafeHandleZeroOrMinusOneIsInvalid
{
    internal NativeWritebackPlan(int length, bool durable) : base(true) => SetHandle(fk_writeback_new(length, durable ? 1 : 0));
    internal int Next(int reply) => fk_writeback_next(this, reply);
    protected override bool ReleaseHandle() { fk_writeback_drop(handle); return true; }
    private const string Lib = NativeKernel.Library;
    [DllImport(Lib)] private static extern nint fk_writeback_new(int length, int durable);
    [DllImport(Lib)] private static extern void fk_writeback_drop(nint plan);
    [DllImport(Lib)] private static extern int fk_writeback_next(NativeWritebackPlan plan, int reply);
}

internal sealed class NativeWritebackBatch : SafeHandleZeroOrMinusOneIsInvalid
{
    internal NativeWritebackBatch(bool sync, bool durable) : base(true) => SetHandle(fk_writeback_batch_new(sync ? 1 : 0, durable ? 1 : 0));
    internal unsafe void SetPages(uint[] pages)
    {
        fixed (uint* ptr = pages) fk_writeback_batch_pages(this, ptr, (nuint)pages.Length);
    }
    internal int Next(int reply, out uint page) => fk_writeback_batch_next(this, reply, out page);
    protected override bool ReleaseHandle() { fk_writeback_batch_drop(handle); return true; }
    private const string Lib = NativeKernel.Library;
    [DllImport(Lib)] private static extern nint fk_writeback_batch_new(int sync, int durable);
    [DllImport(Lib)] private static extern void fk_writeback_batch_drop(nint batch);
    [DllImport(Lib)] private static extern unsafe void fk_writeback_batch_pages(NativeWritebackBatch batch, uint* pages, nuint count);
    [DllImport(Lib)] private static extern int fk_writeback_batch_next(NativeWritebackBatch batch, int reply, out uint page);
}
#endif
