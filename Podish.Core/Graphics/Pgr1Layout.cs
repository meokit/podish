using System.Buffers.Binary;
using Fiberish.Core;

namespace Podish.Core.Graphics;

// Android PGR1 transport layout, independent of host graphics API. Keep the
// matching constants in gralloc-podish/podish_buffer.h (Android vendor patch).
internal readonly record struct Pgr1Metadata(int Fd, uint Width, uint Height, uint Format,
    uint PixelStride, uint Pitch, uint Offset, uint Size);

internal static class Pgr1Layout
{
    internal const uint RowAlignment = 256, MaxSide = 4096, MaxSize = 32u << 20;
    internal const int NativeHandleSize = 48;
    internal const uint Rgba8888 = 1, Rgbx8888 = 2, Bgra8888 = 5, ImplementationDefined = 0x22;
    internal static uint NormalizeFormat(uint format) => format switch
    {
        Rgba8888 or Rgbx8888 or Bgra8888 => format,
        ImplementationDefined => Rgba8888,
        _ => 0
    };

    internal static bool TryCalculate(uint width, uint height, uint hostAlignment, out uint pitch, out uint size)
    {
        pitch = size = 0;
        if (width is 0 or > MaxSide || height is 0 or > MaxSide || hostAlignment == 0 ||
            (hostAlignment & (hostAlignment - 1)) != 0) return false;
        ulong row = ((ulong)width * 4 + RowAlignment - 1) & ~(RowAlignment - 1UL);
        ulong bytes = (row * height + hostAlignment - 1) & ~(hostAlignment - 1UL);
        if (bytes is 0 or > MaxSize) return false;
        pitch = (uint)row; size = (uint)bytes;
        return true;
    }

    // Caller snapshots exactly one Android native_handle_t (12-byte header,
    // one fd and eight int fields) through its own guest MMU. No guest
    // pointer dereference or renderer-specific format capability here.
    internal static bool TryParse(ReadOnlySpan<byte> handle, out Pgr1Metadata metadata) =>
        TryParse(handle, (uint)Environment.SystemPageSize, out metadata);

    internal static bool TryParse(ReadOnlySpan<byte> handle, uint hostAlignment, out Pgr1Metadata metadata)
    {
        metadata = default;
        if (handle.Length != NativeHandleSize ||
            U32(handle, 0) != 12 || U32(handle, 4) != 1 || U32(handle, 8) != 8 ||
            U32(handle, 16) != 0x50475231) return false;
        int fd = unchecked((int)U32(handle, 12));
        uint width = U32(handle, 20), height = U32(handle, 24), format = U32(handle, 28);
        if (fd < 0 || format == 0 || NormalizeFormat(format) != format ||
            !TryCalculate(width, height, hostAlignment, out uint pitch, out uint size) ||
            U32(handle, 32) != pitch / 4 || U32(handle, 36) != pitch ||
            U32(handle, 40) != 0 || U32(handle, 44) != size) return false;
        metadata = new(fd, width, height, format, pitch / 4, pitch, 0, size);
        return true;
    }

    // Resolve the exact owner fd, typed emulator backing and allocation size;
    // nativeAlignment is the backend's independently queried import constraint.
    // AcquireDirect retains the backing and exclusive producer import lease.
    internal static SharedGpuPrimeLease? AcquireDirect(FiberTask task, in Pgr1Metadata metadata, ulong nativeAlignment)
    {
        if (!TryCalculate(metadata.Width, metadata.Height, (uint)Environment.SystemPageSize, out uint pitch, out uint size) ||
            metadata.Format == 0 || NormalizeFormat(metadata.Format) != metadata.Format ||
            metadata.Pitch != pitch || metadata.PixelStride != pitch / 4 || metadata.Offset != 0 ||
            metadata.Size != size || metadata.Fd < 0) return null;
        var file = task.Process.Syscalls.PinFD(metadata.Fd, task);
        if (file == null) return null;
        try { return SharedGpuPrime.AcquireDirect(file, metadata.Size, nativeAlignment); }
        finally { file.Close(); }
    }

    private static uint U32(ReadOnlySpan<byte> bytes, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(bytes[offset..]);
}
