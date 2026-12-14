using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.Core;

// Each provider owns one cache. Rust retains copies of the digest and payload,
// never a pointer into a managed string or an HTTP receive buffer.
internal sealed unsafe class NativeLayerCache : SafeHandleZeroOrMinusOneIsInvalid
{
    internal NativeLayerCache() : base(true) => SetHandle(fk_layer_cache_new());

    protected override bool ReleaseHandle()
    {
        fk_layer_cache_free(handle);
        return true;
    }

    internal int Plan(long dataOffset, long offset, int count, out long start, out int length, out int skip) =>
        fk_layer_cache_plan(this, dataOffset, offset, count, out start, out length, out skip);

    internal int Read(string digest, long start, int length, int skip, Span<byte> destination)
    {
        fixed (char* key = digest)
        fixed (byte* buffer = destination)
            return fk_layer_cache_read(this, key, digest.Length, start, length, skip, buffer, destination.Length);
    }

    internal void Store(string digest, long start, int length, ReadOnlySpan<byte> source)
    {
        fixed (char* key = digest)
        fixed (byte* buffer = source)
            fk_layer_cache_store(this, key, digest.Length, start, length, buffer, source.Length);
    }

    // Every successful Join needs one Leave, including after Complete or Fail.
    internal long Join(string digest, long start, int length)
    {
        fixed (char* key = digest)
            return fk_layer_cache_join(this, key, digest.Length, start, length);
    }

    internal bool Leave(long ticket) => fk_layer_cache_leave(this, ticket) != 0;

    internal bool Complete(long ticket, ReadOnlySpan<byte> source)
    {
        fixed (byte* buffer = source)
            return fk_layer_cache_complete(this, ticket, buffer, source.Length) != 0;
    }

    internal bool Fail(long ticket) => fk_layer_cache_fail(this, ticket) != 0;

    private const string Lib = NativeKernel.Library;
    [DllImport(Lib)] private static extern nint fk_layer_cache_new();
    [DllImport(Lib)] private static extern void fk_layer_cache_free(nint cache);
    [DllImport(Lib)] private static extern int fk_layer_cache_plan(NativeLayerCache cache,
        long dataOffset, long offset, int count, out long start, out int length, out int skip);
    [DllImport(Lib)] private static extern int fk_layer_cache_read(NativeLayerCache cache,
        char* digest, int digestLength, long start, int length, int skip, byte* destination, int capacity);
    [DllImport(Lib)] private static extern void fk_layer_cache_store(NativeLayerCache cache,
        char* digest, int digestLength, long start, int length, byte* source, int count);
    [DllImport(Lib)] private static extern long fk_layer_cache_join(NativeLayerCache cache,
        char* digest, int digestLength, long start, int length);
    [DllImport(Lib)] private static extern int fk_layer_cache_leave(NativeLayerCache cache, long ticket);
    [DllImport(Lib)] private static extern int fk_layer_cache_complete(NativeLayerCache cache,
        long ticket, byte* source, int count);
    [DllImport(Lib)] private static extern int fk_layer_cache_fail(NativeLayerCache cache, long ticket);
}
