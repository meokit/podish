using System.Runtime.Versioning;

namespace Podish.Browser;

/// <summary>Sequential, bounded-memory output for an explicit stopped-volume archive.</summary>
[SupportedOSPlatform("browser")]
internal sealed class BrowserVolumeWriteStream(BrowserDataVolume destination) : Stream
{
    private long _position;
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => _position;
    public override long Position
    {
        get => _position;
        set => throw new NotSupportedException();
    }
    public override void Flush() => destination.Flush();
    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
    public override void Write(ReadOnlySpan<byte> buffer)
    {
        destination.Write(_position, buffer);
        _position = checked(_position + buffer.Length);
    }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
