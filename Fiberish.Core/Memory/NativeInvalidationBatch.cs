#if FIBER_NATIVE_KERNEL
using System.Runtime.InteropServices;
using Fiberish.Core;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.Memory;

internal sealed class NativeInvalidationBatch : SafeHandleZeroOrMinusOneIsInvalid
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct Entry { internal uint Target, Padding; internal ulong Page; }
    internal NativeInvalidationBatch() : base(true) => SetHandle(fk_coherence_batch_new());
    internal unsafe int Count => checked((int)fk_coherence_batch_snapshot(this, null, 0));
    internal void AddHostPage(nint page) => fk_coherence_host_page(this, page);
    [DllImport(NativeKernel.Library)] private static extern void fk_coherence_host_page(NativeInvalidationBatch batch, nint page);
    internal void Clear() => fk_coherence_batch_clear(this);
    internal void Add(nuint writer, nuint identity, int target, ulong page) => fk_coherence_batch_add(this, writer, identity, (uint)target, page);
    internal unsafe Entry[] Snapshot()
    {
        var count = Count;
        if (count == 0) return Array.Empty<Entry>();
        var result = new Entry[count];
        fixed (Entry* p = result) fk_coherence_batch_snapshot(this, p, (nuint)count);
        return result;
    }
    protected override bool ReleaseHandle() { fk_coherence_batch_drop(handle); return true; }
    [DllImport(NativeKernel.Library)] private static extern nint fk_coherence_batch_new();
    [DllImport(NativeKernel.Library)] private static extern void fk_coherence_batch_drop(nint batch);
    [DllImport(NativeKernel.Library)] private static extern void fk_coherence_batch_clear(NativeInvalidationBatch batch);
    [DllImport(NativeKernel.Library)] private static extern void fk_coherence_batch_add(NativeInvalidationBatch batch, nuint writer, nuint identity, uint target, ulong page);
    [DllImport(NativeKernel.Library)] private static extern unsafe nuint fk_coherence_batch_snapshot(NativeInvalidationBatch batch, Entry* output, nuint capacity);
}
#endif
