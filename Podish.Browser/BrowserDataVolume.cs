using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using Fiberish.Native;
using Fiberish.VFS;

namespace Podish.Browser;

/// <summary>One exclusively opened OPFS sync access handle, supplied by the worker launcher.</summary>
[SupportedOSPlatform("browser")]
internal sealed partial class BrowserDataVolume(int token) : IPersistentVolumeStorage
{
    private bool _closed;

    public long Length
    {
        get
        {
            var result = GetLength(token);
            if (result < 0) throw Error((int)result, "stat");
            return checked((long)result);
        }
    }

    public unsafe int Read(long offset, Span<byte> destination)
    {
        if (destination.IsEmpty) return 0;
        fixed (byte* pointer = destination)
        {
            var result = ReadInto(token, offset, (nint)pointer, destination.Length);
            if (result < 0) throw Error(result, "read");
            return result;
        }
    }

    public unsafe void Write(long offset, ReadOnlySpan<byte> source)
    {
        while (!source.IsEmpty)
        {
            int result;
            fixed (byte* pointer = source)
                result = WriteFrom(token, offset, (nint)pointer, source.Length);
            if (result < 0) throw Error(result, "write");
            if (result == 0 || result > source.Length) throw Error(-(int)Errno.EIO, "short write");
            offset += result;
            source = source[result..];
        }
    }

    public void Flush()
    {
        var rc = FlushHandle(token);
        if (rc < 0) throw Error(rc, "flush");
    }

    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        CloseHandle(token);
    }

    private static PersistentVolumeIOException Error(int rc, string operation) =>
        new(-rc, $"OPFS data volume {operation} failed: {-rc}");

    [JSImport("dataVolumeLength", "podish-data-volume")]
    private static partial double GetLength(int token);

    [JSImport("dataVolumeRead", "podish-data-volume")]
    private static unsafe partial int ReadInto(int token, double offset, nint pointer, int length);

    [JSImport("dataVolumeWrite", "podish-data-volume")]
    private static unsafe partial int WriteFrom(int token, double offset, nint pointer, int length);

    [JSImport("dataVolumeFlush", "podish-data-volume")]
    private static partial int FlushHandle(int token);

    [JSImport("dataVolumeClose", "podish-data-volume")]
    private static partial void CloseHandle(int token);
}
