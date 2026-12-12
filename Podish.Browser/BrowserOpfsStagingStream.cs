using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;

namespace Podish.Browser;

/// <summary>Sequential staging I/O for stopped-volume import and export.</summary>
[SupportedOSPlatform("browser")]
internal sealed partial class BrowserOpfsStagingStream(int token, FileAccess access, bool leaveOpen = false, long maxLength = long.MaxValue) : Stream
{
    private long _position;
    private bool _closed;
    public override bool CanRead => !_closed && (access & FileAccess.Read) != 0;
    public override bool CanWrite => !_closed && (access & FileAccess.Write) != 0;
    public override bool CanSeek => false;
    public override long Length => BrowserOpfsInterop.CheckLength(GetLength(token));
    public override long Position { get => _position; set => throw new NotSupportedException(); }
    public override void Flush() => BrowserOpfsInterop.Check(FlushHandle(token), "flush");

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    public override unsafe int Read(Span<byte> buffer)
    {
        if (!CanRead) throw new NotSupportedException();
        if (buffer.IsEmpty) return 0;
        int n;
        fixed (byte* pointer = buffer)
            n = BrowserOpfsInterop.Check(ReadInto(token, _position, (nint)pointer, buffer.Length), "read");
        _position += n;
        return n;
    }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
    public override unsafe void Write(ReadOnlySpan<byte> buffer)
    {
        if (!CanWrite) throw new NotSupportedException();
        if (buffer.Length > maxLength - _position)
            throw new InvalidDataException("Checkpoint file exceeds the size limit.");
        while (!buffer.IsEmpty)
        {
            int n;
            fixed (byte* pointer = buffer)
                n = BrowserOpfsInterop.Check(WriteFrom(token, _position, (nint)pointer, buffer.Length), "write");
            if (n <= 0 || n > buffer.Length) throw new IOException("Short OPFS staging write.");
            _position += n;
            buffer = buffer[n..];
        }
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    protected override void Dispose(bool disposing)
    {
        if (disposing && !_closed)
        {
            _closed = true;
            if (!leaveOpen) BrowserOpfsInterop.Close(token);
        }
        base.Dispose(disposing);
    }

    [JSImport("dataVolumeLength", "podish-data-volume")]
    private static partial double GetLength(int token);
    [JSImport("dataVolumeRead", "podish-data-volume")]
    private static unsafe partial int ReadInto(int token, double offset, nint pointer, int length);
    [JSImport("dataVolumeWrite", "podish-data-volume")]
    private static unsafe partial int WriteFrom(int token, double offset, nint pointer, int length);
    [JSImport("dataVolumeFlush", "podish-data-volume")]
    private static partial int FlushHandle(int token);
}
